using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;

using static HackPDM.Tests.Core.SwStreamStoreChunkTests;

namespace HackPDM.Tests.Core;

/// <summary>
/// Compact (&lt;16 KB) synthetic OLE2 and Modern SolidWorks samples generated under the test output directory,
/// plus optional discovery of real <c>support_files/</c> binaries when present on disk.
/// </summary>
internal static class SwSamples
{
	public const string KitBotFolder = "KitBot FRC 2026_SW2026";
	public const string ShaftAssembly =
		"am-4722 am-4722_pin am-4722_mag ToughBox S AM14U Length Hex Output Shaft_Inboard Pin  _1__1.SLDASM";
	public static readonly string[] ShaftParts =
		[ "250x1000_dowel_1.SLDPRT", "am-4722 ToughBox S AM14U Length Hex Output Shaft_1.SLDPRT" ];
	public const string ScrewAndNutsAssembly =
		"am-1002 and am-1042 10-32 x 0500 and Nylock Nut Assembly_Square Configuration (19) _1__1.SLDASM";
	public static readonly string[] ScrewAndNutsParts =
	[
		"10-32x0500_shcs_HX-SHCS 0.19-32x1.375x1-C-15_1.SLDPRT",
		"10-32 Nylock Nut 1_90631A411_1.SLDPRT",
		"10-32 Nylock Nut 1_90631A411-16_1.SLDPRT",
	];

	public static string Root { get; } = EnsureAllSyntheticSamples();
	public static string? RealRoot { get; } = FindRealSupportFiles();
	public static string Old( string name ) => Path.Combine( Root, name );
	public static string KitBot( string name ) => Path.Combine( Root, KitBotFolder, name );
	public static bool HasKitBot => Directory.Exists( Path.Combine( Root, KitBotFolder ) );

	public static Dictionary<string, Tuple<string, string, string, object>> FileProps( SwFileReader reader, string path )
		=> reader.GetProperties( path )!.Where( p => p.Item1 == "" ).ToDictionary( p => p.Item2, p => p );

	private static string? FindRealSupportFiles()
	{
		for( DirectoryInfo? dir = new( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			string candidate = Path.Combine( dir.FullName, "support_files" );
			if( Directory.Exists( candidate )
				&& File.Exists( Path.Combine( candidate, "old.SLDPRT" ) )
				&& File.Exists( Path.Combine( candidate, "old.SLDASM" ) )
				&& File.Exists( Path.Combine( candidate, "new.SLDASM" ) ) )
				return candidate;
			if( File.Exists( Path.Combine( dir.FullName, "HackPDM.Lite.sln" ) ) )
				break;
		}
		return null;
	}

	private static string EnsureAllSyntheticSamples()
	{
		string dir = Path.Combine( AppContext.BaseDirectory, "SyntheticSwSamples" );
		EnsureOleSamples( dir );
		EnsureKitBot( Path.Combine( dir, KitBotFolder ) );
		return dir;
	}

	private static void EnsureOleSamples( string dir )
	{
		Directory.CreateDirectory( dir );
		string marker = Path.Combine( dir, "old.SLDPRT" );
		if( File.Exists( marker ) && File.Exists( Path.Combine( dir, "new.SLDASM" ) ) )
			return;

		byte[] oldPart = new SyntheticOleBuilder()
			.AddStream( "PreviewPNG", TestKit.MinimalPng )
			.AddStream( "_MO_VERSION_13000/stub", [ 1 ] )
			.AddStream( "Contents/CMgrHdr2", SyntheticOleBuilder.BuildConfigHeader2(
				( 0, "X000545" ), ( 1, "Mining Edition" ), ( 2, "X002623" ) ) )
			.AddStream( "\u0005DocumentSummaryInformation", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "PartNum", OlePropertySet.VarType.LpStr, "X000545" ),
				( "Description", OlePropertySet.VarType.LpStr, "Engine, Cummins 6cyl - QSB6.7-C FR91637" ),
				( "Date1", OlePropertySet.VarType.LpStr, "3/21/2008" ),
			] ) )
			.AddStream( "Config-0-Properties", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "PartNum", OlePropertySet.VarType.LpStr, "X000545" ),
			] ) )
			.AddStream( "Config-1-Properties", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "PartNum", OlePropertySet.VarType.LpStr, "MINING" ),
			] ) )
			.AddStream( "Config-2-Properties", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "PartNum", OlePropertySet.VarType.LpStr, "X002623" ),
			] ) )
			.Build();
		File.WriteAllBytes( Path.Combine( dir, "old.SLDPRT" ), oldPart );

		byte[] newPart = new SyntheticOleBuilder()
			.AddStream( "PreviewPNG", TestKit.MinimalPng )
			.AddStream( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\temp\tmp engine 2.SLDPRT" ) )
			.AddStream( "\u0005DocumentSummaryInformation", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "PartNum", OlePropertySet.VarType.LpStr, "NEW-001" ),
			] ) )
			.Build();
		File.WriteAllBytes( Path.Combine( dir, "new.SLDPRT" ), newPart );

		byte[] oldAsm = new SyntheticOleBuilder()
			.AddStream( "PreviewPNG", TestKit.MinimalPng )
			.AddStream( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\temp\new.SLDPRT" ) )
			.Build();
		File.WriteAllBytes( Path.Combine( dir, "old.SLDASM" ), oldAsm );

		byte[] newAsm = new SyntheticOleBuilder()
			.AddStream( "PreviewPNG", TestKit.MinimalPng )
			.AddStream( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\temp\new.SLDPRT", @"C:\temp\old.SLDASM" ) )
			.Build();
		File.WriteAllBytes( Path.Combine( dir, "new.SLDASM" ), newAsm );

		File.WriteAllBytes( Path.Combine( dir, "asm.delta" ), "SYNTHETIC_DELTA_BINARY"u8.ToArray() );
		File.WriteAllBytes( Path.Combine( dir, "asm.signature" ), "SYNTHETIC_SIGNATURE_BINARY"u8.ToArray() );
	}

	private static string CustomPropsXml( params (string Name, string Value, string? Eval)[] props )
		=> "<Properties><propertySection name=\"UserDefinedProperties\">"
			+ string.Concat( props.Select( p =>
				$"<property name=\"{p.Name}\"><lpstr>{p.Value}</lpstr>"
				+ ( p.Eval is null ? "" : $"<FPVals><lpstr>{p.Eval}</lpstr></FPVals>" )
				+ "</property>" ) )
			+ "</propertySection></Properties>";

	private static void EnsureKitBot( string dir )
	{
		if( Directory.Exists( dir ) && Directory.GetFiles( dir, "*.SLD*" ).Length >= 9 )
			return;
		Directory.CreateDirectory( dir );

		foreach( string p in (string[])[ .. ScrewAndNutsParts, .. ShaftParts, "KB-26014_ Battery Access Panel_1.SLDPRT" ] )
			WriteModernSwFile( dir, p );

		WriteModernSwFile( dir, ScrewAndNutsAssembly, refs: ScrewAndNutsParts );
		WriteModernSwFile( dir, ShaftAssembly, refs: ShaftParts );
		WriteModernSwFile( dir, "Kitbot2026withBumpers(2).SLDASM", refs: [ "KB-26014_ Battery Access Panel_1.SLDPRT" ] );

		string topXml = CustomPropsXml(
			( "Description", "Top KitBot Assembly", null ),
			( "Nomenclature", "KitBot", null ),
			( "Part Number", "$PRPSHEET:\"SW-File Name\"", "Kitbot 2026" ),
			( "Source", "REV/AndyMark", null ) );
		WriteModernSwFile( dir, "0_Kitbot2026withBumpers.SLDASM",
			refs: [ "Kitbot2026withBumpers(2).SLDASM" ], selfSavedName: "Kitbot2026withBumpers.SLDASM",
			treeAllFiles: [ "0_Kitbot2026withBumpers.SLDASM", "Kitbot2026withBumpers(2).SLDASM", "KB-26014_ Battery Access Panel_1.SLDPRT" ],
			customXml: topXml );
	}

	private static void WriteModernSwFile(
		string dir, string fileName, string[]? refs = null, string? selfSavedName = null,
		string[]? treeAllFiles = null, string? customXml = null )
	{
		const string infoXml =
			"<ISolidWorksInformation><property name=\"SW-Configuration Name\"><lpstr>Default</lpstr></property></ISolidWorksInformation>";
		string defaultCustom = CustomPropsXml( ( "Description", fileName, null ), ( "Part Number", "SW-PN", "Kitbot 2026" ) );
		List<byte[]> chunks =
		[
			Chunk( "PreviewPNG", TestKit.MinimalPng ),
			Chunk( "docProps/ISolidWorksInformation.xml", infoXml ),
			Chunk( "docProps/custom.xml", customXml ?? defaultCustom ),
		];

		if( refs is { Length: > 0 } )
		{
			string[] allPaths = [ $@"C:\KitBot\{selfSavedName ?? fileName}", .. refs.Select( r => $@"C:\KitBot\{r}" ) ];
			chunks.Add( Chunk(
				"SwDocContentMgr/SwDocContentMgrInfo", Encoding.Unicode.GetBytes( string.Join( "\0", allPaths ) + "\0" ) ) );
			string[] treeItems = treeAllFiles ?? [ fileName, .. refs ];
			string treeXml = "<COMPINSTANCETREE>"
				+ string.Concat( treeItems.Select( f => $"<swFile swPath=\"C:\\KitBot\\{f}\" />" ) )
				+ "</COMPINSTANCETREE>";
			chunks.Add( Chunk( "swXmlContents/COMPINSTANCETREE", treeXml ) );
		}
		File.WriteAllBytes( Path.Combine( dir, fileName ), Container( [ .. chunks ] ) );
	}
}

