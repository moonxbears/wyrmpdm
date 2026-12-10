using System.Xml.Linq;

namespace HackPDM.Tests.Client;

/// <summary>Verifies bundled SVG file-type and status icons stay well-formed, consistent, opaque, and Direct2D-safe.</summary>
public sealed class IconAssetsTests
{
	private static readonly string[] Direct2DHazards = [ "transform-box", "bx:", "<image", "<filter", "<text" ];

	private static readonly string[] ExpectedStatuses = [ "cm", "co", "dt", "ft", "if", "lm", "lo", "nv", "ro" ];

	/// <summary>All 85 active production database file extensions pinned for the Lite kernel icon set.</summary>
	private static readonly string[] LiteDatabaseExtensions =
	[
		"3mf", "ai", "asmdot", "asmprp", "avi", "bas", "bat", "bmp", "btl", "cnc",
		"cs", "csproj", "csv", "cwr", "dat", "db", "dic", "doc", "docx", "dot",
		"drwdot", "dwg", "dxf", "edrw", "eps", "gcode", "gif", "gz", "htm", "igs",
		"indd", "index", "jpg", "ldb", "log", "m", "mdb", "ods", "odt", "pdf",
		"png", "propdesc", "prtdot", "prtprp", "ps", "resx", "rpt", "settings", "sla", "sldasm",
		"sldblk", "sldbomtbt", "slddrt", "slddrw", "sldedb", "sldedbold", "sldgtolfvt", "sldholtbt", "sldlfp", "sldmtnfvt",
		"sldprt", "sldpuntbt", "sldrevtbt", "sldsffvt", "sldtbt", "sldweldfvt", "sldwldtbt", "sln", "sqy", "suo",
		"svg", "swp", "sym", "tbox", "tif", "ttf", "txt", "wxm", "wxmx", "x_b",
		"x_t", "xls", "xlsx", "xml", "zip",
	];

	private static string AssetsDir()
	{
		for( DirectoryInfo? dir = new( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			string candidate = Path.Combine( dir.FullName, "Src", "HackPDM.UI.Kernel", "Assets" );
			if( Directory.Exists( candidate ) )
				return candidate;
		}
		throw new DirectoryNotFoundException( $"Could not locate Src/HackPDM.UI.Kernel/Assets above {AppContext.BaseDirectory}" );
	}

	[Fact]
	public void AllBundledSvgIcons_AreConsistent24x24WellFormedAndDirect2DSafe()
	{
		string assets = AssetsDir();
		string[] fileIcons = Directory.GetFiles( Path.Combine( assets, "Icons" ), "*.svg" );
		string[] statusIcons = Directory.GetFiles( Path.Combine( assets, "StatusIcons" ), "*.svg" );
		Assert.NotEmpty( fileIcons );
		Assert.NotEmpty( statusIcons );

		foreach( string file in fileIcons )
		{
			string xml = File.ReadAllText( file );
			XDocument doc = XDocument.Parse( xml );
			Assert.Equal( "svg", doc.Root?.Name.LocalName );
			Assert.Equal( "0 0 24 24", doc.Root?.Attribute( "viewBox" )?.Value );
			foreach( string hazard in Direct2DHazards )
				Assert.DoesNotContain( hazard, xml, StringComparison.OrdinalIgnoreCase );
		}

		foreach( string file in statusIcons )
		{
			string xml = File.ReadAllText( file );
			XDocument doc = XDocument.Parse( xml );
			Assert.Equal( "svg", doc.Root?.Name.LocalName );
			Assert.Equal( "0 0 16 16", doc.Root?.Attribute( "viewBox" )?.Value );
			foreach( string hazard in Direct2DHazards )
				Assert.DoesNotContain( hazard, xml, StringComparison.OrdinalIgnoreCase );
		}
	}

	[Fact]
	public void SlddrwIcon_RendersFilledPaperSheetBehindDrawingViews()
	{
		string path = Path.Combine( AssetsDir(), "Icons", "slddrw.svg" );
		XDocument doc = XDocument.Load( path );
		XElement? sheetRect = doc.Descendants()
			.FirstOrDefault( e => e.Name.LocalName == "rect" );
		Assert.NotNull( sheetRect );
		string? fill = sheetRect.Attribute( "fill" )?.Value;
		Assert.False( string.IsNullOrWhiteSpace( fill ) );
		Assert.NotEqual( "none", fill, StringComparer.OrdinalIgnoreCase );
	}

	[Fact]
	public void StatusIcons_CoverAllOverlayStates_OpaqueAndSquare()
	{
		string statusDir = Path.Combine( AssetsDir(), "StatusIcons" );
		string[] statusFiles = Directory.GetFiles( statusDir, "*.svg" );
		Assert.Equal( 9, statusFiles.Length );
		Assert.False( File.Exists( Path.Combine( statusDir, "ds.svg" ) ), "Dead status icon ds.svg should be deleted" );

		foreach( string code in ExpectedStatuses )
		{
			string path = Path.Combine( statusDir, $"{code}.svg" );
			Assert.True( File.Exists( path ), $"Missing status icon {code}.svg" );

			string xml = File.ReadAllText( path );
			Assert.DoesNotContain( "fill-opacity", xml, StringComparison.OrdinalIgnoreCase );
		}
	}

	[Fact]
	public void LiteDatabaseExtensions_AndGenericFallback_AllHaveBundledVectorIcons()
	{
		string iconsDir = Path.Combine( AssetsDir(), "Icons" );
		foreach( string ext in LiteDatabaseExtensions.Append( "def_fi" ) )
		{
			string path = Path.Combine( iconsDir, $"{ext}.svg" );
			Assert.True( File.Exists( path ), $"Missing Lite DB vector icon {ext}.svg" );
		}
	}

	[Fact]
	public void LegacyDuplicateFoldersAndUnrelatedExoticIcons_AreRemoved()
	{
		string assets = AssetsDir();
		Assert.False( Directory.Exists( Path.Combine( assets, "ExtensionIcons" ) ) );
		Assert.False( Directory.Exists( Path.Combine( assets, "FolderIcons" ) ) );
		Assert.Empty( Directory.GetFiles( Path.Combine( assets, "StatusIcons" ), "*.png" ) );

		foreach( string dead in new[] { "delete_image_button.png", "loading.gif", "square_empty.png", "UnknownImage.png" } )
			Assert.False( File.Exists( Path.Combine( assets, dead ) ), $"Dead asset {dead} should be deleted" );

		string iconsDir = Path.Combine( assets, "Icons" );
		foreach( string unrelated in new[] { "agda", "befunge", "cobol", "haskell", "idris", "lolcode", "nim", "prolog", "zig" } )
			Assert.False( File.Exists( Path.Combine( iconsDir, $"{unrelated}.svg" ) ) );
	}
}
