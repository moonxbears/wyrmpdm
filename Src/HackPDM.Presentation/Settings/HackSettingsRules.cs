using System;
using System.Collections.Generic;
using System.IO;
using System.Security;

using HackPDM.Core.Primitives;

namespace HackPDM.Presentation.Settings;

/// <summary>Optional filesystem probe injected by hosts for symlink resolution while keeping Presentation rules pure.</summary>
public sealed record PathLinkProbe(
	Func<string, bool> PathExists,
	Func<string, string?> ResolveLinkTarget );

/// <summary>Pure WinUI-free folder path validation, overlap detection, and vault-change comparison rules (zero direct disk I/O).</summary>
public static class HackSettingsRules
{
	public const string OverlapErrorMessage = "temporary folder cannot be the same as, inside, or a parent of the PWA folder";

	public static bool IsValidDirectoryPath( string? path )
	{
		if( string.IsNullOrWhiteSpace( path ) || !Path.IsPathFullyQualified( path ) ) {
			return false;
		}
		try {
			_ = Path.GetFullPath( path );
			return true;
		} catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException ) {
			return false;
		}
	}

	public static string NormalizeDirectoryPath( string path, PathLinkProbe? linkProbe = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		string fullPath = Path.GetFullPath( path );
		string resolved = linkProbe is null
			? fullPath
			: ResolveExistingSymlinkPrefix( fullPath, linkProbe, depth: 0 );
		return Path.TrimEndingDirectorySeparator( resolved );
	}

	public static bool ArePathsOverlapping( string pwaPath, string tempPath, PathLinkProbe? linkProbe = null )
	{
		if( !IsValidDirectoryPath( pwaPath ) || !IsValidDirectoryPath( tempPath ) ) {
			return false;
		}
		string normPwa = NormalizeDirectoryPath( pwaPath, linkProbe );
		string normTemp = NormalizeDirectoryPath( tempPath, linkProbe );
		return IsSameOrInside( normTemp, normPwa ) || IsSameOrInside( normPwa, normTemp );
	}

	public static (string PwaPath, string TempPath, List<string> Errors) ValidateFolders(
		string? rawPwaPath,
		string? rawTempPath,
		PathLinkProbe? linkProbe = null )
	{
		string pwa = rawPwaPath?.Trim() ?? string.Empty;
		string temp = rawTempPath?.Trim() ?? string.Empty;
		List<string> errors = [];

		bool pwaValid = IsValidDirectoryPath( pwa );
		bool tempValid = IsValidDirectoryPath( temp );
		if( !pwaValid ) {
			errors.Add( "invalid pwa directory path" );
		}
		if( !tempValid ) {
			errors.Add( "invalid temporary directory path" );
		}
		if( pwaValid && tempValid && ArePathsOverlapping( pwa, temp, linkProbe ) ) {
			errors.Add( OverlapErrorMessage );
		}

		return (pwa, temp, errors);
	}

	public static bool HasVaultPathChanged( string? previousPwa, string newPwa, PathLinkProbe? linkProbe = null )
	{
		string prev = previousPwa?.Trim() ?? string.Empty;
		string next = newPwa.Trim();
		if( prev.Length == 0 ) {
			return next.Length > 0;
		}
		return !string.Equals(
			NormalizeOrTrim( prev, linkProbe ),
			NormalizeOrTrim( next, linkProbe ),
			PwaPaths.PathComparison );
	}

	private static string NormalizeOrTrim( string path, PathLinkProbe? linkProbe )
	{
		return IsValidDirectoryPath( path )
			? NormalizeDirectoryPath( path, linkProbe )
			: Path.TrimEndingDirectorySeparator( path );
	}

	private static bool IsSameOrInside( string candidate, string root )
	{
		if( string.Equals( candidate, root, PwaPaths.PathComparison ) ) {
			return true;
		}
		string prefix = root.EndsWith( Path.DirectorySeparatorChar ) ? root : root + Path.DirectorySeparatorChar;
		return candidate.StartsWith( prefix, PwaPaths.PathComparison );
	}

	private static string ResolveExistingSymlinkPrefix( string fullPath, PathLinkProbe linkProbe, int depth )
	{
		if( depth >= 32 ) {
			return fullPath;
		}
		try {
			string? root = Path.GetPathRoot( fullPath );
			if( string.IsNullOrEmpty( root ) ) {
				return fullPath;
			}

			string[] segments = fullPath[ root.Length.. ].Split(
				[ Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ],
				StringSplitOptions.RemoveEmptyEntries );
			string current = root;
			for( int i = 0; i < segments.Length; i++ ) {
				string next = Path.Combine( current, segments[ i ] );
				if( TryResolve( () => linkProbe.ResolveLinkTarget( next ) ) is { } resolvedTarget ) {
					current = ResolveExistingSymlinkPrefix( Path.GetFullPath( resolvedTarget ), linkProbe, depth + 1 );
					continue;
				}
				if( !linkProbe.PathExists( next ) ) {
					current = Path.Combine( [ next, .. segments[ ( i + 1 ).. ] ] );
					break;
				}
				current = next;
			}
			return Path.GetFullPath( current );
		} catch( Exception ex ) when( IsRecoverablePathOrIoException( ex ) ) {
			return fullPath;
		}
	}

	private static string? TryResolve( Func<string?> probe )
	{
		try {
			return probe();
		} catch( Exception ex ) when( IsRecoverablePathOrIoException( ex ) ) {
			return null;
		}
	}

	private static bool IsRecoverablePathOrIoException( Exception ex )
		=> ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException;
}