/// <summary>A [Fact] that is skipped unless the (gitignored) SolidWorks 2026 KitBot samples are present.</summary>
public sealed class KitBotFactAttribute : FactAttribute
{
	public KitBotFactAttribute()
	{
		if( !SwSamples.HasKitBot )
			Skip = $"support_files/{SwSamples.KitBotFolder} is not present (it is gitignored)";
	}
}

/// <summary>A [Fact] that is skipped unless the (gitignored) legacy SolidWorks support_files binaries are present.</summary>
public sealed class RealSupportFilesFactAttribute : FactAttribute
{
	public RealSupportFilesFactAttribute()
	{
		if( SwSamples.RealRoot is null ) {
			this.Skip = "support_files/ real sample binaries (old.SLDPRT, old.SLDASM, new.SLDASM) are not present (gitignored).";
		}
	}
}

/// <summary>SolidWorks 2014-and-earlier files (OLE compound files), from the tracked samples.</summary>
public class SwFileReaderOleTests
{
	private readonly SwFileReader _reader = new();

	[Fact]
	public void OldSamples_AreOleContainers()
	{
		foreach( string name in new[] { "old.SLDPRT", "old.SLDASM", "new.SLDPRT", "new.SLDASM" } )
			Assert.Equal( SwStreamStore.ContainerFormat.Ole, SwStreamStore.Open( SwSamples.Old( name ) ).Format );
	}

	[Fact]
	public void ConfigurationNames_ComeFromTheConfigurationHeader()
	{
		var names = SwFileReader.ConfigurationNames( SwStreamStore.Open( SwSamples.Old( "old.SLDPRT" ) ), [ 0, 1, 2 ] );
		Assert.Equal( "X000545", names[ 0 ] );
		Assert.Equal( "Mining Edition", names[ 1 ] );
		Assert.Equal( "X002623", names[ 2 ] );
	}

	[Fact]
	public void FileProperties_AreReadFromTheSummaryPropertySet()
	{
		var file = SwSamples.FileProps( _reader, SwSamples.Old( "old.SLDPRT" ) );
		Assert.Equal( "text", file[ "PartNum" ].Item3 );
		Assert.Equal( "X000545", file[ "PartNum" ].Item4 );
		Assert.Equal( "Engine, Cummins 6cyl - QSB6.7-C FR91637", file[ "Description" ].Item4 );
		Assert.Equal( "3/21/2008", file[ "Date1" ].Item4 );
	}

	[Fact]
	public void ConfigurationProperties_CarryTheConfigurationName()
	{
		var props = _reader.GetProperties( SwSamples.Old( "old.SLDPRT" ) )!;
		Assert.Equal( [ "", "Mining Edition", "X000545", "X002623" ], props.Select( p => p.Item1 ).Distinct().Order() );
		Assert.Contains( props, p => p.Item1 == "X000545" && p.Item2 == "PartNum" && (string)p.Item4 == "X000545" );
	}

	[Fact]
	public void References_ComeFromHeader2_WithoutTheDocumentItself()
	{
		Assert.Equal( [ [ "new.SLDPRT", @"C:\temp\new.SLDPRT" ] ], _reader.GetDependencies( SwSamples.Old( "old.SLDASM" ) )! );
		Assert.Equal( [ "new.SLDPRT", "old.SLDASM" ],
			_reader.GetDependencies( SwSamples.Old( "new.SLDASM" ) )!.Select( d => d[ 0 ] ).Order() );
	}

