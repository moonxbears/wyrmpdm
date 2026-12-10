using System.Buffers;
using System.ComponentModel;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

public sealed record ClientEditionIdentity(
	string Edition,
	string GitHubRepo,
	string AssetPrefix,
	bool AllowLegacyScalarFallback );

public readonly record struct VersionCheckResult( bool IsAllowed, string? Reason );

[Bindable( true )]
public sealed record UpdateInfo(
	string Version, string DownloadUrl, string Sha256, string? ReleaseNotesUrl, string Source, bool IsMandatory );

/// <summary>Checks client version against Odoo's client_version rule and downloads SHA-256 verified installers.</summary>
public static class ClientUpdate
{
	private readonly record struct ParsedVersion( Version Core, string[] Prerelease ) : IComparable<ParsedVersion>
	{
		public int CompareTo( ParsedVersion other )
		{
			int coreCmp = Core.CompareTo( other.Core );
			if( coreCmp != 0 )
				return coreCmp;

			bool leftHasPre = Prerelease.Length > 0;
			bool rightHasPre = other.Prerelease.Length > 0;
			if( !leftHasPre && !rightHasPre )
				return 0;
			if( !leftHasPre )
				return 1;
			if( !rightHasPre )
				return -1;

			int minLen = Math.Min( Prerelease.Length, other.Prerelease.Length );
			for( int i = 0; i < minLen; i++ )
			{
				int idCmp = ComparePrereleaseIdentifier( Prerelease[ i ], other.Prerelease[ i ] );
				if( idCmp != 0 )
					return idCmp;
			}
			return Prerelease.Length.CompareTo( other.Prerelease.Length );
		}
	}

