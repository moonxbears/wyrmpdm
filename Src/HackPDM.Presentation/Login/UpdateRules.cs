using System.Runtime.InteropServices;
using System.Text.Json;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Presentation.Login;

/// <summary>How a verified update package should be handed off to the user on the active platform.</summary>
public enum UpdateDownloadAction
{
	LaunchWindowsInstaller,
	OpenArchiveFolderForManualInstall,
}

/// <summary>Pure WinUI-free server update evaluation, URL validation, and platform update handoff rules.</summary>
public static class UpdateRules
{
	public static string DefaultReleaseNotesUrl => $"https://github.com/{ClientUpdate.Edition.GitHubRepo}/releases";

	public static bool TryNormalizeHttpUrl( string? raw, out string? safeUrl )
	{
		safeUrl = null;
		if( string.IsNullOrWhiteSpace( raw ) )
			return false;
		string trimmed = raw.Trim();
		if( !Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? uri ) )
			return false;
		if( ( !string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase )
				&& !string.Equals( uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase ) )
			|| string.IsNullOrWhiteSpace( uri.Host ) )
		{
			return false;
		}
		safeUrl = uri.AbsoluteUri;
		return true;
	}

	public static bool IsArchivePackage( string? packagePathOrUrl )
	{
		if( string.IsNullOrWhiteSpace( packagePathOrUrl ) )
			return false;
		string cleaned = packagePathOrUrl.Trim();
		int cut = cleaned.IndexOfAny( [ '?', '#' ] );
		if( cut >= 0 )
			cleaned = cleaned[ ..cut ];
		return cleaned.EndsWith( ".tar.gz", StringComparison.OrdinalIgnoreCase )
			|| cleaned.EndsWith( ".tgz", StringComparison.OrdinalIgnoreCase );
	}

	public static UpdateDownloadAction GetDownloadAction( string? packagePathOrUrl = null, bool? isWindows = null )
	{
		bool windows = isWindows ?? OperatingSystem.IsWindows();
		return windows && !IsArchivePackage( packagePathOrUrl )
			? UpdateDownloadAction.LaunchWindowsInstaller
			: UpdateDownloadAction.OpenArchiveFolderForManualInstall;
	}

	public static string? ResolveDownloadFolderPath( string? packagePath )
	{
		if( string.IsNullOrWhiteSpace( packagePath ) )
			return null;
		string trimmed = packagePath.Trim();
		if( trimmed.StartsWith( '/' ) && !trimmed.Contains( '\\' ) )
		{
			int lastSlash = trimmed.LastIndexOf( '/' );
			return lastSlash <= 0 ? "/" : trimmed[ ..lastSlash ];
		}
		if( OperatingSystem.IsWindows() || !trimmed.Contains( '\\' ) )
		{
			string? dir = Path.GetDirectoryName( trimmed );
			return string.IsNullOrWhiteSpace( dir ) ? null : dir;
		}
		int lastBackslash = trimmed.LastIndexOf( '\\' );
		if( lastBackslash <= 0 )
			return null;
		if( lastBackslash == 2 && trimmed[ 1 ] == ':' )
			return trimmed[ ..3 ];
		return trimmed[ ..lastBackslash ];
	}

	public static string FormatInstallButtonText( string? version, string? packageUrl = null, bool? isWindows = null )
	{
		UpdateDownloadAction action = GetDownloadAction( packageUrl, isWindows );
		string? ver = string.IsNullOrWhiteSpace( version ) ? null : version.Trim();
		if( action == UpdateDownloadAction.LaunchWindowsInstaller )
			return ver is not null ? $"Download & Install {ver}" : "Download & Install";
		return ver is not null ? $"Download Update {ver}" : "Download Update";
	}

	public static string FormatOperationLockName( string? packageUrl = null, bool? isWindows = null )
		=> GetDownloadAction( packageUrl, isWindows ) == UpdateDownloadAction.LaunchWindowsInstaller
			? "Install Update"
			: "Download Update";

	public static string FormatDownloadingStatus( string version )
		=> $"Downloading and verifying HackPDM {version}…";

	public static string FormatRecommendedUpdatePrompt( UpdateInfo update, string currentVersion, bool? isWindows = null )
	{
		ArgumentNullException.ThrowIfNull( update );
		UpdateDownloadAction action = GetDownloadAction( update.DownloadUrl, isWindows );
		string header = $"A newer version of HackPDM ({update.Version}) is available (you are running {currentVersion}).";
		return action == UpdateDownloadAction.LaunchWindowsInstaller
			? $"{header}\n\nDownload and install the update now?"
			: $"{header}\n\nDownload and verify the update archive now? HackPDM will open the download folder so you can close the app and extract the .tar.gz archive manually.";
	}

	public static string FormatMandatoryUpdatePrompt( UpdateInfo update, string? denialReason, bool? isWindows = null )
	{
		ArgumentNullException.ThrowIfNull( update );
		string baseMsg = $"{denialReason}\nAccess is denied until you update HackPDM to a compatible version.";
		UpdateDownloadAction action = GetDownloadAction( update.DownloadUrl, isWindows );
		return action == UpdateDownloadAction.LaunchWindowsInstaller
			? $"{baseMsg}\n\nDownload and install the published version now?"
			: $"{baseMsg}\n\nDownload and verify the published update archive now? HackPDM will open the download folder so you can close the app and extract the .tar.gz archive manually.";
	}

	public static string FormatDownloadFailedMessage( string? error, string? packageUrl = null, bool? isWindows = null )
		=> GetDownloadAction( packageUrl, isWindows ) == UpdateDownloadAction.LaunchWindowsInstaller
			? $"The update was not installed: {error}"
			: $"The update archive could not be downloaded: {error}";

	public static string FormatManualExtractMessage( string packagePath, bool folderOpened )
	{
		string trimmed = packagePath.Trim();
		string fileName = ExtractPackageFileName( trimmed );
		string? folder = ResolveDownloadFolderPath( trimmed );
		if( folderOpened )
		{
			return $"The verified update archive ({fileName}) was saved to:\n{trimmed}\n\n"
				+ "The download folder has been opened. Close HackPDM, extract the .tar.gz archive, and replace your existing HackPDM installation files.";
		}
		string folderHint = folder is not null ? $" ({folder})" : string.Empty;
		return $"The verified update archive ({fileName}) was saved to:\n{trimmed}\n\n"
			+ $"Could not open the download folder automatically{folderHint}. Open that folder, close HackPDM, extract the .tar.gz archive, and replace your existing HackPDM installation files.";
	}

	public static string FormatLaunchFailedMessage( string packagePath, bool? isWindows = null )
		=> GetDownloadAction( packagePath, isWindows ) == UpdateDownloadAction.LaunchWindowsInstaller
			? $"The update was downloaded to {packagePath} but could not be opened; run it from there."
			: FormatManualExtractMessage( packagePath, folderOpened: false );

	public static string FormatPostUpdateStatus( bool succeeded, string? packageUrlOrPath = null, bool? isWindows = null )
	{
		UpdateDownloadAction action = GetDownloadAction( packageUrlOrPath, isWindows );
		if( succeeded )
		{
			return action == UpdateDownloadAction.LaunchWindowsInstaller
				? "Update package downloaded."
				: "Verified update archive downloaded. Close HackPDM and extract the .tar.gz archive to update.";
		}
		return action == UpdateDownloadAction.LaunchWindowsInstaller
			? "Update was not installed."
			: "Update archive was not downloaded.";
	}

	public static string FormatPlatformUpdateHint( bool? isWindows = null )
		=> ( isWindows ?? OperatingSystem.IsWindows() )
			? string.Empty
			: "On Linux and macOS, updates download a SHA-256 verified .tar.gz archive and open its folder for manual extraction.";

	private static string ExtractPackageFileName( string packagePath )
	{
		int sep = packagePath.LastIndexOfAny( [ '/', '\\' ] );
		return sep >= 0 && sep + 1 < packagePath.Length
			? packagePath[ ( sep + 1 ).. ]
			: packagePath;
	}

	public static string CurrentRuntimeIdentifier()
		=> OperatingSystem.IsWindows()
			? "win-x64"
			: OperatingSystem.IsMacOS()
				? ( RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64" )
				: "linux-x64";

	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		rejectionReason = null;
		string? sha = ClientUpdate.ParseSha256File( rawSha256 );
		if( string.IsNullOrWhiteSpace( downloadUrl ) || sha is null )
			return null;

		string? latest = latestVersion?.Trim();
		string? resolvedRequirement = requiredRequirement;
		if( !string.IsNullOrWhiteSpace( latest ) )
		{
			if( latest.Any( char.IsWhiteSpace ) || !Version.TryParse( latest, out Version? latestVer ) )
			{
				rejectionReason = $"Server client_latest_version '{latest}' is not a valid version.";
				return null;
			}
			VersionCheckResult compat = ClientUpdate.CheckVersion( latestVer, resolvedRequirement );
			if( !compat.IsAllowed )
			{
				rejectionReason = $"Server published version '{latest}' does not satisfy required client_version '{resolvedRequirement}': {compat.Reason}";
				return null;
			}
		}

		if( !isMandatory && !ClientUpdate.IsOutdated( current, latest ) )
			return null;

		string versionLabel = !string.IsNullOrWhiteSpace( latest ) ? latest : ( resolvedRequirement?.Trim() ?? "latest" );
		return new UpdateInfo( versionLabel, downloadUrl.Trim(), sha, DefaultReleaseNotesUrl, "Odoo Server", isMandatory );
	}

	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		string? clientReleasesJson,
		bool isMandatory,
		out string? rejectionReason,
		string? edition = null,
		string? runtimeIdentifier = null,
		bool? allowLegacyScalarFallback = null,
		bool? isWindows = null )
	{
		rejectionReason = null;
		string effectiveEdition = string.IsNullOrWhiteSpace( edition ) ? ClientUpdate.Edition.Edition : edition.Trim();
		string effectiveRid = string.IsNullOrWhiteSpace( runtimeIdentifier ) ? CurrentRuntimeIdentifier() : runtimeIdentifier.Trim();
		bool allowLegacy = allowLegacyScalarFallback ?? ClientUpdate.Edition.AllowLegacyScalarFallback;
		bool windows = isWindows ?? OperatingSystem.IsWindows();

		if( TryResolveFromManifest(
			current, requiredRequirement, clientReleasesJson, effectiveEdition, effectiveRid, isMandatory,
			out UpdateInfo? manifestInfo, out string? manifestRejection ) )
		{
			return manifestInfo;
		}
		if( manifestRejection is not null )
		{
			rejectionReason = manifestRejection;
			return null;
		}

		if( !allowLegacy || !windows )
			return null;

		return ResolveServerUpdateInfo(
			current, requiredRequirement, latestVersion, downloadUrl, rawSha256, isMandatory, out rejectionReason );
	}

	private static bool TryResolveFromManifest(
		Version current,
		string? requiredRequirement,
		string? clientReleasesJson,
		string edition,
		string rid,
		bool isMandatory,
		out UpdateInfo? info,
		out string? rejectionReason )
	{
		info = null;
		rejectionReason = null;
		if( string.IsNullOrWhiteSpace( clientReleasesJson ) )
			return false;

		try
		{
			using JsonDocument doc = JsonDocument.Parse( clientReleasesJson );
			JsonElement root = doc.RootElement;
			if( root.ValueKind != JsonValueKind.Object )
				return false;

			string? manifestRequired = JsonObjectCloner.OptionalString( root, "required_version" );
			string? effectiveRequired = string.IsNullOrWhiteSpace( requiredRequirement ) ? manifestRequired : requiredRequirement;

			if( !JsonObjectCloner.TryKind( root, "editions", JsonValueKind.Object, out JsonElement editions ) )
				return false;
			if( !TryGetPropertyIgnoreCase( editions, edition, out JsonElement editionEl ) || editionEl.ValueKind != JsonValueKind.Object )
				return false;

			string? editionLatest = JsonObjectCloner.OptionalString( editionEl, "latest_version" );
			if( !JsonObjectCloner.TryKind( editionEl, "packages", JsonValueKind.Object, out JsonElement packages ) )
				return false;
			if( !TryGetPropertyIgnoreCase( packages, rid, out JsonElement pkg ) || pkg.ValueKind != JsonValueKind.Object )
				return false;

			string? url = JsonObjectCloner.OptionalString( pkg, "url" );
			string? sha = JsonObjectCloner.OptionalString( pkg, "sha256" );
			string? notes = JsonObjectCloner.OptionalString( editionEl, "release_notes_url" )
				?? JsonObjectCloner.OptionalString( root, "release_notes_url" );

			bool hasValidPackage = !string.IsNullOrWhiteSpace( url ) && ClientUpdate.ParseSha256File( sha ) is not null;
			info = ResolveServerUpdateInfo(
				current, effectiveRequired, editionLatest, url, sha, isMandatory, out rejectionReason );
			if( info is not null && TryNormalizeHttpUrl( notes, out string? safeNotes ) )
				info = info with { ReleaseNotesUrl = safeNotes };
			if( rejectionReason is not null )
				return false;
			return info is not null || hasValidPackage;
		}
		catch( JsonException ex )
		{
			rejectionReason = $"Server client_releases_json is invalid JSON: {ex.Message}";
			return false;
		}
	}

	private static bool TryGetPropertyIgnoreCase( JsonElement obj, string name, out JsonElement value )
	{
		if( obj.TryGetProperty( name, out value ) )
			return true;
		foreach( JsonProperty prop in obj.EnumerateObject() )
		{
			if( string.Equals( prop.Name, name, StringComparison.OrdinalIgnoreCase ) )
			{
				value = prop.Value;
				return true;
			}
		}
		value = default;
		return false;
	}
}