	[Fact]
	public void NonSolidWorksFiles_ReturnNull()
	{
		Assert.Null( _reader.GetDependencies( SwSamples.Old( "asm.delta" ) ) );
		Assert.Null( _reader.GetProperties( SwSamples.Old( "asm.delta" ) ) );
	}

	[Fact]
	public void MissingFile_Throws_UnlessNoInterrupt()
	{
		string missing = SwSamples.Old( "does-not-exist.SLDASM" );
		Assert.ThrowsAny<IOException>( () => _reader.GetDependencies( missing ) );
		Assert.Null( _reader.GetDependencies( missing, noInterrupt: true ) );
	}
}

/// <summary>SolidWorks 2015+ files (chunk container), from the SolidWorks 2026 KitBot samples.</summary>
public class SwFileReaderModernTests
{
	private const string Shaft = SwSamples.ShaftAssembly;
	private const string TopAssembly = "0_Kitbot2026withBumpers.SLDASM";
	private readonly SwFileReader _reader = new();

	[KitBotFact]
	public void Samples_AreModernContainers()
		=> Assert.Equal( SwStreamStore.ContainerFormat.Modern, SwStreamStore.Open( SwSamples.KitBot( Shaft ) ).Format );

	[KitBotFact]
	public void References_AreTheDirectComponents_WithoutTheDocumentItself()
	{
		var deps = _reader.GetDependencies( SwSamples.KitBot( Shaft ) )!;
		Assert.Equal( SwSamples.ShaftParts, deps.Select( d => d[ 0 ] ).Order() );
		Assert.All( deps, d => Assert.EndsWith( @"\" + d[ 0 ], d[ 1 ] ) );
	}

	[KitBotFact]
	public void RenamedTopAssembly_ListsItsSubassemblies_NotItself()
	{
		var deps = _reader.GetDependencies( SwSamples.KitBot( TopAssembly ) )!;
		Assert.NotEmpty( deps );
		Assert.DoesNotContain( deps, d => d[ 0 ].Equals( "Kitbot2026withBumpers.SLDASM", StringComparison.OrdinalIgnoreCase ) );
		Assert.Contains( deps, d => d[ 0 ] == "Kitbot2026withBumpers(2).SLDASM" );
	}

	[KitBotFact]
	public void FileProperties_UseTheEvaluatedValues()
	{
		var file = SwSamples.FileProps( _reader, SwSamples.KitBot( TopAssembly ) );
		Assert.Equal( [ "Description", "Nomenclature", "Part Number", "Source" ], file.Keys.Order() );
		Assert.Equal( "text", file[ "Part Number" ].Item3 );
		Assert.Equal( "Kitbot 2026", file[ "Part Number" ].Item4 );
	}

	[KitBotFact]
	public void SingleConfiguration_IsNamedAfterTheActiveConfiguration()
	{
		SwStreamStore store = SwStreamStore.Open( SwSamples.KitBot( "KB-26014_ Battery Access Panel_1.SLDPRT" ) );
		Assert.Equal( "Default", SwFileReader.ConfigurationNames( store, [ 0 ] )[ 0 ] );
	}

	[KitBotFact]
	public void EveryAssembly_HasReferences_AndNoneReferencesItself()
	{
		string[] assemblies = Directory.GetFiles( Path.Combine( SwSamples.Root!, SwSamples.KitBotFolder ), "*.SLDASM" );
		Assert.NotEmpty( assemblies );
		foreach( string file in assemblies )
		{
			var deps = _reader.GetDependencies( file )!;
			Assert.True( deps.Count > 0, $"no references read from {Path.GetFileName( file )}" );
			Assert.DoesNotContain( deps, d => d[ 0 ].Equals( Path.GetFileName( file ), StringComparison.OrdinalIgnoreCase ) );
			_ = _reader.GetProperties( file );
		}
	}
}

/// <summary>The 2015+ chunk container, built by hand.</summary>
public class SwStreamStoreChunkTests
{
	internal static void U16( Span<byte> buf, int offset, ushort v )
		=> BinaryPrimitives.WriteUInt16LittleEndian( buf[ offset.. ], v );
	internal static void U32s( Span<byte> buf, params (int Offset, uint Value)[] pairs )
	{
		foreach( var (offset, value) in pairs )
			BinaryPrimitives.WriteUInt32LittleEndian( buf[ offset.. ], value );
	}

	internal static byte[] Chunk( string name, string utf8Content ) => Chunk( name, Encoding.UTF8.GetBytes( utf8Content ) );

	internal static byte[] Chunk( string name, byte[] content, bool corrupt = false )
	{
		using MemoryStream deflated = new();
		using( DeflateStream deflater = new( deflated, CompressionLevel.Optimal, leaveOpen: true ) )
			deflater.Write( content );
		byte[] payload = deflated.ToArray();

		byte[] encodedName = [ .. Encoding.ASCII.GetBytes( name ).Select( b => (byte)( ( b >> 4 ) | ( b << 4 ) ) ) ];
		byte[] chunk = new byte[ 26 + encodedName.Length + payload.Length ];
		new byte[] { 0x14, 0x00, 0x06, 0x00, 0x08, 0x00 }.CopyTo( chunk, 0 );
		U32s( chunk, ( 6, 0x7F667FDF ), ( 10, Crc32.HashToUInt32( content ) ^ ( corrupt ? 1u : 0u ) ),
			( 14, (uint)payload.Length ), ( 18, (uint)content.Length ), ( 22, (uint)encodedName.Length ) );
		encodedName.CopyTo( chunk, 26 );
		payload.CopyTo( chunk, 26 + encodedName.Length );
		return chunk;
	}

	internal static byte[] Container( params byte[][] chunks )
		=> [ 0x12, 0x34, 0x56, 0x78, 0x00, 0x00, 0x00, 0x04, .. chunks.SelectMany( c => c ) ];

	internal static SwStreamStore StoreFrom( params byte[][] chunks ) => SwStreamStore.FromBytes( Container( chunks ) );

	[Fact]
	public void DamagedCopies_AreSkipped_ForTheIntactOne()
	{
		byte[] good = "<Properties>the real one</Properties>"u8.ToArray();
		var store = StoreFrom(
			Chunk( "docProps/custom.xml", "stale copy, damaged"u8.ToArray(), corrupt: true ),
			Chunk( "docProps/custom.xml", good ),
			Chunk( "PreviewPNG", [ 0x89, 0x50, 0x4E, 0x47 ] ) );

		Assert.Equal( SwStreamStore.ContainerFormat.Modern, store.Format );
		Assert.Equal( good, store.Get( "docProps/custom.xml" ) );
		Assert.Equal( [ 0x89, 0x50, 0x4E, 0x47 ], store.Get( "PreviewPNG" ) );
		Assert.Null( store.Get( "swXmlContents/COMPINSTANCETREE" ) );
	}

	[Fact]
	public void AStreamWithOnlyDamagedCopies_IsMissing()
		=> Assert.Null( StoreFrom( Chunk( "Header2", [ 1, 2, 3, 4, 5, 6, 7, 8 ], corrupt: true ) ).Get( "Header2" ) );

	[Fact]
	public void InvalidDeflateBlockType_AndStaleEarlierCopies_ResolveNewestWithoutThrowing()
	{
		byte[] good = [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ];
		// Build a stale chunk whose payload begins with reserved DEFLATE BTYPE=11 (0x06),
		// which would otherwise trigger InvalidDataException in System.IO.Compression.
		byte[] badChunk = Chunk( "PreviewPNG", "stale bad payload"u8.ToArray() );
		int badPayloadOffset = 26 + "PreviewPNG".Length;
		badChunk[ badPayloadOffset ] = 0x06;

		var store = StoreFrom( badChunk, badChunk, Chunk( "PreviewPNG", good ) );
		Assert.Equal( good, store.Get( "PreviewPNG" ) );

		// Even when only invalid-BTYPE chunks exist, Get returns null cleanly.
		var onlyBad = StoreFrom( badChunk );
		Assert.Null( onlyBad.Get( "PreviewPNG" ) );
	}

	[Fact]
	public void UnknownBytes_AreNotAContainer()
		=> Assert.Equal( SwStreamStore.ContainerFormat.Unknown,
			SwStreamStore.FromBytes( "not a solidworks file at all"u8.ToArray() ).Format );
}

/// <summary>Saved preview images, read without SolidWorks.</summary>
public class SwPreviewTests
{
	private static void AssertHasPngPreview( string path )
	{
		byte[]? png = new SwFileReader().GetPreviewPng( path );
		Assert.NotNull( png );
		Assert.Equal( TestKit.PngHeader, png![ ..8 ] );
	}

	[Fact]
	public void OldFiles_HaveAPngPreview()
	{
		AssertHasPngPreview( SwSamples.Old( "old.SLDPRT" ) );
		AssertHasPngPreview( SwSamples.Old( "old.SLDASM" ) );
	}

	[KitBotFact]
	public void ModernFiles_HaveAPngPreview() => AssertHasPngPreview( SwSamples.KitBot( "0_Kitbot2026withBumpers.SLDASM" ) );

	[Fact]
	public void NonSolidWorksOrMissingFiles_HaveNoPreview()
	{
		SwFileReader reader = new();
		Assert.Null( reader.GetPreviewPng( SwSamples.Old( "asm.delta" ) ) );
		Assert.Null( reader.GetPreviewPng( SwSamples.Old( "missing.SLDPRT" ) ) );
	}
}

/// <summary>A committed SolidWorks version carries the file's preview, so every client can show it.</summary>
[Collection( SharedStateCollection.Name )]
public class VersionPreviewStagingTests
{
	[Fact]
	public void PreparedVersion_OfASolidWorksFile_IncludesItsPreview()
	{
		using Operations.ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.Lookups = OdooDefaults.Instance.Lookups with { RestrictTypes = false };
		HpEntry entry = new() { id = 1, windows_complete_name = @"root\Projects" };

		HpVersion part = OpCommitStaging.PrepareVersion( new HackFile( SwSamples.Old( "old.SLDPRT" ) ), entry, 1 )!;
		Assert.Equal( new SwFileReader().GetPreviewPng( SwSamples.Old( "old.SLDPRT" ) ), part.preview_image );
		HackFile sig = new( SwSamples.Old( "asm.signature" ) );
		Assert.Null( OpCommitStaging.PrepareVersion( sig, entry, 1 )!.preview_image );
	}
}

/// <summary>Hardening tests for OLE bounds/cycles, Unicode paths, MFC CString overflow, COM SAFEARRAY helpers, and DocMgr reset.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class SwHardeningTests : IDisposable
{
	private static readonly byte[] OleSig = [ 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 ];
	private readonly TempDir _dir = new( "sw-hard" );
	public void Dispose() => _dir.Dispose();

	private static byte[] InitOleHeader( int sectorCount, uint fatSectors, uint dirStart, uint difatStart, uint difatSectors )
	{
		byte[] data = new byte[ 512 * sectorCount ];
		OleSig.CopyTo( data, 0 );
		U16( data, 0x1E, 9 );
		U16( data, 0x20, 6 );
		U32s( data,
			( 0x2C, fatSectors ), ( 0x30, dirStart ), ( 0x38, 4096 ),
			( 0x3C, 0xFFFFFFFE ), ( 0x44, difatStart ), ( 0x48, difatSectors ) );
		for( int i = 0; i < 109; i++ )
			BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x4C + i * 4 ), 0xFFFFFFFF );
		return data;
	}

