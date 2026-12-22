using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.Win32.SafeHandles;

namespace HackPDM.Login;

/// <summary>
/// Checks that this client satisfies the server's <c>client_version</c> policy, offers non-blocking prompts when
/// <c>client_latest_version</c> is newer, and supports on-demand checks against Odoo or GitHub Releases.
/// </summary>
internal static class HackUpdater
{
	private static bool _promptedRecommendedThisSession;

	private static string? Setting( string name )
	{
		var settings = OdooDefaults.Instance?.HpSettings;
		if( settings is null )
			return null;
		for( int i = 0; i < settings.Length; i++ )
		{
			if( settings[ i ].name == name )
				return settings[ i ].char_value;
		}
		return null;
	}

	public static string? RequiredVersionRequirement => Setting( PdmConstants.ClientVersionKey );
	public static string? LatestServerVersion => Setting( PdmConstants.ClientLatestVersionKey );

	public static async Task<bool> EnsureUpdatedAsync( bool showOutdatedUpdater = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		string? required = RequiredVersionRequirement;
		VersionCheckResult check = ClientUpdate.CheckVersion( ClientUpdate.Current, required );
		if( !check.IsAllowed )
		{
			HackLogger.Warn( "Updater", $"Client version check denied access: {check.Reason}" );
			if( showOutdatedUpdater )
			{
				UpdateInfo? mandatoryUpdate = GetServerUpdateInfo( isMandatory: true );
				if( mandatoryUpdate is not null )
				{
					if( await AppComposition.Dialogs.ShowMessageAsync(
							$"{check.Reason}\n" +
							"Access is denied until you update HackPDM to a compatible version.\n\n" +
							"Download and install the published version now?",
							"Version Mismatch — Update Required",
							MessageBoxButtons.YesNo, MessageBoxIcon.Warning ) == DialogResult.Yes )
					{
						await InstallUpdateAsync( mandatoryUpdate, token );
					}
				}
				else
				{
					await AppComposition.Dialogs.ShowMessageAsync(
						$"{check.Reason}\n" +
						"Access is denied until you update HackPDM to a compatible version.",
						"Version Mismatch — Update Required",
						MessageBoxButtons.OK, MessageBoxIcon.Warning );
				}
			}
			return false;
		}

		if( showOutdatedUpdater && !_promptedRecommendedThisSession )
		{
			UpdateInfo? serverUpdate = GetServerUpdateInfo( isMandatory: false );
			if( serverUpdate is not null )
			{
				_promptedRecommendedThisSession = true;
				HackLogger.Info( "Updater", $"Recommended client update {serverUpdate.Version} available from server (current {ClientUpdate.CurrentText})." );
				if( await AppComposition.Dialogs.ShowMessageAsync(
						$"A newer version of HackPDM ({serverUpdate.Version}) is available (you are running {ClientUpdate.CurrentText}).\n\n" +
						"Download and install the update now?",
						"HackPDM Update Available",
						MessageBoxButtons.YesNo, MessageBoxIcon.Information ) == DialogResult.Yes )
				{
					await InstallUpdateAsync( serverUpdate, token );
				}
			}
		}

		return true;
	}

	public static async Task<Result<UpdateInfo?>> CheckForUpdateAsync( bool allowGitHubFallback = true, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		VersionCheckResult serverCheck = ClientUpdate.CheckVersion( ClientUpdate.Current, RequiredVersionRequirement );
		UpdateInfo? serverUpdate = GetServerUpdateInfo( isMandatory: !serverCheck.IsAllowed );
		if( serverUpdate is not null )
			return Result<UpdateInfo?>.Success( serverUpdate );

		return allowGitHubFallback
			? await Task.Run( () => ClientUpdate.CheckGitHubLatestReleaseAsync( token: token ), token )
			: Result<UpdateInfo?>.Success( null );
	}

	private static UpdateInfo? GetServerUpdateInfo( bool isMandatory )
	{
		UpdateInfo? info = UpdatePolicyLogic.ResolveServerUpdateInfo(
			ClientUpdate.Current,
			RequiredVersionRequirement,
			LatestServerVersion,
			Setting( PdmConstants.ClientDownloadUrlKey ),
			Setting( PdmConstants.ClientDownloadSha256Key ),
			isMandatory,
			out string? rejectionReason );
		if( rejectionReason is not null )
			HackLogger.Warn( "Updater", rejectionReason );
		return info;
	}

	public static Task<bool> InstallUpdateAsync( UpdateInfo update, CancellationToken token = default )
		=> DownloadAndLaunchAsync( update.DownloadUrl, update.Sha256, token );

