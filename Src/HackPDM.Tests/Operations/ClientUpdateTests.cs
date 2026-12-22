using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

namespace HackPDM.Tests.Operations;

public class ClientUpdateTests : IDisposable
{
	private readonly string _dir = Path.Combine( Path.GetTempPath(), $"hackpdm-update-test-{Guid.NewGuid():N}" );

	public ClientUpdateTests() => Directory.CreateDirectory( _dir );

	public void Dispose()
	{
		try { Directory.Delete( _dir, true ); } catch { }
	}

	private sealed class StubHttpMessageHandler( Func<HttpRequestMessage, HttpResponseMessage> handler ) : HttpMessageHandler
	{
		public int RequestCount { get; private set; }
		public List<Uri> RequestedUris { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
		{
			cancellationToken.ThrowIfCancellationRequested();
			RequestCount++;
			if( request.RequestUri is not null )
				RequestedUris.Add( request.RequestUri );
			return Task.FromResult( handler( request ) );
		}
	}

	private sealed class ChunkedNoLengthStream( byte[] data, int chunkSize = 4096 ) : Stream
	{
		private int _offset;
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override int Read( byte[] buffer, int offset, int count )
		{
			if( _offset >= data.Length )
				return 0;
			int toCopy = Math.Min( Math.Min( count, chunkSize ), data.Length - _offset );
			Buffer.BlockCopy( data, _offset, buffer, offset, toCopy );
			_offset += toCopy;
			return toCopy;
		}
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}

	private static string PlatformFileName( string stem = "HackPDM-9.9.9" )
		=> stem + ClientUpdate.GetPlatformAssetSuffix();

	[Theory]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.1", false )]
	[InlineData( "1.1.0.0", "1.1.0", false )]
	[InlineData( "1.1.0.0", "1.1.0.1", true )]
	[InlineData( "1.1.0.0", "1.2", true )]
	[InlineData( "1.1.0.0", "2.0.0", true )]
	[InlineData( "1.1.0.0", "", false )]
	[InlineData( "1.1.0.0", null, false )]
	[InlineData( "1.1.0.0", "not a version", false )]
	[InlineData( "1.1.0.0", " 1.2.0 ", true )]
	public void IsOutdated_ComparesWithTheServersMinimum( string current, string? required, bool outdated )
		=> Assert.Equal( outdated, ClientUpdate.IsOutdated( Version.Parse( current ), required ) );

	[Theory]
	// Exact version match
	[InlineData( "1.1.0.0", "1.1.0", true )]
	[InlineData( "1.1.0.0", "1.1", true )]
	[InlineData( "1.1.0.0", "==1.1.0", true )]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.2.0", false )]
	// Lower bound only (above)
	[InlineData( "1.1.0.0", ">=1.1.0", true )]
	[InlineData( "1.1.0.0", ">= 1.0.0", true )]
	[InlineData( "1.1.0.0", ">1.1.0", false )]
	[InlineData( "1.2.0.0", ">1.1.0", true )]
	// Upper bound only (below)
	[InlineData( "1.1.0.0", "<=1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.3.0", true )]
	[InlineData( "1.1.0.0", "<1.1.0", false )]
	[InlineData( "2.0.0.0", "<2.0.0", false )]
	// Combined range (above AND below)
	[InlineData( "1.1.0.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.9.5.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.0.9.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "2.0.0.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "1.2.0.0", ">=1.1.0 <=1.3.0", true )]
	[InlineData( "1.4.0.0", ">=1.1.0 <=1.3.0", false )]
	// Inclusive hyphen range
	[InlineData( "1.1.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.3.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.0.9.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.3.1.0", "1.1.0 - 1.3.0", false )]
	// Empty allows; malformed fails closed
	[InlineData( "1.1.0.0", "", true )]
	[InlineData( "1.1.0.0", null, true )]
	[InlineData( "1.1.0.0", "not-a-version", false )]
	[InlineData( "1.1.0.0", "2.0.0 - 1.0.0", false )]
	public void CheckVersion_SupportsExactAndWorkableRanges( string current, string? requirement, bool expectedAllowed )
	{
		VersionCheckResult result = ClientUpdate.CheckVersion( Version.Parse( current ), requirement );
		Assert.Equal( expectedAllowed, result.IsAllowed );
		Assert.Equal( !expectedAllowed, ClientUpdate.IsVersionMismatch( Version.Parse( current ), requirement ) );
		if( !expectedAllowed )
			Assert.False( string.IsNullOrWhiteSpace( result.Reason ) );
	}