	[Fact]
	public void SwStreamStore_TruncatedOleHeader_ThrowsInvalidDataException_AndNoInterruptReturnsNull()
	{
		byte[] truncatedOle = [ .. OleSig, 0x00, 0x00 ];
		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes( truncatedOle ) );

		string path = _dir.WriteBytes( "short.SLDPRT", truncatedOle );
		SwFileReader reader = new();
		Assert.Throws<InvalidDataException>( () => reader.GetDependencies( path, noInterrupt: false ) );
		Assert.Null( reader.GetDependencies( path, noInterrupt: true ) );
	}

	[Fact]
	public void SwStreamStore_CyclicDifat_ThrowsInvalidDataExceptionWithoutOom()
	{
		byte[] data = InitOleHeader( sectorCount: 2, fatSectors: 200_000, dirStart: 0, difatStart: 0, difatSectors: 1_000_000 );
		U32s( data, ( 512 + 508, 0 ) );
		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes( data ) );
	}

	[Fact]
	public void SwStreamStore_OversizedStreamAndMiniSectorOverflow_ReturnNullWithoutThrowing()
	{
		byte[] data = InitOleHeader( sectorCount: 4, fatSectors: 1, dirStart: 1, difatStart: 0xFFFFFFFE, difatSectors: 0 );
		U32s( data, ( 0x4C, 0 ), ( 512, 0xFFFFFFFD ), ( 516, 0xFFFFFFFE ), ( 520, 0xFFFFFFFE ) );

		static void WriteDirEntry( Span<byte> entry, string name, byte type, uint left, uint right, uint child, uint start, uint size )
		{
			byte[] utf16 = Encoding.Unicode.GetBytes( name + "\0" );
			utf16.CopyTo( entry );
			U16( entry, 0x40, (ushort)utf16.Length );
			entry[ 0x42 ] = type;
			U32s( entry, ( 0x44, left ), ( 0x48, right ), ( 0x4C, child ), ( 0x74, start ), ( 0x78, size ) );
		}

		WriteDirEntry( data.AsSpan( 1024, 128 ), "Root Entry", 5, 0xFFFFFFFF, 0xFFFFFFFF, 1, 2, 0x80000040 );
		WriteDirEntry( data.AsSpan( 1152, 128 ), "HugeStream", 2, 0xFFFFFFFF, 2, 0xFFFFFFFF, 2, 0x80001000 );
		WriteDirEntry( data.AsSpan( 1280, 128 ), "BadMini", 2, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, 0x04000000, 16 );

		var store = SwStreamStore.FromBytes( data );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, store.Format );
		Assert.Null( store.Get( "HugeStream" ) );
		Assert.Null( store.Get( "BadMini" ) );
	}

	[Fact]
	public void SwStreamStore_Open_ReadsFileHeldWithReadWriteShare()
	{
		string path = _dir.WriteBytes( "locked.SLDPRT", Container( Chunk( "docProps/custom.xml", "<Properties />" ) ) );
		using FileStream cadLock = new( path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete );
		var store = SwStreamStore.Open( path );
		Assert.Equal( SwStreamStore.ContainerFormat.Modern, store.Format );
		Assert.Equal( "<Properties />", store.GetText( "docProps/custom.xml" ) );
	}

	[Fact]
	public void SwFileReader_PreservesNonLatin1UnicodePaths()
	{
		const string unicodeRef = @"C:\Projects\Robot – 2026\Śruba_łódź_部品_деталь.SLDPRT";
		byte[] contentMgrBytes = Encoding.Unicode.GetBytes( $"C:\\Projects\\Top.SLDASM\0{unicodeRef}\0" );
		SwStreamStore cmStore = StoreFrom( Chunk( "SwDocContentMgr/SwDocContentMgrInfo", contentMgrBytes ) );
		Assert.Equal( [ unicodeRef ], SwFileReader.GetReferences( cmStore, "Top.SLDASM" ) );

		byte[] header2Bytes = [ 0x01, 0x00, 0x00, 0x00, .. Encoding.Unicode.GetBytes( unicodeRef + "\0" ) ];
		Assert.Equal( [ unicodeRef ], SwFileReader.GetReferences( StoreFrom( Chunk( "Header2", header2Bytes ) ), "Top.SLDASM" ) );
	}

	[Fact]
	public void ConfigHeaderReader_CStringOverflow_DoesNotThrowArgumentOutOfRange()
	{
		byte[] payload =
		[
			0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00,
			0x00, 0x00, 0x00, 0x00, 0xFF, 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0x00, 0x00, 0x40,
		];
		Assert.Empty( ConfigHeaderReader.ReadNames(
			StoreFrom( Chunk( "_MO_VERSION_13000/stub", [ 1 ] ), Chunk( "Contents/CMgrHdr2", payload ) ) ) );
	}

	[Fact]
	public void SolidWorksUtil_DocMgr_SupportsExplicitOverrideAndLazyReset()
	{
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		try
		{
			SolidWorksUtil.Reset();
			ISwDocumentReader first = SolidWorksUtil.DocMgr;
			Assert.IsType<SwFileReader>( first );
			Assert.Same( first, SolidWorksUtil.DocMgr );

			SwFileReader explicitReader = new();
			SolidWorksUtil.DocMgr = explicitReader;
			Assert.Same( explicitReader, SolidWorksUtil.DocMgr );

			SolidWorksUtil.Reset();
			ISwDocumentReader afterReset = SolidWorksUtil.DocMgr;
			Assert.IsType<SwFileReader>( afterReset );
			Assert.NotSame( explicitReader, afterReset );
		}
		finally
		{
			SolidWorksUtil.DocMgr = prevDocMgr;
			SolidWorksUtil.Reset();
		}
	}
}

