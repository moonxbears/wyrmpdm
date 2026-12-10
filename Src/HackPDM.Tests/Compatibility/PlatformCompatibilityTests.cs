using System.Runtime.InteropServices;

namespace HackPDM.Tests.Compatibility;

/// <summary>
/// Cross-platform compatibility and adapter checks across Windows, Linux, and macOS.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class PlatformCompatibilityTests : IDisposable
{
	private readonly ICredentialStore? _previousStore = CrossPlatformCredentialManager.PlatformStore;
	private readonly TempDir _temp = new( "plat-compat" );

	public PlatformCompatibilityTests()
	{
		CrossPlatformCredentialManager.ClearSessionStore();
	}

	public void Dispose()
	{
		CrossPlatformCredentialManager.ClearSessionStore();
		CrossPlatformCredentialManager.PlatformStore = _previousStore;
		_temp.Dispose();
	}

	[Fact]
	public void OperatingSystem_Detection_IdentifiesCurrentPlatformWithoutCrashing()
	{
		bool isWindows = OperatingSystem.IsWindows();
		bool isLinux = OperatingSystem.IsLinux();
		bool isMacOS = OperatingSystem.IsMacOS();
		Assert.True( isWindows || isLinux || isMacOS );
		OSPlatform expected = isWindows ? OSPlatform.Windows : isLinux ? OSPlatform.Linux : OSPlatform.OSX;
		Assert.True( RuntimeInformation.IsOSPlatform( expected ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_SessionOnlyStore_RoundTripsUnicodeCredentialsInMemory()
	{
		const string plainText = "SuperP@ssw0rd!#_2026_Unicode_\u2713";
		CrossPlatformCredentialManager.WriteSession( "unicode_target", "cad_user", plainText );
		Assert.Equal( ( "cad_user", plainText ), CrossPlatformCredentialManager.ReadSession( "unicode_target" ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_SessionStore_WritesAndReadsOnAnyPlatformWithoutDiskPersistence()
	{
		using IDisposable configScope = TestKit.WithEnvVar( AppDataPaths.ConfigDirVariable, _temp.Path );
		CrossPlatformCredentialManager.PlatformStore = null;

		CrossPlatformCredentialManager.WriteCredential( "test_odoo_server_linux", "cad_engineer_linux", "VaultPassword456$!" );
		Assert.Empty( Directory.GetFiles( _temp.Path ) );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.NotNull( CrossPlatformCredentialManager.DegradedWarning );
		Assert.Equal( ( "cad_engineer_linux", "VaultPassword456$!" ),
			CrossPlatformCredentialManager.ReadCredential( "test_odoo_server_linux" ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_SessionStore_MissingTargetReturnsNullGracefully()
	{
		Assert.Null( CrossPlatformCredentialManager.ReadSession( "unknown_target" ) );
		CrossPlatformCredentialManager.WriteSession( "target_A", "userA", "passA" );
		Assert.Null( CrossPlatformCredentialManager.ReadSession( "target_B" ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_ForceSessionOnly_ExecutesEndToEnd()
	{
		using IDisposable configScope = TestKit.WithEnvVar( AppDataPaths.ConfigDirVariable, _temp.Path );
		CrossPlatformCredentialManager.WriteCredential(
			"odoo.company.internal", "linux_worker", "SecretP@ss789", forceSessionOnly: true );
		Assert.Empty( Directory.GetFiles( _temp.Path ) );
		Assert.Equal( ( "linux_worker", "SecretP@ss789" ),
			CrossPlatformCredentialManager.ReadCredential( "odoo.company.internal", forceSessionOnly: true ) );
	}

	[Theory]
	[InlineData( @"root\Mechanical\Gears\Pinion.sldprt" )]
	[InlineData( "root/Mechanical/Gears/Pinion.sldprt" )]
	[InlineData( @"root\Mechanical/Gears\Pinion.sldprt" )]
	public void PathNormalization_WindowsAndLinuxSeparators_ProducePlatformSeparators( string input )
		=> Assert.Equal( Path.Combine( "Mechanical", "Gears", "Pinion.sldprt" ), PwaPaths.ToRelative( input ) );

	[Fact]
	public void PathNormalization_NullInput_ReturnsNullGracefully()
	{
		Assert.Null( PwaPaths.ToAbsolute( null ) );
		Assert.Equal( "", PwaPaths.ToRelative( null ) );
	}

	[Fact]
	public void SolidWorksAdapter_OnAnyPlatform_ReturnsValidReaderWithoutThrowing()
	{
		ISwDocumentReader docMgr = SolidWorksUtil.DocMgr;
		Assert.NotNull( docMgr );
		Assert.IsType<SwFileReader>( docMgr );

		Assert.Null( docMgr.GetDependencies( "not-a-solidworks-file.txt", noInterrupt: true ) );
	}

	[Fact]
	public void AppDataPaths_ResolveRootedDirectories()
	{
		Assert.True( Path.IsPathRooted( AppDataPaths.Config ) );
		Assert.True( Path.IsPathRooted( AppDataPaths.Data ) );
		Assert.EndsWith( AppDataPaths.FolderName, AppDataPaths.Config, StringComparison.Ordinal );
		Assert.EndsWith( AppDataPaths.FolderName, AppDataPaths.Data, StringComparison.Ordinal );
	}
}
