using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Presentation.FileManager;

/// <summary>
/// Pure-C# resolution and formatting of relative (breadcrumb/vault) and absolute paths for folders and entries.
/// Accepts explicit <c>vaultRoot</c> and <c>serverRoot</c> parameters with zero ambient static reads or disk I/O.
/// </summary>
public static class PathCopyRules
{
	private static readonly string[] s_mixedSeparators = [ PwaPaths.DirectorySeparator, "\\", "/" ];
	private static readonly char[] s_slashSeparators = [ '\\', '/' ];

	public static string? ResolveFolderRelativePath( string? treePath, IEnumerable<string?>? breadcrumbNames = null )
	{
		if( CollectSegments( breadcrumbNames ) is { Count: > 0 } trail ) {
			return string.Join( PwaPaths.NameSeparator, trail );
		}

		string[] segments = SplitSegments( treePath );
		return segments.Length > 0 ? string.Join( PwaPaths.NameSeparator, segments ) : null;
	}

	public static string? ResolveFolderAbsolutePath(
		string? treePath,
		IEnumerable<string?>? breadcrumbNames = null,
		string? vaultRoot = null,
		string? serverRoot = null )
	{
		if( string.IsNullOrWhiteSpace( vaultRoot ) ) {
			return null;
		}

		if( CollectSegments( breadcrumbNames ) is { Count: > 0 } trail ) {
			IEnumerable<string> belowRoot = trail.Count == 1 ? [] : trail.Skip( 1 );
			return CombineInsideVault( vaultRoot, belowRoot );
		}

		if( string.IsNullOrWhiteSpace( treePath ) ) {
			return null;
		}

		string[] segments = StripLeadingRoot( SplitSegments( treePath ), serverRoot );
		return CombineInsideVault( vaultRoot, segments );
	}

	public static string? ResolveEntryRelativePath(
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null,
		string? vaultRoot = null,
		string? serverRoot = null )
	{
		if( entry is null ) {
			return null;
		}

		string effectiveRoot = string.IsNullOrWhiteSpace( serverRoot ) ? PwaPaths.DefaultRoot : serverRoot.Trim();
		string rootName = FirstNonEmpty( breadcrumbNames )
			?? FirstSegment( currentFolderTreePath )
			?? effectiveRoot;

		if( entry.FullName is { Length: > 0 } fullName ) {
			if( entry.ReprType == EntryReprType.Local || Path.IsPathFullyQualified( fullName ) ) {
				if( TryExtractLocalSegments( fullName, vaultRoot ) is { Length: > 0 } localSegments ) {
					return string.Join( PwaPaths.NameSeparator, localSegments.Prepend( rootName ) );
				}
			} else {
				string[] segments = SplitSegments( fullName );
				if( segments.Length > 0 ) {
					return string.Join( PwaPaths.NameSeparator, segments );
				}
			}
		}

		if( entry.Name is { Length: > 0 } name ) {
			string? folder = ResolveFolderRelativePath( currentFolderTreePath, breadcrumbNames );
			return folder is { Length: > 0 } ? $"{folder}{PwaPaths.NameSeparator}{name}" : name;
		}

		return null;
	}

	public static string? ResolveEntryAbsolutePath(
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null,
		string? vaultRoot = null,
		string? serverRoot = null )
	{
		if( entry is null ) {
			return null;
		}

		string effectiveRoot = string.IsNullOrWhiteSpace( serverRoot ) ? PwaPaths.DefaultRoot : serverRoot.Trim();
		if( entry.FullName is { Length: > 0 } fullName ) {
			if( Path.IsPathFullyQualified( fullName ) ) {
				return PwaPaths.TryFullPath( fullName );
			}

			if( entry.ReprType != EntryReprType.Local && !string.IsNullOrWhiteSpace( vaultRoot ) ) {
				string[] segments = SplitSegments( fullName );
				if( segments.Length > 0 ) {
					string? customRoot = FirstNonEmpty( breadcrumbNames ) ?? FirstSegment( currentFolderTreePath );
					IEnumerable<string> relativeSegments = customRoot is not null
						&& !string.Equals( customRoot, effectiveRoot, StringComparison.OrdinalIgnoreCase )
						&& string.Equals( segments[ 0 ], customRoot, StringComparison.OrdinalIgnoreCase )
						? segments.Skip( 1 )
						: StripLeadingRoot( segments, effectiveRoot );
					if( CombineInsideVault( vaultRoot, relativeSegments ) is { Length: > 0 } resolved ) {
						return resolved;
					}
				}
			}
		}

		if( LocalFileWriter.IsSingleSafeFileName( entry.Name )
			&& ResolveFolderAbsolutePath( currentFolderTreePath, breadcrumbNames, vaultRoot, serverRoot ) is { Length: > 0 } folderAbs ) {
			return Path.Combine( folderAbs, entry.Name );
		}

		return null;
	}