/// <summary>Exhaustive edge-case and binary-format robustness tests verifying SwFileReader replaces SwDocMgr.</summary>
public sealed class SwFileReaderRobustnessTests : IDisposable
{
	private readonly TempDir _dir = new( "sw-robust" );
	private readonly SwFileReader _reader = new();
	public void Dispose() => _dir.Dispose();

	[Theory]
	[InlineData( "part.SLDPRT", SwDocumentKind.Part )]
	[InlineData( "part.sldprt", SwDocumentKind.Part )]
	[InlineData( "assy.SLDASM", SwDocumentKind.Assembly )]
	[InlineData( "drawing.SLDDRW", SwDocumentKind.Drawing )]
	[InlineData( "notes.txt", SwDocumentKind.Unknown )]
	[InlineData( "", SwDocumentKind.Unknown )]
	[InlineData( null, SwDocumentKind.Unknown )]
	public void SwDocumentTypes_Of_ReturnsNativeSwDocumentKind( string? path, SwDocumentKind expected )
		=> Assert.Equal( expected, SwDocumentTypes.Of( path ) );

	[Fact]
	public void GetReferences_PreservesCaretInDirectoryName_WhileExcludingVirtualComponents()
	{
		byte[] bytes = SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk(
				"SwDocContentMgr/SwDocContentMgrInfo",
				Encoding.Unicode.GetBytes(
					@"C:\Vault\Rev^2\Top.SLDASM" + "\0" +
					@"C:\Vault\Rev^2\Bracket.SLDPRT" + "\0" +
					@"C:\Vault\Rev^2\VirtPart^Top.SLDPRT" + "\0" ) ) );
		var store = SwStreamStore.FromBytes( bytes );

