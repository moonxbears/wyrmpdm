using System.Xml.Linq;

namespace HackPDM.Tests.Client;

/// <summary>Verifies bundled SVG file-type and status icons stay well-formed, consistent, opaque, and Direct2D-safe.</summary>
public sealed class IconAssetsTests
{
	private static readonly string[] Direct2DHazards = [ "transform-box", "bx:", "<image", "<filter", "<text" ];

	private static readonly string[] ExpectedStatuses = [ "cm", "co", "ds", "dt", "ft", "if", "lm", "lo", "nv", "ro" ];

	/// <summary>All 90 distinct file extensions observed in the production vault database.</summary>
	private static readonly string[] VaultDatabaseExtensions =
	[
		"3mf", "ai", "asmdot", "asmprp", "avi", "bak", "bas", "bat", "bd2", "bdf",
		"bmp", "btl", "cnc", "cs", "csproj", "csv", "cwr", "dat", "db", "dic",
		"doc", "docx", "dot", "drwdot", "dwg", "dxf", "eps", "gcode", "gif", "gz",
		"htm", "igs", "indd", "index", "jpg", "log", "m", "mdb", "mfc", "ods",
		"odt", "pdf", "png", "propdesc", "prtdot", "prtprp", "resx", "rpt", "settings", "sl3",
		"sla", "sldasm", "sldblk", "sldbomtbt", "slddrt", "slddrw", "sldedb", "sldedbold", "sldgtolfvt", "sldholtbt",
		"sldlfp", "sldmtnfvt", "sldprt", "sldpuntbt", "sldrevtbt", "sldsffvt", "sldtbt", "sldweldfvt", "sldwldtbt", "sln",
		"sqy", "stl", "stp", "suo", "svg", "swj", "swp", "sym", "tbox", "tif",
		"ttf", "txt", "wxm", "wxmx", "x_b", "x_t", "xls", "xlsx", "xml", "zip",
	];

	/// <summary>Relevant PDM, CAD, Odoo, Salesforce, HubSpot, and general file extensions.</summary>
	private static readonly string[] EcosystemAndGeneralExtensions =
	[
		"def_fi", "default_file",
		"drwprp", "edrw", "eprt", "easm", "swb", "step", "iges", "sat", "obj", "fbx", "gltf", "scad",
		"py", "po", "pot", "mo", "rst", "sql", "pgsql", "conf", "yaml", "yml", "json", "toml",
		"cls", "trigger", "apex", "page", "component", "cmp", "soql", "sosl",
		"hubl", "eml", "msg", "ics", "vcf",
		"ppt", "pptx", "vsd", "rtf", "md", "html", "css", "scss", "js", "ts", "ps1", "sh",
		"mp4", "mov", "mp3", "wav", "webp", "ico", "psd", "7z", "rar", "tar", "iso", "exe", "dll", "msi", "crt",
	];

	private static string AssetsDir()
	{
		for( DirectoryInfo? dir = new( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			string candidate = Path.Combine( dir.FullName, "Src", "HackPDM", "Assets" );
			if( Directory.Exists( candidate ) )
				return candidate;
		}
		throw new DirectoryNotFoundException( $"Could not locate Src/HackPDM/Assets above {AppContext.BaseDirectory}" );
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
		foreach( string code in ExpectedStatuses )
		{
			string path = Path.Combine( statusDir, $"{code}.svg" );
			Assert.True( File.Exists( path ), $"Missing status icon {code}.svg" );

			string xml = File.ReadAllText( path );
			Assert.DoesNotContain( "fill-opacity", xml, StringComparison.OrdinalIgnoreCase );
		}
	}

	[Fact]
	public void VaultDatabaseAndEcosystemExtensions_AllHaveBundledVectorIcons()
	{
		string iconsDir = Path.Combine( AssetsDir(), "Icons" );
		foreach( string ext in VaultDatabaseExtensions.Concat( EcosystemAndGeneralExtensions ) )
		{
			string path = Path.Combine( iconsDir, $"{ext}.svg" );
			Assert.True( File.Exists( path ), $"Missing vector icon {ext}.svg" );
		}
	}

	[Fact]
	public void LegacyDuplicateFoldersAndUnrelatedExoticIcons_AreRemoved()
	{
		string assets = AssetsDir();
		Assert.False( Directory.Exists( Path.Combine( assets, "ExtensionIcons" ) ) );
		Assert.False( Directory.Exists( Path.Combine( assets, "FolderIcons" ) ) );
		Assert.Empty( Directory.GetFiles( Path.Combine( assets, "StatusIcons" ), "*_640.png" ) );

		string iconsDir = Path.Combine( assets, "Icons" );
		foreach( string unrelated in new[] { "agda", "befunge", "cobol", "haskell", "idris", "lolcode", "nim", "prolog", "zig" } )
			Assert.False( File.Exists( Path.Combine( iconsDir, $"{unrelated}.svg" ) ) );
	}
}
