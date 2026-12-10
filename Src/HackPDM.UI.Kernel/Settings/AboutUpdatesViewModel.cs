using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Login;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>View model for <see cref="AboutUpdatesView"/>: edition branding, version metadata, update checks/install, and diagnostics links.</summary>
[Bindable]
public sealed partial class AboutUpdatesViewModel : OperationLockedViewModelBase
{
	private const string DefaultStatus = "Click Check for Updates to query your Odoo server and GitHub Releases.";
	private const string DefaultDescription =
		"Open-source, local-first product data management (PDM) desktop client for CAD & Odoo.";
	private const string DefaultTagline = "Version details, software updates, and diagnostics.";

	private static readonly Lock StateGate = new();
	private static CancellationTokenSource? s_updateCts;
	private static bool s_sharedUpdating;
	private static UpdateInfo? s_sharedUpdate;
	private static string s_sharedStatus = DefaultStatus;
	private static string s_sharedReleaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;
	private static string? s_sharedPolicyOverride;
	private static event Action? SharedStateChanged;

	private readonly IDialogService _dialogs;
	private readonly IDesktopShellService _shell;
	private readonly string _defaultReleaseNotesUrl;
	private string _releaseNotesUrl;

	public AboutUpdatesViewModel(
		IPdmOperationLock? operationLock,
		IDialogService dialogs,
		IDesktopShellService shell,
		IEditionBranding? branding = null ) : base( operationLock )
	{
		ArgumentNullException.ThrowIfNull( dialogs );
		ArgumentNullException.ThrowIfNull( shell );
		this._dialogs = dialogs;
		this._shell = shell;

		this.EditionName = !string.IsNullOrWhiteSpace( branding?.EditionName )
			? branding.EditionName.Trim()
			: ClientUpdate.Edition.Edition;
		this.ProductDisplayName = !string.IsNullOrWhiteSpace( branding?.ProductDisplayName )
			? branding.ProductDisplayName.Trim()
			: "HackPDM";
		this.Description = !string.IsNullOrWhiteSpace( branding?.Description )
			? branding.Description.Trim()
			: DefaultDescription;
		this.Tagline = !string.IsNullOrWhiteSpace( branding?.Tagline )
			? branding.Tagline.Trim()
			: DefaultTagline;
		this.RepositoryUrl = !string.IsNullOrWhiteSpace( branding?.RepositoryUrl )
			? branding.RepositoryUrl.Trim()
			: $"https://github.com/{ClientUpdate.Edition.GitHubRepo}";
		this.LicenseAndRepositoryText = $"License: GNU GPL-3.0  •  Repository: {FormatRepositoryDisplay( this.RepositoryUrl )}";

		this._defaultReleaseNotesUrl = !string.IsNullOrWhiteSpace( branding?.ReleasesUrl )
			? branding.ReleasesUrl.Trim()
			: UpdateRules.DefaultReleaseNotesUrl;
		this._releaseNotesUrl = this._defaultReleaseNotesUrl;
		this.Attach();
	}

	public string EditionName { get; }
	public string ProductDisplayName { get; }
	public string Description { get; }
	public string Tagline { get; }
	public string RepositoryUrl { get; }
	public string LicenseAndRepositoryText { get; }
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

	public bool HasAvailableUpdate => this.AvailableUpdate is not null;
	public string InstallButtonText => UpdateRules.FormatInstallButtonText(
		this.AvailableUpdate?.Version,
		this.AvailableUpdate?.DownloadUrl );
	public string PlatformUpdateHintText { get; } = UpdateRules.FormatPlatformUpdateHint();
	public bool HasPlatformUpdateHint => this.PlatformUpdateHintText.Length > 0;

	public void RefreshServerPolicy()
	{
		this.ServerPolicyText = FormatServerPolicy();
	}

	public void CancelPendingUpdates()
	{
		CtsHelper.CancelAndDispose( ref s_updateCts );
	}

	protected override void OnAttached()
	{
		SharedStateChanged += this.OnSharedStateChanged;
		this.SyncFromSharedState();
		this.RefreshServerPolicy();
	}

	protected override void OnDetached()
	{
		SharedStateChanged -= this.OnSharedStateChanged;
	}

	protected override void OnOperationLockChanged()
	{
		this.InstallUpdateCommand.NotifyCanExecuteChanged();
	}

	private bool CanCheckUpdates()
	{
		return !this.IsUpdating;
	}

	private bool CanInstallUpdate()
	{
		return !this.IsUpdating && !this.IsOperationLocked && this.AvailableUpdate is not null;
	}

	private void OnSharedStateChanged()
	{
		if( this.LockGate.IsAttached ) {
			this.SyncFromSharedState();
		}
	}

	private void SyncFromSharedState()
	{
		bool updating;
		UpdateInfo? available;
		string status;
		string releaseNotesUrl;
		string? policyOverride;
		lock( StateGate ) {
			updating = s_sharedUpdating;
			available = s_sharedUpdate;
			status = s_sharedStatus;
			releaseNotesUrl = s_sharedReleaseNotesUrl;
			policyOverride = s_sharedPolicyOverride;
		}
		this.IsUpdating = updating;
		this.AvailableUpdate = available;
		this.UpdateStatusText = status;
		this._releaseNotesUrl = !string.IsNullOrWhiteSpace( releaseNotesUrl ) ? releaseNotesUrl : this._defaultReleaseNotesUrl;
		if( policyOverride is not null ) {
			this.ServerPolicyText = policyOverride;
		}
	}