		List<string> refs = SwFileReader.GetReferences( store, "Top.SLDASM" );
		Assert.Equal( [ @"C:\Vault\Rev^2\Bracket.SLDPRT" ], refs );
	}

	[Fact]
	public void GetReferences_FallbackAndStandaloneBehavior_ForSwDocContentMgrInfo()
	{
		// Empty/corrupt SwDocContentMgrInfo (no valid UTF-16 paths) falls back to Header2
		byte[] fallbackBytes = SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "SwDocContentMgr/SwDocContentMgrInfo", [ 0x00, 0x01, 0x02 ] ),
			SwStreamStoreChunkTests.Chunk( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\Fallback.SLDPRT" ) ) );
		Assert.Equal(
			[ @"C:\Vault\Fallback.SLDPRT" ],
			SwFileReader.GetReferences( SwStreamStore.FromBytes( fallbackBytes ), "Top.SLDASM" ) );

		// Valid standalone part (only self-path in SwDocContentMgrInfo) does NOT leak stale Header2 refs
		byte[] standaloneBytes = SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "SwDocContentMgr/SwDocContentMgrInfo", Encoding.Unicode.GetBytes( @"C:\Vault\Standalone.SLDPRT" + "\0" ) ),
			SwStreamStoreChunkTests.Chunk( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\Stale.SLDPRT" ) ) );
		Assert.Empty( SwFileReader.GetReferences( SwStreamStore.FromBytes( standaloneBytes ), "Standalone.SLDPRT" ) );
	}

	[Fact]
	public void Drawing_ReadsDependenciesAndFileProperties_AndSkipsConfigurationProperties()
	{
		string path = _dir.WriteBytes( "sheet.SLDDRW", SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "SwDocContentMgr/SwDocContentMgrInfo",
				Encoding.Unicode.GetBytes( @"C:\Vault\sheet.SLDDRW" + "\0" + @"C:\Vault\model.SLDASM" + "\0" ) ),
			SwStreamStoreChunkTests.Chunk( "docProps/custom.xml",
				"<Properties><propertySection name=\"UserDefinedProperties\"><property name=\"DrawnBy\"><lpstr>JJ</lpstr></property></propertySection></Properties>" ),
			SwStreamStoreChunkTests.Chunk( "docProps/Config-0-Properties.xml",
				"<Properties><propertySection name=\"UserDefinedProperties\"><property name=\"ShouldSkip\"><lpstr>No</lpstr></property></propertySection></Properties>" ) ) );

		Assert.Equal( [ [ "model.SLDASM", @"C:\Vault\model.SLDASM" ] ], _reader.GetDependencies( path ) );
		var props = _reader.GetProperties( path )!;
		var single = Assert.Single( props );
		Assert.Equal( ( "", "DrawnBy", "text", (object)"JJ" ), ( single.Item1, single.Item2, single.Item3, single.Item4 ) );
	}

	[Fact]
	public void MalformedCustomXml_FallsBackToOleDocumentSummaryInformation()
	{
		byte[] bytes = new SyntheticOleBuilder()
			.AddStream( "docProps/custom.xml", "<Properties><broken"u8.ToArray() )
			.AddStream( "\u0005DocumentSummaryInformation", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "FallbackProp", OlePropertySet.VarType.LpStr, "FromOle" ),
			] ) )
			.Build();

		var props = SwFileReader.ReadProperties( SwStreamStore.FromBytes( bytes ) );
		var p = Assert.Single( props );
		Assert.Equal( ( "", "FallbackProp", "text", (object)"FromOle" ), ( p.Configuration, p.Name, p.Type, p.Value ) );
	}

	[Fact]
	public void ModernXmlProperties_MapAllTypesIncludingNumericFileTimeAndFallbacks()
	{
		long ft = new DateTime( 2025, 06, 15, 12, 0, 0, DateTimeKind.Utc ).ToFileTimeUtc();
		string xml = $"""
			<Properties><propertySection name="UserDefinedProperties">
			  <property name="TextA"><lpstr>Hello</lpstr></property>
			  <property name="TextB"><lpwstr>World</lpwstr></property>
			  <property name="TextC"><bstr>BStrVal</bstr></property>
			  <property name="BoolYes"><bool>yes</bool></property>
			  <property name="BoolNegOne"><bool>-1</bool></property>
			  <property name="BoolFalse"><bool>no</bool></property>
			  <property name="DateIso"><date>2025-01-02T03:04:05Z</date></property>
			  <property name="FileTimeNumeric"><filetime>{ft}</filetime></property>
			  <property name="BadFileTime"><filetime>not-a-date</filetime></property>
			  <property name="IntVal"><i4>42</i4></property>
			  <property name="DecVal"><decimal>12.5</decimal></property>
			  <property name="BadNum"><r8>NaN</r8></property>
			</propertySection></Properties>
			""";
		var props = SwFileReader.ReadProperties( SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "docProps/custom.xml", xml ) ) ) ).ToDictionary( p => p.Name );

		Assert.Equal( ( "text", (object)"Hello" ), ( props[ "TextA" ].Type, props[ "TextA" ].Value ) );
		Assert.Equal( ( "text", (object)"World" ), ( props[ "TextB" ].Type, props[ "TextB" ].Value ) );
		Assert.Equal( ( "text", (object)"BStrVal" ), ( props[ "TextC" ].Type, props[ "TextC" ].Value ) );
		Assert.Equal( ( "yesno", (object)true ), ( props[ "BoolYes" ].Type, props[ "BoolYes" ].Value ) );
		Assert.Equal( ( "yesno", (object)true ), ( props[ "BoolNegOne" ].Type, props[ "BoolNegOne" ].Value ) );
		Assert.Equal( ( "yesno", (object)false ), ( props[ "BoolFalse" ].Type, props[ "BoolFalse" ].Value ) );
		Assert.Equal( "date", props[ "DateIso" ].Type );
		Assert.Equal( ( "date", (object)DateTime.FromFileTimeUtc( ft ) ), ( props[ "FileTimeNumeric" ].Type, props[ "FileTimeNumeric" ].Value ) );
		Assert.Equal( ( "", (object)"not-a-date" ), ( props[ "BadFileTime" ].Type, props[ "BadFileTime" ].Value ) );
		Assert.Equal( ( "number", (object)42m ), ( props[ "IntVal" ].Type, props[ "IntVal" ].Value ) );
		Assert.Equal( ( "number", (object)12.5m ), ( props[ "DecVal" ].Type, props[ "DecVal" ].Value ) );
		Assert.Equal( "", props[ "BadNum" ].Type );
	}

	[Fact]
	public void OleProperties_DecodeExtendedVarTypes_AndUnicodeCodePage1200()
	{
		DateTime oaDate = new( 2024, 3, 4, 0, 0, 0, DateTimeKind.Utc );
		DateTime ftDate = new( 2025, 7, 8, 9, 10, 0, DateTimeKind.Utc );
		byte[] stream = SyntheticOleBuilder.BuildOlePropertySet(
		[
			( "SignedByte", OlePropertySet.VarType.I1, (sbyte)-7 ),
			( "UnsignedByte", OlePropertySet.VarType.UI1, (byte)200 ),
			( "ShortVal", OlePropertySet.VarType.I2, (short)-123 ),
			( "UShortVal", OlePropertySet.VarType.UI2, (ushort)50000 ),
			( "IntVal", OlePropertySet.VarType.I4, -99 ),
			( "UIntVal", OlePropertySet.VarType.UI4, 3000000000u ),
			( "LongVal", OlePropertySet.VarType.I8, -5000000000L ),
			( "ULongVal", OlePropertySet.VarType.UI8, 9000000000UL ),
			( "FloatVal", OlePropertySet.VarType.R4, 1.5f ),
			( "DoubleVal", OlePropertySet.VarType.R8, 2.25 ),
			( "CurrencyVal", OlePropertySet.VarType.Cy, 123.4567m ),
			( "BoolVal", OlePropertySet.VarType.Bool, true ),
			( "DateVal", OlePropertySet.VarType.Date, oaDate ),
			( "FileTimeVal", OlePropertySet.VarType.FileTime, ftDate ),
			( "BStrVal", OlePropertySet.VarType.BStr, "Unicode_Śruba" ),
		], codePage: 1200 );

		byte[] container = new SyntheticOleBuilder().AddStream( "\u0005DocumentSummaryInformation", stream ).Build();
		var props = SwFileReader.ReadProperties( SwStreamStore.FromBytes( container ) ).ToDictionary( p => p.Name );

		Assert.Equal( -7m, props[ "SignedByte" ].Value );
		Assert.Equal( 200m, props[ "UnsignedByte" ].Value );
		Assert.Equal( -123m, props[ "ShortVal" ].Value );
		Assert.Equal( 50000m, props[ "UShortVal" ].Value );
		Assert.Equal( -99m, props[ "IntVal" ].Value );
		Assert.Equal( 3000000000m, props[ "UIntVal" ].Value );
		Assert.Equal( -5000000000m, props[ "LongVal" ].Value );
		Assert.Equal( 9000000000m, props[ "ULongVal" ].Value );
		Assert.Equal( 1.5m, props[ "FloatVal" ].Value );
		Assert.Equal( 2.25m, props[ "DoubleVal" ].Value );
		Assert.Equal( 123.4567m, props[ "CurrencyVal" ].Value );
		Assert.Equal( true, props[ "BoolVal" ].Value );
		Assert.Equal( oaDate, props[ "DateVal" ].Value );
		Assert.Equal( DateTimeKind.Utc, Assert.IsType<DateTime>( props[ "DateVal" ].Value ).Kind );
		Assert.Equal( ftDate, props[ "FileTimeVal" ].Value );
		Assert.Equal( DateTimeKind.Utc, Assert.IsType<DateTime>( props[ "FileTimeVal" ].Value ).Kind );
		Assert.Equal( ( "text", (object)"Unicode_Śruba" ), ( props[ "BStrVal" ].Type, props[ "BStrVal" ].Value ) );
	}

	[Fact]
	public void OlePropertySet_CodePage1252_DecodesWindowsAnsiCharacters()
	{
		// SyntheticOleBuilder writes CP1252 strings via Latin-1 bytes; 0x80='€', 0x97='—', 0x94='”' in Windows-1252.
		byte[] stream = SyntheticOleBuilder.BuildOlePropertySet(
		[
			( "AnsiText", OlePropertySet.VarType.LpStr, "\u0080100\u0097\u0094" ),
		], codePage: 1252 );

		List<(string Name, ushort VarType, object? Value)> props = OlePropertySet.ReadUserDefined( stream );
		(string Name, ushort VarType, object? Value) ansi = Assert.Single( props );
		Assert.Equal( "AnsiText", ansi.Name );
		Assert.Equal( "\u20AC100\u2014\u201D", ansi.Value );
	}

	[Fact]
	public void OlePropertySet_InvalidOaDateAndFileTime_ReturnNullWithoutThrowing()
	{
		byte[] stream = BuildOlePropertySetWithInvalidDates();
		Dictionary<string, object?> byName = OlePropertySet.ReadUserDefined( stream ).ToDictionary( p => p.Name, p => p.Value );
		Assert.True( byName.ContainsKey( "BadOaDate" ) );
		Assert.True( byName.ContainsKey( "BadFileTime" ) );
		Assert.Null( byName[ "BadOaDate" ] );
		Assert.Null( byName[ "BadFileTime" ] );
	}

	internal static byte[] BuildOlePropertySetWithInvalidDates()
	{
		DateTime sentinelOa = new( 2024, 3, 4, 5, 6, 7, DateTimeKind.Utc );
		DateTime sentinelFt = new( 2025, 7, 8, 9, 10, 11, DateTimeKind.Utc );
		byte[] stream = SyntheticOleBuilder.BuildOlePropertySet(
		[
			( "BadOaDate", OlePropertySet.VarType.Date, sentinelOa ),
			( "BadFileTime", OlePropertySet.VarType.FileTime, sentinelFt ),
		], codePage: 1252 );

		byte[] oaNeedle = new byte[ 8 ];
		BinaryPrimitives.WriteDoubleLittleEndian( oaNeedle, sentinelOa.ToOADate() );
		int oaPos = stream.AsSpan().IndexOf( oaNeedle );
		Assert.True( oaPos >= 0 );
		BinaryPrimitives.WriteDoubleLittleEndian( stream.AsSpan( oaPos, 8 ), double.NaN );

		byte[] ftNeedle = new byte[ 8 ];
		BinaryPrimitives.WriteInt64LittleEndian( ftNeedle, sentinelFt.ToFileTimeUtc() );
		int ftPos = stream.AsSpan().IndexOf( ftNeedle );
		Assert.True( ftPos >= 0 );
		BinaryPrimitives.WriteInt64LittleEndian( stream.AsSpan( ftPos, 8 ), -1L );

		return stream;
	}

	[Fact]
	public void SwStreamStore_FileBackedMode_StreamsModernAndOleContainersWithoutFullMemoryBuffer()
	{
		byte[] padding = new byte[ 80 * 1024 ];
		new Random( 42 ).NextBytes( padding );
		const string expectedXml = "<Properties><property name=\"PartNo\"><lpstr>BIG-ASM-01</lpstr></property></Properties>";
		byte[] modernBytes = SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "Body/LargePayload", padding ),
			SwStreamStoreChunkTests.Chunk( "docProps/custom.xml", expectedXml ) );

		string modernPath = _dir.WriteBytes( "large-modern.SLDASM", modernBytes );
		using( FileStream held = new( modernPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete ) )
		{
			SwStreamStore modernStore = SwStreamStore.Open( modernPath, inMemoryThresholdBytes: 1024 );
			Assert.True( modernStore.IsFileBacked );
			Assert.Equal( SwStreamStore.ContainerFormat.Modern, modernStore.Format );
			Assert.Equal( expectedXml, modernStore.GetText( "docProps/custom.xml" ) );
			Assert.Equal( padding, modernStore.Get( "Body/LargePayload" ) );
		}

		byte[] regularPayload = new byte[ 5000 ];
		for( int i = 0; i < regularPayload.Length; i++ )
			regularPayload[ i ] = (byte)( i & 0xFF );
		byte[] miniPayload = Encoding.UTF8.GetBytes( "small-mini-stream-payload" );
		byte[] zlbPayload = SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\StreamedRef.SLDPRT" );
		byte[] oleBytes = new SyntheticOleBuilder()
			.AddStream( "Contents/LargeRegular", regularPayload )
			.AddStream( "Contents/SmallMini", miniPayload )
			.AddZlbStream( "Header2", zlbPayload )
			.Build();

		string olePath = _dir.WriteBytes( "large-ole.SLDASM", oleBytes );
		SwStreamStore oleStore = SwStreamStore.Open( olePath, inMemoryThresholdBytes: 1024 );
		Assert.True( oleStore.IsFileBacked );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, oleStore.Format );
		Assert.Equal( regularPayload, oleStore.Get( "Contents/LargeRegular" ) );
		Assert.Equal( miniPayload, oleStore.Get( "Contents/SmallMini" ) );
		Assert.Equal( zlbPayload, oleStore.Get( "Header2" ) );
	}

	[Fact]
	public void OleZlbStreams_RoundTripValidPayload_AndRejectOversizedBomb()
	{
		byte[] expected = SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\ZlibRef.SLDPRT" );
		byte[] zlbOle = new SyntheticOleBuilder().AddZlbStream( "Header2", expected ).Build();
		Assert.Equal( expected, SwStreamStore.FromBytes( zlbOle ).Get( "Header2" ) );

		// >128 MiB compressed payload of zeros (~130 MiB uncompressed) stays tiny compressed (~130 KB)
		byte[] bombPayload = new byte[ 129 * 1024 * 1024 ];
		byte[] bombOle = new SyntheticOleBuilder().AddZlbStream( "Header2", bombPayload ).Build();
		Assert.Null( SwStreamStore.FromBytes( bombOle ).Get( "Header2" ) );
	}

	[Fact]
	public void ConfigurationNames_ResolveCutlistActiveAndFallbackNames()
	{
		var cutlistStore = SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "docProps/Config-0-Cutlist-Properties.xml",
				"<CutList><Configuration Name=\"Weldment-A\" /></CutList>" ) ) );
		Assert.Equal( "Weldment-A", SwFileReader.ConfigurationNames( cutlistStore, [ 0 ] )[ 0 ] );

		var activeStore = SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "docProps/ISolidWorksInformation.xml",
				"<ISolidWorksInformation><property name=\"SW-Configuration Name\"><lpstr>ActiveCfg</lpstr></property></ISolidWorksInformation>" ) ) );
		Assert.Equal( "ActiveCfg", SwFileReader.ConfigurationNames( activeStore, [ 0 ] )[ 0 ] );

		var emptyStore = SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "PreviewPNG", TestKit.MinimalPng ) ) );
		Assert.Equal( "Config-2", SwFileReader.ConfigurationNames( emptyStore, [ 2 ] )[ 2 ] );
	}

	[RealSupportFilesFact]
	public void RealSupportFiles_WhenPresentOnDisk_MatchExpectedMetadata()
	{
		Assert.NotNull( SwSamples.RealRoot );
		string oldPart = Path.Combine( SwSamples.RealRoot!, "old.SLDPRT" );
		string oldAsm = Path.Combine( SwSamples.RealRoot, "old.SLDASM" );
		string newAsm = Path.Combine( SwSamples.RealRoot, "new.SLDASM" );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, SwStreamStore.Open( oldPart ).Format );
		Assert.Equal( [ "X000545", "Mining Edition", "X002623" ],
			SwFileReader.ConfigurationNames( SwStreamStore.Open( oldPart ), [ 0, 1, 2 ] ).OrderBy( kv => kv.Key ).Select( kv => kv.Value ) );
		Assert.NotNull( _reader.GetPreviewPng( oldPart ) );
		Assert.Contains( _reader.GetDependencies( oldAsm )!, d => d[ 0 ] == "new.SLDPRT" );
		Assert.Contains( _reader.GetDependencies( newAsm )!, d => d[ 0 ] == "old.SLDASM" );
	}
}

