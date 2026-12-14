using System.Buffers;
using System.IO.Enumeration;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Queries;

/// <summary>Builds the directory tree shown in the file manager: Odoo folders merged with local-only folders (LoadAsync -> Shape).</summary>
public interface IQueryTree
{
	Task<DirectoryNode?> LoadAsync();
	Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default ) => LoadAsync();
	Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
		=> LoadAsync( progress, token );
}

public sealed class QueryTree : IQueryTree
{
	public Task<DirectoryNode?> LoadAsync() => LoadAsync( progress: null, includeDeleted: false, token: CancellationToken.None );

	public Task<DirectoryNode?> LoadAsync( bool includeDeleted, CancellationToken token = default )
		=> LoadAsync( progress: null, includeDeleted, token );

	public Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default )
		=> LoadAsync( progress, includeDeleted: false, token );

	public async Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
	{
		try
		{
			if( OdooDefaults.Instance.Lookups.HpDirectoryRoot is not HpDirectory remoteRoot )
				return null;

			string rootName = remoteRoot.name is { Length: > 0 } rn ? rn.Trim() : OdooDefaults.Instance.ServerRootName;

			progress?.Report( "Fetching folder structure from Odoo…" );
			Result<SubdirectoryDto> tree = await remoteRoot
				.GetSubdirectoriesAsync( withEntries: false, includeDeleted: includeDeleted, token: token )
				.ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			if( tree.Value is not { } remote )
			{
				HackLogger.Error( "DirectoryTree", $"Directory tree could not be read: {tree.Error}" );
				return null;
			}

			progress?.Report( "Merging local workspace folders…" );
			(HashSet<string> localPaths, bool rootExists) = LocalTreePathSet( HackDefaults.Instance.PwaPathAbsolute, rootName, token );
			return Shape( remote, rootName, localPaths, rootExists, token );
		}
		catch( OperationCanceledException )
		{
			throw;
		}
		catch( Exception exception )
		{
			HackLogger.Error( "DirectoryTree", $"Directory tree failed to load: {exception.Message}", exception );
			return null;
		}
	}

	/// <summary>Pure in-memory merge of remote directory hierarchy with scanned local folder paths.</summary>
	internal static DirectoryNode Shape(
		SubdirectoryDto remote, string rootName, IReadOnlySet<string> localPaths,
		bool rootExists, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		string resolvedRootName = !string.IsNullOrWhiteSpace( rootName )
			? rootName.Trim()
			: ( remote.Name is { Length: > 0 } rn ? rn.Trim() : OdooDefaults.Instance.ServerRootName );
		HashSet<string> remotePaths = new( StringComparer.OrdinalIgnoreCase );
		bool needsIgnoreCaseCopy = localPaths.Count > 0
			&& !( localPaths is HashSet<string> localSet && ReferenceEquals( localSet.Comparer, StringComparer.OrdinalIgnoreCase ) );
		HashSet<string>? localPathsIgnoreCase = needsIgnoreCaseCopy
			? new HashSet<string>( localPaths, StringComparer.OrdinalIgnoreCase )
			: null;

		DirectoryNode BuildRemote( SubdirectoryDto dir, string? parentPath )
		{
			string name = parentPath is null
				? resolvedRootName
				: ( dir.Name is { Length: > 0 } n ? n : PwaPaths.Root );
			string treePath = parentPath is null ? name : $"{parentPath}\\{name}";
			remotePaths.Add( treePath );

			bool existsLocally = parentPath is null
				? rootExists
				: ( localPaths.Contains( treePath ) || ( localPathsIgnoreCase is not null && localPathsIgnoreCase.Contains( treePath ) ) );
			DirectoryNode node = new( name, dir.Id )
			{
				ExistsLocally = existsLocally,
				IsDeleted = dir.IsDeleted,
			};
			foreach( SubdirectoryDto child in dir.Directories ) {
				node.Children.Add( BuildRemote( child, treePath ) );
			}
			return node;
		}

		DirectoryNode root = BuildRemote( remote, parentPath: null );
		if( localPaths.Count > 0 ) {
			DirectoryTreeMerger.AddLocalDirectories( root, localPaths.Where( p => !remotePaths.Contains( p ) ) );
		}
		root.SortRecursive();
		return root;
	}

	internal static (HashSet<string> Paths, bool RootExists) LocalTreePathSet(
		string pwa, string rootName, CancellationToken token )
	{
		HashSet<string> set = new( PwaPaths.PathComparer );
		if( string.IsNullOrEmpty( pwa ) || !Directory.Exists( pwa ) ) {
			return ( set, false );
		}

		string normalizedPwa = PwaPaths.NormalizeFull( pwa );
		int prefixLen = normalizedPwa.Length;
		FileSystemEnumerable<string> directories = new(
			normalizedPwa,
			( ref FileSystemEntry entry ) => BuildLocalTreePath( entry.Directory, entry.FileName, prefixLen, rootName ),
			FileOps.RecursiveEnumOptions )
		{
			ShouldIncludePredicate = static ( ref FileSystemEntry entry ) => entry.IsDirectory,
		};

		foreach( string treePath in directories ) {
			token.ThrowIfCancellationRequested();
			if( treePath.Length > 0 ) {
				set.Add( treePath );
			}
		}
		return ( set, true );
	}

	private static string BuildLocalTreePath( ReadOnlySpan<char> parentDirectory, ReadOnlySpan<char> folderName, int prefixLen, string rootName )
	{
		if( folderName.IsEmpty ) {
			return string.Empty;
		}
		ReadOnlySpan<char> parentTail = parentDirectory.Length > prefixLen
			? parentDirectory.Slice( prefixLen ).Trim( "\\/" )
			: ReadOnlySpan<char>.Empty;

		int totalLen = rootName.Length + 1 + ( parentTail.IsEmpty ? 0 : parentTail.Length + 1 ) + folderName.Length;
		char[]? rented = totalLen > 512 ? ArrayPool<char>.Shared.Rent( totalLen ) : null;
		try {
			Span<char> buffer = rented is not null ? rented.AsSpan( 0, totalLen ) : stackalloc char[ totalLen ];
			int pos = 0;
			rootName.AsSpan().CopyTo( buffer );
			pos += rootName.Length;
			buffer[ pos++ ] = '\\';
			if( !parentTail.IsEmpty ) {
				Span<char> tailDest = buffer.Slice( pos, parentTail.Length );
				parentTail.CopyTo( tailDest );
				tailDest.Replace( '/', '\\' );
				pos += parentTail.Length;
				buffer[ pos++ ] = '\\';
			}
			folderName.CopyTo( buffer.Slice( pos, folderName.Length ) );
			return new string( buffer );
		} finally {
			if( rented is not null ) {
				ArrayPool<char>.Shared.Return( rented );
			}
		}
	}
}