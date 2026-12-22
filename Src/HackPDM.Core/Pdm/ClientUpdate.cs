using System.Buffers;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;

namespace HackPDM.Core.Pdm;

public readonly record struct VersionCheckResult( bool IsAllowed, string? Reason );

[Bindable( true )]
public sealed record UpdateInfo(
	string Version,
	string DownloadUrl,
	string Sha256,
	string? ReleaseNotesUrl,
	string Source,
	bool IsMandatory );

/// <summary>Checks client version against Odoo's client_version rule and downloads SHA-256 verified installers.</summary>
public static partial class ClientUpdate
{
	public const string AllowUncUpdatesEnvVar = "HACKPDM_ALLOW_UNC_UPDATES";
	public const int MaxMetadataBytes = 2 * 1024 * 1024;
	public const int MaxChecksumBytes = 4 * 1024;
	public const long MaxInstallerBytes = 512L * 1024 * 1024;
	internal const int MaxRedirects = 5;

	private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds( 30 );
	private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes( 30 );
	private static readonly HttpClient Http = new( CreateSocketsHandler() )
	{
		Timeout = Timeout.InfiniteTimeSpan,
	};

	public static IReadOnlySet<string> AllowedGitHubApiHosts { get; } =
		new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "api.github.com" };

	public static IReadOnlySet<string> AllowedGitHubWebHosts { get; } =
		new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "github.com" };

	public static IReadOnlySet<string> AllowedGitHubAssetHosts { get; } =
		new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "github.com", "objects.githubusercontent.com", ".githubusercontent.com" };

	private static readonly HashSet<string> ReservedWindowsNames = new( StringComparer.OrdinalIgnoreCase )
	{
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
	};

	private static readonly SearchValues<char> ForbiddenFileNameChars = BuildForbiddenFileNameChars();
	private static readonly char[] ClauseSeparators = [ ',', ';' ];
	private static readonly SearchValues<char> WhitespaceChars = SearchValues.Create( " \t\r\n" );

	[GeneratedRegex( @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant )]
	private static partial Regex OwnerRepoRegex();

	private static SocketsHttpHandler CreateSocketsHandler() => new()
	{
		AllowAutoRedirect = false,
		AutomaticDecompression = DecompressionMethods.None,
		ConnectTimeout = TimeSpan.FromSeconds( 15 ),
		PooledConnectionLifetime = TimeSpan.FromMinutes( 2 ),
	};

	private static SearchValues<char> BuildForbiddenFileNameChars()
	{
		HashSet<char> chars = [ .. Path.GetInvalidFileNameChars() ];
		foreach( char c in new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*', '%' } )
			chars.Add( c );
		return SearchValues.Create( [ .. chars ] );
	}

	public static Version Current { get; } = typeof( ClientUpdate ).Assembly.GetName().Version ?? new Version( 0, 0 );

	public static string CurrentText { get; } =
		typeof( ClientUpdate ).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
		?? Current.ToString();

	public static bool IsOutdated( Version current, string? required )
		=> Version.TryParse( required?.Trim(), out Version? minimum ) && Normalize( current ) < Normalize( minimum );

	public static VersionCheckResult CheckVersion( Version current, string? requirement )
	{
		if( string.IsNullOrWhiteSpace( requirement ) )
			return new( true, null );

		string spec = requirement.Trim();
		Version normalizedCurrent = Normalize( current );

		int dashIdx = spec.IndexOf( " - ", StringComparison.Ordinal );
		if( dashIdx >= 0 )
		{
			string left = spec[ ..dashIdx ].Trim();
			string right = spec[ ( dashIdx + 3 ).. ].Trim();
			if( !Version.TryParse( left, out Version? minVer ) || !Version.TryParse( right, out Version? maxVer ) )
				return new( false, $"Invalid server client_version range '{spec}'." );
			if( Normalize( minVer ) > Normalize( maxVer ) )
				return new( false, $"Invalid server client_version range '{spec}' (minimum exceeds maximum)." );
			bool inRange = normalizedCurrent >= Normalize( minVer ) && normalizedCurrent <= Normalize( maxVer );
			return inRange
				? new( true, null )
				: new( false, $"Client version {FormatVersion( current )} is outside the allowed server version range '{spec}'." );
		}

		string[] rawTokens = spec.Split( ClauseSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		List<string> clauses = [];
		foreach( string token in rawTokens )
		{
			string[] parts = token.Split( ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
			for( int i = 0; i < parts.Length; i++ )
			{
				if( parts[ i ] is ">=" or "<=" or "==" or ">" or "<" or "=" && i + 1 < parts.Length )
				{
					clauses.Add( parts[ i ] + parts[ i + 1 ] );
					i++;
				}
				else
				{
					clauses.Add( parts[ i ] );
				}
			}
		}

		foreach( string clause in clauses )
		{
			( string op, string verText ) = clause switch
			{
				_ when clause.StartsWith( ">=", StringComparison.Ordinal ) || clause.StartsWith( "<=", StringComparison.Ordinal ) || clause.StartsWith( "==", StringComparison.Ordinal )
					=> ( clause[ ..2 ], clause[ 2.. ].Trim() ),
				_ when clause.StartsWith( ">", StringComparison.Ordinal ) || clause.StartsWith( "<", StringComparison.Ordinal ) || clause.StartsWith( "=", StringComparison.Ordinal )
					=> ( clause[ ..1 ], clause[ 1.. ].Trim() ),
				_ => ( "==", clause ),
			};

			if( !Version.TryParse( verText, out Version? bound ) )
				return new( false, $"Invalid server client_version requirement '{spec}'." );

			Version normalizedBound = Normalize( bound );
			bool matches = op switch
			{
				">=" => normalizedCurrent >= normalizedBound,
				">" => normalizedCurrent > normalizedBound,
				"<=" => normalizedCurrent <= normalizedBound,
				"<" => normalizedCurrent < normalizedBound,
				"=" or "==" => normalizedCurrent == normalizedBound,
				_ => false,
			};
			if( !matches )
				return new( false, $"Client version {FormatVersion( current )} does not match the server's required version '{spec}'." );
		}
		return new( true, null );
	}

	public static bool IsVersionMismatch( Version current, string? requirement )
		=> !CheckVersion( current, requirement ).IsAllowed;

	private static Version Normalize( Version v )
		=> new( v.Major, Math.Max( 0, v.Minor ), Math.Max( 0, v.Build ), Math.Max( 0, v.Revision ) );

	private static string FormatVersion( Version v )
		=> v.Revision > 0
			? $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}.{v.Revision}"
			: $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}";

	public static bool IsUncUpdatesAllowed()
	{
		string? value = Environment.GetEnvironmentVariable( AllowUncUpdatesEnvVar );
		return value is not null
			&& ( value.Trim().Equals( "1", StringComparison.Ordinal )
				|| value.Trim().Equals( "true", StringComparison.OrdinalIgnoreCase ) );
	}

	public static string RedactUrlForLog( string? raw )
	{
		if( string.IsNullOrWhiteSpace( raw ) )
			return "(unset)";
		string trimmed = raw.Trim();
		if( Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? uri )
			&& ( uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps )
			&& !string.IsNullOrEmpty( uri.Host ) )
		{
			return uri.GetComponents( UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped );
		}
		int cut = trimmed.IndexOfAny( [ '?', '#' ] );
		string withoutQuery = cut >= 0 ? trimmed[ ..cut ] : trimmed;
		return LogRedactor.Redact( withoutQuery );
	}

	public static bool IsSafeHttpsUrl(
		string? raw,
		out Uri? uri,
		IReadOnlySet<string>? allowedHosts = null )
	{
		uri = null;
		if( string.IsNullOrWhiteSpace( raw ) || ContainsControlChars( raw ) )
			return false;

		string trimmed = raw.Trim();
		if( HasBackslashInAuthority( trimmed ) || OdooEndpoint.HasAtInAuthority( trimmed ) )
			return false;
		if( !Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? parsed ) )
			return false;
		if( parsed.Scheme != Uri.UriSchemeHttps )
			return false;
		if( !string.IsNullOrEmpty( parsed.UserInfo ) )
			return false;
		if( string.IsNullOrEmpty( parsed.Host )
			|| Uri.CheckHostName( parsed.Host ) == UriHostNameType.Unknown
			|| parsed.Port <= 0 )
			return false;
		if( ContainsControlChars( parsed.AbsoluteUri ) )
			return false;
		if( allowedHosts is not null && !HostMatchesAllowlist( parsed.Host, allowedHosts ) )
			return false;

		uri = parsed;
		return true;
	}

	public static bool IsAllowedUncPath( string? raw )
	{
		if( string.IsNullOrWhiteSpace( raw ) || ContainsControlChars( raw ) )
			return false;

		string trimmed = raw.Trim();
		if( trimmed.Length < 5
			|| trimmed[ 0 ] != '\\'
			|| trimmed[ 1 ] != '\\'
			|| trimmed[ 2 ] is '\\' or '?' or '.' )
			return false;
		if( trimmed.Contains( '/' ) )
			return false;

		string[] segments = trimmed[ 2.. ].Split( '\\' );
		if( segments.Length < 3 )
			return false;

		string server = segments[ 0 ];
		if( string.IsNullOrWhiteSpace( server )
			|| server is "." or ".."
			|| server.Contains( ' ' )
			|| server.IndexOfAny( [ ':', '*', '?', '"', '<', '>', '|', '%', '@' ] ) >= 0
			|| ContainsControlChars( server ) )
			return false;

		string share = segments[ 1 ];
		if( !IsSafePathSegment( share ) )
			return false;
		if( share.Length == 2 && char.IsAsciiLetter( share[ 0 ] ) && share[ 1 ] == '$' )
			return false;

		for( int i = 2; i < segments.Length; i++ )
		{
			if( !IsSafePathSegment( segments[ i ] ) )
				return false;
		}

		string fileName = segments[ ^1 ];
		return IsSafeInstallerFileName( fileName, isWindows: true ) || IsSafeInstallerFileName( fileName, isWindows: false );
	}

	public static bool IsSafeInstallerFileName( string? name, bool isWindows )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( name ) )
			return false;
		if( name.EndsWith( '.' ) || name.EndsWith( ' ' ) )
			return false;
		if( ContainsControlChars( name ) || name.AsSpan().IndexOfAny( ForbiddenFileNameChars ) >= 0 )
			return false;

		int firstDot = name.IndexOf( '.' );
		ReadOnlySpan<char> baseName = ( firstDot >= 0 ? name.AsSpan( 0, firstDot ) : name.AsSpan() ).TrimEnd( ' ' );
		if( baseName.Length == 0 || ReservedWindowsNames.Contains( baseName.ToString() ) )
			return false;

		if( isWindows )
			return ( name.EndsWith( ".exe", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".msi", StringComparison.OrdinalIgnoreCase ) )
				&& name.Length > 4;

		return name.EndsWith( ".tar.gz", StringComparison.OrdinalIgnoreCase ) && name.Length > 7;
	}

	public static string? ValidateDownloadSource( string? source, bool allowUnc = false )
	{
		if( string.IsNullOrWhiteSpace( source ) )
			return "the server does not say where to download the client (hp.settings client_download_url)";
		if( ContainsControlChars( source ) )
			return "the download URL contains invalid control characters";

		string trimmed = source.Trim();
		if( IsSafeHttpsUrl( trimmed, out Uri? httpsUri ) )
		{
			string fileName = ExtractFileNameFromUrlPath( httpsUri!.AbsolutePath );
			if( !string.IsNullOrEmpty( fileName )
				&& !IsSafeInstallerFileName( fileName, isWindows: true )
				&& !IsSafeInstallerFileName( fileName, isWindows: false ) )
			{
				return $"the download URL points to an unsupported or unsafe installer filename '{fileName}'";
			}
			return null;
		}

		if( trimmed.StartsWith( @"\\", StringComparison.Ordinal ) )
		{
			if( !allowUnc )
				return $"refusing UNC share update path (HTTPS is required unless local opt-in {AllowUncUpdatesEnvVar}=1 is enabled)";
			return IsAllowedUncPath( trimmed )
				? null
				: "the UNC update path is invalid or unsafe";
		}

		if( Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? otherUri ) )
		{
			if( otherUri.Scheme == Uri.UriSchemeHttp )
				return "refusing insecure http:// download URL (HTTPS is required)";
			if( otherUri.Scheme == Uri.UriSchemeHttps )
				return "the HTTPS download URL is invalid or must not include credentials";
			if( otherUri.IsFile )
				return "refusing file:// download URL (HTTPS is required)";
			return $"refusing unsupported download URL scheme '{otherUri.Scheme}' (HTTPS is required)";
		}

		return "refusing local or invalid download source (HTTPS is required)";
	}

	public static Task<Result<string>> DownloadInstallerAsync(
		string? source,
		string? sha256,
		string? targetDirectory = null,
		CancellationToken token = default,
		bool allowUncUpdates = false )
	{
		bool effectiveAllowUnc = allowUncUpdates || IsUncUpdatesAllowed();
		string? sourceError = ValidateDownloadSource( source, effectiveAllowUnc );
		if( sourceError is not null )
			return Task.FromResult( Result<string>.Fail( sourceError ) );

		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !IsValidSha256Hex( expected.AsSpan() ) )
			return Task.FromResult( Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" ) );

		string trimmed = source!.Trim();
		if( IsSafeHttpsUrl( trimmed, out Uri? uri ) )
		{
			string fileName = ResolveTargetFileName( uri!.AbsolutePath );
			if( fileName.Length == 0 )
				return Task.FromResult( Result<string>.Fail( "the download URL points to an unsupported or unsafe installer filename for this platform" ) );
			return DownloadInstallerCoreAsync( uri, expected, Http, fileName, targetDirectory, MaxInstallerBytes, token );
		}

		return DownloadFromUncAsync( trimmed, expected, targetDirectory, MaxInstallerBytes, token );
	}

	internal static Task<Result<string>> DownloadInstallerWithHandlerAsync(
		string? source,
		string? sha256,
		HttpMessageHandler handler,
		string? targetDirectory = null,
		long maxBytes = MaxInstallerBytes,
		CancellationToken token = default )
	{
		string? sourceError = ValidateDownloadSource( source, allowUnc: false );
		if( sourceError is not null )
			return Task.FromResult( Result<string>.Fail( sourceError ) );

		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !IsValidSha256Hex( expected.AsSpan() ) )
			return Task.FromResult( Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" ) );

		string trimmed = source!.Trim();
		if( !IsSafeHttpsUrl( trimmed, out Uri? uri ) )
			return Task.FromResult( Result<string>.Fail( "refusing non-HTTPS download URL" ) );

		string fileName = ResolveTargetFileName( uri!.AbsolutePath );
		if( fileName.Length == 0 )
			return Task.FromResult( Result<string>.Fail( "the download URL points to an unsupported or unsafe installer filename for this platform" ) );

		return DownloadInstallerWithTemporaryClientAsync( uri, expected, handler, fileName, targetDirectory, maxBytes, token );
	}

	private static async Task<Result<string>> DownloadInstallerWithTemporaryClientAsync(
		Uri uri,
		string expectedSha256,
		HttpMessageHandler handler,
		string fileName,
		string? targetDirectory,
		long maxBytes,
		CancellationToken token )
	{
		using HttpClient client = new( handler, disposeHandler: false ) { Timeout = Timeout.InfiniteTimeSpan };
		return await DownloadInstallerCoreAsync( uri, expectedSha256, client, fileName, targetDirectory, maxBytes, token ).ConfigureAwait( false );
	}

	private static async Task<Result<string>> DownloadInstallerCoreAsync(
		Uri initialUri,
		string expectedSha256,
		HttpClient client,
		string fileName,
		string? targetDirectory,
		long maxBytes,
		CancellationToken token )
	{
		string safeLogUrl = RedactUrlForLog( initialUri.AbsoluteUri );
		using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource( token );
		timeoutCts.CancelAfter( DownloadTimeout );

		try
		{
			using HttpResponseMessage response = await SendWithSafeRedirectsAsync(
				client,
				initialUri,
				validateUri: static u => IsSafeHttpsUrl( u.AbsoluteUri, out _ ),
				blockPrivatePivot: true,
				token: timeoutCts.Token ).ConfigureAwait( false );

			if( !response.IsSuccessStatusCode )
				return Result<string>.Fail( $"could not download the installer from {safeLogUrl}: HTTP {(int)response.StatusCode}" );

			if( response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes )
				return Result<string>.Fail( $"could not download the installer from {safeLogUrl}: installer exceeds maximum allowed size of {maxBytes} bytes" );

			Stream input = await response.Content.ReadAsStreamAsync( timeoutCts.Token ).ConfigureAwait( false );
			await using( input.ConfigureAwait( false ) )
				return await CopyVerifyAndCommitAsync( input, fileName, expectedSha256, targetDirectory, maxBytes, safeLogUrl, timeoutCts.Token ).ConfigureAwait( false );
		}
		catch( Exception e ) when( e is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException && !token.IsCancellationRequested )
		{
			HackLogger.Error( "Updater", $"Installer download from '{safeLogUrl}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {safeLogUrl}: {e.Message}" );
		}
	}

	private static async Task<Result<string>> DownloadFromUncAsync(
		string uncPath,
		string expectedSha256,
		string? targetDirectory,
		long maxBytes,
		CancellationToken token )
	{
		string safeLogSource = RedactUrlForLog( uncPath );
		string fileName = uncPath[ ( uncPath.LastIndexOf( '\\' ) + 1 ).. ];
		if( !IsSafeInstallerFileName( fileName, OperatingSystem.IsWindows() ) )
			return Result<string>.Fail( $"the UNC update path points to an unsupported or unsafe installer filename '{fileName}' for this platform" );

		try
		{
			FileStream input = new( uncPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true );
			await using( input.ConfigureAwait( false ) )
			{
				if( input.Length > maxBytes )
					return Result<string>.Fail( $"could not download the installer from {safeLogSource}: installer exceeds maximum allowed size of {maxBytes} bytes" );

				return await CopyVerifyAndCommitAsync( input, fileName, expectedSha256, targetDirectory, maxBytes, safeLogSource, token ).ConfigureAwait( false );
			}
		}
		catch( Exception e ) when( e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException && !token.IsCancellationRequested )
		{
			HackLogger.Error( "Updater", $"Installer download from '{safeLogSource}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {safeLogSource}: {e.Message}" );
		}
	}

	internal static async Task<Result<string>> CopyVerifyAndCommitAsync(
		Stream input,
		string fileName,
		string expectedSha256,
		string? targetDirectory,
		long maxBytes,
		string sourceLabel,
		CancellationToken token )
	{
		string expected = ( expectedSha256 ?? "" ).Trim().ToLowerInvariant();
		if( !IsValidSha256Hex( expected.AsSpan() ) )
			return Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" );
		if( !IsSafeInstallerFileName( fileName, isWindows: true ) && !IsSafeInstallerFileName( fileName, isWindows: false ) )
			return Result<string>.Fail( $"unsupported or unsafe installer filename '{fileName}'" );

		string safeLogSource = RedactUrlForLog( sourceLabel );
		bool createdTempDir = targetDirectory is null;
		bool tempDirCreatedOnDisk = false;
		bool partialCreated = false;
		targetDirectory ??= Path.Combine( Path.GetTempPath(), $"hackpdm-update-{Guid.NewGuid():N}" );
		string target = Path.Combine( targetDirectory, fileName );
		string partial = target + ".download";

		try
		{
			if( createdTempDir )
			{
				if( !OperatingSystem.IsWindows() )
					Directory.CreateDirectory( targetDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
				else
					Directory.CreateDirectory( targetDirectory );
				tempDirCreatedOnDisk = true;
			}
			else
			{
				Directory.CreateDirectory( targetDirectory );
			}

			byte[] expectedBytes = Convert.FromHexString( expected );
			byte[] actualDigest = new byte[ SHA256.HashSizeInBytes ];
			using( IncrementalHash hasher = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 ) )
			{
				FileStream output = new( partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true );
				partialCreated = true;
				await using( output.ConfigureAwait( false ) )
				{
					await CopyAndHashAsync( input, output, hasher, maxBytes, token ).ConfigureAwait( false );
					hasher.GetHashAndReset( actualDigest );
				}
			}

			string actual = Convert.ToHexStringLower( actualDigest );
			if( !CryptographicOperations.FixedTimeEquals( actualDigest, expectedBytes ) )
			{
				CleanupFailedDownload( partialCreated ? partial : null, tempDirCreatedOnDisk ? targetDirectory : null );
				HackLogger.Error( "Updater", $"SHA-256 mismatch for installer from '{safeLogSource}': expected={expected}, actual={actual}; file deleted." );
				return Result<string>.Fail( $"the downloaded installer does not match the server's SHA-256 (got {actual}); it was deleted" );
			}

			if( File.Exists( target ) && ( File.GetAttributes( target ) & FileAttributes.ReparsePoint ) != 0 )
				throw new IOException( "Refusing to overwrite symlink or reparse point target." );

			File.Move( partial, target, overwrite: true );
			HackLogger.Info( "Updater", $"Downloaded and verified installer '{fileName}' (sha256={actual})." );
			return Result<string>.Success( target );
		}
		catch( Exception e ) when( e is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException && !token.IsCancellationRequested )
		{
			CleanupFailedDownload( partialCreated ? partial : null, tempDirCreatedOnDisk ? targetDirectory : null );
			HackLogger.Error( "Updater", $"Installer download from '{safeLogSource}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {safeLogSource}: {e.Message}" );
		}
		catch
		{
			CleanupFailedDownload( partialCreated ? partial : null, tempDirCreatedOnDisk ? targetDirectory : null );
			throw;
		}
	}

	private static void CleanupFailedDownload( string? partialPath, string? autoCreatedDirectory )
	{
		if( partialPath is not null )
			FileOps.TryDelete( partialPath );
		if( autoCreatedDirectory is not null )
		{
			try
			{
				if( Directory.Exists( autoCreatedDirectory ) && !Directory.EnumerateFileSystemEntries( autoCreatedDirectory ).Any() )
					Directory.Delete( autoCreatedDirectory, recursive: false );
			}
			catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
			{
			}
		}
	}

	private static async Task CopyAndHashAsync( Stream input, Stream output, IncrementalHash hasher, long maxBytes, CancellationToken token )
	{
		byte[] buffer = ArrayPool<byte>.Shared.Rent( 64 * 1024 );
		long total = 0;
		try
		{
			int read;
			while( ( read = await input.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 )
			{
				if( read > maxBytes - total )
					throw new InvalidDataException( $"Installer exceeds maximum allowed size of {maxBytes} bytes." );
				total += read;
				hasher.AppendData( buffer.AsSpan( 0, read ) );
				await output.WriteAsync( buffer.AsMemory( 0, read ), token ).ConfigureAwait( false );
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	private static async Task<byte[]> ReadBoundedBytesAsync( HttpResponseMessage response, int maxBytes, CancellationToken token )
	{
		if( response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes )
			throw new InvalidDataException( $"Response exceeds maximum allowed size of {maxBytes} bytes." );

		Stream stream = await response.Content.ReadAsStreamAsync( token ).ConfigureAwait( false );
		await using( stream.ConfigureAwait( false ) )
		{
			byte[] buffer = ArrayPool<byte>.Shared.Rent( Math.Min( 16 * 1024, Math.Max( 1, maxBytes ) ) );
			using MemoryStream ms = new();
			long total = 0;
			try
			{
				int read;
				while( ( read = await stream.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 )
				{
					if( read > maxBytes - total )
						throw new InvalidDataException( $"Response exceeds maximum allowed size of {maxBytes} bytes." );
					total += read;
					ms.Write( buffer, 0, read );
				}
				return ms.ToArray();
			}
			finally
			{
				ArrayPool<byte>.Shared.Return( buffer );
			}
		}
	}

	private static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
		HttpClient client,
		Uri initialUri,
		Func<Uri, bool> validateUri,
		bool blockPrivatePivot,
		CancellationToken token,
		Action<HttpRequestMessage>? configureRequest = null,
		int maxRedirects = MaxRedirects )
	{
		if( !validateUri( initialUri ) )
			throw new HttpRequestException( $"Refused request to disallowed URL '{RedactUrlForLog( initialUri.AbsoluteUri )}'." );

		bool initialIsLoopback = IsLoopbackHost( initialUri );
		bool initialIsPrivateOrLoopback = IsLoopbackOrPrivateHost( initialUri );
		Uri current = initialUri;

		for( int hop = 0; ; hop++ )
		{
			using HttpRequestMessage req = new( HttpMethod.Get, current );
			configureRequest?.Invoke( req );

			HttpResponseMessage resp = await client.SendAsync( req, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false );
			if( !IsRedirectStatus( resp.StatusCode ) )
				return resp;

			using( resp )
			{
				if( hop >= maxRedirects )
					throw new HttpRequestException( $"Too many redirects (exceeded {maxRedirects}) for '{RedactUrlForLog( initialUri.AbsoluteUri )}'." );

				string? location = resp.Headers.Location?.OriginalString;
				if( string.IsNullOrWhiteSpace( location ) || ContainsControlChars( location ) )
					throw new HttpRequestException( "Redirect response is missing a valid Location header." );
				if( OdooEndpoint.HasAtInAuthority( location ) || HasBackslashInAuthority( location ) )
					throw new HttpRequestException( "Refused redirect with invalid authority or credentials." );
				if( !Uri.TryCreate( current, location, out Uri? next ) )
					throw new HttpRequestException( "Redirect response contains an invalid Location URI." );
				if( !IsSafeHttpsUrl( next.AbsoluteUri, out Uri? validatedNext ) || !validateUri( validatedNext! ) )
					throw new HttpRequestException( $"Refused redirect to disallowed URL '{RedactUrlForLog( next.AbsoluteUri )}'." );

				if( blockPrivatePivot )
				{
					if( !initialIsLoopback && IsLoopbackHost( validatedNext! ) )
						throw new HttpRequestException( $"Refused redirect to loopback host '{validatedNext!.Host}'." );
					if( !initialIsPrivateOrLoopback && IsLoopbackOrPrivateHost( validatedNext! ) )
						throw new HttpRequestException( $"Refused redirect to private or link-local address '{validatedNext!.Host}'." );
				}

				current = validatedNext!;
			}
		}
	}

	private static bool IsRedirectStatus( HttpStatusCode status )
		=> status is HttpStatusCode.MovedPermanently
			or HttpStatusCode.Found
			or HttpStatusCode.SeeOther
			or HttpStatusCode.TemporaryRedirect
			or HttpStatusCode.PermanentRedirect;

	private static bool IsLoopbackHost( Uri uri )
		=> uri.IsLoopback
			|| uri.DnsSafeHost.EndsWith( ".localhost", StringComparison.OrdinalIgnoreCase )
			|| ( IPAddress.TryParse( uri.DnsSafeHost, out IPAddress? ip )
				&& IPAddress.IsLoopback( ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip ) );

	private static bool IsLoopbackOrPrivateHost( Uri uri )
	{
		if( IsLoopbackHost( uri ) )
			return true;
		if( !IPAddress.TryParse( uri.DnsSafeHost, out IPAddress? ip ) )
			return false;
		if( ip.IsIPv4MappedToIPv6 )
			ip = ip.MapToIPv4();

		byte[] bytes = ip.GetAddressBytes();
		if( ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork )
		{
			return bytes[ 0 ] switch
			{
				0 => true,                                            // 0.0.0.0/8
				10 => true,                                           // 10.0.0.0/8
				127 => true,                                          // 127.0.0.0/8
				169 when bytes[ 1 ] == 254 => true,                   // 169.254.0.0/16
				172 when bytes[ 1 ] >= 16 && bytes[ 1 ] <= 31 => true,// 172.16.0.0/12
				192 when bytes[ 1 ] == 168 => true,                   // 192.168.0.0/16
				100 when bytes[ 1 ] >= 64 && bytes[ 1 ] <= 127 => true,// 100.64.0.0/10
				_ => false,
			};
		}

		if( ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 )
		{
			return IPAddress.IsLoopback( ip )
				|| ip.Equals( IPAddress.IPv6Any )
				|| ip.IsIPv6LinkLocal
				|| ip.IsIPv6SiteLocal
				|| ( bytes[ 0 ] & 0xFE ) == 0xFC;                     // fc00::/7 ULA
		}

		return false;
	}

	private static bool HostMatchesAllowlist( string host, IReadOnlySet<string> allowedHosts )
	{
		if( allowedHosts.Contains( host ) )
			return true;
		foreach( string entry in allowedHosts )
		{
			if( entry.Length > 1
				&& entry[ 0 ] == '.'
				&& host.Length > entry.Length
				&& host.EndsWith( entry, StringComparison.OrdinalIgnoreCase ) )
			{
				return true;
			}
		}
		return false;
	}

	private static bool HasBackslashInAuthority( string url )
	{
		int schemeSep = url.IndexOf( "://", StringComparison.Ordinal );
		if( schemeSep < 0 )
			return false;
		string afterScheme = url[ ( schemeSep + 3 ).. ];
		int authorityEnd = afterScheme.IndexOfAny( [ '/', '?', '#' ] );
		ReadOnlySpan<char> authority = authorityEnd >= 0 ? afterScheme.AsSpan( 0, authorityEnd ) : afterScheme.AsSpan();
		return authority.Contains( '\\' );
	}

	private static bool ContainsControlChars( string value )
	{
		for( int i = 0; i < value.Length; i++ )
		{
			if( char.IsControl( value[ i ] ) )
				return true;
		}
		return false;
	}

	private static bool ContainsWhitespace( string value )
	{
		for( int i = 0; i < value.Length; i++ )
		{
			if( char.IsWhiteSpace( value[ i ] ) )
				return true;
		}
		return false;
	}

	private static bool IsSafePathSegment( string segment )
	{
		if( string.IsNullOrEmpty( segment )
			|| segment is "." or ".."
			|| segment.EndsWith( '.' )
			|| segment.EndsWith( ' ' )
			|| ContainsControlChars( segment )
			|| segment.AsSpan().IndexOfAny( ForbiddenFileNameChars ) >= 0 )
			return false;

		int firstDot = segment.IndexOf( '.' );
		ReadOnlySpan<char> baseName = ( firstDot >= 0 ? segment.AsSpan( 0, firstDot ) : segment.AsSpan() ).TrimEnd( ' ' );
		return baseName.Length > 0 && !ReservedWindowsNames.Contains( baseName.ToString() );
	}

	private static string ExtractFileNameFromUrlPath( string absolutePath )
	{
		int slash = absolutePath.LastIndexOf( '/' );
		return slash >= 0 ? absolutePath[ ( slash + 1 ).. ] : absolutePath;
	}

	private static string ResolveTargetFileName( string absolutePath )
	{
		string fileName = ExtractFileNameFromUrlPath( absolutePath );
		if( string.IsNullOrEmpty( fileName ) )
			return OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup.tar.gz";
		return IsSafeInstallerFileName( fileName, OperatingSystem.IsWindows() ) ? fileName : "";
	}

	private static bool IsValidOwnerRepo( string? ownerRepo )
	{
		if( string.IsNullOrWhiteSpace( ownerRepo ) || !OwnerRepoRegex().IsMatch( ownerRepo ) )
			return false;
		int slash = ownerRepo.IndexOf( '/' );
		string owner = ownerRepo[ ..slash ];
		string repo = ownerRepo[ ( slash + 1 ).. ];
		return owner is not ( "." or ".." )
			&& repo is not ( "." or ".." )
			&& !owner.Contains( "..", StringComparison.Ordinal )
			&& !repo.Contains( "..", StringComparison.Ordinal );
	}

	private static bool IsValidSha256Hex( ReadOnlySpan<char> hex )
	{
		if( hex.Length != 64 )
			return false;
		for( int i = 0; i < hex.Length; i++ )
		{
			if( !Uri.IsHexDigit( hex[ i ] ) )
				return false;
		}
		return true;
	}

	public static string? ParseSha256File( string? content )
	{
		if( string.IsNullOrWhiteSpace( content ) )
			return null;
		ReadOnlySpan<char> span = content.AsSpan().TrimStart();
		int end = span.IndexOfAny( WhitespaceChars );
		ReadOnlySpan<char> token = end >= 0 ? span[ ..end ] : span;
		return IsValidSha256Hex( token ) ? token.ToString().ToLowerInvariant() : null;
	}

	public static string GetPlatformAssetSuffix()
	{
		if( OperatingSystem.IsWindows() )
			return "-win-x64-setup.exe";
		if( OperatingSystem.IsMacOS() )
			return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "-osx-arm64.tar.gz" : "-osx-x64.tar.gz";
		return "-linux-x64.tar.gz";
	}

	public static Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseAsync(
		string ownerRepo = "moonxbears/wyrmpdm",
		CancellationToken token = default )
		=> CheckGitHubLatestReleaseCoreAsync( ownerRepo, Http, MaxMetadataBytes, MaxChecksumBytes, token );

	internal static async Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseWithHandlerAsync(
		string ownerRepo,
		HttpMessageHandler handler,
		int maxMetadataBytes = MaxMetadataBytes,
		int maxChecksumBytes = MaxChecksumBytes,
		CancellationToken token = default )
	{
		using HttpClient client = new( handler, disposeHandler: false ) { Timeout = Timeout.InfiniteTimeSpan };
		return await CheckGitHubLatestReleaseCoreAsync( ownerRepo, client, maxMetadataBytes, maxChecksumBytes, token ).ConfigureAwait( false );
	}

	private static async Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseCoreAsync(
		string ownerRepo,
		HttpClient client,
		int maxMetadataBytes,
		int maxChecksumBytes,
		CancellationToken token )
	{
		if( !IsValidOwnerRepo( ownerRepo ) )
			return Result<UpdateInfo?>.Fail( $"Invalid GitHub repository identifier '{ownerRepo}'." );

		using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource( token );
		timeoutCts.CancelAfter( MetadataTimeout );

		try
		{
			Uri releaseUri = new( $"https://api.github.com/repos/{ownerRepo}/releases/latest" );
			using HttpResponseMessage resp = await SendWithSafeRedirectsAsync(
				client,
				releaseUri,
				validateUri: static u => IsSafeHttpsUrl( u.AbsoluteUri, out _, AllowedGitHubApiHosts ),
				blockPrivatePivot: true,
				token: timeoutCts.Token,
				configureRequest: static req =>
				{
					req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) );
					req.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/vnd.github+json" ) );
				} ).ConfigureAwait( false );

			if( !resp.IsSuccessStatusCode )
				return Result<UpdateInfo?>.Fail( $"GitHub release check returned HTTP {(int)resp.StatusCode}." );

			byte[] jsonBytes = await ReadBoundedBytesAsync( resp, maxMetadataBytes, timeoutCts.Token ).ConfigureAwait( false );
			using JsonDocument doc = JsonDocument.Parse( jsonBytes );
			JsonElement root = doc.RootElement;

			if( root.TryGetProperty( "draft", out JsonElement draftEl ) && draftEl.ValueKind == JsonValueKind.True )
				return Result<UpdateInfo?>.Success( null );
			if( root.TryGetProperty( "prerelease", out JsonElement preEl ) && preEl.ValueKind == JsonValueKind.True )
				return Result<UpdateInfo?>.Success( null );

			string tag = root.TryGetProperty( "tag_name", out JsonElement tagEl ) && tagEl.ValueKind == JsonValueKind.String
				? tagEl.GetString() ?? ""
				: "";
			string versionText = tag.Trim().TrimStart( 'v', 'V' ).Split( '-', 2 )[ 0 ];
			if( ContainsWhitespace( versionText ) )
				return Result<UpdateInfo?>.Fail( $"Release tag '{tag}' is not a valid version." );
			if( !IsOutdated( Current, versionText ) )
				return Result<UpdateInfo?>.Success( null );

			string? rawHtmlUrl = root.TryGetProperty( "html_url", out JsonElement urlEl ) && urlEl.ValueKind == JsonValueKind.String
				? urlEl.GetString()
				: null;
			string? htmlUrl = IsSafeHttpsUrl( rawHtmlUrl, out Uri? safeHtmlUri, AllowedGitHubWebHosts )
				? safeHtmlUri!.AbsoluteUri
				: null;

			string suffix = GetPlatformAssetSuffix();
			string? downloadName = null;
			string? downloadUrl = null;
			Dictionary<string, string?> shaAssets = new( StringComparer.OrdinalIgnoreCase );
			HashSet<string> duplicateShaAssets = new( StringComparer.OrdinalIgnoreCase );

			if( root.TryGetProperty( "assets", out JsonElement assetsEl ) && assetsEl.ValueKind == JsonValueKind.Array )
			{
				foreach( JsonElement asset in assetsEl.EnumerateArray() )
				{
					string name = asset.TryGetProperty( "name", out JsonElement nameEl ) && nameEl.ValueKind == JsonValueKind.String
						? nameEl.GetString() ?? ""
						: "";
					string url = asset.TryGetProperty( "browser_download_url", out JsonElement dlEl ) && dlEl.ValueKind == JsonValueKind.String
						? dlEl.GetString() ?? ""
						: "";
					if( string.IsNullOrEmpty( name ) || string.IsNullOrEmpty( url ) )
						continue;

					if( name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) )
					{
						if( downloadName is not null )
							return Result<UpdateInfo?>.Fail( $"Release {tag} contains multiple ambiguous packages for this platform ({suffix})." );
						if( !IsSafeInstallerFileName( name, OperatingSystem.IsWindows() ) )
							return Result<UpdateInfo?>.Fail( $"Release {tag} package filename '{name}' is unsafe." );
						if( !IsSafeHttpsUrl( url, out Uri? safeAssetUri, AllowedGitHubAssetHosts ) )
							return Result<UpdateInfo?>.Fail( $"Release {tag} package URL is not an allowed GitHub HTTPS URL." );
						downloadName = name;
						downloadUrl = safeAssetUri!.AbsoluteUri;
					}
					else if( name.EndsWith( ".sha256", StringComparison.OrdinalIgnoreCase ) )
					{
						if( !shaAssets.TryAdd( name, url ) )
							duplicateShaAssets.Add( name );
					}
				}
			}

			if( downloadName is null || downloadUrl is null )
				return Result<UpdateInfo?>.Fail( $"Release {tag} does not include a verified package for this platform ({suffix})." );

			string expectedShaName = downloadName + ".sha256";
			if( duplicateShaAssets.Contains( expectedShaName ) )
				return Result<UpdateInfo?>.Fail( $"Release {tag} contains duplicate checksum files for '{downloadName}'." );
			if( !shaAssets.TryGetValue( expectedShaName, out string? rawShaUrl ) || string.IsNullOrWhiteSpace( rawShaUrl ) )
				return Result<UpdateInfo?>.Fail( $"Release {tag} does not include a matching checksum file ({expectedShaName})." );
			if( !IsSafeHttpsUrl( rawShaUrl, out Uri? safeShaUri, AllowedGitHubAssetHosts ) )
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum URL is not an allowed GitHub HTTPS URL." );

			using HttpResponseMessage shaResp = await SendWithSafeRedirectsAsync(
				client,
				safeShaUri!,
				validateUri: static u => IsSafeHttpsUrl( u.AbsoluteUri, out _, AllowedGitHubAssetHosts ),
				blockPrivatePivot: true,
				token: timeoutCts.Token,
				configureRequest: static req => req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) ) ).ConfigureAwait( false );

			if( !shaResp.IsSuccessStatusCode )
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum download returned HTTP {(int)shaResp.StatusCode}." );

			byte[] shaBytes = await ReadBoundedBytesAsync( shaResp, maxChecksumBytes, timeoutCts.Token ).ConfigureAwait( false );
			string? sha256 = ParseSha256File( Encoding.UTF8.GetString( shaBytes ) );
			if( sha256 is null )
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum file could not be parsed." );

			return Result<UpdateInfo?>.Success( new UpdateInfo(
				Version: versionText,
				DownloadUrl: downloadUrl,
				Sha256: sha256,
				ReleaseNotesUrl: htmlUrl,
				Source: "GitHub Releases",
				IsMandatory: false ) );
		}
		catch( Exception e ) when( e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException && !token.IsCancellationRequested )
		{
			return Result<UpdateInfo?>.Fail( $"Could not check GitHub Releases: {e.Message}" );
		}
	}
}
