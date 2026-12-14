using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Login;
using HackPDM.Presentation.Navigation;
using HackPDM.Search;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Login;

[Bindable]
public sealed partial class ProfileManagerViewModel : OperationLockedViewModelBase
{
	private const string ProfileExtension = ".json";

	private static readonly string[] s_sharedCategoryFilterOptions =
	[
		"All Areas",
		ProfileStatusCategory.Login,
		ProfileStatusCategory.Connection,
		ProfileStatusCategory.Configuration,
		ProfileStatusCategory.Settings,
	];

	private static readonly string[] s_sharedLevelFilterOptions =
		[ "All Levels", "Errors & Warnings", "Errors Only", "Info & Success" ];

	private static readonly Lock s_initGate = new();
	private static Task? s_inflightInitTask;
	private static long s_initGeneration;

	private readonly LoginSession _session;
	private readonly IDialogService _dialogs;
	private readonly IFilePickerService _pickers;
	private readonly INavigationService _navigation;
	private readonly Func<Task> _accountChanged;
	private readonly Func<IReadOnlyList<(StatusMessage Status, string Category, string Message)>> _inspectSettings;
	private readonly SearchOdooViewModel _search;
	private readonly Action? _onAuthStateChanged;
	private readonly IPdmReadClient? _readClient;
	private readonly IDockablePanelService? _panels;
	private readonly IPdmWorkflowService? _workflow;
	private readonly IPdmSessionContext? _pdmSession;
	private readonly ILifecycleHookRegistry? _lifecycleHooks;
	private readonly ISettingsProvider? _settings;
	private readonly IDesktopShellService? _shell;

	private CancellationTokenSource? _operationCts;
	private CancellationTokenSource? _inspectCts;
	private Task? _inspectTask;
	private int _batchingSessionLogs;
	private StatusCounts _counts;
	private string _activeProfileId = string.Empty;

	public ProfileManagerViewModel(
		LoginSession session,
		IDialogService dialogs,
		IFilePickerService pickers,
		INavigationService navigation,
		Func<Task> accountChanged,
		Func<IReadOnlyList<(StatusMessage Status, string Category, string Message)>> inspectSettings,
		SearchOdooViewModel search,
		Action? onAuthStateChanged = null,
		IPdmOperationLock? operationLock = null,
		IPdmReadClient? readClient = null,
		IDockablePanelService? panels = null,
		IPdmWorkflowService? workflow = null,
		IPdmSessionContext? pdmSession = null,
		ILifecycleHookRegistry? lifecycleHooks = null,
		ISettingsProvider? settings = null,
		IDesktopShellService? shell = null )
		: base( operationLock ?? workflow?.OperationLock )
	{
		ArgumentNullException.ThrowIfNull( session );
		ArgumentNullException.ThrowIfNull( dialogs );
		ArgumentNullException.ThrowIfNull( pickers );
		ArgumentNullException.ThrowIfNull( navigation );
		ArgumentNullException.ThrowIfNull( accountChanged );
		ArgumentNullException.ThrowIfNull( inspectSettings );
		ArgumentNullException.ThrowIfNull( search );
		this._session = session;
		this._dialogs = dialogs;
		this._pickers = pickers;
		this._navigation = navigation;
		this._accountChanged = accountChanged;
		this._inspectSettings = inspectSettings;
		this._search = search;
		this._onAuthStateChanged = onAuthStateChanged;
		this._readClient = readClient;
		this._panels = panels;
		this._workflow = workflow;
		this._pdmSession = pdmSession;
		this._lifecycleHooks = lifecycleHooks;
		this._settings = settings;
		this._shell = shell;
		this.IsLoggedIn = session.IsLoggedIn;
		this.Attach();
	}

