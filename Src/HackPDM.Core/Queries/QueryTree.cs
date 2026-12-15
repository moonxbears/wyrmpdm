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

	async Task<FolderTreeSnapshot?> LoadSnapshotAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
	{
		DirectoryNode? root = await this.LoadAsync( progress, includeDeleted, token ).ConfigureAwait( false );
		return root is null ? null : FolderTreeSnapshot.FromDirectoryNode( root, includeDeleted );
	}
}

public sealed class QueryTree : IQueryTree
{
	private static readonly Comparison<DirectoryNode> s_byNameDeterministic = static ( a, b ) => {
		int cmp = StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name );
		return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( a.Name, b.Name );
	};

	public Task<DirectoryNode?> LoadAsync() => this.LoadAsync( progress: null, includeDeleted: false, token: CancellationToken.None );

	public Task<DirectoryNode?> LoadAsync( bool includeDeleted, CancellationToken token = default )
		=> this.LoadAsync( progress: null, includeDeleted, token );

	public Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default )
		=> this.LoadAsync( progress, includeDeleted: false, token );

	public async Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
	{
		FolderTreeSnapshot? snapshot = await this.LoadSnapshotAsync( progress, includeDeleted, token ).ConfigureAwait( false );
		return snapshot?.ToDirectoryNode();
	}

	public async Task<FolderTreeSnapshot?> LoadSnapshotAsync( IProgress<string>? progress, bool includeDeleted, CancellationToken token = default )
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
			return FolderTreeSnapshotBuilder.Build(
				rootId,
				remoteRoot.name,
				remoteRoot.deleted is true,
				includeDeleted,
				chunksRes.Value ?? [],
				localDirs,
				rootExists,
				version: 1,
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

	/// <summary>Scans local directories off-lock and returns an updated canonical snapshot overlay, or <see langword="null"/> if unchanged.</summary>
	public static FolderTreeSnapshot? ResyncLocalOverlay( FolderTreeSnapshot current, string pwaPath, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( current );
		ArgumentException.ThrowIfNullOrWhiteSpace( pwaPath );
		token.ThrowIfCancellationRequested();

		(PagedLocalDirList localDirs, bool rootExists) = ScanLocalTreeIterative( pwaPath, token );
		return FolderTreeSnapshotBuilder.ResyncLocalOverlay( current, localDirs, rootExists, token );
	}

	/// <summary>Resynchronizes local directory presence and local-only folders on <paramref name="root"/> against <paramref name="pwaPath"/>.</summary>
	public static bool ResyncLocalDirectories( DirectoryNode root, string pwaPath, Lock treeGate, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		ArgumentException.ThrowIfNullOrWhiteSpace( pwaPath );
		if( treeGate is null ) {
			throw new ArgumentNullException( nameof( treeGate ) );
		}
		token.ThrowIfCancellationRequested();

		(PagedLocalDirList localDirs, bool rootExists) = ScanLocalTreeIterative( pwaPath, token );
		Dictionary<int, List<int>>? localChildrenByParent = FolderTreeSnapshotBuilder.BuildLocalChildrenByParent( localDirs, token );
		token.ThrowIfCancellationRequested();

		lock( treeGate ) {
			return ReconcileLocalTreeIterative( root, localDirs, localChildrenByParent, rootExists );
		}
	}

	private static bool ReconcileLocalTreeIterative(
		DirectoryNode root,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>>? localChildrenByParent,
		bool rootExists )
	{
		bool changed = false;
		if( root.ExistsLocally != rootExists ) {
			root.ExistsLocally = rootExists;
			changed = true;
		}

		if( root.Children.Count == 0 && ( localChildrenByParent is null || !localChildrenByParent.ContainsKey( -1 ) ) ) {
			return changed;
		}

		Dictionary<string, string>? namePool = null;
		bool checkRemoteCiFallback = !OperatingSystem.IsWindows();
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> syncStack = new();
		syncStack.Push( (-1, root) );

		while( syncStack.Count > 0 ) {
			(int localParentIdx, DirectoryNode targetNode) = syncStack.Pop();
			if( localChildrenByParent is null
				|| localParentIdx < -1
				|| !localChildrenByParent.TryGetValue( localParentIdx, out List<int>? localKidIndices ) ) {
				if( ClearUnmatchedChildren( targetNode, syncStack ) ) {
					changed = true;
				}
				continue;
			}

			if( targetNode.Children.Count == 0 ) {
				AddAllLocalChildren( targetNode, localDirs, localChildrenByParent, localKidIndices, ref namePool, syncStack );
				changed = true;
				continue;
			}

			if( ReconcileExistingChildren(
				targetNode,
				localDirs,
				localChildrenByParent,
				localKidIndices,
				checkRemoteCiFallback,
				ref namePool,
				syncStack ) ) {
				changed = true;
			}
		}

		return changed;
	}

	private static bool ClearUnmatchedChildren(
		DirectoryNode targetNode,
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> syncStack )
	{
		bool changed = false;
		for( int i = targetNode.Children.Count - 1; i >= 0; i-- ) {
			DirectoryNode child = targetNode.Children[ i ];
			if( !child.IsRemote ) {
				targetNode.Children.RemoveAt( i );
				changed = true;
			} else {
				if( child.ExistsLocally ) {
					child.ExistsLocally = false;
					changed = true;
				}
				if( child.Children.Count > 0 ) {
					syncStack.Push( (-2, child) );
				}
			}
		}
		return changed;
	}

	private static void AddAllLocalChildren(
		DirectoryNode targetNode,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>> localChildrenByParent,
		List<int> localKidIndices,
		ref Dictionary<string, string>? namePool,
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> syncStack )
	{
		targetNode.Children.Capacity = localKidIndices.Count;
		for( int i = 0; i < localKidIndices.Count; i++ ) {
			int localIdx = localKidIndices[ i ];
			DirectoryNode localNode = new( DedupName( ref namePool, localDirs[ localIdx ].Name ) )
			{
				ExistsLocally = true,
			};
			targetNode.Children.Add( localNode );
			if( localChildrenByParent.ContainsKey( localIdx ) ) {
				syncStack.Push( (localIdx, localNode) );
			}
		}
		if( targetNode.Children.Count > 1 ) {
			targetNode.Children.Sort( s_byNameDeterministic );
		}
	}

	private static bool ReconcileExistingChildren(
		DirectoryNode targetNode,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>> localChildrenByParent,
		List<int> localKidIndices,
		bool checkRemoteCiFallback,
		ref Dictionary<string, string>? namePool,
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> syncStack )
	{
		List<DirectoryNode> children = targetNode.Children;
		int existingCount = children.Count;
		bool[] matched = ArrayPool<bool>.Shared.Rent( existingCount );
		Array.Clear( matched, 0, existingCount );
		bool changed = false;
		bool addedAny = false;

		try {
			Dictionary<string, int>? exactMap = null;
			Dictionary<string, int>? remoteCi = null;
			if( existingCount > 16 ) {
				exactMap = new Dictionary<string, int>( existingCount, PwaPaths.PathComparer );
				for( int i = 0; i < existingCount; i++ ) {
					DirectoryNode existing = children[ i ];
					exactMap.TryAdd( existing.Name, i );
					if( checkRemoteCiFallback && existing.IsRemote ) {
						remoteCi ??= new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
						remoteCi.TryAdd( existing.Name, i );
					}
				}
			}

			bool canFallbackToRemoteCi = checkRemoteCiFallback && ( exactMap is null || remoteCi is not null );
			List<int>? nonExact = null;
			for( int i = 0; i < localKidIndices.Count; i++ ) {
				int localIdx = localKidIndices[ i ];
				string localName = localDirs[ localIdx ].Name;
				int matchIdx = exactMap is not null
					? ( exactMap.TryGetValue( localName, out int foundIdx ) ? foundIdx : -1 )
					: FindExactChildIndex( children, existingCount, localName );
				if( matchIdx >= 0 ) {
					if( MarkMatchedChild( children[ matchIdx ], matchIdx, matched, localIdx, localChildrenByParent, syncStack ) ) {
						changed = true;
					}
				} else if( canFallbackToRemoteCi ) {
					( nonExact ??= [] ).Add( localIdx );
				} else {
					AppendLocalChild( children, localName, localIdx, localChildrenByParent, ref namePool, syncStack );
					addedAny = true;
					changed = true;
				}
			}

			if( nonExact is not null ) {
				for( int i = 0; i < nonExact.Count; i++ ) {
					int localIdx = nonExact[ i ];
					string localName = localDirs[ localIdx ].Name;
					int matchIdx = remoteCi is not null
						? ( remoteCi.TryGetValue( localName, out int foundIdx ) && !matched[ foundIdx ] ? foundIdx : -1 )
						: FindUnmatchedRemoteCiChildIndex( children, existingCount, localName, matched );
					if( matchIdx >= 0 ) {
						if( MarkMatchedChild( children[ matchIdx ], matchIdx, matched, localIdx, localChildrenByParent, syncStack ) ) {
							changed = true;
						}
					} else {
						AppendLocalChild( children, localName, localIdx, localChildrenByParent, ref namePool, syncStack );
						addedAny = true;
						changed = true;
					}
				}
			}

			for( int i = existingCount - 1; i >= 0; i-- ) {
				if( matched[ i ] ) {
					continue;
				}
				DirectoryNode existing = children[ i ];
				if( !existing.IsRemote ) {
					children.RemoveAt( i );
					changed = true;
				} else {
					if( existing.ExistsLocally ) {
						existing.ExistsLocally = false;
						changed = true;
					}
					if( existing.Children.Count > 0 ) {
						syncStack.Push( (-2, existing) );
					}
				}
			}

			if( addedAny && children.Count > 1 ) {
				children.Sort( s_byNameDeterministic );
			}
		} finally {
			ArrayPool<bool>.Shared.Return( matched );
		}

		return changed;
	}

	private static int FindExactChildIndex( List<DirectoryNode> children, int existingCount, string localName )
	{
		for( int i = 0; i < existingCount; i++ ) {
			if( string.Equals( children[ i ].Name, localName, PwaPaths.PathComparison ) ) {
				return i;
			}
		}
		return -1;
	}

	private static int FindUnmatchedRemoteCiChildIndex(
		List<DirectoryNode> children,
		int existingCount,
		string localName,
		bool[] matched )
	{
		for( int i = 0; i < existingCount; i++ ) {
			if( !matched[ i ] && children[ i ].IsRemote
				&& string.Equals( children[ i ].Name, localName, StringComparison.OrdinalIgnoreCase ) ) {
				return i;
			}
		}
		return -1;
	}

	private static bool MarkMatchedChild(
		DirectoryNode existing,
		int matchIdx,
		bool[] matched,
		int localIdx,
		Dictionary<int, List<int>> localChildrenByParent,
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> syncStack )
	{
		bool firstMatch = !matched[ matchIdx ];
		matched[ matchIdx ] = true;
		bool changed = false;
		if( !existing.ExistsLocally ) {
			existing.ExistsLocally = true;
			changed = true;
		}
		if( firstMatch && ( existing.Children.Count > 0 || localChildrenByParent.ContainsKey( localIdx ) ) ) {
			syncStack.Push( (localIdx, existing) );
		}
		return changed;
	}

	private static void AppendLocalChild(
		List<DirectoryNode> children,
		string localName,
		int localIdx,
		Dictionary<int, List<int>> localChildrenByParent,
		ref Dictionary<string, string>? namePool,
		Stack<(int LocalParentIdx, DirectoryNode TargetNode)> syncStack )
	{
		DirectoryNode localNode = new( DedupName( ref namePool, localName ) )
		{
			ExistsLocally = true,
		};
		children.Add( localNode );
		if( localChildrenByParent.ContainsKey( localIdx ) ) {
			syncStack.Push( (localIdx, localNode) );
		}
	}

	private static string DedupName( ref Dictionary<string, string>? namePool, string raw )
	{
		if( string.IsNullOrEmpty( raw ) ) {
			return string.Empty;
		}
		namePool ??= new Dictionary<string, string>( StringComparer.Ordinal );
		return FolderTreeSnapshot.DedupName( namePool, raw );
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