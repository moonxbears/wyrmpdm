using System;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Login;
using HackPDM.Presentation.Settings;
using HackPDM.Presentation.State;
using HackPDM.Search;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

[Bindable]
public sealed partial class OdooSettingsViewModel : OperationLockedViewModelBase
{
	private const string LogCategory = "OdooSettings";

	private readonly IDialogService _dialogs;
	private readonly LoginSession? _session;
	private readonly FileManagerState _fileManagerState;
	private readonly SearchOdooViewModel _search;
	private readonly Func<Task>? _accountChanged;
	private readonly Action? _onAuthStateChanged;
	private readonly IPdmWorkflowService? _workflow;
	private CancellationTokenSource? _loadCts;
	private Task? _credentialsLoadTask;
	private bool _loadingCredentials;
	private bool _credentialsLoadSucceeded;
	private bool _userDirty;
	private bool _passDirty;

	[ObservableProperty] public partial string OdooAddress { get; set; }
	[ObservableProperty] public partial string OdooPort { get; set; }
	[ObservableProperty] public partial string OdooDb { get; set; }
	[ObservableProperty] public partial string OdooUser { get; set; } = string.Empty;
	[ObservableProperty] public partial string OdooPass { get; set; } = string.Empty;
	[ObservableProperty] public partial bool OdooUseHttps { get; set; }
	[ObservableProperty] public partial bool IsKeyringDegraded { get; set; }
	[ObservableProperty] public partial string KeyringWarningTitle { get; set; } = string.Empty;
	[ObservableProperty] public partial string KeyringWarningMessage { get; set; } = string.Empty;

	partial void OnOdooUserChanged( string value )
	{
		this._userDirty |= !this._loadingCredentials;
	}

	partial void OnOdooPassChanged( string value )
	{
		this._passDirty |= !this._loadingCredentials;
	}

	public OdooSettingsViewModel(
		IDialogService dialogs,
		LoginSession? session,
		FileManagerState fileManagerState,
		SearchOdooViewModel search,
		Func<Task>? accountChanged = null,
		Action? onAuthStateChanged = null,
		IPdmOperationLock? operationLock = null,
		IPdmWorkflowService? workflow = null )
		: base( operationLock ?? workflow?.OperationLock )
	{
		ArgumentNullException.ThrowIfNull( dialogs );
		ArgumentNullException.ThrowIfNull( fileManagerState );
		ArgumentNullException.ThrowIfNull( search );
		this._dialogs = dialogs;
		this._session = session;
		this._fileManagerState = fileManagerState;
		this._search = search;
		this._accountChanged = accountChanged;
		this._onAuthStateChanged = onAuthStateChanged;
		this._workflow = workflow;
		OdooDefaults d = OdooDefaults.Instance;
		this.OdooAddress = d.OdooAddress ?? string.Empty;
		this.OdooPort = d.OdooPort ?? string.Empty;
		this.OdooDb = d.OdooDb ?? string.Empty;
		this.OdooUseHttps = d.OdooUseHttps;
		this.RefreshKeyringWarning();
	}

	public void RefreshKeyringWarning()
	{
		bool degraded = this._session?.CredentialStoreDegraded ?? CrossPlatformCredentialManager.IsDegraded;
		string? detail = this._session?.CredentialStoreDegradedWarning ?? CrossPlatformCredentialManager.DegradedWarning;
		KeyringWarningBanner banner = ProfileStatusRules.BuildKeyringWarning( degraded, detail );
		this.IsKeyringDegraded = banner.IsVisible;
		this.KeyringWarningTitle = banner.Title;
		this.KeyringWarningMessage = banner.Message;
	}

	protected override void OnOperationLockChanged()
	{
		this.SubmitCommand.NotifyCanExecuteChanged();
	}

	private bool CanSubmit()
	{
		return !this.IsOperationLocked;
	}

	public Task LoadCredentialsAsync()
	{
		return this._credentialsLoadTask = this.LoadCredentialsCoreAsync( CtsHelper.Replace( ref this._loadCts ).Token );
	}

	public void CancelPendingLoads()
	{
		CtsHelper.CancelAndDispose( ref this._loadCts );
	}

	public override void Dispose()
	{
		base.Dispose();
		this.CancelPendingLoads();
	}