	public RangeObservableCollection<BasicStatusMessage> OStatus { get; } = [];
	public RangeObservableCollection<BasicStatusMessage> FilteredStatus { get; } = [];
	public RangeObservableCollection<SavedProfileEntry> SavedProfiles { get; } = [];
	public string[] CategoryFilterOptions => s_sharedCategoryFilterOptions;
	public string[] LevelFilterOptions => s_sharedLevelFilterOptions;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ConnectionBadgeText ) )]
	public partial bool IsLoggedIn { get; set; }

	partial void OnIsLoggedInChanged( bool value )
	{
		this._session.IsLoggedIn = value;
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsBusy ), nameof( IsIdle ), nameof( CanMutateSession ), nameof( CanSwitchSavedProfile ), nameof( CanRemoveSavedProfile ), nameof( CanSaveCurrentProfile ), nameof( LoginButtonText ) )]
	[NotifyCanExecuteChangedFor( nameof( LoginCommand ), nameof( LogoutCommand ), nameof( LoadProfileCommand ), nameof( SwitchSavedProfileCommand ), nameof( SaveCurrentProfileToListCommand ), nameof( RemoveSavedProfileCommand ), nameof( CancelOperationCommand ) )]
	public partial bool IsLoggingIn { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsBusy ), nameof( IsIdle ), nameof( CanMutateSession ), nameof( CanSwitchSavedProfile ), nameof( CanRemoveSavedProfile ), nameof( CanSaveCurrentProfile ), nameof( TestConnectionButtonText ) )]
	[NotifyCanExecuteChangedFor( nameof( LoginCommand ), nameof( LogoutCommand ), nameof( LoadProfileCommand ), nameof( SwitchSavedProfileCommand ), nameof( SaveCurrentProfileToListCommand ), nameof( RemoveSavedProfileCommand ), nameof( CancelOperationCommand ) )]
	public partial bool IsTestingConnection { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( HasSelectedSavedProfile ), nameof( CanSwitchSavedProfile ), nameof( CanRemoveSavedProfile ), nameof( SelectedSavedProfileSummary ) )]
	[NotifyCanExecuteChangedFor( nameof( SwitchSavedProfileCommand ), nameof( RemoveSavedProfileCommand ) )]
	public partial SavedProfileEntry? SelectedSavedProfile { get; set; }

	[ObservableProperty] public partial bool IsKeyringDegraded { get; set; }
	[ObservableProperty] public partial string KeyringWarningTitle { get; set; } = string.Empty;
	[ObservableProperty] public partial string KeyringWarningMessage { get; set; } = string.Empty;

	[ObservableProperty] public partial string LoginStatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial string ConnectionTargetText { get; set; } = string.Empty;
	[ObservableProperty] public partial int SelectedCategoryFilterIndex { get; set; }
	[ObservableProperty] public partial int SelectedLevelFilterIndex { get; set; }
	[ObservableProperty] public partial bool HasBanner { get; set; }
	[ObservableProperty] public partial StatusMessage BannerStatus { get; set; } = StatusMessage.INFO;
	[ObservableProperty] public partial string BannerTitle { get; set; } = string.Empty;
	[ObservableProperty] public partial string BannerMessage { get; set; } = string.Empty;
	[ObservableProperty] public partial bool ShowOpenConfigurationsAction { get; set; }
	[ObservableProperty] public partial string StatusCountsText { get; set; } = "No messages";
	[ObservableProperty] public partial string EmptyHintTitle { get; set; } = "Ready to connect";
	[ObservableProperty]
	public partial string EmptyHintSubtitle { get; set; } =
		"Click Odoo Login below to authenticate and sync workspace metadata.";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( HasSelectedStatusMessage ), nameof( SelectedStatusMessageText ) )]
	public partial BasicStatusMessage? SelectedStatusMessage { get; set; }

	public bool IsBusy => this.IsLoggingIn || this.IsTestingConnection;
	public bool IsIdle => !this.IsBusy;
	public bool CanMutateSession => this.IsIdle && !this.IsOperationLocked;
	public bool HasSavedProfiles => this.SavedProfiles.Count > 0;
	public bool HasSelectedSavedProfile => this.SelectedSavedProfile is not null;
	public bool CanSwitchSavedProfile => ProfileStatusRules.CanSwitchToProfile( this.SelectedSavedProfile, this._activeProfileId, this.CanMutateSession );
	public bool CanRemoveSavedProfile => this.SelectedSavedProfile is not null && this.CanMutateSession;
	public bool CanSaveCurrentProfile => ProfileStatusRules.CanSaveCurrentProfile(
		OdooDefaults.Instance.OdooAddress, OdooDefaults.Instance.OdooDb, this.CanMutateSession );
	public string SelectedSavedProfileSummary => this.SelectedSavedProfile is { } entry
		? ProfileStatusRules.FormatSavedProfileSubtitle( entry )
		: string.Empty;
	public string LoginButtonText => this.IsLoggingIn ? "Signing in…" : "Odoo Login";
	public string TestConnectionButtonText => this.IsTestingConnection ? "Testing…" : "Test Connection";
	public string ConnectionBadgeText => this.IsLoggedIn ? "Signed In" : "Not Signed In";
	public bool IsFilteredStatusEmpty => this.FilteredStatus.Count == 0;
	public bool HasSelectedStatusMessage => this.SelectedStatusMessage is not null;
	public string SelectedStatusMessageText => this.SelectedStatusMessage is { } m
		? $"[{m.TimestampText}] [{m.Status}] {m.Category}: {m.Message}"
		: string.Empty;

	partial void OnSelectedCategoryFilterIndexChanged( int value )
	{
		this.ApplyFilters();
	}

	partial void OnSelectedLevelFilterIndexChanged( int value )
	{
		this.ApplyFilters();
	}

	protected override void OnAttached()
	{
		this._session.MessageLogged += this.OnSessionMessageLogged;
		this._session.MessagesCleared += this.OnSessionMessagesCleared;
		this.SyncFromSession();
		this.RefreshKeyringWarning();
		this.RefreshSavedProfiles();
	}

	protected override void OnDetached()
	{
		CtsHelper.CancelAndDispose( ref this._operationCts );
		CtsHelper.CancelAndDispose( ref this._inspectCts );
		this._session.MessageLogged -= this.OnSessionMessageLogged;
		this._session.MessagesCleared -= this.OnSessionMessagesCleared;
	}

	protected override void OnOperationLockChanged()
	{
		this.OnPropertyChanged( nameof( this.CanMutateSession ) );
		this.OnPropertyChanged( nameof( this.CanSwitchSavedProfile ) );
		this.OnPropertyChanged( nameof( this.CanRemoveSavedProfile ) );
		this.OnPropertyChanged( nameof( this.CanSaveCurrentProfile ) );
		this.LoginCommand.NotifyCanExecuteChanged();
		this.LogoutCommand.NotifyCanExecuteChanged();
		this.LoadProfileCommand.NotifyCanExecuteChanged();
		this.SwitchSavedProfileCommand.NotifyCanExecuteChanged();
		this.SaveCurrentProfileToListCommand.NotifyCanExecuteChanged();
		this.RemoveSavedProfileCommand.NotifyCanExecuteChanged();
	}

	public void RefreshKeyringWarning()
	{
		KeyringWarningBanner banner = ProfileStatusRules.BuildKeyringWarning(
			this._session.CredentialStoreDegraded, this._session.CredentialStoreDegradedWarning );
		this.IsKeyringDegraded = banner.IsVisible;
		this.KeyringWarningTitle = banner.Title;
		this.KeyringWarningMessage = banner.Message;
	}

	public void RefreshSavedProfiles()
	{
		IReadOnlyList<SavedProfileEntry> profiles = ProfileStore.GetSavedProfiles( this._settings );
		OdooConnectionSettings conn = OdooDefaults.Instance.Connection;
		this._activeProfileId = ProfileStatusRules.ResolveCurrentProfileId( conn );
		string? previousSelectedId = this.SelectedSavedProfile?.Id;

		this.SavedProfiles.ReplaceAll( profiles );

		SavedProfileEntry? nextSelected = null;
		if( !string.IsNullOrEmpty( previousSelectedId ) ) {
			for( int i = 0; i < profiles.Count; i++ ) {
				if( string.Equals( profiles[ i ].Id, previousSelectedId, StringComparison.OrdinalIgnoreCase ) ) {
					nextSelected = profiles[ i ];
					break;
				}
			}
		}
		nextSelected ??= ProfileStatusRules.FindActiveSavedProfile(
			profiles,
			conn.OdooAddress,
			conn.OdooPort,
			conn.OdooUseHttps,
			conn.OdooDb,
			conn.OdooUser,
			conn.OdooCredentialTarget );
		nextSelected ??= profiles.Count > 0 ? profiles[ 0 ] : null;

		this.SelectedSavedProfile = nextSelected;
		this.OnPropertyChanged( nameof( this.HasSavedProfiles ) );
		this.OnPropertyChanged( nameof( this.CanSwitchSavedProfile ) );
		this.OnPropertyChanged( nameof( this.CanRemoveSavedProfile ) );
		this.OnPropertyChanged( nameof( this.CanSaveCurrentProfile ) );
		this.OnPropertyChanged( nameof( this.SelectedSavedProfileSummary ) );
		this.SwitchSavedProfileCommand.NotifyCanExecuteChanged();
		this.RemoveSavedProfileCommand.NotifyCanExecuteChanged();
		this.SaveCurrentProfileToListCommand.NotifyCanExecuteChanged();
	}

	public void RefreshConnectionSummary()
	{
		_ = this.RefreshConnectionSummaryAsync();
	}

	public Task RefreshConnectionSummaryAsync()
	{
		this.IsLoggedIn = this._session.IsLoggedIn;
		return this._inspectTask = this.RunInspectAsync( forceLog: false, CtsHelper.Replace( ref this._inspectCts ).Token );
	}

	public void OpenStatusLog()
	{
		this._panels?.Show( DockPanelId.Status );
	}

	// ------------------------------------------------------------------ commands

	[RelayCommand]
	private Task CheckStatusAsync()
	{
		return this._inspectTask = this.RunInspectAsync( forceLog: true, CtsHelper.Replace( ref this._inspectCts ).Token );
	}

	[RelayCommand]
	private void OpenSettings()
	{
		this._navigation.NavigateTo( NavPageId.Configuration );
	}

	[RelayCommand]
	private void ClearStatus()
	{
		this._session.ClearMessages();
		this.HasBanner = false;
		this.ShowOpenConfigurationsAction = false;
	}

	[RelayCommand( CanExecute = nameof( IsBusy ) )]
	private void CancelOperation()
	{
		CtsHelper.CancelAndDispose( ref this._operationCts );
	}

	[RelayCommand]
	private async Task TestConnectionAsync()
	{
		if( this.IsBusy ) {
			return;
		}
		CancellationToken token = CtsHelper.Replace( ref this._operationCts ).Token;
		this.IsTestingConnection = true;
		this.LoginStatusText = "Testing connection to Odoo…";
		try {
			await this.WaitPendingInspectAsync( token );
			(OdooDefaults _, string host, string portText, bool useHttps, string url) = ReadOdooEndpoint();
			if( host.Length == 0 || OdooConnection.ResolveEndpoint( host, portText, useHttps ) is not (string resolvedHost, int resolvedPort ) ) {
				this.LogError( ProfileStatusCategory.Configuration, "Cannot test connection: Odoo server address or port is missing or invalid." );
				return;
			}

			(StatusMessage secStatus, string secMsg) = EvaluateEndpointSecurity( url, useHttps, forTest: true );
			this.LogSession( secStatus, ProfileStatusCategory.Connection, secMsg, updateBanner: secStatus == StatusMessage.ERROR );
			if( secStatus == StatusMessage.ERROR ) {
				return;
			}

			this.LoginStatusText = $"Resolving host '{resolvedHost}'…";
			if( !await OdooConnection.CorrectOdooAddress().WaitAsync( token ) ) {
				this.LogError( ProfileStatusCategory.Connection, $"Host '{resolvedHost}' is unreachable or could not be resolved in DNS." );
				return;
			}

			this.LoginStatusText = $"Checking TCP port {resolvedPort}…";
			if( !await OdooConnection.CorrectOdooPort().WaitAsync( token ) ) {
				this.LogError( ProfileStatusCategory.Connection, $"TCP port {resolvedPort} on '{resolvedHost}' refused the connection or timed out." );
				return;
			}

			if( this._readClient is null ) {
				this.LogError( ProfileStatusCategory.Connection, "Read client service is not available to probe Odoo JSON-RPC." );
				return;
			}

			this.LoginStatusText = "Probing Odoo JSON-RPC service…";
			Stopwatch sw = Stopwatch.StartNew();
			PdmResult<ServerProbeDto> probe = await this._readClient.ProbeServerAsync(
				new ProbeServerQuery( url, AllowPlainHttp: !useHttps ), token );
			sw.Stop();
			if( probe.IsSuccess ) {
				string? ver = probe.Value?.ServerVersion;
				string label = ver is { Length: > 0 } ? $" (Odoo {ver})" : string.Empty;
				this.LogBanner( StatusMessage.SUCCESS, ProfileStatusCategory.Connection,
					$"Odoo JSON-RPC responded at {url}{label} in {sw.ElapsedMilliseconds} ms." );
			} else {
				this.LogError( ProfileStatusCategory.Connection,
					$"TCP port {resolvedPort} opened, but Odoo JSON-RPC probe failed: {probe.Error?.Message ?? "unknown error"}" );
			}
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			this.LogError( ProfileStatusCategory.Connection, $"Connection test failed: {ex.Message}" );
		} finally {
			if( this.LockGate.IsAttached ) {
				this.LoginStatusText = string.Empty;
			}
			this.IsTestingConnection = false;
		}
	}

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private Task LogoutAsync()
	{
		return this.GuardProfileAsync( "Sign out", ProfileStatusCategory.Login, () =>
			this.RunWithLockAsync( this._dialogs, "Sign Out", async () => {
				if( !await this.InvokeBeforeSignOutHooksAsync( CancellationToken.None ) ) {
					this.LogSession( StatusMessage.WARNING, ProfileStatusCategory.Login, "Sign-out cancelled by a session lifecycle hook.", updateBanner: true );
					return;
				}
				string target = await Task.Run( FormatConnectionTarget );
				await this.ResetSessionStateAsync( clearVersionMismatch: true, CancellationToken.None );
				await this._accountChanged();
				await this.InvokeSignedOutHooksAsync( CancellationToken.None );
				this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Login, $"Signed out of Odoo session ({target})." );
			} ) );
	}

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private async Task LoginAsync()
	{
		if( this.IsBusy ) {
			return;
		}
		CancellationToken token = default;
		bool signedIn = false;
		await this.RunWithLockAsync( this._dialogs, "Sign In", async () => {
			token = CtsHelper.Replace( ref this._operationCts ).Token;
			this.IsLoggingIn = true;
			this.LoginStatusText = "Signing in to Odoo…";
			try {
				await this.WaitPendingInspectAsync( token );
				signedIn = await this.AbleToLoginAsync( token );
				this.IsLoggedIn = signedIn;
				if( signedIn ) {
					await this.FinalizeSuccessfulLoginAsync( token );
				}
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				signedIn = false;
				this.IsLoggedIn = false;
			} catch( Exception ex ) {
				signedIn = false;
				this.IsLoggedIn = false;
				HackLogger.Error( "Login", $"Post-login setup failed: {ex.Message}", ex );
				this.LogError( ProfileStatusCategory.Login, $"Sign-in failed: {ex.Message}" );
			} finally {
				string refreshedTarget = await Task.Run( FormatConnectionTarget );
				if( this.LockGate.IsAttached ) {
					this.ConnectionTargetText = refreshedTarget;
					if( !signedIn ) {
						this.LoginStatusText = string.Empty;
					}
				}
				this.IsLoggingIn = false;
			}
		} );
		if( signedIn && !token.IsCancellationRequested ) {
			this._navigation.NavigateTo( NavPageId.FileManager );
			this.LoginStatusText = string.Empty;
		}
	}

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private Task LoadProfileAsync()
	{
		return this.GuardProfileAsync( "Load profile", ProfileStatusCategory.Configuration, async () => {
			if( !await this.LockGate.EnsureNotLockedAsync( this._dialogs, "Load Profile" ) ) {
				return;
			}
			if( await this._pickers.PickOpenFileAsync( ProfileExtension ) is not { } path ) {
				return;
			}
			CancellationToken token = CtsHelper.Replace( ref this._operationCts ).Token;
			string fileName = Path.GetFileName( path );

			SavedProfileData? profile = null;
			string? readError = null;
			try {
				profile = await ProfileStore.ReadAsync( path ).WaitAsync( token );
				if( profile is null ) {
					readError = "profile JSON evaluated to null";
				}
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				return;
			} catch( Exception ex ) when( ex is JsonException or IOException or UnauthorizedAccessException ) {
				readError = ex.Message;
			}

			if( profile is null ) {
				this.LogError( ProfileStatusCategory.Configuration,
					$"Unable to load profile '{fileName}': {readError ?? "invalid JSON format"}." );
				await this._dialogs.ShowMessageAsync(
					"Unable to read JSON profile file.", "Invalid Profile", MessageBoxButtons.OK, MessageBoxIcon.Error );
				return;
			}

			bool applied = false;
			SavedProfileEntry? savedEntry = null;
			await this.RunWithLockAsync( this._dialogs, "Load Profile", async () => {
				bool targetChanged;
				string? applyError = null;
				try {
					(targetChanged, savedEntry) = await Task.Run( () => {
						bool changed = ProfileStatusRules.ApplyProfileDataAndResetSession(
							this._session,
							profile,
							saveToMru: true,
							settings: this._settings,
							OdooDefaults.Instance,
							HackDefaults.Instance,
							out SavedProfileEntry? entry );
						return (changed, entry);
					}, token );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return;
				} catch( ArgumentException ex ) {
					applyError = ex.Message;
					targetChanged = false;
				}
				if( applyError is not null ) {
					this.LogError( ProfileStatusCategory.Configuration, $"Unable to apply profile '{fileName}': {applyError}" );
					await this._dialogs.ShowMessageAsync(
						applyError, "Invalid Profile", MessageBoxButtons.OK, MessageBoxIcon.Warning );
					return;
				}

				await this.ResetSessionStateAsync( clearVersionMismatch: true, token );
				if( targetChanged ) {
					await this._accountChanged();
				}
				if( savedEntry is not null ) {
					await this.InvokeProfileSwitchedHooksAsync( savedEntry.Id, token );
				}
				applied = true;
			} );
			if( !applied ) {
				return;
			}

			this.RefreshSavedProfiles();
			this.RefreshKeyringWarning();
			string targetSummary = await Task.Run( FormatConnectionTarget, token );
			this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration, $"Loaded profile '{fileName}' ({targetSummary})." );
			if( string.IsNullOrEmpty( profile.Password ) ) {
				this.LogSession( StatusMessage.WARNING, ProfileStatusCategory.Configuration,
					$"Profile '{fileName}' has no password; existing keyring or Configurations credentials will be used." );
			}
			await this.RefreshConnectionSummaryAsync();
		} );
	}

	[RelayCommand( CanExecute = nameof( CanSwitchSavedProfile ) )]
	private Task SwitchSavedProfileAsync()
	{
		return this.GuardProfileAsync( "Switch profile", ProfileStatusCategory.Configuration, async () => {
			if( this.SelectedSavedProfile is not { } target || !this.CanSwitchSavedProfile ) {
				return;
			}
			if( !await this.LockGate.EnsureNotLockedAsync( this._dialogs, "Switch Profile" ) ) {
				return;
			}

			CancellationToken token = CtsHelper.Replace( ref this._operationCts ).Token;
			SavedProfileEntry? switched = null;
			bool applied = false;
			await this.RunWithLockAsync( this._dialogs, "Switch Profile", async () => {
				string? switchError = null;
				try {
					(applied, switched) = await Task.Run( () => {
						bool ok = ProfileStatusRules.ApplyProfileSwitchAndResetSession(
							this._session, target.Id, settings: this._settings, out SavedProfileEntry? entry );
						return (ok, entry);
					}, token );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return;
				} catch( ArgumentException ex ) {
					switchError = ex.Message;
				}
				if( switchError is not null ) {
					this.LogError( ProfileStatusCategory.Configuration, $"Unable to switch profile '{target.DisplayName}': {switchError}" );
					await this._dialogs.ShowMessageAsync(
						switchError, "Invalid Profile", MessageBoxButtons.OK, MessageBoxIcon.Warning );
					return;
				}
				if( !applied || switched is null ) {
					return;
				}

				await this.ResetSessionStateAsync( clearVersionMismatch: true, token );
				await this._accountChanged();
				await this.InvokeProfileSwitchedHooksAsync( switched.Id, token );
			} );
			if( !applied || switched is null ) {
				return;
			}

			this.RefreshSavedProfiles();
			this.RefreshKeyringWarning();
			string targetSummary = await Task.Run( FormatConnectionTarget, token );
			this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration,
				$"Switched to saved profile '{switched.DisplayName}' ({targetSummary})." );
			await this.RefreshConnectionSummaryAsync();
		} );
	}

	[RelayCommand( CanExecute = nameof( CanSaveCurrentProfile ) )]
	private Task SaveCurrentProfileToListAsync()
	{
		return this.GuardProfileAsync( "Save profile", ProfileStatusCategory.Configuration, async () => {
			if( !this.CanSaveCurrentProfile ) {
				return;
			}
			SavedProfileEntry? saved;
			try {
				saved = await Task.Run( () => ProfileStore.SaveCurrentProfile( settings: this._settings ) );
			} catch( ArgumentException ex ) {
				this.LogError( ProfileStatusCategory.Configuration, $"Cannot save current profile: {ex.Message}" );
				await this._dialogs.ShowMessageAsync(
					ex.Message, "Invalid Profile", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			this.RefreshSavedProfiles();
			this.SelectedSavedProfile = saved;
			this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration,
				$"Saved '{saved.DisplayName}' to saved profiles (metadata and keyring reference only)." );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRemoveSavedProfile ) )]
	private Task RemoveSavedProfileAsync()
	{
		return this.GuardProfileAsync( "Remove saved profile", ProfileStatusCategory.Configuration, async () => {
			if( this.SelectedSavedProfile is not { } target ) {
				return;
			}
			bool removed = await Task.Run( () => ProfileStore.RemoveSavedProfile( target.Id, this._settings ) );
			if( !removed ) {
				return;
			}
			this.RefreshSavedProfiles();
			this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration,
				$"Removed saved profile '{target.DisplayName}'." );
		} );
	}

	[RelayCommand]
	private Task SaveProfileAsync()
	{
		return this.SaveAsync( () => ProfileStore.Current( includePassword: true ), "profile (with password)" );
	}

	[RelayCommand]
	private Task SaveProfileWithoutPasswordAsync()
	{
		return this.SaveAsync( () => ProfileStore.Current( includePassword: false ), "profile (without password)" );
	}

	[RelayCommand]
	private Task CreateTemplateAsync()
	{
		return this.SaveAsync( static () => ProfileStore.Template, "template profile" );
	}

	// ------------------------------------------------------------------ login & connection helpers

	public async Task<bool> AbleToLoginAsync( CancellationToken token = default )
	{
		bool initializedAttempt = false;
		try {
			token.ThrowIfCancellationRequested();
			List<(string Category, string Message)> errors = [];
			using UiThreadProgress<string> stageProgress = new( message => {
				if( !token.IsCancellationRequested && this.LockGate.IsAttached ) {
					this.LoginStatusText = message;
				}
			} );

			(OdooDefaults odoo, string _, string _, bool useHttps, string url) = ReadOdooEndpoint();
			string db = odoo.OdooDb?.Trim() ?? string.Empty;
			string user = odoo.OdooUser?.Trim() ?? string.Empty;
			if( !await this.InvokeBeforeSignInHooksAsync( url, db, user, token ) ) {
				this.LogError( ProfileStatusCategory.Login, "Sign-in was cancelled by a session lifecycle hook." );
				return false;
			}

			this.LoginStatusText = "Signing in to Odoo…";
			string targetText = await Task.Run( FormatConnectionTarget, token );
			this.LogSession( StatusMessage.INFO, ProfileStatusCategory.Login, $"Attempting login ({targetText})…" );

			(bool authenticated, string? signInError) = await this.RunSignInWorkflowAsync(
				url, db, user, odoo.OdooPass, useHttps, stageProgress, errors, token );
			initializedAttempt = true;
			token.ThrowIfCancellationRequested();

			if( authenticated ) {
				if( await this.VerifyClientCompatibilityAsync( errors, token ) ) {
					return true;
				}
			} else {
				this.LoginStatusText = "Checking server reachability…";
				if( !await OdooConnection.CorrectOdooAddress().WaitAsync( token ) ) {
					errors.Add( (ProfileStatusCategory.Connection, "Invalid Odoo address or unreachable host.") );
				} else if( !await OdooConnection.CorrectOdooPort().WaitAsync( token ) ) {
					errors.Add( (ProfileStatusCategory.Connection, "Invalid Odoo port or server is down.") );
				} else if( !string.IsNullOrWhiteSpace( signInError ) ) {
					errors.Add( (ProfileStatusRules.ClassifyErrorCategory( signInError ), signInError) );
				} else if( OdooDefaults.Instance.LoginError is { Length: > 0 } loginErr ) {
					errors.Add( (ProfileStatusRules.ClassifyErrorCategory( loginErr ), loginErr) );
				} else if( errors.Count == 0 ) {
					errors.Add( (ProfileStatusCategory.Login, "Invalid Odoo credentials.") );
				}
			}

			foreach( (string category, string message) in errors.DistinctBy( static e => $"{e.Category}:{e.Message}", StringComparer.OrdinalIgnoreCase ) ) {
				this.LogError( category, message );
			}
			return false;
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			if( initializedAttempt ) {
				await this.ResetSessionStateAsync( clearVersionMismatch: false, CancellationToken.None );
			}
			throw;
		} catch( Exception ex ) {
			if( initializedAttempt ) {
				await this.ResetSessionStateAsync( clearVersionMismatch: false, CancellationToken.None );
			}
			HackLogger.Error( "Login", $"Unexpected login error: {ex.Message}", ex );
			this.LogError( ProfileStatusCategory.Login, $"Unexpected login error: {ex.Message}" );
			return false;
		}
	}

	private async Task FinalizeSuccessfulLoginAsync( CancellationToken token )
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		this._session.IsCurrentUserPdmAdmin = odoo.IsCurrentUserPdmAdmin;
		string accountKey = $"{odoo.OdooUrl}|{odoo.OdooDb}|{odoo.OdooUser}|{HackDefaults.Instance.PwaPathAbsolute}";
		if( this._session.LoggedInAs( accountKey ) ) {
			await this._accountChanged();
			this._search.ResetForSessionChange();
			this.LogSession( StatusMessage.INFO, ProfileStatusCategory.Login,
				$"Switched active account to '{odoo.OdooUser}' on '{odoo.OdooDb}'; cached workspace cleared." );
		}
		this._onAuthStateChanged?.Invoke();
		this._search.LoadLookups();

		bool savedCredentials = await Task.Run( () => odoo.SaveCredentials(), token );
		try {
			await Task.Run( () => ProfileStore.SaveCurrentProfile( settings: this._settings ), token );
		} catch( ArgumentException ex ) {
			HackLogger.Warn( "Profile", $"Skipped updating MRU saved profile on login: {ex.Message}", ex );
		}
		this.RefreshSavedProfiles();
		this.RefreshKeyringWarning();

		bool storedPersistently = savedCredentials && !this.IsKeyringDegraded;
		this.LogSession(
			storedPersistently ? StatusMessage.INFO : StatusMessage.WARNING,
			ProfileStatusCategory.Settings,
			storedPersistently
				? $"Credentials saved to keyring ({odoo.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials})."
				: this.IsKeyringDegraded && this.KeyringWarningMessage.Length > 0
					? this.KeyringWarningMessage
					: "Credentials could not be stored in the system keyring; password is kept in memory for this session only." );
		this.LogBanner( StatusMessage.SUCCESS, ProfileStatusCategory.Login,
			$"Signed in as '{odoo.OdooUser}' (uid {odoo.OdooId}) on '{odoo.OdooDb}'." );

		await this.InvokeSignedInAndLookupsHooksAsync( token );
		this.LoginStatusText = "Opening File Manager…";
	}

	private async Task<(bool Authenticated, string? ErrorMessage)> RunSignInWorkflowAsync(
		string url,
		string db,
		string user,
		string? pass,
		bool useHttps,
		IProgress<string> stageProgress,
		List<(string Category, string Message)> errors,
		CancellationToken token )
	{
		Task? priorInit;
		lock( s_initGate ) {
			priorInit = s_inflightInitTask;
		}
		if( priorInit is { IsCompleted: false } ) {
			try {
				await priorInit.WaitAsync( token );
			} catch( Exception ) when( !token.IsCancellationRequested ) {
			}
			if( !this._session.IsLoggedIn ) {
				await this.SignOutWorkflowSafeAsync( CancellationToken.None );
			}
		}

		long myGen;
		Task<PdmResult<SessionStatusDto>> initTask;
		lock( s_initGate ) {
			myGen = ++s_initGeneration;
			if( this._workflow is { } workflow ) {
				SignInCommand cmd = new(
					OdooUrl: url,
					Database: db,
					Username: user,
					Password: pass,
					UseHttps: useHttps,
					VerifyClientVersion: false );
				IProgress<PdmProgressEvent> progress = new Progress<PdmProgressEvent>( evt => {
					if( !string.IsNullOrWhiteSpace( evt.Message ) ) {
						stageProgress.Report( evt.Message );
					}
				} );
				initTask = workflow.SignInAsync( cmd, progress, token );
			} else {
				initTask = RunFallbackInitializeAsync( stageProgress, token );
			}
			s_inflightInitTask = initTask;
		}

		try {
			PdmResult<SessionStatusDto> res = await initTask.WaitAsync( token );
			ClearInflight();
			if( !res.IsSuccess ) {
				return (false, res.Error?.Message);
			}
			return (res.Value?.IsAuthenticated == true && OdooConnection.CorrectUserId() == 1, null);
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			LoginSession capturedSession = this._session;
			IPdmWorkflowService? capturedWorkflow = this._workflow;
			_ = initTask.ContinueWith(
				static ( t, state ) => {
					_ = t.Exception;
					(LoginSession s, long gen, Task task, IPdmWorkflowService? wf) = ( (LoginSession, long, Task, IPdmWorkflowService?) )state!;
					bool shouldSignOut = false;
					lock( s_initGate ) {
						if( ReferenceEquals( s_inflightInitTask, task ) ) {
							s_inflightInitTask = null;
						}
						if( s_initGeneration == gen && !s.IsLoggedIn ) {
							shouldSignOut = true;
						}
					}
					if( shouldSignOut && wf is not null ) {
						_ = wf.SignOutAsync( CancellationToken.None ).ContinueWith(
							static signOutTask => {
								if( signOutTask.Exception is { } signOutEx ) {
									HackLogger.Warn( "Login", $"Background sign-out after cancellation failed: {signOutEx.GetBaseException().Message}", signOutEx.GetBaseException() );
								}
							},
							CancellationToken.None,
							TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
							TaskScheduler.Default );
					}
				},
				(capturedSession, myGen, ( Task )initTask, capturedWorkflow),
				CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default );
			throw;
		} catch( Exception ex ) {
			ClearInflight();
			await this.SignOutWorkflowSafeAsync( CancellationToken.None );
			errors.Add( (ProfileStatusRules.ClassifyErrorCategory( ex.Message ), ex.Message) );
			return (false, ex.Message);
		}

		void ClearInflight()
		{
			lock( s_initGate ) {
				if( ReferenceEquals( s_inflightInitTask, initTask ) ) {
					s_inflightInitTask = null;
				}
			}
		}

		static async Task<PdmResult<SessionStatusDto>> RunFallbackInitializeAsync( IProgress<string> progress, CancellationToken ct )
		{
			await Task.Run( () => OdooDefaults.Instance.InitializeAsync( progress, ct ), ct );
			OdooDefaults o = OdooDefaults.Instance;
			return PdmResult<SessionStatusDto>.Success( new SessionStatusDto(
				IsAuthenticated: o.OdooId > 0,
				UserId: o.OdooId,
				Username: o.OdooUser,
				Database: o.OdooDb,
				OdooUrl: o.OdooUrl,
				NodeId: o.MyNode?.id,
				NodeName: o.MyNode?.name,
				RootDirectoryId: o.HpDirectoryRoot?.id,
				VaultRootPath: HackDefaults.Instance.PwaPathAbsolute,
				TempRootPath: PdmConstants.TemporaryPath,
				VersionMismatchMessage: null,
				IsPdmAdmin: o.IsCurrentUserPdmAdmin ) );
		}
	}

	private async Task<bool> VerifyClientCompatibilityAsync( List<(string Category, string Message)> errors, CancellationToken token )
	{
		this.LoginStatusText = "Checking client compatibility…";
		bool compatible = this._shell is not null
			? await HackUpdater.EnsureUpdatedAsync( this._dialogs, this._shell, showOutdatedUpdater: true, token: token )
			: ClientUpdate.CheckVersion( ClientUpdate.Current, HackUpdater.RequiredVersionRequirement ).IsAllowed;
		if( compatible ) {
			this._session.VersionMismatchMessage = null;
			OdooDefaults odoo = OdooDefaults.Instance;
			this.LogSession( StatusMessage.INFO, ProfileStatusCategory.Connection,
				$"Synced server metadata (node: {odoo.MyNode?.name ?? "(none)"}, {odoo.HpTypes?.Length ?? 0} file types, {odoo.HpProperties?.Length ?? 0} properties)." );
			return true;
		}
		await this.ResetSessionStateAsync( clearVersionMismatch: false, token );
		string required = HackUpdater.RequiredVersionRequirement ?? "(unspecified)";
		string mismatchMsg =
			$"Access denied: HackPDM {ClientUpdate.CurrentText} does not satisfy the server's required version '{required}'. Update HackPDM to continue.";
		this._session.VersionMismatchMessage = mismatchMsg;
		this._panels?.Close( DockPanelId.Search );
		errors.Add( (ProfileStatusCategory.Login, mismatchMsg) );
		return false;
	}

	// ------------------------------------------------------------------ session lifecycle hooks

	private async Task<bool> InvokeBeforeSignInHooksAsync( string url, string db, string user, CancellationToken ct )
	{
		if( this._lifecycleHooks is null ) {
			return true;
		}
		IReadOnlyList<ISessionLifecycleHook> hooks = this._lifecycleHooks.GetSessionHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				if( !await hooks[ i ].OnBeforeSignInAsync( url, db, user, ct ) ) {
					return false;
				}
			} catch( Exception ex ) {
				HackLogger.Warn( "Login", $"Session hook '{hooks[ i ].HookId}' failed in OnBeforeSignInAsync: {ex.Message}", ex );
			}
		}
		return true;
	}

	private async Task InvokeSignedInAndLookupsHooksAsync( CancellationToken ct )
	{
		if( this._lifecycleHooks is null || this._pdmSession is null ) {
			return;
		}
		PdmSessionSnapshot snap = this._pdmSession.Current;
		IReadOnlyList<ISessionLifecycleHook> hooks = this._lifecycleHooks.GetSessionHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				await hooks[ i ].OnSignedInAsync( snap, ct );
				await hooks[ i ].OnLookupsRefreshedAsync( ct );
			} catch( Exception ex ) {
				HackLogger.Warn( "Login", $"Session hook '{hooks[ i ].HookId}' failed after sign-in: {ex.Message}", ex );
			}
		}
	}

	private async Task<bool> InvokeBeforeSignOutHooksAsync( CancellationToken ct )
	{
		if( this._lifecycleHooks is null || this._pdmSession is null ) {
			return true;
		}
		PdmSessionSnapshot snap = this._pdmSession.Current;
		IReadOnlyList<ISessionLifecycleHook> hooks = this._lifecycleHooks.GetSessionHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				if( !await hooks[ i ].OnBeforeSignOutAsync( snap, ct ) ) {
					return false;
				}
			} catch( Exception ex ) {
				HackLogger.Warn( "Login", $"Session hook '{hooks[ i ].HookId}' failed in OnBeforeSignOutAsync: {ex.Message}", ex );
			}
		}
		return true;
	}

	private async Task InvokeSignedOutHooksAsync( CancellationToken ct )
	{
		if( this._lifecycleHooks is null ) {
			return;
		}
		IReadOnlyList<ISessionLifecycleHook> hooks = this._lifecycleHooks.GetSessionHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				await hooks[ i ].OnSignedOutAsync( ct );
			} catch( Exception ex ) {
				HackLogger.Warn( "Login", $"Session hook '{hooks[ i ].HookId}' failed in OnSignedOutAsync: {ex.Message}", ex );
			}
		}
	}

	private async Task InvokeProfileSwitchedHooksAsync( string profileId, CancellationToken ct )
	{
		if( this._lifecycleHooks is null || string.IsNullOrWhiteSpace( profileId ) ) {
			return;
		}
		IReadOnlyList<ISessionLifecycleHook> hooks = this._lifecycleHooks.GetSessionHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				await hooks[ i ].OnProfileSwitchedAsync( profileId, ct );
			} catch( Exception ex ) {
				HackLogger.Warn( "Profile", $"Session hook '{hooks[ i ].HookId}' failed in OnProfileSwitchedAsync: {ex.Message}", ex );
			}
		}
	}

	// ------------------------------------------------------------------ profile IO & inspection

	private Task SaveAsync( Func<SavedProfileData> buildProfile, string label )
	{
		return this.GuardProfileAsync(
			$"Save {label}", ProfileStatusCategory.Configuration, async () => {
				if( await this._pickers.PickSaveFileAsync( "JSON file", ProfileExtension, "hack-odoo" ) is not { } path ) {
					return;
				}
				string fileName = Path.GetFileName( path );
				try {
					await ProfileStore.WriteAsync( path, await Task.Run( buildProfile ) );
					this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration, $"Saved {label}: '{fileName}'." );
				} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or JsonException ) {
					this.LogError( ProfileStatusCategory.Configuration, $"Failed saving {label} '{fileName}': {ex.Message}" );
					await this._dialogs.ShowMessageAsync(
						$"Unable to save {label}: {ex.Message}", "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
				}
			} );
	}

	private async Task WaitPendingInspectAsync( CancellationToken token )
	{
		if( this._inspectTask is not { IsCompleted: false } pending ) {
			return;
		}
		try {
			await pending.WaitAsync( token );
		} catch( OperationCanceledException ) when( !token.IsCancellationRequested ) {
		}
	}

	private async Task RunInspectAsync( bool forceLog, CancellationToken token )
	{
		try {
			(string target, List<(StatusMessage Status, string Category, string Message)> findings) =
				await Task.Run( this.GatherEnvironmentSnapshot, token );
			if( token.IsCancellationRequested ) {
				return;
			}

			this.ConnectionTargetText = target;
			this.RefreshKeyringWarning();
			this.RefreshSavedProfiles();
			string fingerprint = string.Join( '|', findings.Select( static f => $"{(int)f.Status}:{f.Category}:{f.Message}" ) );
			if( forceLog || !string.Equals( this._session.LastReadinessFingerprint, fingerprint, StringComparison.Ordinal ) ) {
				this._session.LastReadinessFingerprint = fingerprint;
				Volatile.Write( ref this._batchingSessionLogs, 1 );
				try {
					foreach( (StatusMessage status, string category, string message) in findings ) {
						this._session.AddStatus( status, category, message );
					}
				} finally {
					Volatile.Write( ref this._batchingSessionLogs, 0 );
				}
				this.SyncFromSession();
			}

			(StatusMessage Status, string Category, string Message) firstError =
				findings.FirstOrDefault( static f => f.Status == StatusMessage.ERROR && f.Message.Length > 0 );
			(StatusMessage Status, string Category, string Message) firstWarning =
				findings.FirstOrDefault( static f => f.Status == StatusMessage.WARNING && f.Message.Length > 0 );
			if( firstError.Message is { Length: > 0 } ) {
				this.SetBanner( StatusMessage.ERROR, firstError.Category, firstError.Message );
			} else if( firstWarning.Message is { Length: > 0 } ) {
				this.SetBanner( StatusMessage.WARNING, firstWarning.Category, firstWarning.Message );
			} else if( this._session.LastErrors is { Count: > 0 } lastErrors ) {
				BasicStatusMessage latest = lastErrors[ ^1 ];
				this.SetBanner( latest.Status, latest.Category, latest.Message ?? string.Empty );
			} else if( this.IsLoggedIn ) {
				this.SetBanner( StatusMessage.SUCCESS, ProfileStatusCategory.Login, $"Connected as {this.ConnectionTargetText}." );
			}
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "ProfileManager", $"Environment inspection failed: {ex.Message}", ex );
		}
	}

	private (string Target, List<(StatusMessage Status, string Category, string Message)> Findings) GatherEnvironmentSnapshot()
	{
		List<(StatusMessage Status, string Category, string Message)> findings = [];
		void AddCfg( StatusMessage status, string message )
		{
			findings.Add( (status, ProfileStatusCategory.Configuration, message) );
		}

		(OdooDefaults odoo, string host, string port, bool useHttps, string url) = ReadOdooEndpoint();
		string db = odoo.OdooDb?.Trim() ?? string.Empty;
		string user = odoo.OdooUser?.Trim() ?? string.Empty;
		string pass = odoo.OdooPass ?? string.Empty;

		if( host.Length == 0 ) {
			AddCfg( StatusMessage.ERROR, "Odoo server address is not configured." );
		} else if( port.Length > 0 && ( !int.TryParse( port, out int parsedPort ) || parsedPort is < 1 or > 65535 ) ) {
			AddCfg( StatusMessage.ERROR, $"Odoo port '{port}' is invalid (expected 1–65535)." );
		}

		if( db.Length == 0 ) {
			AddCfg( StatusMessage.ERROR, "Odoo database name is not configured." );
		}
		if( user.Length == 0 || pass.Length == 0 ) {
			AddCfg( StatusMessage.WARNING, "Odoo username or password is not set." );
		}
		if( host.Length > 0 && db.Length > 0 && user.Length > 0 ) {
			AddCfg( StatusMessage.INFO, $"Odoo configuration target: {user} @ {db} ({url})." );
		}

		string pwa = HackDefaults.Instance.PwaPathAbsolute.Trim();
		if( pwa.Length == 0 ) {
			AddCfg( StatusMessage.WARNING, "Local workspace folder (PWA) is not configured." );
		} else if( !Directory.Exists( pwa ) ) {
			AddCfg( StatusMessage.WARNING, $"Local workspace folder does not exist yet: '{pwa}'." );
		} else {
			AddCfg( StatusMessage.INFO, $"Local workspace folder ready: '{pwa}'." );
		}

		if( host.Length > 0 ) {
			(StatusMessage secStatus, string secMsg) = EvaluateEndpointSecurity( url, useHttps, forTest: false );
			findings.Add( (secStatus, ProfileStatusCategory.Connection, secMsg) );
		}
		if( this._session.CredentialStoreDegraded ) {
			KeyringWarningBanner keyringBanner = ProfileStatusRules.BuildKeyringWarning(
				isDegraded: true, this._session.CredentialStoreDegradedWarning );
			findings.Add( (StatusMessage.WARNING, ProfileStatusCategory.Settings, keyringBanner.Message) );
		}
		if( this._inspectSettings() is { } settingsItems ) {
			findings.AddRange( settingsItems );
		}

		return (ProfileStatusRules.FormatConnectionTarget( host, port, useHttps, url, user, db ), findings);
	}

	private static (StatusMessage Status, string Message) EvaluateEndpointSecurity( string url, bool useHttps, bool forTest )
	{
		if( OdooEndpoint.InsecureReason( url, allowPlainHttp: !useHttps ) is { } blocked ) {
			return (StatusMessage.ERROR, blocked);
		}
		if( !useHttps && OdooEndpoint.InsecureReason( url, allowPlainHttp: false ) is not null ) {
			string noun = forTest ? "credentials" : "passwords";
			return (StatusMessage.WARNING, $"Plain HTTP enabled for {url}; {noun} are not encrypted.");
		}
		return (StatusMessage.INFO, forTest ? $"Endpoint policy valid: {url}." : $"Connection endpoint ready: {url}.");
	}

	// ------------------------------------------------------------------ status list & banner helpers

	private static (OdooDefaults Odoo, string Host, string Port, bool UseHttps, string Url) ReadOdooEndpoint()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		string host = odoo.OdooAddress?.Trim() ?? string.Empty;
		string port = odoo.OdooPort?.Trim() ?? string.Empty;
		string url = odoo.OdooUrl is { Length: > 0 } existing ? existing : OdooEndpoint.BuildUrl( host, port, odoo.OdooUseHttps );
		return (odoo, host, port, odoo.OdooUseHttps, url);
	}

	private static string FormatConnectionTarget()
	{
		OdooDefaults o = OdooDefaults.Instance;
		return ProfileStatusRules.FormatConnectionTarget( o.OdooAddress, o.OdooPort, o.OdooUseHttps, o.OdooUrl, o.OdooUser, o.OdooDb );
	}

	private async Task SignOutWorkflowSafeAsync( CancellationToken ct )
	{
		if( this._workflow is not null ) {
			try {
				_ = await this._workflow.SignOutAsync( ct );
			} catch( Exception ex ) {
				HackLogger.Debug( "Login", $"Workflow SignOutAsync failed during cleanup: {ex.Message}", ex );
			}
		}
	}

	private async Task GuardProfileAsync( string what, string category, Func<Task> body )
	{
		try {
			await body();
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Error( "Profile", $"{what} failed: {ex.Message}", ex );
			this.LogError( category, $"{what} failed: {ex.Message}" );
		}
	}

	private async Task ResetSessionStateAsync( bool clearVersionMismatch, CancellationToken ct )
	{
		this._session.ResetSessionState( clearVersionMismatch );
		this.IsLoggedIn = false;
		await this.SignOutWorkflowSafeAsync( ct );
		this._onAuthStateChanged?.Invoke();
		this._search.ResetForSessionChange();
	}

	private void LogError( string category, string message )
	{
		this.LogBanner( StatusMessage.ERROR, category, message );
	}

	private void LogBanner( StatusMessage status, string category, string message )
	{
		this.LogSession( status, category, message, updateBanner: true );
	}

	private void LogSession( StatusMessage status, string category, string message, bool updateBanner = false )
	{
		BasicStatusMessage entry = this._session.AddStatus( status, category, message );
		if( updateBanner ) {
			UiDispatcher.RunOrPost( () => this.SetBanner( entry.Status, entry.Category, entry.Message ?? string.Empty ) );
		}
	}

	private void SetBanner( StatusMessage status, string category, string message )
	{
		if( string.IsNullOrWhiteSpace( message ) ) {
			this.HasBanner = false;
			this.ShowOpenConfigurationsAction = false;
			return;
		}
		this.BannerStatus = status;
		string levelWord = status switch
		{
			StatusMessage.ERROR => "Error",
			StatusMessage.WARNING => "Warning",
			StatusMessage.SUCCESS => "Ready",
			_ => "Status",
		};
		this.BannerTitle = string.IsNullOrEmpty( category ) ? levelWord : $"{category} {levelWord}";
		this.BannerMessage = message;
		this.ShowOpenConfigurationsAction = status is StatusMessage.ERROR or StatusMessage.WARNING
			&& category is ProfileStatusCategory.Configuration or ProfileStatusCategory.Connection;
		this.HasBanner = true;
	}

	private void OnSessionMessageLogged( BasicStatusMessage entry )
	{
		if( Volatile.Read( ref this._batchingSessionLogs ) != 0 ) {
			return;
		}
		UiDispatcher.RunOrPost( () => {
			StatusCounts counts = this._counts;
			ProfileStatusRules.AppendCapped(
				this.OStatus, this.FilteredStatus, ref counts, entry, this.MatchesFilters, this.SelectedStatusMessage, out bool clearSelected );
			this._counts = counts;
			if( clearSelected ) {
				this.SelectedStatusMessage = null;
			}
			if( entry.Status is StatusMessage.ERROR or StatusMessage.WARNING or StatusMessage.SUCCESS ) {
				this.SetBanner( entry.Status, entry.Category, entry.Message ?? string.Empty );
			}
			this.UpdateCountsAndHints();
		} );
	}

	private void OnSessionMessagesCleared()
	{
		UiDispatcher.RunOrPost( () => {
			this.OStatus.ClearIfNonEmpty();
			this.FilteredStatus.ClearIfNonEmpty();
			this.SelectedStatusMessage = null;
			this._counts = default;
			this.UpdateCountsAndHints();
		} );
	}

	private void SyncFromSession()
	{
		this._counts = ProfileStatusRules.SyncCapped(
			this._session.LastErrors, this.OStatus.ReplaceAll, this.FilteredStatus.ReplaceAll,
			this.MatchesFilters, this.SelectedStatusMessage, out bool clearSelected );
		if( clearSelected ) {
			this.SelectedStatusMessage = null;
		}
		this.UpdateCountsAndHints();
	}

	private void ApplyFilters()
	{
		List<BasicStatusMessage> matching = [ .. this.OStatus.Reverse().Where( this.MatchesFilters ) ];
		this.FilteredStatus.ReplaceAll( matching );
		if( this.SelectedStatusMessage is { } current && !matching.Contains( current ) ) {
			this.SelectedStatusMessage = null;
		}
		this.UpdateCountsAndHints();
	}

	private bool MatchesFilters( BasicStatusMessage item )
	{
		return ProfileStatusRules.MatchesFilters(
			item, this.SelectedCategoryFilterIndex, this.CategoryFilterOptions, this.SelectedLevelFilterIndex );
	}

	private void UpdateCountsAndHints()
	{
		this.OnPropertyChanged( nameof( this.IsFilteredStatusEmpty ) );
		this.StatusCountsText = ProfileStatusRules.FormatCountsText( this.OStatus.Count, this._counts );
		bool filteredEmpty = this.OStatus.Count > 0 && this.FilteredStatus.Count == 0;
		this.EmptyHintTitle = filteredEmpty ? "No matching status messages" : "Ready to connect";
		this.EmptyHintSubtitle = this.OStatus.Count == 0
			? "Click Odoo Login or Test Connection to record login, connection, config, and settings status."
			: filteredEmpty
				? "Change the area or severity filter above to view other recorded messages."
				: "Click Odoo Login below to authenticate and sync workspace metadata.";
	}
}