	private static string FormatRepositoryDisplay( string url )
	{
		if( Uri.TryCreate( url, UriKind.Absolute, out Uri? uri ) ) {
			string display = $"{uri.Host}{uri.AbsolutePath}".TrimEnd( '/' );
			if( display.Length > 0 ) {
				return display;
			}
		}
		return url;
	}

	private static string FormatServerPolicy()
	{
		string? required = HackUpdater.RequiredVersionRequirement;
		string? latest = HackUpdater.LatestServerVersion;
		return (string.IsNullOrWhiteSpace( required ), string.IsNullOrWhiteSpace( latest )) switch {
			(true, true ) => "Server update policy: not connected or no policy configured (GitHub Releases fallback enabled).",
			(false, true ) => $"Server required version: {required}",
			(true, false ) => $"Server latest published version: {latest}",
			(false, false ) => $"Server required version: {required}  •  Latest published: {latest}",
		};
	}

	[RelayCommand( CanExecute = nameof( CanCheckUpdates ) )]
	private Task CheckUpdatesAsync()
	{
		string fallbackNotesUrl = this._defaultReleaseNotesUrl;
		return RunSharedUpdateAsync(
			static () => "Checking for updates…",
			clearAvailable: true,
			async token => {
				Result<UpdateInfo?> result = await HackUpdater.CheckForUpdateAsync( allowGitHubFallback: true, token: token );
				if( token.IsCancellationRequested ) {
					return;
				}
				lock( StateGate ) {
					s_sharedPolicyOverride = FormatServerPolicy();
					if( !result.Ok ) {
						s_sharedStatus = $"Update check failed: {result.Error}";
					} else if( result.Value is not { } update ) {
						s_sharedStatus = $"You are up to date (HackPDM {ClientUpdate.CurrentText}).";
					} else {
						s_sharedUpdate = update;
						s_sharedReleaseNotesUrl = UpdateRules.TryNormalizeHttpUrl( update.ReleaseNotesUrl, out string? safeNotesUrl )
							? safeNotesUrl!
							: fallbackNotesUrl;
						string kind = update.IsMandatory ? "Required update" : "Update";
						s_sharedStatus = $"{kind} available: HackPDM {update.Version} (from {update.Source}).";
					}
				}
			},
			"Manual update check failed",
			"Update check failed",
			onFinallyLocked: static () => s_sharedPolicyOverride = FormatServerPolicy() );
	}

	[RelayCommand( CanExecute = nameof( CanInstallUpdate ) )]
	private Task InstallUpdateAsync()
	{
		string lockName = UpdateRules.FormatOperationLockName( this.AvailableUpdate?.DownloadUrl );
		return this.RunWithLockAsync( this._dialogs, lockName, () => {
			UpdateInfo? target = null;
			return RunSharedUpdateAsync(
				() => ( target = s_sharedUpdate ) is null
					? null
					: UpdateRules.FormatDownloadingStatus( target.Version ),
				clearAvailable: false,
				async token => {
					bool ok = await HackUpdater.InstallUpdateAsync( this._dialogs, this._shell, target!, token );
					if( !token.IsCancellationRequested ) {
						lock( StateGate ) {
							s_sharedStatus = UpdateRules.FormatPostUpdateStatus( ok, target!.DownloadUrl );
						}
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
		lock( StateGate ) {
			if( s_sharedUpdating || resolveStatus() is not { } statusText ) {
				return;
			}
			s_sharedUpdating = true;
			if( clearAvailable ) {
				s_sharedUpdate = null;
			}
			s_sharedStatus = statusText;
			token = CtsHelper.Replace( ref s_updateCts ).Token;
		}
		UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );

		try {
			await work( token );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Error( "Updater", $"{logPrefix}: {ex.Message}", ex );
			lock( StateGate ) {
				s_sharedStatus = $"{statusPrefix}: {ex.Message}";
			}
		} finally {
			lock( StateGate ) {
				onFinallyLocked?.Invoke();
				s_sharedUpdating = false;
			}
			UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );
		}
	}

	[RelayCommand]
	private void OpenReleaseNotes()
	{
		if( UpdateRules.TryNormalizeHttpUrl( this._releaseNotesUrl, out string? safeUrl ) ) {
			this._shell.OpenUrl( safeUrl! );
		}
	}

	[RelayCommand]
	private void OpenRepo()
	{
		if( UpdateRules.TryNormalizeHttpUrl( this.RepositoryUrl, out string? safeUrl ) ) {
			this._shell.OpenUrl( safeUrl! );
		}
	}

	[RelayCommand]
	private Task OpenLogsAsync()
	{
		return Task.Run( () => {
			try {
				Directory.CreateDirectory( HackLogger.LogDirectory );
			} catch( Exception ex ) {
				HackLogger.Warn( "Updater", $"Could not ensure log directory '{HackLogger.LogDirectory}': {ex.Message}", ex );
			}
			this._shell.OpenFolder( HackLogger.LogDirectory );
		} );
	}
}