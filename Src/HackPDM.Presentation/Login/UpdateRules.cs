using System.Runtime.InteropServices;
using System.Text.Json;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Presentation.Login;

/// <summary>Pure WinUI-free server update evaluation and compatibility validation rules.</summary>
public static class UpdateRules
{
	public static string DefaultReleaseNotesUrl => $"https://github.com/{ClientUpdate.Edition.GitHubRepo}/releases";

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
			if( info is not null && !string.IsNullOrWhiteSpace( notes ) )
				info = info with { ReleaseNotesUrl = notes.Trim() };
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
