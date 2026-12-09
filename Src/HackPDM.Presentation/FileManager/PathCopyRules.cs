using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Presentation.FileManager;

/// <summary>Pure-C# resolution and formatting of relative (breadcrumb/vault) and absolute paths for folders and entries.</summary>
public static class PathCopyRules
{
	private static readonly string[] MixedSeparators = [ PwaPaths.DirectorySeparator, "\\", "/" ];

	public static string? ResolveFolderRelativePath( string? treePath, IEnumerable<string?>? breadcrumbNames = null )
	{
		if( CollectSegments( breadcrumbNames ) is { Count: > 0 } trail )
			return string.Join( PwaPaths.NameSeparator, trail );

		string[] segments = SplitSegments( treePath );
		return segments.Length > 0 ? string.Join( PwaPaths.NameSeparator, segments ) : null;
	}

	public static string? ResolveFolderAbsolutePath( string? treePath, IEnumerable<string?>? breadcrumbNames = null )
	{
		if( string.IsNullOrWhiteSpace( PwaPaths.Vault ) )
			return null;

		if( CollectSegments( breadcrumbNames ) is { Count: > 0 } trail )
		{
			string serverPath = trail.Count == 1
				? PwaPaths.Root
				: PwaPaths.ToServerName( trail.Skip( 1 ) );
			return PwaPaths.ToAbsolute( serverPath );
		}

		return string.IsNullOrWhiteSpace( treePath ) ? null : PwaPaths.ToAbsolute( treePath );
	}

	public static string? ResolveEntryRelativePath(
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		if( entry is null )
			return null;

		string rootName = FirstNonEmpty( breadcrumbNames )
			?? FirstSegment( currentFolderTreePath )
			?? PwaPaths.Root;

		if( entry.FullName is { Length: > 0 } fullName )
		{
			if( entry.ReprType == EntryReprType.Local || Path.IsPathFullyQualified( fullName ) )
			{
				if( PwaPaths.LocalSegments( fullName ) is { Length: > 0 } localSegments )
					return string.Join( PwaPaths.NameSeparator, localSegments.Prepend( rootName ) );
			}
			else
			{
				string[] segments = SplitSegments( fullName );
				if( segments.Length > 0 )
					return string.Join( PwaPaths.NameSeparator, segments );
			}
		}

		if( entry.Name is { Length: > 0 } name )
		{
			string? folder = ResolveFolderRelativePath( currentFolderTreePath, breadcrumbNames );
			return folder is { Length: > 0 } ? $"{folder}{PwaPaths.NameSeparator}{name}" : name;
		}

		return null;
	}

	public static string? ResolveEntryAbsolutePath(
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		if( entry is null )
			return null;

		if( entry.FullName is { Length: > 0 } fullName )
		{
			if( Path.IsPathFullyQualified( fullName ) )
				return PwaPaths.TryFullPath( fullName );

			if( entry.ReprType != EntryReprType.Local )
			{
				string[] segments = SplitSegments( fullName );
				if( segments.Length > 0 )
				{
					string? customRoot = FirstNonEmpty( breadcrumbNames ) ?? FirstSegment( currentFolderTreePath );
					string serverPath = customRoot is not null
						&& !string.Equals( customRoot, PwaPaths.Root, StringComparison.OrdinalIgnoreCase )
						&& string.Equals( segments[ 0 ], customRoot, StringComparison.OrdinalIgnoreCase )
						? PwaPaths.ToServerName( segments.Skip( 1 ) )
						: fullName;
					if( PwaPaths.ToAbsolute( serverPath ) is { Length: > 0 } resolved )
						return resolved;
				}
			}
		}

		if( LocalFileWriter.IsSingleSafeFileName( entry.Name )
			&& ResolveFolderAbsolutePath( currentFolderTreePath, breadcrumbNames ) is { Length: > 0 } folderAbs )
		{
			return Path.Combine( folderAbs, entry.Name );
		}

		return null;
	}

	public static string? FormatEntryPaths(
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		if( entries.Count == 0 )
			return null;

		List<string> paths = new( entries.Count );
		for( int i = 0; i < entries.Count; i++ )
		{
			string? resolved = absolute
				? ResolveEntryAbsolutePath( entries[ i ], currentFolderTreePath, breadcrumbNames )
				: ResolveEntryRelativePath( entries[ i ], currentFolderTreePath, breadcrumbNames );
			if( !string.IsNullOrWhiteSpace( resolved ) )
				paths.Add( resolved );
		}

		return paths.Count == 0 ? null : string.Join( Environment.NewLine, paths );
	}

	public static bool CanCopyEntryPaths(
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		for( int i = 0; i < entries.Count; i++ )
		{
			string? resolved = absolute
				? ResolveEntryAbsolutePath( entries[ i ], currentFolderTreePath, breadcrumbNames )
				: ResolveEntryRelativePath( entries[ i ], currentFolderTreePath, breadcrumbNames );
			if( !string.IsNullOrWhiteSpace( resolved ) )
				return true;
		}
		return false;
	}

	private static List<string>? CollectSegments( IEnumerable<string?>? names )
	{
		if( names is null )
			return null;
		List<string> result = [];
		foreach( string? name in names )
		{
			if( !string.IsNullOrEmpty( name ) )
				result.Add( name );
		}
		return result;
	}

	private static string[] SplitSegments( string? path )
		=> string.IsNullOrWhiteSpace( path )
			? []
			: path.Split( MixedSeparators, StringSplitOptions.RemoveEmptyEntries );

	private static string? FirstNonEmpty( IEnumerable<string?>? names )
	{
		if( names is null )
			return null;
		foreach( string? name in names )
		{
			if( !string.IsNullOrEmpty( name ) )
				return name;
		}
		return null;
	}

	private static string? FirstSegment( string? path )
	{
		string[] segments = SplitSegments( path );
		return segments.Length > 0 ? segments[ 0 ] : null;
	}
}