	[Fact]
	public void Current_IsTheBuildVersion()
	{
		Assert.True( ClientUpdate.Current >= new Version( 1, 1 ), ClientUpdate.Current.ToString() );
		Assert.StartsWith( $"{ClientUpdate.Current.Major}.{ClientUpdate.Current.Minor}.", ClientUpdate.CurrentText );
	}

	private (byte[] Bytes, string Sha256) Payload()
	{
		byte[] bytes = RandomNumberGenerator.GetBytes( 70_000 );
		return (bytes, Convert.ToHexStringLower( SHA256.HashData( bytes ) ));
	}

	[Fact]
	public async Task CopyVerifyAndCommit_ChecksHash_AndUsesPrivateTempDirOnUnix()
	{
		var (bytes, sha) = Payload();
		string fileName = PlatformFileName();
		string target = Path.Combine( _dir, "verified" );
		await using MemoryStream ms = new( bytes );

		var got = await ClientUpdate.CopyVerifyAndCommitAsync(
			ms, fileName, sha.ToUpperInvariant(), target, ClientUpdate.MaxInstallerBytes, "https://example.com/" + fileName, CancellationToken.None );

		Assert.True( got.Ok, got.Error );
		Assert.Equal( Path.Combine( target, fileName ), got.Value );
		Assert.Equal( bytes, File.ReadAllBytes( got.Value! ) );

		if( !OperatingSystem.IsWindows() )
		{
			await using MemoryStream ms2 = new( bytes );
			var tempGot = await ClientUpdate.CopyVerifyAndCommitAsync(
				ms2, fileName, sha, targetDirectory: null, ClientUpdate.MaxInstallerBytes, "https://example.com/" + fileName, CancellationToken.None );
			Assert.True( tempGot.Ok, tempGot.Error );
			string autoDir = Path.GetDirectoryName( tempGot.Value! )!;
			try
			{
				UnixFileMode mode = File.GetUnixFileMode( autoDir );
				Assert.Equal( UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode );
			}
			finally
			{
				Directory.Delete( autoDir, recursive: true );
			}
		}
	}

	[Fact]
	public async Task CopyVerifyAndCommit_WithTheWrongHash_LeavesNothing()
	{
		var (bytes, _) = Payload();
		string target = Path.Combine( _dir, "out" );
		await using MemoryStream ms = new( bytes );
		var got = await ClientUpdate.CopyVerifyAndCommitAsync(
			ms, PlatformFileName(), new string( 'a', 64 ), target, ClientUpdate.MaxInstallerBytes, "https://example.com/setup", CancellationToken.None );
		Assert.False( got.Ok );
		Assert.Contains( "does not match", got.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( target ) );
	}

	[Fact]
	public async Task CopyVerifyAndCommit_EnforcesSizeCap_AndDeletesPartial()
	{
		byte[] bytes = new byte[ 2048 ];
		string sha = Convert.ToHexStringLower( SHA256.HashData( bytes ) );
		string target = Path.Combine( _dir, "capped" );
		await using MemoryStream ms = new( bytes );

		var got = await ClientUpdate.CopyVerifyAndCommitAsync(
			ms, PlatformFileName(), sha, target, maxBytes: 1024, "https://example.com/setup", CancellationToken.None );

		Assert.False( got.Ok );
		Assert.Contains( "maximum allowed size", got.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( target ) );
	}

	[Fact]
	public async Task CopyVerifyAndCommit_DoesNotOverwritePreExistingPartialFile()
	{
		var (bytes, sha) = Payload();
		string fileName = PlatformFileName();
		string target = Path.Combine( _dir, "preexisting" );
		Directory.CreateDirectory( target );
		string partial = Path.Combine( target, fileName + ".download" );
		File.WriteAllText( partial, "keep-me" );

		await using MemoryStream ms = new( bytes );
		var got = await ClientUpdate.CopyVerifyAndCommitAsync(
			ms, fileName, sha, target, ClientUpdate.MaxInstallerBytes, "https://example.com/" + fileName, CancellationToken.None );

		Assert.False( got.Ok );
		Assert.Equal( "keep-me", File.ReadAllText( partial ) );
	}

