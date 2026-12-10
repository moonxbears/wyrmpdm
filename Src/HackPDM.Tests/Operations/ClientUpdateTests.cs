using System.Net;
using System.Reflection;
using System.Security.Cryptography;

namespace HackPDM.Tests.Operations;

public class ClientUpdateTests : IDisposable
{
	private static readonly string DummySha = new( 'a', 64 );
	private readonly TempDir _dir = new( "update-test" );
	public void Dispose() => _dir.Dispose();

	private sealed class StubMetadataAssembly( params AssemblyMetadataAttribute[] attributes ) : Assembly
	{
		public override object[] GetCustomAttributes( bool inherit ) => attributes;

		public override object[] GetCustomAttributes( Type attributeType, bool inherit )
			=> attributeType.IsAssignableFrom( typeof( AssemblyMetadataAttribute ) ) ? attributes : Array.Empty<Attribute>();
	}

	private sealed class StubHttpMessageHandler( Func<HttpRequestMessage, HttpResponseMessage> handler ) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
			=> Task.FromResult( handler( request ) );
	}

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
	[InlineData( "1.2.0.0", "1.2.0-rc.1", false )]
	[InlineData( "1.1.0.0", "1.2.0-rc.1", true )]
	public void IsOutdated_ComparesWithTheServersMinimum( string current, string? required, bool outdated )
		=> Assert.Equal( outdated, ClientUpdate.IsOutdated( Version.Parse( current ), required ) );

	[Theory]
	[InlineData( "1.2.0-alpha.1", "1.2.0-alpha.2", true )]
	[InlineData( "1.2.0-alpha.2", "1.2.0-beta.1", true )]
	[InlineData( "1.2.0-beta.2", "1.2.0-beta.11", true )]
	[InlineData( "1.2.0-beta.11", "1.2.0-rc.1", true )]
	[InlineData( "1.2.0-rc.1", "1.2.0", true )]
	[InlineData( "1.2.0", "1.2.0-rc.1", false )]
	[InlineData( "1.2.0-1", "1.2.0-alpha", true )]
	[InlineData( "1.2.0-alpha", "1.2.0-alpha.1", true )]
	[InlineData( "1.2.0-rc.1+sha.111", "1.2.0-rc.1+sha.222", false )]
	[InlineData( "1.2.0+sha.111", "1.2.0", false )]
	public void IsOutdated_StringOverload_PreservesPrereleaseSemVerOrdering( string current, string candidate, bool outdated )
		=> Assert.Equal( outdated, ClientUpdate.IsOutdated( current, candidate ) );

	[Theory]
	[InlineData( "1.1.0.0", "1.1.0", true )]
	[InlineData( "1.1.0.0", "1.1", true )]
	[InlineData( "1.1.0.0", "==1.1.0", true )]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.2.0", false )]
	[InlineData( "1.1.0.0", ">=1.1.0", true )]
	[InlineData( "1.1.0.0", ">= 1.0.0", true )]
	[InlineData( "1.1.0.0", ">1.1.0", false )]
	[InlineData( "1.2.0.0", ">1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.3.0", true )]
	[InlineData( "1.1.0.0", "<1.1.0", false )]
	[InlineData( "2.0.0.0", "<2.0.0", false )]
	[InlineData( "1.1.0.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.9.5.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.0.9.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "2.0.0.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "1.2.0.0", ">=1.1.0 <=1.3.0", true )]
	[InlineData( "1.4.0.0", ">=1.1.0 <=1.3.0", false )]
	[InlineData( "1.1.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.3.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.0.9.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.3.1.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.1.0.0", "", true )]
	[InlineData( "1.1.0.0", null, true )]
	[InlineData( "1.1.0.0", "not-a-version", false )]
	[InlineData( "1.1.0.0", "2.0.0 - 1.0.0", false )]
	public void CheckVersion_SupportsExactAndWorkableRanges( string current, string? requirement, bool expectedAllowed )
	{
		Version v = Version.Parse( current );
		VersionCheckResult result = ClientUpdate.CheckVersion( v, requirement );
		Assert.Equal( expectedAllowed, result.IsAllowed );
		Assert.Equal( !expectedAllowed, ClientUpdate.IsVersionMismatch( v, requirement ) );
		if( !expectedAllowed )
			Assert.False( string.IsNullOrWhiteSpace( result.Reason ) );
	}

	[Fact]
	public void CheckVersion_StringOverload_EnforcesPrereleaseBounds()
	{
		Assert.False( ClientUpdate.CheckVersion( "1.2.0-rc.1", ">=1.2.0" ).IsAllowed );
		Assert.True( ClientUpdate.CheckVersion( "1.2.0-rc.1", ">=1.2.0-beta.1" ).IsAllowed );
		Assert.True( ClientUpdate.CheckVersion( "1.2.0", ">=1.2.0-rc.1" ).IsAllowed );
	}

	[Fact]
	public void ResolveEdition_ReadsAssemblyMetadataAttributes_AndFallsBackToLiteDefaults()
	{
		ClientEditionIdentity fallback = ClientUpdate.ResolveEdition( null );
		Assert.Equal( "lite", fallback.Edition );
		Assert.Equal( "moonxbears/wyrmpdm", fallback.GitHubRepo );
		Assert.Equal( "HackPDM-Lite-", fallback.AssetPrefix );
		Assert.False( fallback.AllowLegacyScalarFallback );

		StubMetadataAssembly fullAssembly = new(
			new AssemblyMetadataAttribute( "HackPdmEdition", "full" ),
			new AssemblyMetadataAttribute( "HackPdmGitHubRepo", "moonxbears/wyrmpdm-full" ),
			new AssemblyMetadataAttribute( "HackPdmAssetPrefix", "HackPDM-Full-" ),
			new AssemblyMetadataAttribute( "HackPdmAllowLegacyScalarFallback", "true" ) );
		ClientEditionIdentity full = ClientUpdate.ResolveEdition( fullAssembly );
		Assert.Equal( "full", full.Edition );
		Assert.Equal( "moonxbears/wyrmpdm-full", full.GitHubRepo );
		Assert.Equal( "HackPDM-Full-", full.AssetPrefix );
		Assert.True( full.AllowLegacyScalarFallback );
	}

	[Fact]
	public void FindReleaseAssets_MatchesPrereleaseVersionTag()
	{
		using JsonDocument doc = JsonDocument.Parse(
			"""
			{
			  "assets": [
			    { "name": "HackPDM-Lite-1.2.0-rc.1-win-x64-setup.exe", "browser_download_url": "https://example.com/setup.exe" },
			    { "name": "HackPDM-Lite-1.2.0-rc.1-win-x64-setup.exe.sha256", "browser_download_url": "https://example.com/setup.exe.sha256" }
			  ]
			}
			""" );
		(string? downloadUrl, string? shaUrl) = ClientUpdate.FindReleaseAssets(
			doc.RootElement, "HackPDM-Lite-", "1.2.0-rc.1", "-win-x64-setup.exe" );
		Assert.Equal( "https://example.com/setup.exe", downloadUrl );
		Assert.Equal( "https://example.com/setup.exe.sha256", shaUrl );
	}

	[Fact]
	public void Current_IsTheBuildVersion()
	{
		Assert.True( ClientUpdate.Current >= new Version( 1, 1 ), ClientUpdate.Current.ToString() );
		Assert.StartsWith( $"{ClientUpdate.Current.Major}.{ClientUpdate.Current.Minor}.", ClientUpdate.CurrentText );
	}

	private static (byte[] Bytes, string Sha256) InstallerBytes()
	{
		byte[] bytes = RandomNumberGenerator.GetBytes( 70_000 );
		return ( bytes, Convert.ToHexStringLower( SHA256.HashData( bytes ) ) );
	}

	private static HttpClient MockHttpsClient( byte[]? payload, HttpStatusCode status = HttpStatusCode.OK )
		=> new( new StubHttpMessageHandler( _ =>
		{
			HttpResponseMessage resp = new( status );
			if( payload is not null )
				resp.Content = new ByteArrayContent( payload );
			return resp;
		} ) );

	[Theory]
	[InlineData( "https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-Lite-1.2.0-win-x64-setup.exe", true )]
	[InlineData( @"\\fileserver\pdm\HackPDM-setup.exe", true )]
	[InlineData( "http://example.com/HackPDM-setup.exe", false )]
	[InlineData( @"C:\Temp\HackPDM-setup.exe", false )]
	[InlineData( "C:/Temp/HackPDM-setup.exe", false )]
	[InlineData( "file:///C:/Temp/HackPDM-setup.exe", false )]
	[InlineData( "/tmp/HackPDM-setup.exe", false )]
	[InlineData( @"\\?\C:\Temp\HackPDM-setup.exe", false )]
	[InlineData( @"\\.\pipe\HackPDM", false )]
	[InlineData( @"\\fileserver\onlyshare", false )]
	[InlineData( "ftp://example.com/HackPDM-setup.exe", false )]
	[InlineData( "relative/HackPDM-setup.exe", false )]
	public void TryParseAllowedInstallerSource_EnforcesHttpsAndUncOnly( string source, bool expectedAllowed )
	{
		bool ok = ClientUpdate.TryParseAllowedInstallerSource( source, out Uri? httpsUri, out string? uncPath, out string? error );
		Assert.Equal( expectedAllowed, ok );
		if( expectedAllowed )
		{
			Assert.True( httpsUri is not null || uncPath is not null );
			Assert.Null( error );
		}
		else
		{
			Assert.False( string.IsNullOrWhiteSpace( error ) );
		}
	}

	[Fact]
	public async Task DownloadInstallerAsync_RejectsHttpLocalPathsAndFileUris()
	{
		string localFile = _dir.WriteBytes( "published/HackPDM-setup.exe", RandomNumberGenerator.GetBytes( 64 ) );
		string[] disallowed =
		[
			"http://updates.example.com/HackPDM-setup.exe",
			localFile,
			new Uri( localFile ).AbsoluteUri,
			@"\\?\C:\Temp\HackPDM-setup.exe",
		];

		foreach( string source in disallowed )
		{
			string target = _dir.Combine( Guid.NewGuid().ToString( "N" ) );
			Result<string> got = await ClientUpdate.DownloadInstallerAsync( source, DummySha, target );
			Assert.False( got.Ok );
			Assert.False( Directory.Exists( target ) );
		}
	}

	[Fact]
	public async Task Download_FromHttps_ChecksTheHash()
	{
		(byte[] payload, string sha) = InstallerBytes();
		using HttpClient client = MockHttpsClient( payload );
		string target = _dir.Combine( Guid.NewGuid().ToString( "N" ) );

		Result<string> got = await ClientUpdate.DownloadInstallerWithClientAsync(
			"https://updates.example.com/HackPDM-setup.exe", sha.ToUpperInvariant(), client, target );

		Assert.True( got.Ok, got.Error );
		Assert.Equal( Path.Combine( target, "HackPDM-setup.exe" ), got.Value );
		Assert.Equal( payload, File.ReadAllBytes( got.Value! ) );
	}

	[Fact]
	public async Task Download_WithTheWrongHash_LeavesNothing()
	{
		(byte[] payload, string _) = InstallerBytes();
		using HttpClient client = MockHttpsClient( payload );
		string target = _dir.Combine( "wrong-hash" );

		Result<string> got = await ClientUpdate.DownloadInstallerWithClientAsync(
			"https://updates.example.com/HackPDM-setup.exe", DummySha, client, target );

		Assert.False( got.Ok );
		Assert.Contains( "does not match", got.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( target ) );
	}

	[Theory]
	[InlineData( null, "x" )]
	[InlineData( "", "x" )]
	[InlineData( "https://updates.example.com/setup.exe", null )]
	[InlineData( "https://updates.example.com/setup.exe", "" )]
	[InlineData( "https://updates.example.com/setup.exe", "abc" )]
	[InlineData( "https://updates.example.com/setup.exe", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz" )]
	public async Task Download_NeedsAPlaceAndAHash( string? source, string? sha256 )
		=> Assert.False( ( await ClientUpdate.DownloadInstallerAsync( source, sha256, _dir.Combine( "out" ) ) ).Ok );

	[Fact]
	public async Task Download_OfAMissingHttpsResource_FailsCleanly()
	{
		using HttpClient client = MockHttpsClient( payload: null, status: HttpStatusCode.NotFound );
		string target = _dir.Combine( "missing-https" );

		Result<string> got = await ClientUpdate.DownloadInstallerWithClientAsync(
			"https://updates.example.com/nope.exe", DummySha, client, target );

		Assert.False( got.Ok );
		Assert.Contains( "could not download", got.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( target ) );
	}

	[Theory]
	[InlineData( "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  HackPDM-1.2.0-win-x64-setup.exe\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" )]
	[InlineData( "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789" )]
	[InlineData( "", null )]
	[InlineData( "not-a-hash  file.exe", null )]
	public void ParseSha256File_ExtractsValidDigest( string content, string? expected )
		=> Assert.Equal( expected, ClientUpdate.ParseSha256File( content ) );
}
