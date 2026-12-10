using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Login;
using HackPDM.UI.Kernel.Hosting;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>View model for <see cref="AboutUpdatesView"/>: version metadata, update checks/install, and diagnostics links.</summary>
[Bindable]
public sealed partial class AboutUpdatesViewModel : OperationLockedViewModelBase
{
	private const string DefaultStatus = "Click Check for Updates to query your Odoo server and GitHub Releases.";

	private static readonly Lock StateGate = new();
	private static CancellationTokenSource? _updateCts;
	private static bool _sharedUpdating;
	private static UpdateInfo? _sharedUpdate;
	private static string _sharedStatus = DefaultStatus;
	private static string _sharedReleaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;
	private static string? _sharedPolicyOverride;
	private static event Action? SharedStateChanged;

	private readonly IDialogService _dialogs;
	private readonly IDesktopShellService _shell;
	private string _releaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;

	public AboutUpdatesViewModel(
		IPdmOperationLock? operationLock = null,
		IDialogService? dialogs = null,
		IDesktopShellService? shell = null ) : base( operationLock )
	{
		_dialogs = dialogs ?? HackAppHost.Services.GetRequired<IDialogService>();
		_shell = shell ?? HackAppHost.Services.GetRequired<IDesktopShellService>();
		Attach();
	}

	public string VersionText { get; } = $"Version {ClientUpdate.CurrentText}";
	public string RuntimeText { get; } = $"{RuntimeInformation.FrameworkDescription}  •  {RuntimeInformation.OSDescription.Trim()}";