	private static async Task<bool> DownloadAndLaunchAsync( string? url, string? sha256, CancellationToken token = default )
	{
		var dialogs = AppComposition.Dialogs;
		string safeUrl = ClientUpdate.RedactUrlForLog( url );
		HackLogger.Info( "Updater", $"Starting client update download from '{safeUrl}'" );
		Result<string> installer = await Task.Run( () => ClientUpdate.DownloadInstallerAsync( url, sha256, token: token ), token );
		token.ThrowIfCancellationRequested();
		if( !installer.Ok )
		{
			HackLogger.Error( "Updater", $"Client update aborted: {installer.Error}" );
			await dialogs.ShowMessageAsync( $"The update was not installed: {installer.Error}", "Update", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return false;
		}
		string installerPath = installer.Value!;
		HackLogger.Info( "Updater", $"Verified update package ready at '{installerPath}'" );

		if( OperatingSystem.IsWindows() )
		{
			(bool started, string? launchError, bool deleteFile) = await Task.Run(
				() => LaunchWindowsInstaller( installerPath, sha256 ), token );
			if( !started )
			{
				if( deleteFile )
					FileOps.TryDelete( installerPath );
				HackLogger.Warn( "Updater", $"Could not launch verified update at '{installerPath}': {launchError}" );
				await dialogs.ShowMessageAsync(
					launchError ?? $"The update was downloaded to {installerPath} but could not be started.",
					"Update", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return false;
			}
			HackLogger.Info( "Updater", "Installer launched; exiting HackPDM for upgrade." );
			await HackApp.ShutdownForUpdateAsync( CancellationToken.None );
			Environment.Exit( 0 );
			return true;
		}

		bool openedFolder = await Task.Run( () => ShellLauncher.OpenFolder( Path.GetDirectoryName( installerPath )! ), token );
		if( !openedFolder )
		{
			HackLogger.Warn( "Updater", $"Could not open folder for verified update at '{installerPath}'" );
			await dialogs.ShowMessageAsync( $"The update was downloaded to {installerPath} but its folder could not be opened; install it from there.",
				"Update", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return false;
		}
		await dialogs.ShowMessageAsync( $"The checked update is in {installerPath}. Close HackPDM and install it.", "Update",
			MessageBoxButtons.OK, MessageBoxIcon.Information );
		return true;
	}

	internal static bool IsAllowedWindowsInstallerExtension( string? path )
		=> UpdatePolicyLogic.IsAllowedWindowsInstallerExtension( path );

	private static (bool Started, string? Error, bool DeleteFile) LaunchWindowsInstaller( string path, string? expectedSha256 )
	{
		if( !IsAllowedWindowsInstallerExtension( path ) )
			return ( false, "The downloaded update is not an allowed Windows installer (.exe or .msi) and was not run.", true );

		string? normalizedExpected = ClientUpdate.ParseSha256File( expectedSha256 );
		if( normalizedExpected is null )
			return ( false, "The update checksum is missing or invalid; the installer was not run.", true );

		try
		{
			using FileStream lockStream = new( path, FileMode.Open, FileAccess.Read, FileShare.Read );

			byte[] expectedBytes = Convert.FromHexString( normalizedExpected );
			byte[] actualBytes = SHA256.HashData( lockStream );
			if( !CryptographicOperations.FixedTimeEquals( actualBytes, expectedBytes ) )
				return ( false, "The installer failed SHA-256 re-verification before launch and was deleted.", true );
			lockStream.Position = 0;

			int trustStatus = VerifyAuthenticode( lockStream.SafeFileHandle, path );
			if( trustStatus == TrustENoSignature )
			{
#if DEBUG
				HackLogger.Warn( "Updater", $"Authenticode signature missing on '{path}'; allowing unsigned installer in DEBUG build only." );
#else
				return ( false, "The installer is not Authenticode-signed and was blocked from running.", true );
#endif
			}
			else if( trustStatus != 0 )
			{
				return ( false, $"The installer failed Authenticode signature verification (0x{trustStatus:X8}) and was deleted.", true );
			}

			ProcessStartInfo psi;
			if( path.EndsWith( ".msi", StringComparison.OrdinalIgnoreCase ) )
			{
				string msiExec = Path.Combine( Environment.SystemDirectory, "msiexec.exe" );
				psi = new ProcessStartInfo( msiExec ) { UseShellExecute = false };
				psi.ArgumentList.Add( "/i" );
				psi.ArgumentList.Add( path );
			}
			else
			{
				psi = new ProcessStartInfo( path ) { UseShellExecute = false };
				psi.ArgumentList.Add( "/CLOSEAPPLICATIONS" );
			}

			using Process? proc = Process.Start( psi );
			if( proc is null )
				return ( false, $"The installer at {path} could not be started.", false );
			return ( true, null, false );
		}
		catch( Win32Exception ex ) when( ex.NativeErrorCode == 1223 )
		{
			HackLogger.Warn( "Updater", $"Installer launch cancelled by user for '{path}'." );
			return ( false, "The installer launch was cancelled.", false );
		}
		catch( Win32Exception ex ) when( ex.NativeErrorCode == 740 )
		{
			HackLogger.Warn( "Updater", $"Installer requires elevation for '{path}' (Win32 error 740)." );
			return ( false, $"The installer requires administrator elevation and could not be started automatically. Verify and run it manually from {path}.", false );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException )
		{
			HackLogger.Error( "Updater", $"Failed to verify or launch installer '{path}': {ex.Message}", ex );
			return ( false, $"The installer at {path} could not be started: {ex.Message}", false );
		}
	}

	private const uint WtdUiNone = 2;
	private const uint WtdRevokeWholeChain = 1;
	private const uint WtdChoiceFile = 1;
	private const uint WtdStateActionVerify = 1;
	private const uint WtdStateActionClose = 2;
	private const uint WtdRevocationCheckChainExcludeRoot = 0x00000080;
	private const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
	private const uint WtdUiContextExecute = 0;
	private const int TrustENoSignature = unchecked( (int)0x800B0100 );
	private const int CertERevocationFailure = unchecked( (int)0x800B010E );
	private const int CryptERevocationOffline = unchecked( (int)0x80092013 );
	private static readonly Guid WintrustActionGenericVerifyV2 = new( "00aac56b-cd44-11d0-8cc2-00c04fc295ee" );

	[StructLayout( LayoutKind.Sequential )]
	private struct WintrustFileInfo
	{
		public uint cbStruct;
		public IntPtr pcwszFilePath;
		public IntPtr hFile;
		public IntPtr pgKnownSubject;
	}

	[StructLayout( LayoutKind.Sequential )]
	private struct WintrustData
	{
		public uint cbStruct;
		public IntPtr pPolicyCallbackData;
		public IntPtr pSIPClientData;
		public uint dwUIChoice;
		public uint fdwRevocationChecks;
		public uint dwUnionChoice;
		public IntPtr pFile;
		public uint dwStateAction;
		public IntPtr hWVTStateData;
		public IntPtr pwszURLReference;
		public uint dwProvFlags;
		public uint dwUIContext;
		public IntPtr pSignatureSettings;
	}

	[DllImport( "wintrust.dll", ExactSpelling = true, SetLastError = false )]
	private static extern int WinVerifyTrust(
		IntPtr hwnd,
		ref Guid pgActionId,
		ref WintrustData pWvtData );

	private static int VerifyAuthenticode( SafeFileHandle fileHandle, string filePath )
	{
		int status = InvokeWinVerifyTrust( fileHandle, filePath, WtdRevocationCheckChainExcludeRoot );
		if( status is CertERevocationFailure or CryptERevocationOffline )
			status = InvokeWinVerifyTrust( fileHandle, filePath, WtdRevocationCheckChainExcludeRoot | WtdCacheOnlyUrlRetrieval );
		return status;
	}

	private static int InvokeWinVerifyTrust( SafeFileHandle fileHandle, string filePath, uint provFlags )
	{
		bool addedRef = false;
		IntPtr pathPtr = IntPtr.Zero;
		IntPtr fileInfoPtr = IntPtr.Zero;
		Guid actionId = WintrustActionGenericVerifyV2;
		WintrustData data = default;

		try
		{
			fileHandle.DangerousAddRef( ref addedRef );
			pathPtr = Marshal.StringToCoTaskMemUni( filePath );
			WintrustFileInfo fileInfo = new()
			{
				cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(),
				pcwszFilePath = pathPtr,
				hFile = fileHandle.DangerousGetHandle(),
				pgKnownSubject = IntPtr.Zero,
			};
			fileInfoPtr = Marshal.AllocCoTaskMem( Marshal.SizeOf<WintrustFileInfo>() );
			Marshal.StructureToPtr( fileInfo, fileInfoPtr, fDeleteOld: false );

			data = new WintrustData
			{
				cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
				dwUIChoice = WtdUiNone,
				fdwRevocationChecks = WtdRevokeWholeChain,
				dwUnionChoice = WtdChoiceFile,
				pFile = fileInfoPtr,
				dwStateAction = WtdStateActionVerify,
				dwProvFlags = provFlags,
				dwUIContext = WtdUiContextExecute,
			};

			return WinVerifyTrust( IntPtr.Zero, ref actionId, ref data );
		}
		finally
		{
			if( fileInfoPtr != IntPtr.Zero && data.cbStruct != 0 )
			{
				data.dwStateAction = WtdStateActionClose;
				_ = WinVerifyTrust( IntPtr.Zero, ref actionId, ref data );
			}
			if( fileInfoPtr != IntPtr.Zero )
				Marshal.FreeCoTaskMem( fileInfoPtr );
			if( pathPtr != IntPtr.Zero )
				Marshal.FreeCoTaskMem( pathPtr );
			if( addedRef )
				fileHandle.DangerousRelease();
		}
	}
}