	private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes( 30 ) };
	private static readonly char[] ClauseSeparators = [ ',', ';' ];
	private static readonly SearchValues<char> WhitespaceChars = SearchValues.Create( " \t\r\n" );
	private static readonly (string Op, Func<ParsedVersion, ParsedVersion, bool> Match)[] VersionOperators =
	[
		( ">=", static ( c, b ) => c.CompareTo( b ) >= 0 ),
		( "<=", static ( c, b ) => c.CompareTo( b ) <= 0 ),
		( "==", static ( c, b ) => c.CompareTo( b ) == 0 ),
		( ">", static ( c, b ) => c.CompareTo( b ) > 0 ),
		( "<", static ( c, b ) => c.CompareTo( b ) < 0 ),
		( "=", static ( c, b ) => c.CompareTo( b ) == 0 ),
	];

	private static Assembly VersionSourceAssembly { get; } = ResolveVersionSourceAssembly();

	internal static Assembly ResolveVersionSourceAssembly()
	{
		Assembly? entry = Assembly.GetEntryAssembly();
		return GetMetadata( entry, "HackPdmEdition" ) is not null
			? entry!
			: typeof( ClientUpdate ).Assembly;
	}

	internal static ClientEditionIdentity ResolveEdition( Assembly? assembly )
		=> new(
			Edition: GetMetadata( assembly, "HackPdmEdition" ) is { Length: > 0 } ed ? ed : "lite",
			GitHubRepo: GetMetadata( assembly, "HackPdmGitHubRepo" ) is { Length: > 0 } repo ? repo : "moonxbears/wyrmpdm",
			AssetPrefix: GetMetadata( assembly, "HackPdmAssetPrefix" ) is { Length: > 0 } prefix ? prefix : "HackPDM-Lite-",
			AllowLegacyScalarFallback: bool.TryParse( GetMetadata( assembly, "HackPdmAllowLegacyScalarFallback" ), out bool legacy ) && legacy );

	private static string? GetMetadata( Assembly? assembly, string key )
		=> assembly?
			.GetCustomAttributes<AssemblyMetadataAttribute>()
			.FirstOrDefault( a => string.Equals( a.Key, key, StringComparison.Ordinal ) )?
			.Value;

	public static ClientEditionIdentity Edition { get; } = ResolveEdition( VersionSourceAssembly );

	public static Version Current { get; } = VersionSourceAssembly.GetName().Version ?? new Version( 0, 0 );

	public static string CurrentText { get; } =
		VersionSourceAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
		?? Current.ToString();

	public static bool TryCompareVersions( string? left, string? right, out int comparison )
	{
		if( TryParseVersion( left, out ParsedVersion parsedLeft ) && TryParseVersion( right, out ParsedVersion parsedRight ) )
		{
			comparison = parsedLeft.CompareTo( parsedRight );
			return true;
		}
		comparison = 0;
		return false;
	}

	public static bool IsOutdated( Version current, string? required )
		=> TryParseVersion( required, out ParsedVersion minimum )
			&& new ParsedVersion( Normalize( current ), [] ).CompareTo( minimum ) < 0;

	public static bool IsOutdated( string? current, string? required )
		=> TryCompareVersions( current, required, out int cmp ) && cmp < 0;

	public static bool IsVersionMismatch( Version current, string? requirement )
		=> !CheckVersion( current, requirement ).IsAllowed;

	public static VersionCheckResult CheckVersion( Version current, string? requirement )
		=> CheckVersionCore( new ParsedVersion( Normalize( current ), [] ), FormatVersion( current ), requirement );

	public static VersionCheckResult CheckVersion( string? current, string? requirement )
	{
		if( string.IsNullOrWhiteSpace( requirement ) )
			return new( true, null );
		if( !TryParseVersion( current, out ParsedVersion parsedCurrent ) )
			return new( false, $"Invalid client version '{current}'." );
		return CheckVersionCore( parsedCurrent, current!.Trim(), requirement );
	}

	public static Task<Result<string>> DownloadInstallerAsync(
		string? source, string? sha256, string? targetDirectory = null, CancellationToken token = default )
		=> DownloadInstallerCoreAsync( source, sha256, targetDirectory, Http, token );

	internal static Task<Result<string>> DownloadInstallerWithClientAsync(
		string? source, string? sha256, HttpClient httpClient, string? targetDirectory = null, CancellationToken token = default )
		=> DownloadInstallerCoreAsync( source, sha256, targetDirectory, httpClient, token );

	internal static bool TryParseAllowedInstallerSource(
		string source, out Uri? httpsUri, out string? uncPath, out string? error )
	{
		httpsUri = null;
		uncPath = null;
		error = null;

		string trimmed = source.Trim();
		if( trimmed.StartsWith( @"\\", StringComparison.Ordinal ) )
		{
			if( trimmed.Length <= 2 || trimmed[ 2 ] is '?' or '.' or '\\' or '/' )
			{
				error = $"installer source '{trimmed}' must use an https:// URL or a UNC \\\\server\\share path";
				return false;
			}
			string remainder = trimmed[ 2.. ];
			int firstSep = remainder.IndexOfAny( [ '\\', '/' ] );
			if( firstSep <= 0 || firstSep + 1 >= remainder.Length )
			{
				error = $"installer source '{trimmed}' is not a valid UNC \\\\server\\share path";
				return false;
			}
			string afterHost = remainder[ ( firstSep + 1 ).. ];
			int secondSep = afterHost.IndexOfAny( [ '\\', '/' ] );
			string share = secondSep >= 0 ? afterHost[ ..secondSep ] : afterHost;
			if( string.IsNullOrWhiteSpace( share ) || secondSep < 0 || secondSep + 1 >= afterHost.Length )
			{
				error = $"installer source '{trimmed}' is not a valid UNC \\\\server\\share\\file path";
				return false;
			}
			uncPath = trimmed;
			return true;
		}

		if( Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? uri ) )
		{
			if( string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase )
				&& !string.IsNullOrEmpty( uri.Host ) )
			{
				httpsUri = uri;
				return true;
			}
			if( string.Equals( uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase ) )
			{
				error = $"insecure http:// installer source '{trimmed}' is not allowed; use https:// or a UNC \\\\server\\share path";
				return false;
			}
		}

		error = $"installer source '{trimmed}' is not allowed; only https:// URLs and UNC \\\\server\\share paths are supported";
		return false;
	}

	private static async Task<Result<string>> DownloadInstallerCoreAsync(
		string? source, string? sha256, string? targetDirectory, HttpClient httpClient, CancellationToken token )
	{
		if( string.IsNullOrWhiteSpace( source ) )
			return Result<string>.Fail( "the server does not say where to download the client (hp.settings client_download_url)" );
		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !Checksums.IsHexDigest( expected.AsSpan(), 64 ) )
			return Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" );

		source = source.Trim();
		if( !TryParseAllowedInstallerSource( source, out Uri? httpsUri, out string? uncPath, out string? sourceError ) )
			return Result<string>.Fail( sourceError! );

		string fileName = httpsUri is not null
			? Path.GetFileName( httpsUri.AbsolutePath )
			: uncPath is { } unc
				? unc[ ( unc.LastIndexOfAny( [ '\\', '/' ] ) + 1 ).. ]
				: string.Empty;
		if( string.IsNullOrEmpty( fileName ) )
			fileName = OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup";

		bool createdTempDir = targetDirectory is null;
		targetDirectory ??= Path.Combine( Path.GetTempPath(), $"hackpdm-update-{Guid.NewGuid():N}" );
		string target = Path.Combine( targetDirectory, fileName );
		string partial = target + ".download";

		try
		{
			Directory.CreateDirectory( targetDirectory );
			string actual = await DownloadAndHashAsync( httpClient, httpsUri, uncPath, partial, token ).ConfigureAwait( false );
			if( actual != expected )
			{
				CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
				HackLogger.Error( "Updater",
					$"SHA-256 mismatch for installer from '{source}': expected={expected}, actual={actual}; file deleted." );
				return Result<string>.Fail( $"the downloaded installer does not match the server's SHA-256 (got {actual}); it was deleted" );
			}

			File.Move( partial, target, overwrite: true );
			HackLogger.Info( "Updater", $"Downloaded and verified installer '{fileName}' (sha256={actual})." );
			return Result<string>.Success( target );
		}
		catch( Exception e ) when(
			e is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException
			&& !token.IsCancellationRequested )
		{
			CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
			HackLogger.Error( "Updater", $"Installer download from '{source}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {source}: {e.Message}" );
		}
		catch
		{
			CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
			throw;
		}
	}

	public static string? ParseSha256File( string? content )
	{
		if( string.IsNullOrWhiteSpace( content ) )
			return null;
		ReadOnlySpan<char> span = content.AsSpan().TrimStart();
		int end = span.IndexOfAny( WhitespaceChars );
		ReadOnlySpan<char> token = end >= 0 ? span[ ..end ] : span;
		return Checksums.IsHexDigest( token, 64 ) ? token.ToString().ToLowerInvariant() : null;
	}

	public static string GetPlatformAssetSuffix()
		=> OperatingSystem.IsWindows()
			? "-win-x64-setup.exe"
			: OperatingSystem.IsMacOS()
				? ( RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "-osx-arm64.tar.gz" : "-osx-x64.tar.gz" )
				: "-linux-x64.tar.gz";

	public static Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseAsync(
		string? ownerRepo, CancellationToken token )
		=> CheckGitHubLatestReleaseAsync( ownerRepo, assetPrefix: null, token );

	public static async Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseAsync(
		string? ownerRepo = null, string? assetPrefix = null, CancellationToken token = default )
	{
		string resolvedRepo = string.IsNullOrWhiteSpace( ownerRepo ) ? Edition.GitHubRepo : ownerRepo.Trim();
		string resolvedPrefix = string.IsNullOrEmpty( assetPrefix ) ? Edition.AssetPrefix : assetPrefix;
		try
		{
			string apiUrl = $"https://api.github.com/repos/{resolvedRepo}/releases/latest";
			using HttpResponseMessage resp = await SendGitHubGetAsync( apiUrl, acceptJson: true, token ).ConfigureAwait( false );
			if( !resp.IsSuccessStatusCode )
				return Result<UpdateInfo?>.Fail( $"GitHub release check returned HTTP {(int)resp.StatusCode}." );

			await using Stream stream = await resp.Content.ReadAsStreamAsync( token ).ConfigureAwait( false );
			using JsonDocument doc = await JsonDocument.ParseAsync( stream, cancellationToken: token ).ConfigureAwait( false );
			JsonElement root = doc.RootElement;

			string tag = JsonObjectCloner.OptionalString( root, "tag_name" ) ?? "";
			string versionText = tag.Trim().TrimStart( 'v', 'V' );
			bool isOutdated = TryParseVersion( CurrentText, out _ )
				? IsOutdated( CurrentText, versionText )
				: IsOutdated( Current, versionText );
			if( !isOutdated )
				return Result<UpdateInfo?>.Success( null );

			string suffix = GetPlatformAssetSuffix();
			(string? downloadUrl, string? shaUrl) = FindReleaseAssets( root, resolvedPrefix, versionText, suffix );
			if( string.IsNullOrWhiteSpace( downloadUrl ) || string.IsNullOrWhiteSpace( shaUrl ) )
				return Result<UpdateInfo?>.Fail( $"Release {tag} does not include a verified package for this platform ({suffix})." );

			using HttpResponseMessage shaResp = await SendGitHubGetAsync( shaUrl, acceptJson: false, token )
				.ConfigureAwait( false );
			shaResp.EnsureSuccessStatusCode();
			string? sha256 = ParseSha256File( await shaResp.Content.ReadAsStringAsync( token ).ConfigureAwait( false ) );
			if( sha256 is null )
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum file could not be parsed." );

			string? htmlUrl = JsonObjectCloner.OptionalString( root, "html_url" );
			return Result<UpdateInfo?>.Success(
				new UpdateInfo( versionText, downloadUrl, sha256, htmlUrl, "GitHub Releases", IsMandatory: false ) );
		}
		catch( Exception e ) when(
			e is HttpRequestException or IOException or TaskCanceledException or JsonException && !token.IsCancellationRequested )
		{
			return Result<UpdateInfo?>.Fail( $"Could not check GitHub Releases: {e.Message}" );
		}
	}

	private static VersionCheckResult CheckVersionCore(
		ParsedVersion normalizedCurrent, string displayCurrent, string? requirement )
	{
		if( string.IsNullOrWhiteSpace( requirement ) )
			return new( true, null );

		string spec = requirement.Trim();
		int dashIdx = spec.IndexOf( " - ", StringComparison.Ordinal );
		if( dashIdx >= 0 )
		{
			if( !TryParseVersion( spec[ ..dashIdx ].Trim(), out ParsedVersion minVer )
				|| !TryParseVersion( spec[ ( dashIdx + 3 ).. ].Trim(), out ParsedVersion maxVer ) )
				return new( false, $"Invalid server client_version range '{spec}'." );
			if( minVer.CompareTo( maxVer ) > 0 )
				return new( false, $"Invalid server client_version range '{spec}' (minimum exceeds maximum)." );
			return normalizedCurrent.CompareTo( minVer ) >= 0 && normalizedCurrent.CompareTo( maxVer ) <= 0
				? new( true, null )
				: new( false, $"Client version {displayCurrent} is outside the allowed server version range '{spec}'." );
		}

		foreach( string clause in TokenizeClauses( spec ) )
		{
			(Func<ParsedVersion, ParsedVersion, bool> match, string verText) = ParseClauseOperator( clause );
			if( !TryParseVersion( verText, out ParsedVersion bound ) )
				return new( false, $"Invalid server client_version requirement '{spec}'." );
			if( !match( normalizedCurrent, bound ) )
				return new( false, $"Client version {displayCurrent} does not match the server's required version '{spec}'." );
		}
		return new( true, null );
	}

	private static bool TryParseVersion( string? raw, out ParsedVersion parsed )
	{
		parsed = default;
		if( string.IsNullOrWhiteSpace( raw ) )
			return false;

		string text = raw.Trim();
		if( text.AsSpan().IndexOfAny( WhitespaceChars ) >= 0 )
			return false;

		int plusIdx = text.IndexOf( '+' );
		if( plusIdx >= 0 )
		{
			if( plusIdx + 1 >= text.Length )
				return false;
			text = text[ ..plusIdx ];
		}

		string coreText = text;
		string[] prerelease = [];
		int dashIdx = text.IndexOf( '-' );
		if( dashIdx >= 0 )
		{
			coreText = text[ ..dashIdx ];
			string preText = text[ ( dashIdx + 1 ).. ];
			if( preText.Length == 0 )
				return false;
			prerelease = preText.Split( '.' );
			foreach( string part in prerelease )
			{
				if( part.Length == 0 )
					return false;
				foreach( char c in part )
				{
					if( !char.IsAsciiLetterOrDigit( c ) && c != '-' )
						return false;
				}
			}
		}

		if( !Version.TryParse( coreText, out Version? core ) )
			return false;

		parsed = new ParsedVersion( Normalize( core ), prerelease );
		return true;
	}

	private static int ComparePrereleaseIdentifier( string left, string right )
	{
		bool leftNum = IsAsciiDigits( left );
		bool rightNum = IsAsciiDigits( right );
		if( leftNum && rightNum )
		{
			ReadOnlySpan<char> a = left.AsSpan().TrimStart( '0' );
			ReadOnlySpan<char> b = right.AsSpan().TrimStart( '0' );
			int lenCmp = a.Length.CompareTo( b.Length );
			return lenCmp != 0 ? lenCmp : a.SequenceCompareTo( b );
		}
		if( leftNum != rightNum )
			return leftNum ? -1 : 1;
		return string.CompareOrdinal( left, right );
	}

	private static bool IsAsciiDigits( string value )
	{
		if( value.Length == 0 )
			return false;
		foreach( char c in value )
		{
			if( !char.IsAsciiDigit( c ) )
				return false;
		}
		return true;
	}

	private static List<string> TokenizeClauses( string spec )
	{
		const StringSplitOptions SplitOpts = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
		List<string> clauses = [];
		foreach( string token in spec.Split( ClauseSeparators, SplitOpts ) )
		{
			string[] parts = token.Split( ' ', SplitOpts );
			for( int i = 0; i < parts.Length; i++ )
			{
				bool isBareOp = i + 1 < parts.Length && Array.Exists( VersionOperators, o => o.Op == parts[ i ] );
				clauses.Add( isBareOp ? parts[ i ] + parts[ ++i ] : parts[ i ] );
			}
		}
		return clauses;
	}

	private static (Func<ParsedVersion, ParsedVersion, bool> Match, string VersionText) ParseClauseOperator( string clause )
	{
		foreach( (string op, Func<ParsedVersion, ParsedVersion, bool> match) in VersionOperators )
		{
			if( clause.StartsWith( op, StringComparison.Ordinal ) )
				return ( match, clause[ op.Length.. ].Trim() );
		}
		return ( VersionOperators[ 2 ].Match, clause );
	}

	private static Version Normalize( Version v )
		=> new( v.Major, Math.Max( 0, v.Minor ), Math.Max( 0, v.Build ), Math.Max( 0, v.Revision ) );

	private static string FormatVersion( Version v )
		=> v.Revision > 0
			? $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}.{v.Revision}"
			: $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}";

	private static async Task<string> DownloadAndHashAsync(
		HttpClient httpClient, Uri? webUri, string? uncSource, string partialPath, CancellationToken token )
	{
		using IncrementalHash hasher = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		await using FileStream output = new(
			partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true );
		using HttpResponseMessage? response = webUri is not null
			? await httpClient.GetAsync( webUri, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false )
			: null;
		response?.EnsureSuccessStatusCode();
		await using Stream input = response is not null
			? await response.Content.ReadAsStreamAsync( token ).ConfigureAwait( false )
			: new FileStream( uncSource!, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true );

		byte[] buffer = ArrayPool<byte>.Shared.Rent( 64 * 1024 );
		try
		{
			int read;
			while( ( read = await input.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 )
			{
				hasher.AppendData( buffer.AsSpan( 0, read ) );
				await output.WriteAsync( buffer.AsMemory( 0, read ), token ).ConfigureAwait( false );
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
		Span<byte> digest = stackalloc byte[ SHA256.HashSizeInBytes ];
		hasher.GetHashAndReset( digest );
		return Convert.ToHexStringLower( digest );
	}

	private static void CleanupFailedDownload( string partialPath, string? autoCreatedDirectory )
	{
		AtomicFileStore.TryDelete( partialPath );
		if( autoCreatedDirectory is null )
			return;
		try
		{
			if( Directory.Exists( autoCreatedDirectory ) && !Directory.EnumerateFileSystemEntries( autoCreatedDirectory ).Any() )
				Directory.Delete( autoCreatedDirectory, recursive: false );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
		}
	}

	private static async Task<HttpResponseMessage> SendGitHubGetAsync( string url, bool acceptJson, CancellationToken token )
	{
		using HttpRequestMessage req = new( HttpMethod.Get, url );
		req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) );
		if( acceptJson )
			req.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/vnd.github+json" ) );
		return await Http.SendAsync( req, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false );
	}

	public static (string? DownloadUrl, string? ShaUrl) FindReleaseAssets(
		JsonElement root, string assetPrefix, string versionText, string suffix )
	{
		string expectedAsset = $"{assetPrefix}{versionText}{suffix}";
		string expectedSha = $"{expectedAsset}.sha256";
		string? downloadUrl = null;
		string? shaUrl = null;
		if( !JsonObjectCloner.TryKind( root, "assets", JsonValueKind.Array, out JsonElement assetsEl ) )
			return ( null, null );
		foreach( JsonElement asset in assetsEl.EnumerateArray() )
		{
			string name = JsonObjectCloner.OptionalString( asset, "name" ) ?? "";
			string url = JsonObjectCloner.OptionalString( asset, "browser_download_url" ) ?? "";
			if( string.IsNullOrEmpty( url ) )
				continue;
			if( name.Equals( expectedAsset, StringComparison.OrdinalIgnoreCase ) )
				downloadUrl = url;
			else if( name.Equals( expectedSha, StringComparison.OrdinalIgnoreCase ) )
				shaUrl = url;
		}
		return ( downloadUrl, shaUrl );
	}
}