/// <summary>Verifies SolidWorks format parser fallback warnings are emitted via <see cref="HackLogger"/>.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class SwFormatLoggingTests : IDisposable
{
	private readonly TempDir _logDir = new( "sw-format-log" );

	public SwFormatLoggingTests()
	{
		HackLogger.FlushAsync().GetAwaiter().GetResult();
		HackLogger.Configure( _logDir.Path, HackLogLevel.Warning, maxFileBytes: 64 * 1024, maxRetainedFiles: 2 );
	}

	public void Dispose()
	{
		TestKit.TryIgnore( () => HackLogger.FlushAsync().GetAwaiter().GetResult() );
		HackLogger.ResetToDefaults();
		_logDir.Dispose();
	}

	private string ReadLogs()
		=> string.Concat( Directory.GetFiles( _logDir.Path, "hackpdm-*.log" ).Select( File.ReadAllText ) );

	[Fact]
	public async Task OlePropertySet_InvalidDates_LogWarningsToHackLogger()
	{
		byte[] stream = SwFileReaderRobustnessTests.BuildOlePropertySetWithInvalidDates();
		_ = OlePropertySet.ReadUserDefined( stream );

		await HackLogger.FlushAsync();
		string logs = ReadLogs();
		Assert.Contains( "[OlePropertySet]", logs );
		Assert.Contains( "VT_DATE", logs );
		Assert.Contains( "VT_FILETIME", logs );
	}

	[Fact]
	public async Task ConfigHeaderReader_MalformedStream_LogsWarningToHackLogger()
	{
		byte[] badHeader = [ 0xFF, 0xFF, 0x01, 0x00, 0x02, 0x00, (byte)'A', (byte)'B', 0x01, 0x00, 0x00, 0x00 ];
		SwStreamStore store = StoreFrom(
			Chunk( "_MO_VERSION_12500/Header", [ 0 ] ),
			Chunk( "Contents/CMgrHdr2", badHeader ) );

		Assert.Empty( ConfigHeaderReader.ReadNames( store ) );

		await HackLogger.FlushAsync();
		string logs = ReadLogs();
		Assert.Contains( "[ConfigHeaderReader]", logs );
	}
}