	[Theory]
	[InlineData( null, "x" )]
	[InlineData( "", "x" )]
	[InlineData( "https://example.com/setup.exe", null )]
	[InlineData( "https://example.com/setup.exe", "" )]
	[InlineData( "https://example.com/setup.exe", "abc" )]
	[InlineData( "https://example.com/setup.exe", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz" )]
	public async Task Download_NeedsAPlaceAndAHash( string? source, string? sha256 )
	{
		var got = await ClientUpdate.DownloadInstallerAsync( source, sha256, Path.Combine( _dir, "out" ) );
		Assert.False( got.Ok );
	}

	[Theory]
	[InlineData( "http://example.com/HackPDM-setup.exe" )]
	[InlineData( "file:///tmp/HackPDM-setup.exe" )]
	[InlineData( "ftp://example.com/HackPDM-setup.exe" )]
	[InlineData( @"C:\temp\HackPDM-setup.exe" )]
	[InlineData( "/tmp/HackPDM-setup.exe" )]
	[InlineData( @"\\server\share\HackPDM-setup.exe" )]
	[InlineData( "https://user:pass@example.com/HackPDM-setup.exe" )]
	public async Task DownloadInstallerAsync_RejectsNonHttpsLocalAndDefaultUncSources( string source )
	{
		string validSha = new( 'a', 64 );
		var got = await ClientUpdate.DownloadInstallerAsync( source, validSha, Path.Combine( _dir, "rejected" ) );
		Assert.False( got.Ok );
	}

	[Fact]
	public async Task DownloadInstallerAsync_AcceptsLocalFileRejectionWithoutCreatingTempDir()
	{
		string localFile = Path.Combine( _dir, PlatformFileName() );
		byte[] bytes = [ 1, 2, 3, 4 ];
		File.WriteAllBytes( localFile, bytes );
		string sha = Convert.ToHexStringLower( SHA256.HashData( bytes ) );

		HashSet<string> before = [ .. Directory.GetDirectories( Path.GetTempPath(), "hackpdm-update-*" ) ];
		var fromPath = await ClientUpdate.DownloadInstallerAsync( localFile, sha );
		var fromFileUri = await ClientUpdate.DownloadInstallerAsync( new Uri( localFile ).AbsoluteUri, sha );
		HashSet<string> after = [ .. Directory.GetDirectories( Path.GetTempPath(), "hackpdm-update-*" ) ];

		Assert.False( fromPath.Ok );
		Assert.False( fromFileUri.Ok );
		Assert.All( after, d => Assert.Contains( d, before ) );
	}

	[Theory]
	[InlineData( "https://example.com/HackPDM-1.2.0-win-x64-setup.exe", false, true )]
	[InlineData( "https://example.com/HackPDM-1.2.0-linux-x64.tar.gz", false, true )]
	[InlineData( "http://example.com/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( "file:///tmp/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( "https://user:pass@example.com/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( @"https://example.com\@evil.com/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( "https://example.com/setup.bat", false, false )]
	[InlineData( "https://example.com/CON.exe", false, false )]
	[InlineData( "https://example.com/setup%201.exe", false, false )]
	[InlineData( "https://example.com/setup:1.exe", false, false )]
	[InlineData( @"\\server\share\HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( @"\\server\share\HackPDM-1.2.0-win-x64-setup.exe", true, true )]
	[InlineData( @"\\server\share\releases\HackPDM-1.2.0-linux-x64.tar.gz", true, true )]
	[InlineData( @"\\?\C:\Windows\HackPDM-setup.exe", true, false )]
	[InlineData( @"\\server\share\..\HackPDM-setup.exe", true, false )]
	[InlineData( @"\\server\C$\HackPDM-setup.exe", true, false )]
	[InlineData( @"\\server\share\setup.bat", true, false )]
	[InlineData( "//server/share/HackPDM-setup.exe", true, false )]
	[InlineData( @"C:\HackPDM-setup.exe", true, false )]
	[InlineData( "/tmp/HackPDM-setup.tar.gz", true, false )]
	[InlineData( "file:///server/share/HackPDM-setup.exe", true, false )]
	public void ValidateDownloadSource_EnforcesHttpsAndOptInUncRules( string source, bool allowUnc, bool expectedValid )
	{
		string? error = ClientUpdate.ValidateDownloadSource( source, allowUnc );
		Assert.Equal( expectedValid, error is null );
	}

	[Theory]
	[InlineData( "HackPDM-setup.exe", true, true )]
	[InlineData( "HackPDM-setup.msi", true, true )]
	[InlineData( "HackPDM-setup.tar.gz", true, false )]
	[InlineData( "HackPDM-setup.tar.gz", false, true )]
	[InlineData( "HackPDM-setup.exe", false, false )]
	[InlineData( "HackPDM-setup.msi", false, false )]
	[InlineData( ".exe", true, false )]
	[InlineData( ".msi", true, false )]
	[InlineData( ".tar.gz", false, false )]
	[InlineData( "setup.bat", true, false )]
	[InlineData( "setup.ps1", true, false )]
	[InlineData( "setup.exe.bat", true, false )]
	[InlineData( "CON.exe", true, false )]
	[InlineData( "nul.tar.gz", false, false )]
	[InlineData( "COM1.msi", true, false )]
	[InlineData( "foo:bar.exe", true, false )]
	[InlineData( "foo%20bar.exe", true, false )]
	[InlineData( "foo%20bar.tar.gz", false, false )]
	[InlineData( "setup.exe.", true, false )]
	[InlineData( "setup.exe ", true, false )]
	[InlineData( "../setup.exe", true, false )]
	[InlineData( @"sub\setup.exe", true, false )]
	[InlineData( "sub/setup.tar.gz", false, false )]
	[InlineData( "bad\nname.exe", true, false )]
	public void IsSafeInstallerFileName_ValidatesCharsReservedNamesAndExtensions( string name, bool isWindows, bool expected )
		=> Assert.Equal( expected, ClientUpdate.IsSafeInstallerFileName( name, isWindows ) );

	[Theory]
	[InlineData( "https://github.com/moonxbears/wyrmpdm/releases", true )]
	[InlineData( "https://evil.github.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "http://github.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "https://user:pass@github.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "https://evil.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "https://github.com/a\r\nb", false )]
	public void IsSafeHttpsUrl_ChecksExactGitHubWebHost( string url, bool expected )
		=> Assert.Equal( expected, ClientUpdate.IsSafeHttpsUrl( url, out _, ClientUpdate.AllowedGitHubWebHosts ) );

	[Theory]
	[InlineData( "https://github.com/org/repo/releases/download/v1/a.tar.gz", true )]
	[InlineData( "https://objects.githubusercontent.com/a.tar.gz", true )]
	[InlineData( "https://release-assets.githubusercontent.com/a.tar.gz", true )]
	[InlineData( "https://githubusercontent.com/a.tar.gz", false )]
	[InlineData( "https://evilgithubusercontent.com/a.tar.gz", false )]
	[InlineData( "https://evil.com/a.tar.gz", false )]
	public void IsSafeHttpsUrl_ChecksGitHubAssetHostsWithDotBoundary( string url, bool expected )
		=> Assert.Equal( expected, ClientUpdate.IsSafeHttpsUrl( url, out _, ClientUpdate.AllowedGitHubAssetHosts ) );

	[Fact]
	public void RedactUrlForLog_StripsCredentialsQueryAndFragment()
	{
		string redacted = ClientUpdate.RedactUrlForLog( "https://user:secret@example.com/dl/setup.exe?token=abc123#frag" );
		Assert.Equal( "https://example.com/dl/setup.exe", redacted );
	}

	[Fact]
	public async Task DownloadInstallerWithHandler_AllowsUpTo5SafeHttpsRedirects()
	{
		var (bytes, sha) = Payload();
		string fileName = PlatformFileName();
		using StubHttpMessageHandler handler = new( req =>
		{
			string path = req.RequestUri!.AbsolutePath;
			if( path == "/start/" + fileName )
				return Redirect( HttpStatusCode.Found, "https://cdn.example.com/hop1/" + fileName );
			if( path == "/hop1/" + fileName )
				return Redirect( HttpStatusCode.TemporaryRedirect, "/hop2/" + fileName );
			if( path == "/hop2/" + fileName )
				return Redirect( HttpStatusCode.MovedPermanently, "/hop3/" + fileName );
			if( path == "/hop3/" + fileName )
				return Redirect( HttpStatusCode.PermanentRedirect, "/hop4/" + fileName );
			if( path == "/hop4/" + fileName )
				return Redirect( HttpStatusCode.SeeOther, "/final/" + fileName );
			return new HttpResponseMessage( HttpStatusCode.OK ) { Content = new ByteArrayContent( bytes ) };
		} );

		string target = Path.Combine( _dir, "redirects-ok" );
		var got = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/start/" + fileName, sha, handler, target );

		Assert.True( got.Ok, got.Error );
		Assert.Equal( 6, handler.RequestCount );
		Assert.Equal( bytes, File.ReadAllBytes( got.Value! ) );
	}

	[Theory]
	[InlineData( "http://example.com/next" )]
	[InlineData( "https://127.0.0.1/next" )]
	[InlineData( "https://localhost/next" )]
	[InlineData( "https://[::1]/next" )]
	[InlineData( "https://10.0.0.1/next" )]
	[InlineData( "https://172.16.0.1/next" )]
	[InlineData( "https://192.168.1.1/next" )]
	[InlineData( "https://169.254.169.254/latest/meta-data" )]
	[InlineData( "https://user:pass@cdn.example.com/next" )]
	[InlineData( "file:///etc/passwd" )]
	public async Task DownloadInstallerWithHandler_RejectsUnsafeRedirects( string location )
	{
		string fileName = PlatformFileName();
		using StubHttpMessageHandler handler = new( _ => Redirect( HttpStatusCode.Found, location ) );
		string target = Path.Combine( _dir, "bad-redirect" );

		var got = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/" + fileName, new string( 'a', 64 ), handler, target );

		Assert.False( got.Ok );
		Assert.Equal( 1, handler.RequestCount );
	}

	[Fact]
	public async Task DownloadInstallerWithHandler_RejectsMoreThan5Redirects()
	{
		string fileName = PlatformFileName();
		int hop = 0;
		using StubHttpMessageHandler handler = new( _ => Redirect( HttpStatusCode.Found, $"https://example.com/hop{++hop}/{fileName}" ) );

		var got = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/start/" + fileName, new string( 'a', 64 ), handler, Path.Combine( _dir, "too-many" ) );

		Assert.False( got.Ok );
		Assert.Contains( "Too many redirects", got.Error );
		Assert.Equal( 6, handler.RequestCount );
	}

	[Fact]
	public async Task DownloadInstallerWithHandler_EnforcesContentLengthAndStreamingCaps()
	{
		string fileName = PlatformFileName();
		byte[] big = new byte[ 4096 ];
		string sha = Convert.ToHexStringLower( SHA256.HashData( big ) );

		using StubHttpMessageHandler headerCapHandler = new( _ =>
		{
			ByteArrayContent content = new( big );
			content.Headers.ContentLength = big.Length;
			return new HttpResponseMessage( HttpStatusCode.OK ) { Content = content };
		} );
		string headerTarget = Path.Combine( _dir, "header-cap" );
		var headerResult = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/" + fileName, sha, headerCapHandler, headerTarget, maxBytes: 1024 );
		Assert.False( headerResult.Ok );
		Assert.Contains( "maximum allowed size", headerResult.Error );

		using StubHttpMessageHandler streamCapHandler = new( _ =>
			new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StreamContent( new ChunkedNoLengthStream( big, 512 ) ) } );
		string streamTarget = Path.Combine( _dir, "stream-cap" );
		var streamResult = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/" + fileName, sha, streamCapHandler, streamTarget, maxBytes: 1024 );
		Assert.False( streamResult.Ok );
		Assert.Contains( "maximum allowed size", streamResult.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( streamTarget ) );
	}

	[Theory]
	[InlineData( "../evil/repo" )]
	[InlineData( "owner/.." )]
	[InlineData( "owner/repo/extra" )]
	[InlineData( "owner/repo?foo=bar" )]
	[InlineData( "" )]
	public async Task CheckGitHubLatestRelease_RejectsInvalidOwnerRepo( string ownerRepo )
	{
		using StubHttpMessageHandler handler = new( _ => throw new InvalidOperationException( "Should not send HTTP request" ) );
		var res = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( ownerRepo, handler );
		Assert.False( res.Ok );
		Assert.Equal( 0, handler.RequestCount );
	}

	[Theory]
	[InlineData( true, false )]
	[InlineData( false, true )]
	public async Task CheckGitHubLatestRelease_SkipsDraftAndPrerelease( bool draft, bool prerelease )
	{
		string json = $$"""{"tag_name":"v99.0.0","draft":{{draft.ToString().ToLowerInvariant()}},"prerelease":{{prerelease.ToString().ToLowerInvariant()}},"assets":[]}""";
		using StubHttpMessageHandler handler = new( _ => JsonResponse( json ) );
		var res = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", handler );
		Assert.True( res.Ok, res.Error );
		Assert.Null( res.Value );
	}

	[Fact]
	public async Task CheckGitHubLatestRelease_RejectsOversizedMetadataAndChecksum()
	{
		string fileName = PlatformFileName( "HackPDM-99.0.0" );
		string json = $$"""
		{
			"tag_name": "v99.0.0",
			"html_url": "https://github.com/moonxbears/wyrmpdm/releases/tag/v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}.sha256"}
			]
		}
		""";

		using StubHttpMessageHandler bigJsonHandler = new( _ => JsonResponse( json ) );
		var bigJsonRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync(
			"moonxbears/wyrmpdm", bigJsonHandler, maxMetadataBytes: 64 );
		Assert.False( bigJsonRes.Ok );

		using StubHttpMessageHandler bigShaHandler = new( req =>
			req.RequestUri!.Host == "api.github.com"
				? JsonResponse( json )
				: new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StringContent( new string( 'a', 64 ) + "  " + new string( 'x', 200 ) ) } );
		var bigShaRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync(
			"moonxbears/wyrmpdm", bigShaHandler, maxChecksumBytes: 128 );
		Assert.False( bigShaRes.Ok );
	}

	[Fact]
	public async Task CheckGitHubLatestRelease_StripsBadHtmlUrl_AndRequiresExactShaPairAndAllowedAssetHost()
	{
		string fileName = PlatformFileName( "HackPDM-99.0.0" );
		string validSha = new( 'b', 64 );

		// Mismatched sha asset name -> rejected
		string mismatchJson = $$"""
		{
			"tag_name": "v99.0.0",
			"html_url": "https://github.com/moonxbears/wyrmpdm/releases/tag/v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "other{{ClientUpdate.GetPlatformAssetSuffix()}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/other.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler mismatchHandler = new( _ => JsonResponse( mismatchJson ) );
		var mismatchRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", mismatchHandler );
		Assert.False( mismatchRes.Ok );
		Assert.Contains( "matching checksum", mismatchRes.Error );

		// Non-GitHub asset URL -> rejected
		string badHostJson = $$"""
		{
			"tag_name": "v99.0.0",
			"html_url": "https://github.com/moonxbears/wyrmpdm/releases/tag/v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://evil.com/{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://evil.com/{{fileName}}.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler badHostHandler = new( _ => JsonResponse( badHostJson ) );
		var badHostRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", badHostHandler );
		Assert.False( badHostRes.Ok );
		Assert.Equal( 1, badHostHandler.RequestCount );

		// Duplicate matching installer assets -> rejected
		string dupJson = $$"""
		{
			"tag_name": "v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "Alt-{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/Alt-{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler dupHandler = new( _ => JsonResponse( dupJson ) );
		var dupRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", dupHandler );
		Assert.False( dupRes.Ok );
		Assert.Contains( "ambiguous", dupRes.Error );

		// Bad html_url cleared to null; sha redirect to objects.githubusercontent.com allowed
		string goodAssetsBadHtml = $$"""
		{
			"tag_name": "v99.0.0",
			"html_url": "https://evil.example/phish",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler okHandler = new( req =>
		{
			if( req.RequestUri!.Host == "api.github.com" )
				return JsonResponse( goodAssetsBadHtml );
			if( req.RequestUri!.Host == "github.com" )
				return Redirect( HttpStatusCode.Found, $"https://objects.githubusercontent.com/{fileName}.sha256" );
			return new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StringContent( $"{validSha}  {fileName}\n" ) };
		} );
		var okRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", okHandler );
		Assert.True( okRes.Ok, okRes.Error );
		Assert.NotNull( okRes.Value );
		Assert.Null( okRes.Value!.ReleaseNotesUrl );
		Assert.Equal( validSha, okRes.Value.Sha256 );

		// Sha redirect to non-GitHub host -> rejected
		using StubHttpMessageHandler badRedirectHandler = new( req =>
			req.RequestUri!.Host == "api.github.com"
				? JsonResponse( goodAssetsBadHtml )
				: Redirect( HttpStatusCode.Found, "https://evil.com/checksum.sha256" ) );
		var badRedirectRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", badRedirectHandler );
		Assert.False( badRedirectRes.Ok );
	}

	[Theory]
	[InlineData( "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  HackPDM-1.2.0-win-x64-setup.exe\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" )]
	[InlineData( "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789" )]
	[InlineData( "", null )]
	[InlineData( "not-a-hash  file.exe", null )]
	public void ParseSha256File_ExtractsValidDigest( string content, string? expected )
		=> Assert.Equal( expected, ClientUpdate.ParseSha256File( content ) );

	private static HttpResponseMessage Redirect( HttpStatusCode code, string location )
	{
		HttpResponseMessage resp = new( code );
		resp.Headers.TryAddWithoutValidation( "Location", location );
		return resp;
	}

	private static HttpResponseMessage JsonResponse( string json )
		=> new( HttpStatusCode.OK ) { Content = new StringContent( json, Encoding.UTF8, "application/json" ) };
}
