using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Login;

namespace HackPDM.Login;

/// <summary>
/// Checks server <c>client_version</c> policy, offers non-blocking prompts for <c>client_latest_version</c>,
/// and supports on-demand checks against Odoo or GitHub Releases.
/// </summary>
internal static class HackUpdater
{
	private const string LogCategory = "Updater";
	private const string ClientReleasesJsonKey = "client_releases_json";
	private static bool s_promptedRecommendedThisSession;

	public static string? RequiredVersionRequirement => Setting( PdmConstants.ClientVersionKey );
	public static string? LatestServerVersion => Setting( PdmConstants.ClientLatestVersionKey );

	private static string? Setting( string name )
	{
		return OdooDefaults.Instance?.HpSettings?.FirstOrDefault( s => s.name == name )?.char_value;
	}

	public static async Task<bool> EnsureUpdatedAsync(
		IDialogService dialogs,
		IDesktopShellService shell,
		bool showOutdatedUpdater = false,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( dialogs );
		ArgumentNullException.ThrowIfNull( shell );
		token.ThrowIfCancellationRequested();
		VersionCheckResult check = ClientUpdate.CheckVersion( ClientUpdate.Current, RequiredVersionRequirement );
		if( !check.IsAllowed ) {
			HackLogger.Warn( LogCategory, $"Client version check denied access: {check.Reason}" );
			if( showOutdatedUpdater ) {
				await NotifyVersionDeniedAsync( dialogs, shell, check.Reason, token );
			}
			return false;
		}

		if( showOutdatedUpdater && !s_promptedRecommendedThisSession && GetServerUpdateInfo( isMandatory: false ) is { } serverUpdate ) {
			s_promptedRecommendedThisSession = true;
			HackLogger.Info(
				LogCategory,
				$"Recommended client update {serverUpdate.Version} available from server (current {ClientUpdate.CurrentText})." );
			await PromptInstallAsync(
				dialogs,
				shell,
				serverUpdate,
				UpdateRules.FormatRecommendedUpdatePrompt( serverUpdate, ClientUpdate.CurrentText ),
				"HackPDM Update Available",
				MessageBoxIcon.Information,
				token );
		}
		return true;
	}

	public static async Task<Result<UpdateInfo?>> CheckForUpdateAsync( bool allowGitHubFallback = true, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		VersionCheckResult serverCheck = ClientUpdate.CheckVersion( ClientUpdate.Current, RequiredVersionRequirement );
		if( GetServerUpdateInfo( isMandatory: !serverCheck.IsAllowed ) is { } serverUpdate ) {
			return Result<UpdateInfo?>.Success( serverUpdate );
		}

		return allowGitHubFallback
			? await Task.Run( () => ClientUpdate.CheckGitHubLatestReleaseAsync( token: token ), token )
			: Result<UpdateInfo?>.Success( null );
	}

	public static async Task<bool> InstallUpdateAsync(
		IDialogService dialogs,
		IDesktopShellService shell,
		UpdateInfo update,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( dialogs );
		ArgumentNullException.ThrowIfNull( shell );
		ArgumentNullException.ThrowIfNull( update );
		HackLogger.Info( LogCategory, $"Starting client update download from '{update.DownloadUrl ?? "(unset)"}'" );
		Result<string> installer = await Task.Run(
			() => ClientUpdate.DownloadInstallerAsync( update.DownloadUrl, update.Sha256, token: token ), token );
		token.ThrowIfCancellationRequested();
		if( !installer.Ok ) {
			HackLogger.Error( LogCategory, $"Client update aborted: {installer.Error}" );
			await dialogs.ShowMessageAsync(
				UpdateRules.FormatDownloadFailedMessage( installer.Error, update.DownloadUrl ),
				"Update",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning );
			return false;
		}

		string installerPath = installer.Value!;
		HackLogger.Info( LogCategory, $"Verified update package ready at '{installerPath}'" );
		UpdateDownloadAction action = UpdateRules.GetDownloadAction( installerPath );

		if( action == UpdateDownloadAction.LaunchWindowsInstaller ) {
			bool started = await Task.Run( () => LaunchWindowsInstaller( shell, installerPath ), token );
			if( !started ) {
				HackLogger.Warn( LogCategory, $"Could not launch verified update at '{installerPath}'" );
				await dialogs.ShowMessageAsync(
					UpdateRules.FormatLaunchFailedMessage( installerPath ),
					"Update",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning );
				return false;
			}

			HackLogger.Info( LogCategory, "Installer launched; exiting HackPDM for upgrade." );
			await HackApp.ShutdownForUpdateAsync( CancellationToken.None );
			Environment.Exit( 0 );
			return true;
		}

		string? folderPath = UpdateRules.ResolveDownloadFolderPath( installerPath );
		bool folderOpened = !string.IsNullOrWhiteSpace( folderPath )
			&& await Task.Run( () => shell.OpenFolder( folderPath ), token );
		if( !folderOpened ) {
			HackLogger.Warn(
				LogCategory,
				$"Could not open download folder '{folderPath ?? "(unresolved)"}' for verified archive '{installerPath}'." );
		}

		await dialogs.ShowMessageAsync(
			UpdateRules.FormatManualExtractMessage( installerPath, folderOpened ),
			"Update Downloaded",
			MessageBoxButtons.OK,
			folderOpened ? MessageBoxIcon.Information : MessageBoxIcon.Warning );
		return true;
	}

	private static Task NotifyVersionDeniedAsync(
		IDialogService dialogs,
		IDesktopShellService shell,
		string? reason,
		CancellationToken token )
	{
		const string title = "Version Mismatch — Update Required";
		string baseMsg = $"{reason}\nAccess is denied until you update HackPDM to a compatible version.";
		return GetServerUpdateInfo( isMandatory: true ) is { } mandatoryUpdate
			? PromptInstallAsync(
				dialogs,
				shell,
				mandatoryUpdate,
				UpdateRules.FormatMandatoryUpdatePrompt( mandatoryUpdate, reason ),
				title,
				MessageBoxIcon.Warning,
				token )
			: dialogs.ShowMessageAsync( baseMsg, title, MessageBoxButtons.OK, MessageBoxIcon.Warning );
	}

	private static async Task PromptInstallAsync(
		IDialogService dialogs,
		IDesktopShellService shell,
		UpdateInfo update,
		string message,
		string caption,
		MessageBoxIcon icon,
		CancellationToken token )
	{
		if( await dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.YesNo, icon ) == DialogResult.Yes ) {
			await InstallUpdateAsync( dialogs, shell, update, token );
		}
	}

	private static UpdateInfo? GetServerUpdateInfo( bool isMandatory )
	{
		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			ClientUpdate.Current,
			RequiredVersionRequirement,
			Setting( ClientReleasesJsonKey ),
			isMandatory,
			out string? rejectionReason );
		if( rejectionReason is not null ) {
			HackLogger.Warn( LogCategory, rejectionReason );
		}
		return info;
	}

	private static bool LaunchWindowsInstaller( IDesktopShellService shell, string path )
	{
		try {
			if( path.EndsWith( ".exe", StringComparison.OrdinalIgnoreCase ) ) {
				using Process? _ = Process.Start( new ProcessStartInfo( path ) { Arguments = "/CLOSEAPPLICATIONS", UseShellExecute = true } );
				return true;
			}
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Direct Windows installer launch failed for '{path}': {ex.Message}", ex );
		}
		return shell.OpenFile( path );
	}
}