	[ObservableProperty] public partial string ServerPolicyText { get; set; } = string.Empty;
	[ObservableProperty] public partial string UpdateStatusText { get; set; } = DefaultStatus;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( CheckUpdatesCommand ), nameof( InstallUpdateCommand ) )]
	public partial bool IsUpdating { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( InstallUpdateCommand ) )]
	[NotifyPropertyChangedFor( nameof( HasAvailableUpdate ), nameof( InstallButtonText ) )]
	public partial UpdateInfo? AvailableUpdate { get; set; }

	public bool HasAvailableUpdate => AvailableUpdate is not null;
	public string InstallButtonText => UpdateRules.FormatInstallButtonText(
		AvailableUpdate?.Version,
		AvailableUpdate?.DownloadUrl );
	public string PlatformUpdateHintText { get; } = UpdateRules.FormatPlatformUpdateHint();
	public bool HasPlatformUpdateHint => PlatformUpdateHintText.Length > 0;

	public void RefreshServerPolicy() => ServerPolicyText = FormatServerPolicy();
	public void CancelPendingUpdates() => CtsHelper.CancelAndDispose( ref _updateCts );

	protected override void OnAttached()
	{
		SharedStateChanged += OnSharedStateChanged;
		SyncFromSharedState();
		RefreshServerPolicy();
	}

	protected override void OnDetached() => SharedStateChanged -= OnSharedStateChanged;
	protected override void OnOperationLockChanged() => InstallUpdateCommand.NotifyCanExecuteChanged();

	private bool CanCheckUpdates() => !IsUpdating;
	private bool CanInstallUpdate() => !IsUpdating && !IsOperationLocked && AvailableUpdate is not null;

	private void OnSharedStateChanged()
	{
		if( LockGate.IsAttached )
			SyncFromSharedState();
	}

	private void SyncFromSharedState()
	{
		bool updating;
		UpdateInfo? available;
		string status;
		string releaseNotesUrl;
		string? policyOverride;
		lock( StateGate )
		{
			updating = _sharedUpdating;
			available = _sharedUpdate;
			status = _sharedStatus;
			releaseNotesUrl = _sharedReleaseNotesUrl;
			policyOverride = _sharedPolicyOverride;
		}
		IsUpdating = updating;
		AvailableUpdate = available;
		UpdateStatusText = status;
		_releaseNotesUrl = releaseNotesUrl;
		if( policyOverride is not null )
			ServerPolicyText = policyOverride;
	}

	private static string FormatServerPolicy()
	{
		string? required = HackUpdater.RequiredVersionRequirement;
		string? latest = HackUpdater.LatestServerVersion;
		return ( string.IsNullOrWhiteSpace( required ), string.IsNullOrWhiteSpace( latest ) ) switch
		{
			( true, true ) => "Server update policy: not connected or no policy configured (GitHub Releases fallback enabled).",
			( false, true ) => $"Server required version: {required}",
			( true, false ) => $"Server latest published version: {latest}",
			( false, false ) => $"Server required version: {required}  •  Latest published: {latest}",
		};
	}

	[RelayCommand( CanExecute = nameof( CanCheckUpdates ) )]
	private Task CheckUpdatesAsync() => RunSharedUpdateAsync(
		static () => "Checking for updates…",
		clearAvailable: true,
		async token =>
		{
			Result<UpdateInfo?> result = await HackUpdater.CheckForUpdateAsync( allowGitHubFallback: true, token: token );
			if( token.IsCancellationRequested )
				return;
			lock( StateGate )
			{
				_sharedPolicyOverride = FormatServerPolicy();
				if( !result.Ok )
					_sharedStatus = $"Update check failed: {result.Error}";
				else if( result.Value is not { } update )
					_sharedStatus = $"You are up to date (HackPDM {ClientUpdate.CurrentText}).";
				else
				{
					_sharedUpdate = update;
					_sharedReleaseNotesUrl = UpdateRules.TryNormalizeHttpUrl( update.ReleaseNotesUrl, out string? safeNotesUrl )
						? safeNotesUrl!
						: UpdateRules.DefaultReleaseNotesUrl;
					string kind = update.IsMandatory ? "Required update" : "Update";
					_sharedStatus = $"{kind} available: HackPDM {update.Version} (from {update.Source}).";
				}
			}
		},
		"Manual update check failed",
		"Update check failed",
		onFinallyLocked: static () => _sharedPolicyOverride = FormatServerPolicy() );

	[RelayCommand( CanExecute = nameof( CanInstallUpdate ) )]
	private Task InstallUpdateAsync()
	{
		string lockName = UpdateRules.FormatOperationLockName( AvailableUpdate?.DownloadUrl );
		return RunWithLockAsync( _dialogs, lockName, () =>
		{
			UpdateInfo? target = null;
			return RunSharedUpdateAsync(
				() => ( target = _sharedUpdate ) is null
					? null
					: UpdateRules.FormatDownloadingStatus( target.Version ),
				clearAvailable: false,
				async token =>
				{
					bool ok = await HackUpdater.InstallUpdateAsync( target!, token );
					if( !token.IsCancellationRequested )
					{
						lock( StateGate )
							_sharedStatus = UpdateRules.FormatPostUpdateStatus( ok, target!.DownloadUrl );
					}
				},
				"Installing update failed",
				"Update failed" );
		} );
	}

	private static async Task RunSharedUpdateAsync(
		Func<string?> resolveStatus,
		bool clearAvailable,
		Func<CancellationToken, Task> work,
		string logPrefix,
		string statusPrefix,
		Action? onFinallyLocked = null )
	{
		CancellationToken token;
		lock( StateGate )
		{
			if( _sharedUpdating || resolveStatus() is not { } statusText )
				return;
			_sharedUpdating = true;
			if( clearAvailable )
				_sharedUpdate = null;
			_sharedStatus = statusText;
			token = CtsHelper.Replace( ref _updateCts ).Token;
		}
		UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );

		try
		{
			await work( token );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Updater", $"{logPrefix}: {ex.Message}", ex );
			lock( StateGate )
				_sharedStatus = $"{statusPrefix}: {ex.Message}";
		}
		finally
		{
			lock( StateGate )
			{
				onFinallyLocked?.Invoke();
				_sharedUpdating = false;
			}
			UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );
		}
	}

	[RelayCommand]
	private void OpenReleaseNotes()
	{
		if( UpdateRules.TryNormalizeHttpUrl( _releaseNotesUrl, out string? safeUrl ) )
			_shell.OpenUrl( safeUrl! );
	}

	[RelayCommand]
	private void OpenRepo() => _shell.OpenUrl( $"https://github.com/{ClientUpdate.Edition.GitHubRepo}" );

	[RelayCommand]
	private Task OpenLogsAsync() => Task.Run( () =>
	{
		try
		{
			Directory.CreateDirectory( HackLogger.LogDirectory );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Updater", $"Could not ensure log directory '{HackLogger.LogDirectory}': {ex.Message}", ex );
		}
		_shell.OpenFolder( HackLogger.LogDirectory );
	} );
}