	public static string? FormatEntryPaths(
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null,
		string? vaultRoot = null,
		string? serverRoot = null )
	{
		ArgumentNullException.ThrowIfNull( entries );
		if( entries.Count == 0 ) {
			return null;
		}

		List<string> paths = new( entries.Count );
		for( int i = 0; i < entries.Count; i++ ) {
			string? resolved = absolute
				? ResolveEntryAbsolutePath( entries[ i ], currentFolderTreePath, breadcrumbNames, vaultRoot, serverRoot )
				: ResolveEntryRelativePath( entries[ i ], currentFolderTreePath, breadcrumbNames, vaultRoot, serverRoot );
			if( !string.IsNullOrWhiteSpace( resolved ) ) {
				paths.Add( resolved );
			}
		}

		return paths.Count == 0 ? null : string.Join( Environment.NewLine, paths );
	}

	public static bool CanCopyEntryPaths(
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null,
		string? vaultRoot = null,
		string? serverRoot = null )
	{
		ArgumentNullException.ThrowIfNull( entries );
		for( int i = 0; i < entries.Count; i++ ) {
			string? resolved = absolute
				? ResolveEntryAbsolutePath( entries[ i ], currentFolderTreePath, breadcrumbNames, vaultRoot, serverRoot )
				: ResolveEntryRelativePath( entries[ i ], currentFolderTreePath, breadcrumbNames, vaultRoot, serverRoot );
			if( !string.IsNullOrWhiteSpace( resolved ) ) {
				return true;
			}
		}
		return false;
	}

	private static string? CombineInsideVault( string vaultRoot, IEnumerable<string> relativeSegments )
	{
		if( string.IsNullOrWhiteSpace( vaultRoot ) || !Path.IsPathFullyQualified( vaultRoot ) ) {
			return null;
		}

		string normalizedRoot = Path.TrimEndingDirectorySeparator( PwaPaths.TryFullPath( vaultRoot ) );
		List<string> safeSegments = [];
		foreach( string seg in relativeSegments ) {
			if( string.IsNullOrWhiteSpace( seg ) ) {
				continue;
			}
			if( seg is "." or ".." || seg.IndexOfAny( s_slashSeparators ) >= 0 || Path.IsPathRooted( seg ) ) {
				return null;
			}
			safeSegments.Add( seg );
		}

		if( safeSegments.Count == 0 ) {
			return normalizedRoot;
		}

		string combined = Path.Combine( [ normalizedRoot, .. safeSegments ] );
		string normalizedTarget = Path.TrimEndingDirectorySeparator( PwaPaths.TryFullPath( combined ) );
		string prefix = normalizedRoot.EndsWith( Path.DirectorySeparatorChar )
			? normalizedRoot
			: normalizedRoot + Path.DirectorySeparatorChar;
		return string.Equals( normalizedTarget, normalizedRoot, PwaPaths.PathComparison )
			|| normalizedTarget.StartsWith( prefix, PwaPaths.PathComparison )
			? normalizedTarget
			: null;
	}

	private static string[]? TryExtractLocalSegments( string localPath, string? vaultRoot )
	{
		if( string.IsNullOrWhiteSpace( vaultRoot )
			|| !Path.IsPathFullyQualified( localPath )
			|| !Path.IsPathFullyQualified( vaultRoot ) ) {
			return null;
		}

		string normalizedRoot = Path.TrimEndingDirectorySeparator( PwaPaths.TryFullPath( vaultRoot ) );
		string normalizedLocal = Path.TrimEndingDirectorySeparator( PwaPaths.TryFullPath( localPath ) );
		if( string.Equals( normalizedLocal, normalizedRoot, PwaPaths.PathComparison ) ) {
			return [];
		}

		string prefix = normalizedRoot.EndsWith( Path.DirectorySeparatorChar )
			? normalizedRoot
			: normalizedRoot + Path.DirectorySeparatorChar;
		if( !normalizedLocal.StartsWith( prefix, PwaPaths.PathComparison ) ) {
			return null;
		}

		string relative = normalizedLocal[ prefix.Length.. ];
		return relative.Split( s_slashSeparators, StringSplitOptions.RemoveEmptyEntries );
	}

	private static string[] StripLeadingRoot( string[] segments, string? serverRoot )
	{
		if( segments.Length == 0 ) {
			return segments;
		}
		string configured = string.IsNullOrWhiteSpace( serverRoot ) ? PwaPaths.DefaultRoot : serverRoot.Trim();
		if( string.Equals( segments[ 0 ], configured, StringComparison.OrdinalIgnoreCase )
			|| string.Equals( segments[ 0 ], PwaPaths.DefaultRoot, StringComparison.OrdinalIgnoreCase ) ) {
			return segments[ 1.. ];
		}
		return segments;
	}

	private static List<string>? CollectSegments( IEnumerable<string?>? names )
	{
		if( names is null ) {
			return null;
		}
		List<string> result = [];
		foreach( string? name in names ) {
			if( !string.IsNullOrEmpty( name ) ) {
				result.Add( name );
			}
		}
		return result;
	}

	private static string[] SplitSegments( string? path )
	{
		return string.IsNullOrWhiteSpace( path )
			? []
			: path.Split( s_mixedSeparators, StringSplitOptions.RemoveEmptyEntries );
	}

	private static string? FirstNonEmpty( IEnumerable<string?>? names )
	{
		if( names is null ) {
			return null;
		}
		foreach( string? name in names ) {
			if( !string.IsNullOrEmpty( name ) ) {
				return name;
			}
		}
		return null;
	}

	private static string? FirstSegment( string? path )
	{
		string[] segments = SplitSegments( path );
		return segments.Length > 0 ? segments[ 0 ] : null;
	}
}