	private async Task LoadCredentialsCoreAsync( CancellationToken token )
	{
		try {
			OdooDefaults defaults = OdooDefaults.Instance;
			(string user, string pass) = await Task.Run(
				() => (defaults.OdooUser ?? string.Empty, defaults.OdooPass ?? string.Empty), token );
			if( token.IsCancellationRequested ) {
				return;
			}

			this._credentialsLoadSucceeded = true;
			UiGuards.RunSuppressed( ref this._loadingCredentials, () => {
				if( !this._userDirty && string.IsNullOrEmpty( this.OdooUser ) ) {
					this.OdooUser = user;
				}
				if( !this._passDirty && string.IsNullOrEmpty( this.OdooPass ) ) {
					this.OdooPass = pass;
				}
			} );
			this.RefreshKeyringWarning();
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			this._credentialsLoadSucceeded = false;
			HackLogger.Warn( LogCategory, $"Loading stored Odoo credentials failed: {ex.Message}", ex );
		}
	}

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( !await this.LockGate.EnsureNotLockedAsync( this._dialogs, "Save Odoo Settings" ) ) {
			return;
		}
		try {
			EndpointValidationResult endpoint = OdooSettingsRules.ValidateAndNormalizeEndpoint(
				this.OdooAddress, this.OdooPort, this.OdooUseHttps );
			if( !endpoint.IsValid ) {
				this._session?.LogError( ProfileStatusCategory.Configuration, $"Odoo configuration error: {endpoint.ErrorMessage}" );
				await this._dialogs.ShowMessageAsync( endpoint.ErrorMessage!, endpoint.ErrorTitle!, MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}
			this.OdooAddress = endpoint.NormalizedAddress;
			this.OdooPort = endpoint.EffectivePort;
			this.OdooUseHttps = endpoint.EffectiveUseHttps;

			if( OdooSettingsRules.RequiresPlainHttpConfirmation( endpoint.BuiltUrl, endpoint.EffectiveUseHttps ) ) {
				if( !await this._dialogs.ConfirmAsync(
					"Without HTTPS your password is sent unencrypted. Save anyway?",
					"Unencrypted connection",
					MessageBoxIcon.Warning ) ) {
					this._session?.LogWarning(
						ProfileStatusCategory.Configuration,
						$"Odoo configuration for '{endpoint.BuiltUrl}' was not saved because unencrypted HTTP was declined." );
					return;
				}
				this._session?.LogWarning(
					ProfileStatusCategory.Connection,
					$"Plain HTTP enabled for {endpoint.BuiltUrl}; Odoo password will be transmitted unencrypted." );
			}

			if( ( !this._userDirty || !this._passDirty ) && this._credentialsLoadTask is { IsCompleted: false } pending ) {
				try {
					await pending;
				} catch( Exception ex ) {
					HackLogger.Debug( LogCategory, $"Pending credential load did not complete cleanly: {ex.Message}", ex );
				}
			}

			string db = this.OdooDb.Trim();
			string uiUser = this.OdooUser;
			string uiPass = this.OdooPass;
			bool userDirty = this._userDirty;
			bool passDirty = this._passDirty;
			bool loadSucceeded = this._credentialsLoadSucceeded;

			(bool Changed, string User, CredentialPersistenceAction Action, bool? CredSaved, string? CredError) result =
				(false, string.Empty, CredentialPersistenceAction.None, null, null);
			bool locked = await this.RunWithLockAsync( this._dialogs, "Save Odoo Settings", async () => {
				result = await Task.Run( () => this.PersistSettings( endpoint, db, uiUser, uiPass, userDirty, passDirty, loadSucceeded ) );
				if( result.CredError is null && result.Changed ) {
					await this.ResetSessionAfterConnectionChangeAsync();
				}
			} );
			if( !locked ) {
				return;
			}

			if( result.CredError is not null ) {
				this._session?.LogError( ProfileStatusCategory.Configuration, $"Odoo credentials error: {result.CredError}" );
				await this._dialogs.ShowMessageAsync( result.CredError, "Incomplete Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			this.ReportSavedSettings( result.User, result.Action, result.CredSaved, db, endpoint.BuiltUrl );
			await this._dialogs.ShowMessageAsync( "Odoo settings saved.", "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information );
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Saving Odoo settings failed: {ex.Message}", ex );
			this._session?.LogError( ProfileStatusCategory.Configuration, $"Failed saving Odoo settings: {ex.Message}" );
			await this._dialogs.ShowMessageAsync(
				$"Unable to save Odoo settings: {ex.Message}", "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
	}

	private (bool Changed, string User, CredentialPersistenceAction Action, bool? CredSaved, string? CredError) PersistSettings(
		EndpointValidationResult endpoint,
		string db,
		string uiUser,
		string uiPass,
		bool userDirty,
		bool passDirty,
		bool loadSucceeded )
	{
		OdooDefaults defaults = OdooDefaults.Instance;
		bool canUpdateCreds = loadSucceeded || userDirty || passDirty;
		string? existingUser = null;
		string? existingPass = null;
		if( loadSucceeded ) {
			try {
				existingUser = defaults.OdooUser;
				existingPass = defaults.OdooPass;
			} catch( Exception ex ) {
				HackLogger.Debug( LogCategory, $"Reading existing Odoo credentials failed: {ex.Message}", ex );
			}
		}

		CredentialSavePlan plan = OdooSettingsRules.ResolveCredentials(
			uiUser, uiPass, userDirty, passDirty, loadSucceeded, existingUser, existingPass );
		if( plan.ErrorMessage is not null ) {
			return (false, string.Empty, CredentialPersistenceAction.None, null, plan.ErrorMessage);
		}

		bool changed = OdooSettingsRules.HasConnectionChanged(
			defaults.OdooUrl, endpoint.BuiltUrl, defaults.OdooDb, db,
			existingUser, plan.EffectiveUser, existingPass, plan.EffectivePass, compareCredentials: canUpdateCreds );
		if( changed && this._workflow is null ) {
			defaults.OdooId = 0;
			defaults.Lookups = OdooLookupCache.Empty;
		}

		defaults.Connection.ApplyConnectionSettings(
			endpoint.NormalizedAddress, endpoint.EffectivePort, db, endpoint.EffectiveUseHttps,
			credentialTarget: null );
		defaults.OdooUrl = endpoint.BuiltUrl;

		bool? persisted = null;
		if( canUpdateCreds ) {
			if( loadSucceeded || userDirty ) {
				defaults.OdooUser = plan.EffectiveUser;
			}
			if( loadSucceeded || passDirty ) {
				defaults.OdooPass = plan.EffectivePass;
			}
			if( plan.Action == CredentialPersistenceAction.Save ) {
				persisted = defaults.SaveCredentials();
			} else if( plan.Action == CredentialPersistenceAction.Delete ) {
				CrossPlatformCredentialManager.DeleteCredential( defaults.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );
				persisted = true;
			}
		}
		return (changed, plan.EffectiveUser, plan.Action, persisted, null);
	}

	private async Task ResetSessionAfterConnectionChangeAsync()
	{
		if( this._workflow is not null ) {
			_ = await this._workflow.SignOutAsync();
		}
		this._session?.ResetSessionState( clearVersionMismatch: true );
		EntryIcons.ClearServerCache();
		this._fileManagerState.Reset();
		if( this._accountChanged is not null ) {
			await this._accountChanged();
		}
		this._onAuthStateChanged?.Invoke();
		this._search.ResetForSessionChange();
	}

	private void ReportSavedSettings( string user, CredentialPersistenceAction action, bool? credSaved, string db, string url )
	{
		this.RefreshKeyringWarning();
		if( credSaved == true && action is CredentialPersistenceAction.Save or CredentialPersistenceAction.Delete ) {
			this._credentialsLoadSucceeded = true;
		}

		if( action == CredentialPersistenceAction.Save ) {
			if( credSaved == true && !this.IsKeyringDegraded ) {
				string target = OdooDefaults.Instance.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials;
				this._session?.LogInfo( ProfileStatusCategory.Settings, $"Credentials saved to keyring ({target})." );
			} else {
				string warningText = this.IsKeyringDegraded && this.KeyringWarningMessage.Length > 0
					? this.KeyringWarningMessage
					: "Credentials could not be stored in the system keyring; password is kept in memory for this session only.";
				this._session?.LogWarning( ProfileStatusCategory.Settings, warningText );
			}
		} else if( action == CredentialPersistenceAction.Delete ) {
			this._session?.LogInfo( ProfileStatusCategory.Settings, "Removed cleared Odoo credentials from keyring." );
		}

		this._session?.LogInfo(
			ProfileStatusCategory.Configuration,
			$"Saved Odoo configuration: {( user.Length > 0 ? user : "(no user)" )} @ {( db.Length > 0 ? db : "(no db)" )} — {url}." );
	}
}