using System.Globalization;

using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

internal static class PdmPathHelpers
{
	private const string VersionsSubfolder = "versions";

	public static string[] DirectorySegments( HackFile hack )
		=> PwaPaths.LocalSegments( hack.FullPath is { Length: > 0 } full ? Path.GetDirectoryName( full ) : hack.DirectoryName ) ?? [];

	public static string ServerWindowsName( HackFile hack )
		=> PwaPaths.ToServerName( [ .. DirectorySegments( hack ), hack.Name ?? "" ] );

	/// <summary>Extracts the sanitized vault-relative directory path for a version, or empty when at vault root or unsafe.</summary>
	public static string RelativeDirectoryFor( HpVersion version )
	{
		string relative = !string.IsNullOrEmpty( version.dir_id?.name )
			? PwaPaths.ToRelative( version.dir_id.name )
			: !string.IsNullOrEmpty( version.windows_complete_name )
				? PwaPaths.FolderOf( version.windows_complete_name )
				: !string.IsNullOrEmpty( version.WinPathway )
					? PwaPaths.ToRelative( Path.IsPathFullyQualified( version.WinPathway )
						? PwaPaths.ToServerDirectory( version.WinPathway ) : version.WinPathway )
					: "";
		return string.IsNullOrEmpty( relative ) || PwaPaths.ContainsTraversalSegment( relative )
			? ""
			: relative;
	}

	/// <summary>Unified versioned temp root: <c>{TemporaryPath}/versions/{rootVersionId}</c>.</summary>
	public static string VersionTempRoot( int rootVersionId )
	{
		string idSegment = Math.Max( 0, rootVersionId ).ToString( CultureInfo.InvariantCulture );
		string versionsRoot = Path.Combine( PdmConstants.TemporaryPath, VersionsSubfolder );
		return PwaPaths.ResolveInsideRoot( versionsRoot, idSegment, allowRoot: false )
			?? Path.Combine( versionsRoot, idSegment );
	}

	/// <summary>
	/// Unified versioned temp directory: <c>{TemporaryPath}/versions/{rootVersionId}/{relativeVaultSubpath}</c>.
	/// Pass <paramref name="rootVersionId"/> when staging a CAD assembly and its transitive dependencies under one shared root.
	/// </summary>
	public static string VersionTempDirectory( HpVersion version, int? rootVersionId = null )
	{
		string baseRoot = VersionTempRoot( rootVersionId ?? version.id ?? 0 );
		string relative = RelativeDirectoryFor( version );
		return string.IsNullOrEmpty( relative )
			? baseRoot
			: PwaPaths.ResolveInsideRoot( baseRoot, relative, allowRoot: true ) ?? baseRoot;
	}

	/// <summary>Unified versioned temp file path: <c>{TemporaryPath}/versions/{rootVersionId}/{relativeVaultSubpath}/{name}</c>.</summary>
	public static string? VersionTempFilePath( HpVersion version, int? rootVersionId = null )
		=> LocalFileWriter.IsSingleSafeFileName( version.name )
			? PwaPaths.ResolveInsideRoot( VersionTempDirectory( version, rootVersionId ), version.name, allowRoot: false )
			: null;
}
