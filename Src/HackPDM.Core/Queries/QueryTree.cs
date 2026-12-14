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
	Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default ) => this.LoadAsync();
	Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
		=> this.LoadAsync( progress, token );
}

public sealed class QueryTree : IQueryTree
{
	internal readonly record struct FlatLocalDir( int ParentIdx, string Name );

	private sealed class PagedLocalDirList
	{
		private const int PageSize = 2048;
		private const int PageShift = 11;
		private const int PageMask = PageSize - 1;

		private readonly List<FlatLocalDir[]> _pages = [];
		private int _count;

		public int Count => this._count;

		public FlatLocalDir this[ int index ] => this._pages[ index >> PageShift ][ index & PageMask ];

		public int Add( FlatLocalDir value )
		{
			int index = this._count;
			int pageIdx = index >> PageShift;
			int slotIdx = index & PageMask;
			if( pageIdx == this._pages.Count ) {
				this._pages.Add( new FlatLocalDir[ PageSize ] );
			}
			this._pages[ pageIdx ][ slotIdx ] = value;
			this._count++;
			return index;
		}
	}

	public Task<DirectoryNode?> LoadAsync() => this.LoadAsync( progress: null, includeDeleted: false, token: CancellationToken.None );

	public Task<DirectoryNode?> LoadAsync( bool includeDeleted, CancellationToken token = default )
		=> this.LoadAsync( progress: null, includeDeleted, token );

