using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Login;
using HackPDM.Settings;
using HackPDM.Shell;

namespace HackPDM.Automation;

internal static partial class UiAutomationCommands
{
	private const long MaxProfileBytes = 64 * 1024;
	private static readonly SemaphoreSlim SessionGate = new( 1, 1 );

	private static void RegisterSession( AutomationRegistry r )
	{
		r.Register(
			"session.login",
			"Sign in to Odoo",
			"Signs in like the Profile Manager's 'Odoo Login' button (server check, metadata sync, client compatibility check). "
				+ "Connection fields that are passed apply only for this login attempt unless it succeeds; omitted ones keep the saved profile values. "
				+ "Returns whether it succeeded and the login status messages.",
			s => s.String( "address", "Server host name or IP" )
				.String( "port", "Server port" )
				.Boolean( "https", "Use HTTPS" )
				.String( "database", "Odoo database" )
				.String( "user", "Odoo login" )
				.String( "password", "Odoo password or API key" )
				.String( "vault_path", "Absolute local working folder" )
				.Integer( "timeout_ms", "Maximum wait", @default: 120_000, minimum: 1000, maximum: 600_000 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] ),
			AutomationHints.RequiresUi | AutomationHints.OpenWorld,
			async ( a, ctx, token ) =>
			{
				await SessionGate.WaitAsync( token );
				bool releaseInFinally = true;
				bool stateMutated = false;
				bool loggedIn = false;
				bool vaultChanged = false;
				Task<object?>? loginTask = null;
				List<KeyValuePair<string, object?>> persistBatch = new( 5 );
				string? prevAddress = null, prevPort = null, prevDb = null, prevUrl = null, prevUser = null, prevPass = null;
				bool prevUseHttps = true;
				string prevVault = "";
				string? effectiveVault = null;

				async Task RestoreIfNotLoggedInAsync()
				{
					bool nowLoggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
					if( nowLoggedIn || !stateMutated )
						return;
					await Task.Run( () =>
					{
						OdooDefaults odoo = OdooDefaults.Instance;
						odoo.Connection.ApplyConnectionAndCredentials(
							prevAddress ?? "",
							prevPort ?? "",
							prevDb ?? "",
							prevUseHttps,
							credentialTarget: null,
							hasExplicitDedicatedTarget: false,
							username: prevUser,
							password: prevPass,
							persistBatch: null );
						if( string.IsNullOrEmpty( prevUser ) )
							odoo.OdooUser = prevUser;
						if( string.IsNullOrEmpty( prevPass ) )
							odoo.OdooPass = prevPass;
						odoo.OdooUrl = prevUrl;
						if( vaultChanged )
							HackDefaults.Instance.SetPwaPathCached( prevVault );
					} );
					if( vaultChanged )
						await AppComposition.OnVaultPathChangedAsync();
				}

				try
				{
					string? address = a.String( "address" );
					string? port = a.String( "port" );
					bool? https = a.Bool( "https" );
					string? db = a.String( "database" );
					string? user = a.String( "user" );
					string? pass = a.String( "password" );
					string? vault = a.String( "vault_path" );
					bool hasEndpoint = a.Has( "address" ) || a.Has( "port" ) || a.Has( "https" );
					bool hasDb = a.Has( "database" );
					bool hasUser = a.Has( "user" );
					bool hasPass = a.Has( "password" );
					bool hasVault = a.Has( "vault_path" );
					bool hasAnyOverride = hasEndpoint || hasDb || hasUser || hasPass || hasVault;

					if( ( hasEndpoint || hasDb || hasVault ) && !ctx.Registry.Policy.AllowDestructive )
						throw new AutomationException( AutomationErrorCodes.Disabled, "overriding address, port, https, database, or vault_path in session.login is disabled when destructive commands are disabled" );

					EndpointValidationResult? validatedEndpoint = null;
					await Task.Run( () =>
					{
						OdooDefaults odoo = OdooDefaults.Instance;
						prevAddress = odoo.OdooAddress;
						prevPort = odoo.OdooPort;
						prevDb = odoo.OdooDb;
						prevUseHttps = odoo.OdooUseHttps;
						prevUrl = odoo.OdooUrl;
						prevUser = odoo.OdooUser;
						prevPass = odoo.OdooPass;
						prevVault = HackDefaults.Instance.PwaPathAbsolute;

						if( hasEndpoint )
						{
							string effAddress = address ?? prevAddress ?? "";
							string effPort = port ?? prevPort ?? "";
							bool effHttps = https ?? prevUseHttps;
							validatedEndpoint = OdooSettingsLogic.ValidateAndNormalizeEndpoint( effAddress, effPort, effHttps );
							if( !validatedEndpoint.IsValid )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, validatedEndpoint.ErrorMessage ?? "invalid Odoo endpoint" );
						}

						string nextUrl = validatedEndpoint?.BuiltUrl ?? prevUrl ?? "";
						string nextDb = ( db ?? prevDb ?? "" ).Trim();
						string nextUser = user ?? prevUser ?? "";
						bool targetIdentityChanged = !string.Equals( prevUrl ?? "", nextUrl, StringComparison.OrdinalIgnoreCase )
							|| !string.Equals( prevDb?.Trim() ?? "", nextDb, StringComparison.Ordinal )
							|| !string.Equals( prevUser ?? "", nextUser, StringComparison.Ordinal );
						if( targetIdentityChanged && string.IsNullOrEmpty( pass ) )
							throw new AutomationException( AutomationErrorCodes.InvalidArguments, "password is required when changing address, port, https, database, or user" );

						if( vault is { Length: > 0 } )
						{
							if( !HackSettingsLogic.IsValidDirectoryPath( vault ) )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, "invalid vault_path directory path" );
							if( File.Exists( vault ) || PwaPaths.IsReparsePointOrSymlink( vault ) )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, "vault_path cannot be a file, symlink, or reparse point" );
							if( HackSettingsLogic.ArePathsOverlapping( vault, PdmConstants.TemporaryPath ) )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, "vault_path cannot overlap with TemporaryPath" );
							if( HackSettingsLogic.ArePathsOverlapping( vault, AppDataPaths.Config ) )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, "vault_path cannot overlap with config directory" );
							if( HackSettingsLogic.ArePathsOverlapping( vault, AppDataPaths.Data ) )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, "vault_path cannot overlap with data directory" );
							effectiveVault = Path.GetFullPath( vault );
						}
					}, token );

					// Navigate to ProfileManager and ensure it is idle BEFORE mutating OdooDefaults / session state
					await UiThread.RunAsync( () =>
					{
						if( HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView )
							AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager );
					}, token );
					bool active = await UiThread.WaitUntilAsync( () => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView, TimeSpan.FromSeconds( 10 ), token );
					if( !active )
						throw new AutomationException( AutomationErrorCodes.Timeout, "ProfileManagerView did not become active within 10 s" );
					bool ready = await UiThread.WaitUntilAsync(
						() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView view && !view.ViewModel.IsBusy,
						TimeSpan.FromSeconds( 10 ),
						token );
					if( !ready )
						throw new AutomationException( AutomationErrorCodes.Busy, "ProfileManagerViewModel is busy (login or connection test already in progress)" );

					vaultChanged = await Task.Run( () =>
					{
						OdooDefaults odoo = OdooDefaults.Instance;
						if( hasAnyOverride )
						{
							stateMutated = true;
							string? nextAddr = validatedEndpoint?.NormalizedAddress;
							string? nextPort = validatedEndpoint?.EffectivePort;
							bool? nextHttps = validatedEndpoint?.EffectiveUseHttps;
							string? nextDb = hasDb ? db?.Trim() ?? "" : null;

							if( nextAddr is not null ) persistBatch.Add( new( nameof( OdooDefaults.OdooAddress ), nextAddr ) );
							if( nextPort is not null ) persistBatch.Add( new( nameof( OdooDefaults.OdooPort ), nextPort ) );
							if( nextHttps is bool h ) persistBatch.Add( new( nameof( OdooDefaults.OdooUseHttps ), h ) );
							if( nextDb is not null ) persistBatch.Add( new( nameof( OdooDefaults.OdooDb ), nextDb ) );

							odoo.Connection.ApplyConnectionAndCredentials(
								nextAddr,
								nextPort,
								nextDb,
								nextHttps,
								credentialTarget: null,
								hasExplicitDedicatedTarget: false,
								username: user,
								password: pass,
								persistBatch: null );
							if( validatedEndpoint is not null )
								odoo.OdooUrl = validatedEndpoint.BuiltUrl;
						}

						bool changed = false;
						if( effectiveVault is not null )
						{
							Directory.CreateDirectory( effectiveVault );
							if( PwaPaths.IsReparsePointOrSymlink( effectiveVault ) )
								throw new AutomationException( AutomationErrorCodes.InvalidArguments, "vault_path cannot be a symlink or reparse point" );
							changed = !string.Equals( prevVault, effectiveVault, PwaPaths.PathComparison );
							if( changed )
							{
								stateMutated = true;
								HackDefaults.Instance.SetPwaPathCached( effectiveVault );
							}
						}

						// Reset cached login state so OdooDefaults.InitializeLoginAsync performs a fresh login
						odoo.OdooId = 0;
						odoo.Lookups = OdooLookupCache.Empty;
						return changed;
					}, token );

					await UiThread.RunAsync( () =>
					{
						AppComposition.Session.IsLoggedIn = false;
						AppComposition.Session.VersionMismatchMessage = null;
					}, token );

					if( vaultChanged )
						await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );

					token.ThrowIfCancellationRequested();
					TimeSpan timeout = TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 120_000 ) );
					loginTask = RunInUiScopeAsync( a, ctx, CancellationToken.None, () =>
						ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( nameof( ProfileManagerViewModel ) ), "Login", default, wait: true ) );
					object? outcome = await loginTask.WaitAsync( timeout, token );

					loggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
					if( loggedIn )
					{
						await Task.Run( () =>
						{
							OdooDefaults odoo = OdooDefaults.Instance;
							ISettingsProvider? odooSettings = odoo.Settings;
							ISettingsProvider? hackSettings = HackDefaults.Instance.SettingsProvider;
							if( vaultChanged && effectiveVault is not null )
							{
								if( ReferenceEquals( odooSettings, hackSettings ) )
									persistBatch.Add( new( nameof( SavedProfileData.PWAPathAbsolute ), effectiveVault ) );
								else
									hackSettings?.Set( nameof( SavedProfileData.PWAPathAbsolute ), effectiveVault );
							}
							if( persistBatch.Count > 0 )
								odooSettings?.SetMany( persistBatch );
						}, token );

						await UiThread.WaitUntilAsync(
							() => HackApp.HomePage?.ContentFrame.Content is FileManager.HackFileManagerView fm
								&& fm.IsLoaded
								&& fm.ViewModel.IsTreeLoaded
								&& !fm.ViewModel.IsEntriesLoading
								&& ( fm.TreeSelectionTask is null || fm.TreeSelectionTask.IsCompleted ),
							TimeSpan.FromSeconds( 15 ),
							token,
							pollMs: 25 );
					}
					else
					{
						await RestoreIfNotLoggedInAsync();
					}
					ctx.Emit( "session.changed", new { loggedIn } );
					return new
					{
						loggedIn,
						loginError = OdooDefaults.Instance.LoginError,
						versionMismatch = AppComposition.Session.VersionMismatchMessage,
						messages = AppComposition.Session.LastErrors.TakeLast( 15 ).Select( m => new { status = m.Status.ToString(), m.Category, m.Message } ).ToList(),
						outcome,
					};
				}
				finally
				{
					if( loginTask is { IsCompleted: false } pending )
					{
						releaseInFinally = false;
						_ = pending.ContinueWith(
							static ( t, state ) =>
							{
								_ = t.Exception;
								var (restore, gate) = ((Func<Task>, SemaphoreSlim))state!;
								_ = Task.Run( async () =>
								{
									try { await restore().ConfigureAwait( false ); }
									catch { }
									finally { gate.Release(); }
								} );
							},
							((Func<Task>)RestoreIfNotLoggedInAsync, SessionGate),
							CancellationToken.None,
							TaskContinuationOptions.ExecuteSynchronously,
							TaskScheduler.Default );
					}
					else if( stateMutated && !loggedIn )
					{
						try { await RestoreIfNotLoggedInAsync(); }
						catch { }
					}
					if( releaseInFinally )
						SessionGate.Release();
				}
			} );

		r.Register(
			"session.logout",
			"Sign out",
			"Signs out of the Odoo session (Profile Manager's Sign out).",
			s => s.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] ),
			AutomationHints.RequiresUi | AutomationHints.ChangesUi,
			async ( a, ctx, token ) =>
			{
				await SessionGate.WaitAsync( token );
				try
				{
					await UiThread.RunAsync( () => AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager ), token );
					bool active = await UiThread.WaitUntilAsync( () => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView, TimeSpan.FromSeconds( 10 ), token );
					if( !active )
						throw new AutomationException( AutomationErrorCodes.Timeout, "ProfileManagerView did not become active within 10 s" );
					bool ready = await UiThread.WaitUntilAsync(
						() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView view && !view.ViewModel.IsBusy,
						TimeSpan.FromSeconds( 10 ),
						token );
					if( !ready )
						throw new AutomationException( AutomationErrorCodes.Busy, "ProfileManagerViewModel is busy" );
					object? outcome = await RunInUiScopeAsync( a, ctx, token, () =>
						ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( nameof( ProfileManagerViewModel ) ), "Logout", default, wait: true ) );
					ctx.Emit( "session.changed", new { loggedIn = AppComposition.Session.IsLoggedIn } );
					return new { loggedIn = AppComposition.Session.IsLoggedIn, outcome };
				}
				finally
				{
					SessionGate.Release();
				}
			} );

		r.Register(
			"session.apply_profile",
			"Load a connection profile",
			"Applies a saved HackPDM profile JSON file inside the allowed profile directory (server, database, user, vault path, optionally password) like Profile Manager's Load. Call session.login afterwards.",
			s => s.String( "path", "Absolute path of the profile .json inside the allowed profile directory", required: true ),
			AutomationHints.RequiresUi | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				await SessionGate.WaitAsync( token );
				try
				{
					string path = a.RequiredString( "path" );
					string allowedDir = AutomationOptions.ProfileDir;
					if( ShellLauncher.HasControlChars( path )
						|| !Path.IsPathFullyQualified( path )
						|| Path.EndsInDirectorySeparator( path )
						|| !string.Equals( Path.GetExtension( path ), ".json", StringComparison.OrdinalIgnoreCase )
						|| !PwaPaths.IsInsideDirectory( path, allowedDir, allowRoot: false ) )
					{
						throw new AutomationException(
							AutomationErrorCodes.InvalidArguments,
							$"'path' must be a .json file inside the allowed profile directory '{allowedDir}' and must not traverse symlinks" );
					}
					string fullPath = Path.GetFullPath( path );
					if( PwaPaths.IsReparsePointOrSymlink( fullPath ) )
						throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'path' cannot be a symlink or reparse point" );
					SavedProfileData profile;
					try
					{
						profile = await ReadProfileCappedAsync( fullPath, token );
					}
					catch( FileNotFoundException )
					{
						throw new AutomationException( AutomationErrorCodes.NotFound, $"profile file '{Path.GetFileName( fullPath )}' does not exist" );
					}
					catch( DirectoryNotFoundException )
					{
						throw new AutomationException( AutomationErrorCodes.NotFound, $"profile file '{Path.GetFileName( fullPath )}' does not exist" );
					}
					catch( JsonException ex )
					{
						throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"invalid profile JSON: {ex.Message}" );
					}
					catch( AutomationException )
					{
						throw;
					}
					catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
					{
						throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"unable to read profile '{Path.GetFileName( fullPath )}': {ex.Message}" );
					}
					bool isBusy = await UiThread.RunAsync(
						() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView view && view.ViewModel.IsBusy,
						token );
					if( isBusy )
					{
						bool ready = await UiThread.WaitUntilAsync(
							() => HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView view || !view.ViewModel.IsBusy,
							TimeSpan.FromSeconds( 10 ),
							token );
						if( !ready )
							throw new AutomationException( AutomationErrorCodes.Busy, "ProfileManagerViewModel is busy (login or connection test already in progress)" );
					}
					await ProfileStore.ApplyAsync( profile, token );
					await UiThread.RunAsync( () =>
					{
						AppComposition.Session.IsLoggedIn = false;
						AppComposition.Session.VersionMismatchMessage = null;
						AppComposition.SearchOdoo.ResetForSessionChange();
					}, token );
					await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
					OdooDefaults odoo = OdooDefaults.Instance;
					return new { applied = true, odoo.OdooUrl, odoo.OdooDb, odoo.OdooUser, vault = PwaPaths.Vault, hasPassword = !string.IsNullOrEmpty( odoo.OdooPass ) };
				}
				finally
				{
					SessionGate.Release();
				}
			} );
	}

	private static async Task<SavedProfileData> ReadProfileCappedAsync( string fullPath, CancellationToken token )
	{
		FileStream stream = new( fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true );
		await using( stream.ConfigureAwait( false ) )
		{
			if( PwaPaths.IsReparsePointOrSymlink( fullPath ) )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'path' cannot be a symlink or reparse point" );
			if( stream.Length > MaxProfileBytes )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"profile file exceeds {MaxProfileBytes / 1024} KiB limit" );
			using MemoryStream buffer = new( (int)Math.Min( stream.Length, MaxProfileBytes ) );
			byte[] chunk = new byte[ 4096 ];
			long total = 0;
			while( true )
			{
				int read = await stream.ReadAsync( chunk, token ).ConfigureAwait( false );
				if( read == 0 )
					break;
				total += read;
				if( total > MaxProfileBytes )
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"profile file exceeds {MaxProfileBytes / 1024} KiB limit" );
				buffer.Write( chunk, 0, read );
			}
			return JsonSerializer.Deserialize( buffer.GetBuffer().AsSpan( 0, (int)buffer.Length ), ProfileJsonContext.Default.SavedProfileData )
				?? throw new AutomationException( AutomationErrorCodes.InvalidArguments, "the file is not a HackPDM profile" );
		}
	}
}