	public Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default )
		=> this.LoadAsync( progress, includeDeleted: false, token );

	public async Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
	{
		try {
			if( OdooDefaults.Instance.Lookups.HpDirectoryRoot is not HpDirectory remoteRoot ) {
				return null;
			}
			if( remoteRoot.id is not int rootId || rootId <= 0 ) {
				HackLogger.Error( "DirectoryTree", "Directory tree root has no valid server id." );
				return null;
			}

			progress?.Report( "Fetching folder structure from Odoo…" );
			Result<PagedIntList> idsRes = await HpDirectory
				.SearchSubdirectoryIdsAsync( rootId, includeDeleted, token )
				.ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			if( !idsRes.Ok ) {
				HackLogger.Error( "DirectoryTree", $"Directory tree could not be read: {idsRes.Error}" );
				return null;
			}

			PagedIntList ids = idsRes.Value ?? new PagedIntList();
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			Task<Result<FlatRemoteDirectory[][]>> remoteChunksTask = HpDirectory.FetchFlatDirectoryChunksAsync( ids, progress, linkedCts.Token );
			PagedLocalDirList localDirs;
			bool rootExists;
			try {
				(localDirs, rootExists) = ScanLocalTreeIterative( HackDefaults.Instance.PwaPathAbsolute, linkedCts.Token );
			} catch {
				linkedCts.Cancel();
				try {
					await remoteChunksTask.ConfigureAwait( false );
				} catch {
					// Primary failure from local scan or caller cancellation takes precedence.
				}
				throw;
			}

			Result<FlatRemoteDirectory[][]> chunksRes = await remoteChunksTask.ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			if( !chunksRes.Ok ) {
				HackLogger.Error( "DirectoryTree", $"Directory tree could not be read: {chunksRes.Error}" );
				return null;
			}

			progress?.Report( "Merging local workspace folders…" );
			return AssembleAndMergeIterative(
				rootId,
				remoteRoot.name,
				remoteRoot.deleted is true,
				includeDeleted,
				chunksRes.Value ?? [],
				localDirs,
				rootExists,
				token );
		} catch( OperationCanceledException ) {
			throw;
		} catch( Exception exception ) {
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

		remotePaths.Add( resolvedRootName );
		DirectoryNode root = new( resolvedRootName, remote.Id )
		{
			ExistsLocally = rootExists,
			IsDeleted = remote.IsDeleted,
		};

		Stack<(SubdirectoryDto Dto, DirectoryNode Node, string TreePath)> stack = new();
		stack.Push( (remote, root, resolvedRootName) );

		while( stack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			(SubdirectoryDto dir, DirectoryNode node, string parentPath) = stack.Pop();
			if( dir.Directories.Count == 0 ) {
				continue;
			}

			node.Children.Capacity = dir.Directories.Count;
			for( int i = 0; i < dir.Directories.Count; i++ ) {
				SubdirectoryDto child = dir.Directories[ i ];
				string name = child.Name is { Length: > 0 } n ? n : PwaPaths.Root;
				string treePath = $"{parentPath}\\{name}";
				remotePaths.Add( treePath );

				bool existsLocally = localPaths.Contains( treePath )
					|| ( localPathsIgnoreCase is not null && localPathsIgnoreCase.Contains( treePath ) );
				DirectoryNode childNode = new( name, child.Id )
				{
					ExistsLocally = existsLocally,
					IsDeleted = child.IsDeleted,
				};
				node.Children.Add( childNode );
				if( child.Directories.Count > 0 ) {
					stack.Push( (child, childNode, treePath) );
				}
			}
		}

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
			return (set, false);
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
		return (set, true);
	}

	private static (PagedLocalDirList Dirs, bool RootExists) ScanLocalTreeIterative(
		string pwa,
		CancellationToken token )
	{
		PagedLocalDirList dirs = new();
		if( string.IsNullOrEmpty( pwa ) || !Directory.Exists( pwa ) ) {
			return (dirs, false);
		}

		string normalizedPwa = PwaPaths.NormalizeFull( pwa );
		Stack<(string OsPath, int LocalIdx)> stack = new();
		stack.Push( (normalizedPwa, -1) );

		while( stack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			(string osPath, int parentIdx) = stack.Pop();
			try {
				foreach( string childPath in Directory.EnumerateDirectories( osPath, "*", FileOps.ShallowEnumOptions ) ) {
					token.ThrowIfCancellationRequested();
					string name = Path.GetFileName( childPath );
					if( string.IsNullOrEmpty( name ) ) {
						continue;
					}
					int childIdx = dirs.Add( new FlatLocalDir( parentIdx, name ) );
					stack.Push( (childPath, childIdx) );
				}
			} catch( Exception ex ) when( ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException ) {
				// Skip folders removed or restricted mid-scan.
			}
		}

		return (dirs, true);
	}

	private static DirectoryNode AssembleAndMergeIterative(
		int rootId,
		string? remoteRootName,
		bool rootDeletedFallback,
		bool includeDeleted,
		FlatRemoteDirectory[][] remoteChunks,
		PagedLocalDirList localDirs,
		bool rootExists,
		CancellationToken token )
	{
		Dictionary<string, string> namePool = new( StringComparer.Ordinal );
		int totalRemote = 0;
		for( int i = 0; i < remoteChunks.Length; i++ ) {
			totalRemote += remoteChunks[ i ].Length;
		}

		Dictionary<int, FlatRemoteDirectory> remoteById = new( totalRemote );
		Dictionary<int, List<int>> remoteChildrenByParent = [];

		for( int c = 0; c < remoteChunks.Length; c++ ) {
			FlatRemoteDirectory[] chunk = remoteChunks[ c ];
			for( int i = 0; i < chunk.Length; i++ ) {
				token.ThrowIfCancellationRequested();
				FlatRemoteDirectory dir = chunk[ i ];
				if( dir.Id <= 0 ) {
					continue;
				}
				if( !includeDeleted && dir.IsDeleted && dir.Id != rootId ) {
					continue;
				}
				if( !remoteById.TryAdd( dir.Id, dir ) ) {
					continue;
				}
				if( dir.ParentId > 0 && dir.Id != rootId ) {
					if( !remoteChildrenByParent.TryGetValue( dir.ParentId, out List<int>? list ) ) {
						remoteChildrenByParent[ dir.ParentId ] = list = [];
					}
					list.Add( dir.Id );
				}
			}
		}

		string resolvedRootName = !string.IsNullOrWhiteSpace( remoteRootName )
			? remoteRootName.Trim()
			: ( remoteById.TryGetValue( rootId, out FlatRemoteDirectory rootMeta ) && !string.IsNullOrWhiteSpace( rootMeta.Name )
				? rootMeta.Name.Trim()
				: OdooDefaults.Instance.ServerRootName );
		bool rootIsDeleted = remoteById.TryGetValue( rootId, out FlatRemoteDirectory foundRoot )
			? foundRoot.IsDeleted
			: rootDeletedFallback;

		DirectoryNode rootNode = new( DedupName( namePool, resolvedRootName ), rootId )
		{
			ExistsLocally = rootExists,
			IsDeleted = rootIsDeleted,
		};

		HashSet<int> visited = [ rootId ];
		Stack<(int DirId, DirectoryNode Node)> remoteStack = new();
		remoteStack.Push( (rootId, rootNode) );

		while( remoteStack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			(int dirId, DirectoryNode node) = remoteStack.Pop();
			if( !remoteChildrenByParent.TryGetValue( dirId, out List<int>? childIds ) ) {
				continue;
			}

			node.Children.Capacity = childIds.Count;
			for( int i = 0; i < childIds.Count; i++ ) {
				int childId = childIds[ i ];
				if( !visited.Add( childId ) || !remoteById.TryGetValue( childId, out FlatRemoteDirectory childMeta ) ) {
					continue;
				}
				string childName = DedupName( namePool, childMeta.Name is { Length: > 0 } n ? n : PwaPaths.Root );
				DirectoryNode childNode = new( childName, childMeta.Id )
				{
					IsDeleted = childMeta.IsDeleted,
				};
				node.Children.Add( childNode );
				remoteStack.Push( (childMeta.Id, childNode) );
			}
		}

		if( localDirs.Count > 0 ) {
			Dictionary<int, List<int>> localChildrenByParent = [];
			for( int i = 0; i < localDirs.Count; i++ ) {
				int pIdx = localDirs[ i ].ParentIdx;
				if( !localChildrenByParent.TryGetValue( pIdx, out List<int>? list ) ) {
					localChildrenByParent[ pIdx ] = list = [];
				}
				list.Add( i );
			}

			MergeLocalChildrenIterative( rootNode, localDirs, localChildrenByParent, namePool, token );
		}

		rootNode.SortRecursive();
		return rootNode;
	}

	private static void MergeLocalChildrenIterative(
		DirectoryNode rootNode,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>> localChildrenByParent,
		Dictionary<string, string> namePool,
		CancellationToken token )
	{
		bool checkRemoteCiFallback = !OperatingSystem.IsWindows();
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> mergeStack = new();
		mergeStack.Push( (-1, rootNode) );

		while( mergeStack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			(int localParentIdx, DirectoryNode targetNode) = mergeStack.Pop();
			if( !localChildrenByParent.TryGetValue( localParentIdx, out List<int>? localKidIndices ) ) {
				continue;
			}

			int existingCount = targetNode.Children.Count;
			if( existingCount == 0 ) {
				targetNode.Children.Capacity = localKidIndices.Count;
				for( int i = 0; i < localKidIndices.Count; i++ ) {
					int localIdx = localKidIndices[ i ];
					DirectoryNode localNode = new( DedupName( namePool, localDirs[ localIdx ].Name ) )
					{
						ExistsLocally = true,
					};
					targetNode.Children.Add( localNode );
					if( localChildrenByParent.ContainsKey( localIdx ) ) {
						mergeStack.Push( (localIdx, localNode) );
					}
				}
			} else if( existingCount <= 16 ) {
				for( int i = 0; i < localKidIndices.Count; i++ ) {
					int localIdx = localKidIndices[ i ];
					string localName = localDirs[ localIdx ].Name;
					DirectoryNode? matched = FindMatchingChildLinear( targetNode.Children, localName, checkRemoteCiFallback );
					if( matched is null ) {
						matched = new DirectoryNode( DedupName( namePool, localName ) );
						targetNode.Children.Add( matched );
					}
					matched.ExistsLocally = true;
					if( localChildrenByParent.ContainsKey( localIdx ) ) {
						mergeStack.Push( (localIdx, matched) );
					}
				}
			} else {
				Dictionary<string, DirectoryNode> exactMap = new( existingCount, PwaPaths.PathComparer );
				Dictionary<string, DirectoryNode>? remoteCi = checkRemoteCiFallback
					? new Dictionary<string, DirectoryNode>( StringComparer.OrdinalIgnoreCase )
					: null;
				for( int i = 0; i < existingCount; i++ ) {
					DirectoryNode existing = targetNode.Children[ i ];
					exactMap.TryAdd( existing.Name, existing );
					if( remoteCi is not null && existing.IsRemote ) {
						remoteCi.TryAdd( existing.Name, existing );
					}
				}

				for( int i = 0; i < localKidIndices.Count; i++ ) {
					int localIdx = localKidIndices[ i ];
					string localName = localDirs[ localIdx ].Name;
					if( !exactMap.TryGetValue( localName, out DirectoryNode? matched )
						&& ( remoteCi is null || !remoteCi.TryGetValue( localName, out matched ) ) ) {
						matched = new DirectoryNode( DedupName( namePool, localName ) );
						targetNode.Children.Add( matched );
						exactMap.TryAdd( matched.Name, matched );
					}
					matched.ExistsLocally = true;
					if( localChildrenByParent.ContainsKey( localIdx ) ) {
						mergeStack.Push( (localIdx, matched) );
					}
				}
			}
		}
	}

	private static DirectoryNode? FindMatchingChildLinear(
		List<DirectoryNode> children,
		string localName,
		bool checkRemoteCiFallback )
	{
		DirectoryNode? fallback = null;
		for( int i = 0; i < children.Count; i++ ) {
			DirectoryNode existing = children[ i ];
			if( string.Equals( existing.Name, localName, PwaPaths.PathComparison ) ) {
				return existing;
			}
			if( checkRemoteCiFallback && fallback is null && existing.IsRemote
				&& string.Equals( existing.Name, localName, StringComparison.OrdinalIgnoreCase ) ) {
				fallback = existing;
			}
		}
		return fallback;
	}

	private static string DedupName( Dictionary<string, string> namePool, string raw )
	{
		if( string.IsNullOrEmpty( raw ) ) {
			return string.Empty;
		}
		if( namePool.TryGetValue( raw, out string? existing ) ) {
			return existing;
		}
		namePool.Add( raw, raw );
		return raw;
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