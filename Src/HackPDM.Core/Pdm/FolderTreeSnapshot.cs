using System.Buffers;
using System.Runtime.InteropServices;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

[Flags]
public enum FolderNodeFlags : byte
{
	None = 0,
	ExistsLocally = 1,
	IsRemote = 2,
	IsDeleted = 4,
	Tombstone = 8,
}

public readonly record struct FolderNodeId( int Index )
{
	public static FolderNodeId None => new( -1 );
	public static FolderNodeId Root => new( 0 );
	public bool IsValid => this.Index >= 0;
}

[StructLayout( LayoutKind.Sequential )]
public readonly record struct TreeNodeRecord(
	int Parent,
	int FirstChild,
	int NextSibling,
	int SubtreeSize,
	int ChildCount,
	int DirectoryId,
	ushort Depth,
	FolderNodeFlags Flags,
	byte Reserved )
{
	public bool ExistsLocally => ( this.Flags & FolderNodeFlags.ExistsLocally ) != 0;
	public bool IsRemote => ( this.Flags & FolderNodeFlags.IsRemote ) != 0;
	public bool IsDeleted => ( this.Flags & FolderNodeFlags.IsDeleted ) != 0;
	public bool IsTombstoned => ( this.Flags & FolderNodeFlags.Tombstone ) != 0;
}

internal readonly record struct FlatLocalDir( int ParentIdx, string Name );

internal sealed class PagedLocalDirList
{
	private const int PageSize = FolderTreeSnapshot.PageSize;
	private const int PageShift = FolderTreeSnapshot.PageShift;
	private const int PageMask = FolderTreeSnapshot.PageMask;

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

public sealed class FolderTreeSnapshot
{
	public const int PageShift = 11;
	public const int PageSize = 2048;
	public const int PageMask = PageSize - 1;

	private static readonly string[] s_directorySeparatorOnly = [ PwaPaths.DirectorySeparator ];
	private static readonly string[] s_mixedSeparators = [ PwaPaths.DirectorySeparator, "\\", "/" ];

	private readonly TreeNodeRecord[][] _recordPages;
	private readonly string[][] _namePages;

	internal FolderTreeSnapshot(
		TreeNodeRecord[][] recordPages,
		string[][] namePages,
		int count,
		int liveCount,
		int baseCount,
		int tombstoneCount,
		bool includeDeleted,
		long version )
	{
		this._recordPages = recordPages;
		this._namePages = namePages;
		this.Count = count;
		this.LiveCount = liveCount;
		this.BaseCount = baseCount;
		this.AppendTailCount = count - baseCount;
		this.TombstoneCount = tombstoneCount;
		this.IncludeDeleted = includeDeleted;
		this.Version = version;
	}

	public int Count { get; }
	public int LiveCount { get; }
	public int BaseCount { get; }
	public int AppendTailCount { get; }
	public int TombstoneCount { get; }
	public bool IncludeDeleted { get; }
	public long Version { get; }
	public bool IsCanonical => this.AppendTailCount == 0 && this.TombstoneCount == 0;

	public ref readonly TreeNodeRecord GetRecord( int index )
	{
		if( ( uint )index >= ( uint )this.Count ) {
			throw new ArgumentOutOfRangeException( nameof( index ) );
		}
		return ref this._recordPages[ index >> PageShift ][ index & PageMask ];
	}

	public string GetName( int index )
	{
		if( ( uint )index >= ( uint )this.Count ) {
			throw new ArgumentOutOfRangeException( nameof( index ) );
		}
		return this._namePages[ index >> PageShift ][ index & PageMask ];
	}

	public bool IsTombstoned( int index )
	{
		if( ( uint )index >= ( uint )this.Count ) {
			throw new ArgumentOutOfRangeException( nameof( index ) );
		}
		return ( this._recordPages[ index >> PageShift ][ index & PageMask ].Flags & FolderNodeFlags.Tombstone ) != 0;
	}

	public bool TryFindBySegments( ReadOnlySpan<string> segmentsBelowRoot, out FolderNodeId nodeId )
	{
		if( this.Count == 0 || this.IsTombstoned( 0 ) ) {
			nodeId = FolderNodeId.None;
			return false;
		}

		int currentIdx = 0;
		for( int i = 0; i < segmentsBelowRoot.Length; i++ ) {
			string segment = segmentsBelowRoot[ i ];
			if( string.IsNullOrEmpty( segment ) ) {
				nodeId = FolderNodeId.None;
				return false;
			}
			int nextIdx = this.FindLiveChild( currentIdx, segment.AsSpan() );
			if( nextIdx < 0 ) {
				nodeId = FolderNodeId.None;
				return false;
			}
			currentIdx = nextIdx;
		}

		nodeId = new FolderNodeId( currentIdx );
		return true;
	}

	public bool TryFindByPath( string? path, out FolderNodeId nodeId )
	{
		if( this.Count == 0 || this.IsTombstoned( 0 ) || string.IsNullOrWhiteSpace( path ) ) {
			nodeId = FolderNodeId.None;
			return false;
		}

		if( Path.IsPathFullyQualified( path ) ) {
			if( PwaPaths.LocalSegments( path ) is not { } localSegments ) {
				nodeId = FolderNodeId.None;
				return false;
			}
			return this.TryFindBySegments( localSegments, out nodeId );
		}

		string[] segments = this.ExtractSegmentsBelowRoot( path, out bool hasSegments );
		if( !hasSegments ) {
			nodeId = FolderNodeId.Root;
			return true;
		}
		return this.TryFindBySegments( segments, out nodeId );
	}

	public string MaterializeFullPath( int index )
	{
		if( ( uint )index >= ( uint )this.Count ) {
			throw new ArgumentOutOfRangeException( nameof( index ) );
		}
		if( index == 0 ) {
			return this.GetName( 0 );
		}

		int capacity = this.GetRecord( index ).Depth + 1;
		if( capacity < 1 ) {
			capacity = 1;
		}

		int[]? rentedIndices = capacity > 64 ? ArrayPool<int>.Shared.Rent( capacity ) : null;
		Span<int> chain = rentedIndices is not null ? rentedIndices.AsSpan( 0, capacity ) : stackalloc int[ capacity ];
		try {
			int depthCount = 0;
			int totalLength = 0;
			int cursor = index;
			while( cursor >= 0 ) {
				if( depthCount == chain.Length ) {
					int nextSize = chain.Length * 2;
					int[] grown = ArrayPool<int>.Shared.Rent( nextSize );
					chain.CopyTo( grown );
					if( rentedIndices is not null ) {
						ArrayPool<int>.Shared.Return( rentedIndices );
					}
					rentedIndices = grown;
					chain = rentedIndices.AsSpan( 0, nextSize );
				}

				string name = this.GetName( cursor );
				chain[ depthCount++ ] = cursor;
				totalLength += name.Length;
				if( cursor == 0 ) {
					break;
				}
				totalLength++;
				cursor = this.GetRecord( cursor ).Parent;
				if( depthCount > this.Count ) {
					throw new InvalidOperationException( "Snapshot contains a parent cycle." );
				}
			}

			char[]? rentedChars = totalLength > 512 ? ArrayPool<char>.Shared.Rent( totalLength ) : null;
			Span<char> buffer = rentedChars is not null ? rentedChars.AsSpan( 0, totalLength ) : stackalloc char[ totalLength ];
			try {
				int writePos = 0;
				for( int i = depthCount - 1; i >= 0; i-- ) {
					string segment = this.GetName( chain[ i ] );
					segment.AsSpan().CopyTo( buffer.Slice( writePos, segment.Length ) );
					writePos += segment.Length;
					if( i > 0 ) {
						buffer[ writePos++ ] = PwaPaths.NameSeparator;
					}
				}
				return new string( buffer[ ..writePos ] );
			} finally {
				if( rentedChars is not null ) {
					ArrayPool<char>.Shared.Return( rentedChars );
				}
			}
		} finally {
			if( rentedIndices is not null ) {
				ArrayPool<int>.Shared.Return( rentedIndices );
			}
		}
	}

	public int FindNearestAncestor( string? path )
	{
		if( this.Count == 0 || this.IsTombstoned( 0 ) ) {
			return -1;
		}
		if( string.IsNullOrWhiteSpace( path ) ) {
			return 0;
		}

		string[] segments;
		if( Path.IsPathFullyQualified( path ) ) {
			if( PwaPaths.LocalSegments( path ) is not { } localSegments ) {
				return -1;
			}
			segments = localSegments;
		} else {
			segments = this.ExtractSegmentsBelowRoot( path, out bool hasSegments );
			if( !hasSegments ) {
				return 0;
			}
		}

		int currentIdx = 0;
		for( int i = 0; i < segments.Length; i++ ) {
			string segment = segments[ i ];
			if( string.IsNullOrEmpty( segment ) ) {
				break;
			}
			int nextIdx = this.FindLiveChild( currentIdx, segment.AsSpan() );
			if( nextIdx < 0 ) {
				break;
			}
			currentIdx = nextIdx;
		}
		return currentIdx;
	}

	public DirectoryNode ToDirectoryNode()
	{
		if( this.Count == 0 || this.IsTombstoned( 0 ) ) {
			throw new InvalidOperationException( "Snapshot is empty." );
		}

		TreeNodeRecord rootRec = this.GetRecord( 0 );
		DirectoryNode rootNode = new( this.GetName( 0 ), rootRec.DirectoryId )
		{
			ExistsLocally = rootRec.ExistsLocally,
			IsDeleted = rootRec.IsDeleted,
		};

		Stack<(int SnapIdx, DirectoryNode Node)> stack = new();
		stack.Push( (0, rootNode) );

		while( stack.Count > 0 ) {
			(int snapIdx, DirectoryNode parentNode) = stack.Pop();
			ref readonly TreeNodeRecord parentRec = ref this.GetRecord( snapIdx );
			if( parentRec.ChildCount > 0 ) {
				parentNode.Children.Capacity = parentRec.ChildCount;
			}

			int childIdx = parentRec.FirstChild;
			while( childIdx >= 0 ) {
				ref readonly TreeNodeRecord childRec = ref this.GetRecord( childIdx );
				if( !childRec.IsTombstoned ) {
					DirectoryNode childNode = new( this.GetName( childIdx ), childRec.DirectoryId )
					{
						ExistsLocally = childRec.ExistsLocally,
						IsDeleted = childRec.IsDeleted,
					};
					parentNode.Children.Add( childNode );
					if( childRec.FirstChild >= 0 ) {
						stack.Push( (childIdx, childNode) );
					}
				}
				childIdx = childRec.NextSibling;
			}
		}

		return rootNode;
	}

	public FolderTreeSnapshot ApplyLocalDelta(
		ReadOnlySpan<string> segmentsBelowRoot,
		bool created,
		out FolderNodeId affectedNode,
		out bool changed )
	{
		if( this.Count == 0 || this.IsTombstoned( 0 ) ) {
			affectedNode = FolderNodeId.None;
			changed = false;
			return this;
		}

		return created
			? this.ApplyCreatedDelta( segmentsBelowRoot, out affectedNode, out changed )
			: this.ApplyDeletedDelta( segmentsBelowRoot, out affectedNode, out changed );
	}

	public FolderTreeSnapshot Compact()
	{
		if( this.Count == 0 ) {
			return this;
		}
		if( this.IsCanonical ) {
			return this;
		}

		PagedSnapshotWriter writer = new( this.LiveCount );
		TreeNodeRecord oldRoot = this.GetRecord( 0 );
		int rootIdx = writer.Allocate(
			new TreeNodeRecord( -1, -1, -1, 1, 0, oldRoot.DirectoryId, 0, oldRoot.Flags & ~FolderNodeFlags.Tombstone, 0 ),
			this.GetName( 0 ) );

		List<CompactFrame> stack =
		[
			new CompactFrame
			{
				OldIdx = 0,
				NewIdx = rootIdx,
				NextOldChild = oldRoot.FirstChild,
				FirstNewChild = -1,
				LastNewChild = -1,
				ChildCount = 0,
				SubtreeSize = 1,
				Depth = 0,
			},
		];

		while( stack.Count > 0 ) {
			Span<CompactFrame> stackSpan = CollectionsMarshal.AsSpan( stack );
			ref CompactFrame top = ref stackSpan[ stackSpan.Length - 1 ];

			int childOldIdx = top.NextOldChild;
			while( childOldIdx >= 0 && this.IsTombstoned( childOldIdx ) ) {
				childOldIdx = this.GetRecord( childOldIdx ).NextSibling;
			}

			if( childOldIdx >= 0 ) {
				TreeNodeRecord childOldRec = this.GetRecord( childOldIdx );
				top.NextOldChild = childOldRec.NextSibling;

				ushort childDepth = ( ushort )Math.Min( ushort.MaxValue, top.Depth + 1 );
				int childNewIdx = writer.Allocate(
					new TreeNodeRecord(
						top.NewIdx,
						-1,
						-1,
						1,
						0,
						childOldRec.DirectoryId,
						childDepth,
						childOldRec.Flags & ~FolderNodeFlags.Tombstone,
						0 ),
					this.GetName( childOldIdx ) );

				if( top.FirstNewChild < 0 ) {
					top.FirstNewChild = childNewIdx;
				} else {
					ref TreeNodeRecord prevRec = ref writer.GetMutableRecord( top.LastNewChild );
					prevRec = prevRec with { NextSibling = childNewIdx };
				}
				top.LastNewChild = childNewIdx;
				top.ChildCount++;

				if( childOldRec.FirstChild < 0 ) {
					top.SubtreeSize++;
				} else {
					stack.Add( new CompactFrame {
						OldIdx = childOldIdx,
						NewIdx = childNewIdx,
						NextOldChild = childOldRec.FirstChild,
						FirstNewChild = -1,
						LastNewChild = -1,
						ChildCount = 0,
						SubtreeSize = 1,
						Depth = childDepth,
					} );
				}
			} else {
				CompactFrame finished = stack[ ^1 ];
				stack.RemoveAt( stack.Count - 1 );

				ref TreeNodeRecord nodeRec = ref writer.GetMutableRecord( finished.NewIdx );
				nodeRec = nodeRec with {
					FirstChild = finished.FirstNewChild,
					ChildCount = finished.ChildCount,
					SubtreeSize = finished.SubtreeSize,
				};

				if( stack.Count > 0 ) {
					CollectionsMarshal.AsSpan( stack )[ ^1 ].SubtreeSize += finished.SubtreeSize;
				}
			}
		}

		return writer.ToCanonicalSnapshot( this.IncludeDeleted, this.Version + 1 );
	}

	public static FolderTreeSnapshot FromDirectoryNode( DirectoryNode root, bool includeDeleted = false, long version = 1 )
	{
		ArgumentNullException.ThrowIfNull( root );

		Dictionary<string, string> namePool = new( StringComparer.Ordinal );
		PagedSnapshotWriter writer = new( 0 );

		FolderNodeFlags rootFlags = ( root.IsRemote ? FolderNodeFlags.IsRemote : FolderNodeFlags.None )
			| ( root.ExistsLocally ? FolderNodeFlags.ExistsLocally : FolderNodeFlags.None )
			| ( root.IsDeleted ? FolderNodeFlags.IsDeleted : FolderNodeFlags.None );
		string rootName = DedupName( namePool, root.Name is { Length: > 0 } rn ? rn : PwaPaths.Root );
		int rootIdx = writer.Allocate(
			new TreeNodeRecord( -1, -1, -1, 1, 0, root.DirectoryId, 0, rootFlags, 0 ),
			rootName );

		List<DirectoryNodeBuildFrame> stack =
		[
			new DirectoryNodeBuildFrame
			{
				Node = root,
				SortedChildren = SortChildrenCopy( root.Children ),
				NewIdx = rootIdx,
				NextChildPos = 0,
				FirstNewChild = -1,
				LastNewChild = -1,
				SubtreeSize = 1,
				Depth = 0,
			},
		];

		while( stack.Count > 0 ) {
			Span<DirectoryNodeBuildFrame> stackSpan = CollectionsMarshal.AsSpan( stack );
			ref DirectoryNodeBuildFrame top = ref stackSpan[ stackSpan.Length - 1 ];

			int childCount = top.SortedChildren?.Length ?? top.Node.Children.Count;
			if( top.NextChildPos < childCount ) {
				DirectoryNode child = top.SortedChildren is not null
					? top.SortedChildren[ top.NextChildPos++ ]
					: top.Node.Children[ top.NextChildPos++ ];

				ushort childDepth = ( ushort )Math.Min( ushort.MaxValue, top.Depth + 1 );
				FolderNodeFlags childFlags = ( child.IsRemote ? FolderNodeFlags.IsRemote : FolderNodeFlags.None )
					| ( child.ExistsLocally ? FolderNodeFlags.ExistsLocally : FolderNodeFlags.None )
					| ( child.IsDeleted ? FolderNodeFlags.IsDeleted : FolderNodeFlags.None );
				string childName = DedupName( namePool, child.Name is { Length: > 0 } cn ? cn : PwaPaths.Root );
				int childNewIdx = writer.Allocate(
					new TreeNodeRecord( top.NewIdx, -1, -1, 1, 0, child.DirectoryId, childDepth, childFlags, 0 ),
					childName );

				if( top.FirstNewChild < 0 ) {
					top.FirstNewChild = childNewIdx;
				} else {
					ref TreeNodeRecord prevRec = ref writer.GetMutableRecord( top.LastNewChild );
					prevRec = prevRec with { NextSibling = childNewIdx };
				}
				top.LastNewChild = childNewIdx;

				if( child.Children.Count == 0 ) {
					top.SubtreeSize++;
				} else {
					stack.Add( new DirectoryNodeBuildFrame {
						Node = child,
						SortedChildren = SortChildrenCopy( child.Children ),
						NewIdx = childNewIdx,
						NextChildPos = 0,
						FirstNewChild = -1,
						LastNewChild = -1,
						SubtreeSize = 1,
						Depth = childDepth,
					} );
				}
			} else {
				DirectoryNodeBuildFrame finished = stack[ ^1 ];
				stack.RemoveAt( stack.Count - 1 );

				int finalChildCount = finished.SortedChildren?.Length ?? finished.Node.Children.Count;
				ref TreeNodeRecord nodeRec = ref writer.GetMutableRecord( finished.NewIdx );
				nodeRec = nodeRec with {
					FirstChild = finished.FirstNewChild,
					ChildCount = finalChildCount,
					SubtreeSize = finished.SubtreeSize,
				};

				if( stack.Count > 0 ) {
					CollectionsMarshal.AsSpan( stack )[ ^1 ].SubtreeSize += finished.SubtreeSize;
				}
			}
		}

		return writer.ToCanonicalSnapshot( includeDeleted, version );
	}

	private FolderTreeSnapshot ApplyCreatedDelta(
		ReadOnlySpan<string> segmentsBelowRoot,
		out FolderNodeId affectedNode,
		out bool changed )
	{
		for( int i = 0; i < segmentsBelowRoot.Length; i++ ) {
			ArgumentException.ThrowIfNullOrEmpty( segmentsBelowRoot[ i ] );
		}

		bool needsRootFlip = !this.GetRecord( 0 ).ExistsLocally;
		if( segmentsBelowRoot.IsEmpty ) {
			if( !needsRootFlip ) {
				affectedNode = FolderNodeId.Root;
				changed = false;
				return this;
			}

			CowPatchWriter rootWriter = new( this, extraNodesNeeded: 0 );
			ref TreeNodeRecord rootRec = ref rootWriter.GetMutableRecord( 0 );
			rootRec = rootRec with { Flags = rootRec.Flags | FolderNodeFlags.ExistsLocally };
			affectedNode = FolderNodeId.Root;
			changed = true;
			return rootWriter.ToSnapshot( this.Version + 1 );
		}

		int currentIdx = 0;
		int matchedCount = 0;
		bool anyExistingNeedsFlip = needsRootFlip;
		for( int i = 0; i < segmentsBelowRoot.Length; i++ ) {
			int nextIdx = this.FindLiveChild( currentIdx, segmentsBelowRoot[ i ].AsSpan() );
			if( nextIdx < 0 ) {
				break;
			}
			if( !this.GetRecord( nextIdx ).ExistsLocally ) {
				anyExistingNeedsFlip = true;
			}
			currentIdx = nextIdx;
			matchedCount++;
		}

		int missingCount = segmentsBelowRoot.Length - matchedCount;
		if( missingCount == 0 && !anyExistingNeedsFlip ) {
			affectedNode = new FolderNodeId( currentIdx );
			changed = false;
			return this;
		}

		CowPatchWriter writer = new( this, missingCount );
		if( anyExistingNeedsFlip ) {
			if( needsRootFlip ) {
				ref TreeNodeRecord rootRec = ref writer.GetMutableRecord( 0 );
				rootRec = rootRec with { Flags = rootRec.Flags | FolderNodeFlags.ExistsLocally };
			}
			int walkIdx = 0;
			for( int i = 0; i < matchedCount; i++ ) {
				walkIdx = this.FindLiveChild( walkIdx, segmentsBelowRoot[ i ].AsSpan() );
				if( !this.GetRecord( walkIdx ).ExistsLocally ) {
					ref TreeNodeRecord walkRec = ref writer.GetMutableRecord( walkIdx );
					walkRec = walkRec with { Flags = walkRec.Flags | FolderNodeFlags.ExistsLocally };
				}
			}
		}

		int parentIdx = currentIdx;
		for( int i = matchedCount; i < segmentsBelowRoot.Length; i++ ) {
			string segment = segmentsBelowRoot[ i ];
			TreeNodeRecord parentSnapshot = writer.GetRecord( parentIdx );
			ushort depth = ( ushort )Math.Min( ushort.MaxValue, parentSnapshot.Depth + 1 );

			int prevSiblingIdx = -1;
			int nextSiblingIdx = parentSnapshot.FirstChild;
			while( nextSiblingIdx >= 0 ) {
				TreeNodeRecord sibRec = writer.GetRecord( nextSiblingIdx );
				if( !sibRec.IsTombstoned ) {
					string sibName = writer.GetName( nextSiblingIdx );
					if( CompareNamesDeterministic( sibName, segment ) > 0 ) {
						break;
					}
				}
				prevSiblingIdx = nextSiblingIdx;
				nextSiblingIdx = sibRec.NextSibling;
			}

			int newIdx = writer.AppendNode(
				new TreeNodeRecord( parentIdx, -1, nextSiblingIdx, 1, 0, 0, depth, FolderNodeFlags.ExistsLocally, 0 ),
				segment );

			if( prevSiblingIdx < 0 ) {
				ref TreeNodeRecord parentRec = ref writer.GetMutableRecord( parentIdx );
				parentRec = parentRec with {
					FirstChild = newIdx,
					ChildCount = parentRec.ChildCount + 1,
				};
			} else {
				ref TreeNodeRecord prevRec = ref writer.GetMutableRecord( prevSiblingIdx );
				prevRec = prevRec with { NextSibling = newIdx };

				ref TreeNodeRecord parentRec = ref writer.GetMutableRecord( parentIdx );
				parentRec = parentRec with { ChildCount = parentRec.ChildCount + 1 };
			}

			parentIdx = newIdx;
		}

		affectedNode = new FolderNodeId( parentIdx );
		changed = true;
		return writer.ToSnapshot( this.Version + 1 );
	}

	private FolderTreeSnapshot ApplyDeletedDelta(
		ReadOnlySpan<string> segmentsBelowRoot,
		out FolderNodeId affectedNode,
		out bool changed )
	{
		if( segmentsBelowRoot.IsEmpty ) {
			affectedNode = FolderNodeId.None;
			changed = false;
			return this;
		}

		int parentIdx = 0;
		for( int i = 0; i < segmentsBelowRoot.Length - 1; i++ ) {
			string seg = segmentsBelowRoot[ i ];
			if( string.IsNullOrEmpty( seg ) ) {
				affectedNode = FolderNodeId.None;
				changed = false;
				return this;
			}
			parentIdx = this.FindLiveChild( parentIdx, seg.AsSpan() );
			if( parentIdx < 0 ) {
				affectedNode = FolderNodeId.None;
				changed = false;
				return this;
			}
		}

		string leafSegment = segmentsBelowRoot[ ^1 ];
		if( string.IsNullOrEmpty( leafSegment ) ) {
			affectedNode = FolderNodeId.None;
			changed = false;
			return this;
		}

		int targetIdx = this.FindLiveChildWithPrevSibling( parentIdx, leafSegment.AsSpan(), out int prevSiblingIdx );
		if( targetIdx < 0 ) {
			affectedNode = FolderNodeId.None;
			changed = false;
			return this;
		}

		TreeNodeRecord targetRec = this.GetRecord( targetIdx );
		if( !targetRec.IsRemote ) {
			CowPatchWriter writer = new( this, extraNodesNeeded: 0 );
			UnlinkChild( ref writer, parentIdx, targetIdx, prevSiblingIdx, targetRec.NextSibling );
			TombstoneSubtreeIterative( ref writer, targetIdx );
			affectedNode = new FolderNodeId( targetIdx );
			changed = true;
			return writer.ToSnapshot( this.Version + 1 );
		}

		if( !this.HasAnyLocalStateInSubtree( targetIdx ) ) {
			affectedNode = new FolderNodeId( targetIdx );
			changed = false;
			return this;
		}

		CowPatchWriter remoteWriter = new( this, extraNodesNeeded: 0 );
		ClearLocalStateRecursiveIterative( ref remoteWriter, targetIdx );
		affectedNode = new FolderNodeId( targetIdx );
		changed = true;
		return remoteWriter.ToSnapshot( this.Version + 1 );
	}

	private bool HasAnyLocalStateInSubtree( int rootIdx )
	{
		Stack<int> stack = new();
		stack.Push( rootIdx );

		while( stack.Count > 0 ) {
			int currentIdx = stack.Pop();
			ref readonly TreeNodeRecord rec = ref this.GetRecord( currentIdx );
			if( rec.IsTombstoned ) {
				continue;
			}
			if( !rec.IsRemote || rec.ExistsLocally ) {
				return true;
			}
			int childIdx = rec.FirstChild;
			while( childIdx >= 0 ) {
				ref readonly TreeNodeRecord childRec = ref this.GetRecord( childIdx );
				if( !childRec.IsTombstoned ) {
					if( !childRec.IsRemote || childRec.ExistsLocally ) {
						return true;
					}
					if( childRec.FirstChild >= 0 ) {
						stack.Push( childIdx );
					}
				}
				childIdx = childRec.NextSibling;
			}
		}

		return false;
	}

	private static void UnlinkChild(
		ref CowPatchWriter writer,
		int parentIdx,
		int targetIdx,
		int prevSiblingIdx,
		int targetNextSibling )
	{
		if( prevSiblingIdx < 0 ) {
			ref TreeNodeRecord parentRec = ref writer.GetMutableRecord( parentIdx );
			parentRec = parentRec with {
				FirstChild = targetNextSibling,
				ChildCount = Math.Max( 0, parentRec.ChildCount - 1 ),
			};
		} else {
			ref TreeNodeRecord prevRec = ref writer.GetMutableRecord( prevSiblingIdx );
			prevRec = prevRec with { NextSibling = targetNextSibling };

			ref TreeNodeRecord parentRec = ref writer.GetMutableRecord( parentIdx );
			parentRec = parentRec with { ChildCount = Math.Max( 0, parentRec.ChildCount - 1 ) };
		}

		ref TreeNodeRecord targetRec = ref writer.GetMutableRecord( targetIdx );
		targetRec = targetRec with { NextSibling = -1 };
	}

	private static void TombstoneSubtreeIterative( ref CowPatchWriter writer, int rootIdx )
	{
		Stack<int> stack = new();
		stack.Push( rootIdx );

		while( stack.Count > 0 ) {
			int currentIdx = stack.Pop();
			TreeNodeRecord currentRec = writer.GetRecord( currentIdx );
			if( currentRec.IsTombstoned ) {
				continue;
			}

			int childIdx = currentRec.FirstChild;
			while( childIdx >= 0 ) {
				TreeNodeRecord childRec = writer.GetRecord( childIdx );
				if( !childRec.IsTombstoned ) {
					stack.Push( childIdx );
				}
				childIdx = childRec.NextSibling;
			}

			ref TreeNodeRecord mutable = ref writer.GetMutableRecord( currentIdx );
			mutable = mutable with {
				FirstChild = -1,
				NextSibling = -1,
				ChildCount = 0,
				Flags = ( mutable.Flags | FolderNodeFlags.Tombstone ) & ~FolderNodeFlags.ExistsLocally,
			};
			writer.MarkTombstoned();
		}
	}

	private static void ClearLocalStateRecursiveIterative( ref CowPatchWriter writer, int rootIdx )
	{
		Stack<int> stack = new();
		stack.Push( rootIdx );

		while( stack.Count > 0 ) {
			int currentIdx = stack.Pop();
			TreeNodeRecord currentRec = writer.GetRecord( currentIdx );
			if( currentRec.IsTombstoned ) {
				continue;
			}

			if( currentRec.ExistsLocally ) {
				ref TreeNodeRecord mutable = ref writer.GetMutableRecord( currentIdx );
				mutable = mutable with { Flags = mutable.Flags & ~FolderNodeFlags.ExistsLocally };
			}

			int prevLiveSibling = -1;
			int childIdx = currentRec.FirstChild;
			while( childIdx >= 0 ) {
				TreeNodeRecord childRec = writer.GetRecord( childIdx );
				int nextSibling = childRec.NextSibling;
				if( childRec.IsTombstoned ) {
					prevLiveSibling = childIdx;
					childIdx = nextSibling;
					continue;
				}

				if( !childRec.IsRemote ) {
					UnlinkChild( ref writer, currentIdx, childIdx, prevLiveSibling, nextSibling );
					TombstoneSubtreeIterative( ref writer, childIdx );
				} else {
					if( childRec.ExistsLocally || childRec.FirstChild >= 0 ) {
						stack.Push( childIdx );
					}
					prevLiveSibling = childIdx;
				}

				childIdx = nextSibling;
			}
		}
	}

	internal int FindLiveChild( int parentIdx, ReadOnlySpan<char> segment )
	{
		int fallbackIdx = -1;
		bool checkIgnoreCase = !OperatingSystem.IsWindows();
		int childIdx = this.GetRecord( parentIdx ).FirstChild;

		while( childIdx >= 0 ) {
			ref readonly TreeNodeRecord childRec = ref this.GetRecord( childIdx );
			if( !childRec.IsTombstoned ) {
				string childName = this.GetName( childIdx );
				if( childName.AsSpan().Equals( segment, PwaPaths.PathComparison ) ) {
					return childIdx;
				}
				if( checkIgnoreCase && fallbackIdx < 0 && childRec.IsRemote
					&& childName.AsSpan().Equals( segment, StringComparison.OrdinalIgnoreCase ) ) {
					fallbackIdx = childIdx;
				}
			}
			childIdx = childRec.NextSibling;
		}

		return fallbackIdx;
	}

	private int FindLiveChildWithPrevSibling( int parentIdx, ReadOnlySpan<char> segment, out int prevSiblingIdx )
	{
		int fallbackIdx = -1;
		int fallbackPrevIdx = -1;
		bool checkIgnoreCase = !OperatingSystem.IsWindows();

		int prevIdx = -1;
		int childIdx = this.GetRecord( parentIdx ).FirstChild;
		while( childIdx >= 0 ) {
			ref readonly TreeNodeRecord childRec = ref this.GetRecord( childIdx );
			if( !childRec.IsTombstoned ) {
				string childName = this.GetName( childIdx );
				if( childName.AsSpan().Equals( segment, PwaPaths.PathComparison ) ) {
					prevSiblingIdx = prevIdx;
					return childIdx;
				}
				if( checkIgnoreCase && fallbackIdx < 0 && childRec.IsRemote
					&& childName.AsSpan().Equals( segment, StringComparison.OrdinalIgnoreCase ) ) {
					fallbackIdx = childIdx;
					fallbackPrevIdx = prevIdx;
				}
			}
			prevIdx = childIdx;
			childIdx = childRec.NextSibling;
		}

		prevSiblingIdx = fallbackPrevIdx;
		return fallbackIdx;
	}

	private string[] ExtractSegmentsBelowRoot( string path, out bool hasSegments )
	{
		string[] raw = path.Contains( PwaPaths.DirectorySeparator, StringComparison.Ordinal ) && !path.Contains( '\\' )
			? path.Split( s_directorySeparatorOnly, StringSplitOptions.RemoveEmptyEntries )
			: path.Split( s_mixedSeparators, StringSplitOptions.RemoveEmptyEntries );

		if( raw.Length == 0 ) {
			hasSegments = false;
			return [];
		}

		string rootName = this.GetName( 0 );
		ReadOnlySpan<char> first = raw[ 0 ].AsSpan();
		bool matchesSnapshotRoot = first.Equals( rootName, PwaPaths.PathComparison )
			|| ( !OperatingSystem.IsWindows() && this.GetRecord( 0 ).IsRemote && first.Equals( rootName, StringComparison.OrdinalIgnoreCase ) );
		bool isRootAlias = !matchesSnapshotRoot
			&& this.FindLiveChild( 0, first ) < 0
			&& ( first.Equals( PwaPaths.Root, StringComparison.OrdinalIgnoreCase )
				|| first.Equals( PwaPaths.DefaultRoot, StringComparison.OrdinalIgnoreCase ) );

		string[] result = ( matchesSnapshotRoot || isRootAlias ) ? raw[ 1.. ] : raw;
		hasSegments = result.Length > 0;
		return result;
	}

	internal static int CompareNamesDeterministic( string a, string b )
	{
		int cmp = StringComparer.OrdinalIgnoreCase.Compare( a, b );
		return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( a, b );
	}

	internal static string DedupName( Dictionary<string, string> namePool, string raw )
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

	private static DirectoryNode[]? SortChildrenCopy( List<DirectoryNode> children )
	{
		if( children.Count <= 1 ) {
			return null;
		}

		bool alreadySorted = true;
		for( int i = 1; i < children.Count; i++ ) {
			if( CompareNamesDeterministic( children[ i - 1 ].Name, children[ i ].Name ) > 0 ) {
				alreadySorted = false;
				break;
			}
		}
		if( alreadySorted ) {
			return null;
		}

		DirectoryNode[] sorted = [ .. children ];
		Array.Sort( sorted, static ( a, b ) => CompareNamesDeterministic( a.Name, b.Name ) );
		return sorted;
	}

	private struct CompactFrame
	{
		public int OldIdx;
		public int NewIdx;
		public int NextOldChild;
		public int FirstNewChild;
		public int LastNewChild;
		public int ChildCount;
		public int SubtreeSize;
		public ushort Depth;
	}

	private struct DirectoryNodeBuildFrame
	{
		public DirectoryNode Node;
		public DirectoryNode[]? SortedChildren;
		public int NewIdx;
		public int NextChildPos;
		public int FirstNewChild;
		public int LastNewChild;
		public int SubtreeSize;
		public ushort Depth;
	}

	private struct CowPatchWriter
	{
		private readonly List<TreeNodeRecord[]> _recordPages;
		private readonly List<string[]> _namePages;
		private readonly bool[] _clonedRecordPages;
		private readonly bool[] _clonedNamePages;
		private readonly int _baseCount;
		private readonly bool _includeDeleted;
		private int _count;
		private int _liveCount;
		private int _tombstoneCount;

		public CowPatchWriter( FolderTreeSnapshot source, int extraNodesNeeded )
		{
			int expectedMaxCount = source.Count + extraNodesNeeded;
			int expectedMaxPages = Math.Max( source._recordPages.Length, ( expectedMaxCount + PageMask ) >> PageShift );

			this._recordPages = new List<TreeNodeRecord[]>( expectedMaxPages );
			this._recordPages.AddRange( source._recordPages );
			this._namePages = new List<string[]>( expectedMaxPages );
			this._namePages.AddRange( source._namePages );
			this._clonedRecordPages = new bool[ expectedMaxPages ];
			this._clonedNamePages = new bool[ expectedMaxPages ];
			this._baseCount = source.BaseCount;
			this._includeDeleted = source.IncludeDeleted;
			this._count = source.Count;
			this._liveCount = source.LiveCount;
			this._tombstoneCount = source.TombstoneCount;
		}

		public TreeNodeRecord GetRecord( int index ) => this._recordPages[ index >> PageShift ][ index & PageMask ];

		public string GetName( int index ) => this._namePages[ index >> PageShift ][ index & PageMask ];

		public ref TreeNodeRecord GetMutableRecord( int index )
		{
			int pageIdx = index >> PageShift;
			if( !this._clonedRecordPages[ pageIdx ] ) {
				TreeNodeRecord[] clone = new TreeNodeRecord[ PageSize ];
				Array.Copy( this._recordPages[ pageIdx ], clone, PageSize );
				this._recordPages[ pageIdx ] = clone;
				this._clonedRecordPages[ pageIdx ] = true;
			}
			return ref this._recordPages[ pageIdx ][ index & PageMask ];
		}

		public int AppendNode( TreeNodeRecord record, string name )
		{
			int index = this._count;
			int pageIdx = index >> PageShift;
			int slotIdx = index & PageMask;

			if( pageIdx == this._recordPages.Count ) {
				this._recordPages.Add( new TreeNodeRecord[ PageSize ] );
				this._namePages.Add( new string[ PageSize ] );
				this._clonedRecordPages[ pageIdx ] = true;
				this._clonedNamePages[ pageIdx ] = true;
			} else {
				if( !this._clonedRecordPages[ pageIdx ] ) {
					TreeNodeRecord[] recClone = new TreeNodeRecord[ PageSize ];
					Array.Copy( this._recordPages[ pageIdx ], recClone, PageSize );
					this._recordPages[ pageIdx ] = recClone;
					this._clonedRecordPages[ pageIdx ] = true;
				}
				if( !this._clonedNamePages[ pageIdx ] ) {
					string[] nameClone = new string[ PageSize ];
					Array.Copy( this._namePages[ pageIdx ], nameClone, PageSize );
					this._namePages[ pageIdx ] = nameClone;
					this._clonedNamePages[ pageIdx ] = true;
				}
			}

			this._recordPages[ pageIdx ][ slotIdx ] = record;
			this._namePages[ pageIdx ][ slotIdx ] = name;
			this._count++;
			this._liveCount++;
			return index;
		}

		public void MarkTombstoned()
		{
			this._tombstoneCount++;
			this._liveCount--;
		}

		public FolderTreeSnapshot ToSnapshot( long version )
			=> new(
				[ .. this._recordPages ],
				[ .. this._namePages ],
				this._count,
				this._liveCount,
				this._baseCount,
				this._tombstoneCount,
				this._includeDeleted,
				version );
	}
}

internal sealed class PagedSnapshotWriter
{
	private readonly List<TreeNodeRecord[]> _recordPages;
	private readonly List<string[]> _namePages;
	private int _count;

	public PagedSnapshotWriter( int initialCapacity )
	{
		int pageCapacity = initialCapacity > 0
			? Math.Max( 1, ( initialCapacity + FolderTreeSnapshot.PageMask ) >> FolderTreeSnapshot.PageShift )
			: 1;
		this._recordPages = new List<TreeNodeRecord[]>( pageCapacity );
		this._namePages = new List<string[]>( pageCapacity );
	}

	public int Allocate( TreeNodeRecord record, string name )
	{
		int index = this._count;
		int pageIdx = index >> FolderTreeSnapshot.PageShift;
		int slotIdx = index & FolderTreeSnapshot.PageMask;
		if( pageIdx == this._recordPages.Count ) {
			this._recordPages.Add( new TreeNodeRecord[ FolderTreeSnapshot.PageSize ] );
			this._namePages.Add( new string[ FolderTreeSnapshot.PageSize ] );
		}
		this._recordPages[ pageIdx ][ slotIdx ] = record;
		this._namePages[ pageIdx ][ slotIdx ] = name;
		this._count++;
		return index;
	}

	public ref TreeNodeRecord GetMutableRecord( int index )
		=> ref this._recordPages[ index >> FolderTreeSnapshot.PageShift ][ index & FolderTreeSnapshot.PageMask ];

	public FolderTreeSnapshot ToCanonicalSnapshot( bool includeDeleted, long version )
		=> new(
			[ .. this._recordPages ],
			[ .. this._namePages ],
			this._count,
			this._count,
			this._count,
			0,
			includeDeleted,
			version );
}

internal static class FolderTreeSnapshotBuilder
{
	private static readonly Comparison<MergedChild> s_byNameDeterministic = static ( MergedChild a, MergedChild b ) => {
		int cmp = FolderTreeSnapshot.CompareNamesDeterministic( a.Name, b.Name );
		return cmp != 0 ? cmp : a.DirectoryId.CompareTo( b.DirectoryId );
	};

	public static FolderTreeSnapshot Build(
		int rootId,
		string? remoteRootName,
		bool rootDeletedFallback,
		bool includeDeleted,
		FlatRemoteDirectory[][] remoteChunks,
		PagedLocalDirList localDirs,
		bool rootExists,
		long version = 1,
		CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();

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

		Dictionary<int, List<int>>? localChildrenByParent = BuildLocalChildrenByParent( localDirs, token );
		Dictionary<string, string> namePool = new( StringComparer.Ordinal );

		string resolvedRootName = !string.IsNullOrWhiteSpace( remoteRootName )
			? remoteRootName.Trim()
			: ( remoteById.TryGetValue( rootId, out FlatRemoteDirectory rootMeta ) && !string.IsNullOrWhiteSpace( rootMeta.Name )
				? rootMeta.Name.Trim()
				: OdooDefaults.Instance.ServerRootName );
		bool rootIsDeleted = remoteById.TryGetValue( rootId, out FlatRemoteDirectory foundRoot )
			? foundRoot.IsDeleted
			: rootDeletedFallback;

		FolderNodeFlags rootFlags = ( rootId != 0 ? FolderNodeFlags.IsRemote : FolderNodeFlags.None )
			| ( rootExists ? FolderNodeFlags.ExistsLocally : FolderNodeFlags.None )
			| ( rootIsDeleted ? FolderNodeFlags.IsDeleted : FolderNodeFlags.None );

		PagedSnapshotWriter writer = new( remoteById.Count + localDirs.Count );
		int rootIdx = writer.Allocate(
			new TreeNodeRecord( -1, -1, -1, 1, 0, rootId, 0, rootFlags, 0 ),
			FolderTreeSnapshot.DedupName( namePool, resolvedRootName ) );

		HashSet<int> visited = [ rootId ];
		List<MergedChild>? rootChildren = BuildMergedChildren(
			rootId,
			-1,
			remoteById,
			remoteChildrenByParent,
			visited,
			localDirs,
			localChildrenByParent,
			namePool,
			token );

		List<BuildFrame> stack =
		[
			new BuildFrame
			{
				NodeIdx = rootIdx,
				Children = rootChildren,
				NextChildPos = 0,
				FirstNewChild = -1,
				LastNewChild = -1,
				SubtreeSize = 1,
				Depth = 0,
			},
		];

		while( stack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			Span<BuildFrame> stackSpan = CollectionsMarshal.AsSpan( stack );
			ref BuildFrame top = ref stackSpan[ stackSpan.Length - 1 ];

			if( top.Children is not null && top.NextChildPos < top.Children.Count ) {
				MergedChild child = top.Children[ top.NextChildPos++ ];
				ushort childDepth = ( ushort )Math.Min( ushort.MaxValue, top.Depth + 1 );
				int childIdx = writer.Allocate(
					new TreeNodeRecord( top.NodeIdx, -1, -1, 1, 0, child.DirectoryId, childDepth, child.Flags, 0 ),
					child.Name );

				if( top.FirstNewChild < 0 ) {
					top.FirstNewChild = childIdx;
				} else {
					ref TreeNodeRecord prevRec = ref writer.GetMutableRecord( top.LastNewChild );
					prevRec = prevRec with { NextSibling = childIdx };
				}
				top.LastNewChild = childIdx;

				List<MergedChild>? grandChildren = BuildMergedChildren(
					child.DirectoryId,
					child.LocalIdx,
					remoteById,
					remoteChildrenByParent,
					visited,
					localDirs,
					localChildrenByParent,
					namePool,
					token );

				if( grandChildren is null ) {
					top.SubtreeSize++;
				} else {
					stack.Add( new BuildFrame {
						NodeIdx = childIdx,
						Children = grandChildren,
						NextChildPos = 0,
						FirstNewChild = -1,
						LastNewChild = -1,
						SubtreeSize = 1,
						Depth = childDepth,
					} );
				}
			} else {
				BuildFrame finished = stack[ ^1 ];
				stack.RemoveAt( stack.Count - 1 );

				int childCount = finished.Children?.Count ?? 0;
				ref TreeNodeRecord nodeRec = ref writer.GetMutableRecord( finished.NodeIdx );
				nodeRec = nodeRec with {
					FirstChild = finished.FirstNewChild,
					ChildCount = childCount,
					SubtreeSize = finished.SubtreeSize,
				};

				if( stack.Count > 0 ) {
					CollectionsMarshal.AsSpan( stack )[ ^1 ].SubtreeSize += finished.SubtreeSize;
				}
			}
		}

		return writer.ToCanonicalSnapshot( includeDeleted, version );
	}

	public static FolderTreeSnapshot? ResyncLocalOverlay(
		FolderTreeSnapshot current,
		PagedLocalDirList localDirs,
		bool rootExists,
		CancellationToken token )
	{
		if( current.Count == 0 || current.IsTombstoned( 0 ) ) {
			return null;
		}

		Dictionary<int, List<int>>? localChildrenByParent = BuildLocalChildrenByParent( localDirs, token );
		token.ThrowIfCancellationRequested();

		if( !HasOverlayChanges( current, localDirs, localChildrenByParent, rootExists, token ) ) {
			return null;
		}

		Dictionary<string, string> namePool = new( StringComparer.Ordinal );
		PagedSnapshotWriter writer = new( Math.Max( current.LiveCount, localDirs.Count ) );

		TreeNodeRecord oldRoot = current.GetRecord( 0 );
		FolderNodeFlags rootFlags = ( oldRoot.Flags & ~FolderNodeFlags.Tombstone & ~FolderNodeFlags.ExistsLocally )
			| ( rootExists ? FolderNodeFlags.ExistsLocally : FolderNodeFlags.None );
		int rootIdx = writer.Allocate(
			new TreeNodeRecord( -1, -1, -1, 1, 0, oldRoot.DirectoryId, 0, rootFlags, 0 ),
			FolderTreeSnapshot.DedupName( namePool, current.GetName( 0 ) ) );

		List<OverlayChild>? rootChildren = BuildMergedOverlayChildren(
			current,
			0,
			-1,
			localDirs,
			localChildrenByParent,
			namePool,
			token );

		List<OverlayBuildFrame> stack =
		[
			new OverlayBuildFrame
			{
				NodeIdx = rootIdx,
				Children = rootChildren,
				NextChildPos = 0,
				FirstNewChild = -1,
				LastNewChild = -1,
				SubtreeSize = 1,
				Depth = 0,
			},
		];

		while( stack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			Span<OverlayBuildFrame> stackSpan = CollectionsMarshal.AsSpan( stack );
			ref OverlayBuildFrame top = ref stackSpan[ stackSpan.Length - 1 ];

			if( top.Children is not null && top.NextChildPos < top.Children.Count ) {
				OverlayChild child = top.Children[ top.NextChildPos++ ];
				ushort childDepth = ( ushort )Math.Min( ushort.MaxValue, top.Depth + 1 );
				int childIdx = writer.Allocate(
					new TreeNodeRecord( top.NodeIdx, -1, -1, 1, 0, child.DirectoryId, childDepth, child.Flags, 0 ),
					child.Name );

				if( top.FirstNewChild < 0 ) {
					top.FirstNewChild = childIdx;
				} else {
					ref TreeNodeRecord prevRec = ref writer.GetMutableRecord( top.LastNewChild );
					prevRec = prevRec with { NextSibling = childIdx };
				}
				top.LastNewChild = childIdx;

				List<OverlayChild>? grandChildren = BuildMergedOverlayChildren(
					current,
					child.OldSnapIdx,
					child.LocalIdx,
					localDirs,
					localChildrenByParent,
					namePool,
					token );

				if( grandChildren is null ) {
					top.SubtreeSize++;
				} else {
					stack.Add( new OverlayBuildFrame {
						NodeIdx = childIdx,
						Children = grandChildren,
						NextChildPos = 0,
						FirstNewChild = -1,
						LastNewChild = -1,
						SubtreeSize = 1,
						Depth = childDepth,
					} );
				}
			} else {
				OverlayBuildFrame finished = stack[ ^1 ];
				stack.RemoveAt( stack.Count - 1 );

				int childCount = finished.Children?.Count ?? 0;
				ref TreeNodeRecord nodeRec = ref writer.GetMutableRecord( finished.NodeIdx );
				nodeRec = nodeRec with {
					FirstChild = finished.FirstNewChild,
					ChildCount = childCount,
					SubtreeSize = finished.SubtreeSize,
				};

				if( stack.Count > 0 ) {
					CollectionsMarshal.AsSpan( stack )[ ^1 ].SubtreeSize += finished.SubtreeSize;
				}
			}
		}

		return writer.ToCanonicalSnapshot( current.IncludeDeleted, current.Version + 1 );
	}

	internal static Dictionary<int, List<int>>? BuildLocalChildrenByParent(
		PagedLocalDirList localDirs,
		CancellationToken token )
	{
		if( localDirs.Count == 0 ) {
			return null;
		}

		Dictionary<int, List<int>> localChildrenByParent = [];
		for( int i = 0; i < localDirs.Count; i++ ) {
			token.ThrowIfCancellationRequested();
			int pIdx = localDirs[ i ].ParentIdx;
			if( !localChildrenByParent.TryGetValue( pIdx, out List<int>? list ) ) {
				localChildrenByParent[ pIdx ] = list = [];
			}
			list.Add( i );
		}
		return localChildrenByParent;
	}

	private static List<MergedChild>? BuildMergedChildren(
		int remoteParentId,
		int localParentIdx,
		Dictionary<int, FlatRemoteDirectory> remoteById,
		Dictionary<int, List<int>> remoteChildrenByParent,
		HashSet<int> visited,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>>? localChildrenByParent,
		Dictionary<string, string> namePool,
		CancellationToken token )
	{
		List<int>? remoteKidIds = remoteParentId > 0 && remoteChildrenByParent.TryGetValue( remoteParentId, out List<int>? rKids )
			? rKids
			: null;
		List<int>? localKidIds = localChildrenByParent is not null
			&& localParentIdx >= -1
			&& localChildrenByParent.TryGetValue( localParentIdx, out List<int>? lKids )
			? lKids
			: null;

		if( remoteKidIds is null && localKidIds is null ) {
			return null;
		}

		List<MergedChild> merged = new( ( remoteKidIds?.Count ?? 0 ) + ( localKidIds?.Count ?? 0 ) );
		if( remoteKidIds is not null ) {
			for( int i = 0; i < remoteKidIds.Count; i++ ) {
				token.ThrowIfCancellationRequested();
				int childId = remoteKidIds[ i ];
				if( !visited.Add( childId ) || !remoteById.TryGetValue( childId, out FlatRemoteDirectory childMeta ) ) {
					continue;
				}
				string childName = FolderTreeSnapshot.DedupName(
					namePool,
					childMeta.Name is { Length: > 0 } n ? n : PwaPaths.Root );
				FolderNodeFlags flags = FolderNodeFlags.IsRemote
					| ( childMeta.IsDeleted ? FolderNodeFlags.IsDeleted : FolderNodeFlags.None );
				merged.Add( new MergedChild( childName, childMeta.Id, -2, flags ) );
			}
		}

		if( localKidIds is not null ) {
			int remoteCount = merged.Count;
			if( remoteCount == 0 ) {
				for( int i = 0; i < localKidIds.Count; i++ ) {
					int localIdx = localKidIds[ i ];
					string localName = FolderTreeSnapshot.DedupName( namePool, localDirs[ localIdx ].Name );
					merged.Add( new MergedChild( localName, 0, localIdx, FolderNodeFlags.ExistsLocally ) );
				}
			} else {
				MergeLocalIntoMergedChildren( merged, remoteCount, localDirs, localKidIds, namePool );
			}
		}

		if( merged.Count == 0 ) {
			return null;
		}
		if( merged.Count > 1 ) {
			merged.Sort( s_byNameDeterministic );
		}
		return merged;
	}

	private static void MergeLocalIntoMergedChildren(
		List<MergedChild> merged,
		int remoteCount,
		PagedLocalDirList localDirs,
		List<int> localKidIds,
		Dictionary<string, string> namePool )
	{
		bool checkRemoteCiFallback = !OperatingSystem.IsWindows();
		bool[] matched = ArrayPool<bool>.Shared.Rent( remoteCount );
		Array.Clear( matched, 0, remoteCount );

		try {
			Dictionary<string, int>? exactMap = null;
			Dictionary<string, int>? remoteCi = null;
			if( remoteCount > 16 ) {
				exactMap = new Dictionary<string, int>( remoteCount, PwaPaths.PathComparer );
				if( checkRemoteCiFallback ) {
					remoteCi = new Dictionary<string, int>( remoteCount, StringComparer.OrdinalIgnoreCase );
				}
				for( int i = 0; i < remoteCount; i++ ) {
					string rName = merged[ i ].Name;
					exactMap.TryAdd( rName, i );
					remoteCi?.TryAdd( rName, i );
				}
			}

			List<int>? nonExact = null;
			for( int i = 0; i < localKidIds.Count; i++ ) {
				int localIdx = localKidIds[ i ];
				string localName = localDirs[ localIdx ].Name;
				int matchIdx = exactMap is not null
					? ( exactMap.TryGetValue( localName, out int foundIdx ) ? foundIdx : -1 )
					: FindExactRemoteIndex( merged, remoteCount, localName );

				if( matchIdx >= 0 ) {
					if( !matched[ matchIdx ] ) {
						matched[ matchIdx ] = true;
						MergedChild existing = merged[ matchIdx ];
						merged[ matchIdx ] = existing with {
							LocalIdx = localIdx,
							Flags = existing.Flags | FolderNodeFlags.ExistsLocally,
						};
					}
				} else if( checkRemoteCiFallback ) {
					( nonExact ??= [] ).Add( localIdx );
				} else {
					merged.Add( new MergedChild(
						FolderTreeSnapshot.DedupName( namePool, localName ),
						0,
						localIdx,
						FolderNodeFlags.ExistsLocally ) );
				}
			}

			if( nonExact is not null ) {
				for( int i = 0; i < nonExact.Count; i++ ) {
					int localIdx = nonExact[ i ];
					string localName = localDirs[ localIdx ].Name;
					int matchIdx = remoteCi is not null
						? ( remoteCi.TryGetValue( localName, out int foundIdx ) ? foundIdx : -1 )
						: FindCiRemoteIndex( merged, remoteCount, localName );

					if( matchIdx >= 0 ) {
						if( !matched[ matchIdx ] ) {
							matched[ matchIdx ] = true;
							MergedChild existing = merged[ matchIdx ];
							merged[ matchIdx ] = existing with {
								LocalIdx = localIdx,
								Flags = existing.Flags | FolderNodeFlags.ExistsLocally,
							};
						}
					} else {
						merged.Add( new MergedChild(
							FolderTreeSnapshot.DedupName( namePool, localName ),
							0,
							localIdx,
							FolderNodeFlags.ExistsLocally ) );
					}
				}
			}
		} finally {
			ArrayPool<bool>.Shared.Return( matched );
		}
	}

	private static bool HasOverlayChanges(
		FolderTreeSnapshot current,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>>? localChildrenByParent,
		bool rootExists,
		CancellationToken token )
	{
		if( current.GetRecord( 0 ).ExistsLocally != rootExists ) {
			return true;
		}

		bool checkRemoteCiFallback = !OperatingSystem.IsWindows();
		Stack<(int SnapIdx, int LocalParentIdx)> stack = new();
		stack.Push( (0, -1) );

		List<(int SnapIdx, string Name, TreeNodeRecord Record)> snapKids = [];
		while( stack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			(int snapIdx, int localParentIdx) = stack.Pop();

			snapKids.Clear();
			int childIdx = current.GetRecord( snapIdx ).FirstChild;
			while( childIdx >= 0 ) {
				TreeNodeRecord childRec = current.GetRecord( childIdx );
				if( !childRec.IsTombstoned ) {
					snapKids.Add( (childIdx, current.GetName( childIdx ), childRec) );
				}
				childIdx = childRec.NextSibling;
			}

			List<int>? localKidIds = localChildrenByParent is not null
				&& localParentIdx >= -1
				&& localChildrenByParent.TryGetValue( localParentIdx, out List<int>? lKids )
				? lKids
				: null;

			if( localKidIds is null ) {
				for( int i = 0; i < snapKids.Count; i++ ) {
					(int cIdx, _, TreeNodeRecord cRec) = snapKids[ i ];
					if( !cRec.IsRemote || cRec.ExistsLocally ) {
						return true;
					}
					if( cRec.FirstChild >= 0 ) {
						stack.Push( (cIdx, -2) );
					}
				}
				continue;
			}

			if( snapKids.Count == 0 ) {
				return true;
			}

			int existingCount = snapKids.Count;
			bool[] matched = ArrayPool<bool>.Shared.Rent( existingCount );
			Array.Clear( matched, 0, existingCount );
			try {
				Dictionary<string, int>? exactMap = null;
				Dictionary<string, int>? remoteCi = null;
				if( existingCount > 16 ) {
					exactMap = new Dictionary<string, int>( existingCount, PwaPaths.PathComparer );
					for( int i = 0; i < existingCount; i++ ) {
						exactMap.TryAdd( snapKids[ i ].Name, i );
						if( checkRemoteCiFallback && snapKids[ i ].Record.IsRemote ) {
							remoteCi ??= new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
							remoteCi.TryAdd( snapKids[ i ].Name, i );
						}
					}
				}

				bool canFallbackToRemoteCi = checkRemoteCiFallback && ( exactMap is null || remoteCi is not null );
				List<int>? nonExact = null;

				for( int i = 0; i < localKidIds.Count; i++ ) {
					int localIdx = localKidIds[ i ];
					string localName = localDirs[ localIdx ].Name;
					int matchIdx = exactMap is not null
						? ( exactMap.TryGetValue( localName, out int foundIdx ) ? foundIdx : -1 )
						: FindExactSnapKidIndex( snapKids, localName );

					if( matchIdx >= 0 ) {
						(int cIdx, _, TreeNodeRecord cRec) = snapKids[ matchIdx ];
						if( !cRec.ExistsLocally ) {
							return true;
						}
						bool firstMatch = !matched[ matchIdx ];
						matched[ matchIdx ] = true;
						if( firstMatch && ( cRec.FirstChild >= 0 || localChildrenByParent!.ContainsKey( localIdx ) ) ) {
							stack.Push( (cIdx, localIdx) );
						}
					} else if( canFallbackToRemoteCi ) {
						( nonExact ??= [] ).Add( localIdx );
					} else {
						return true;
					}
				}

				if( nonExact is not null ) {
					for( int i = 0; i < nonExact.Count; i++ ) {
						int localIdx = nonExact[ i ];
						string localName = localDirs[ localIdx ].Name;
						int matchIdx = remoteCi is not null
							? ( remoteCi.TryGetValue( localName, out int foundIdx ) && !matched[ foundIdx ] ? foundIdx : -1 )
							: FindUnmatchedRemoteCiSnapKidIndex( snapKids, localName, matched );
						if( matchIdx < 0 ) {
							return true;
						}

						(int cIdx, _, TreeNodeRecord cRec) = snapKids[ matchIdx ];
						if( !cRec.ExistsLocally ) {
							return true;
						}
						matched[ matchIdx ] = true;
						if( cRec.FirstChild >= 0 || localChildrenByParent!.ContainsKey( localIdx ) ) {
							stack.Push( (cIdx, localIdx) );
						}
					}
				}

				for( int i = 0; i < existingCount; i++ ) {
					if( matched[ i ] ) {
						continue;
					}
					(int cIdx, _, TreeNodeRecord cRec) = snapKids[ i ];
					if( !cRec.IsRemote || cRec.ExistsLocally ) {
						return true;
					}
					if( cRec.FirstChild >= 0 ) {
						stack.Push( (cIdx, -2) );
					}
				}
			} finally {
				ArrayPool<bool>.Shared.Return( matched );
			}
		}

		return false;
	}

	private static List<OverlayChild>? BuildMergedOverlayChildren(
		FolderTreeSnapshot current,
		int oldSnapParentIdx,
		int localParentIdx,
		PagedLocalDirList localDirs,
		Dictionary<int, List<int>>? localChildrenByParent,
		Dictionary<string, string> namePool,
		CancellationToken token )
	{
		List<int>? localKidIds = localChildrenByParent is not null
			&& localParentIdx >= -1
			&& localChildrenByParent.TryGetValue( localParentIdx, out List<int>? lKids )
			? lKids
			: null;

		List<(int SnapIdx, string Name, TreeNodeRecord Record)> snapKids = [];
		if( oldSnapParentIdx >= 0 ) {
			int childIdx = current.GetRecord( oldSnapParentIdx ).FirstChild;
			while( childIdx >= 0 ) {
				TreeNodeRecord childRec = current.GetRecord( childIdx );
				if( !childRec.IsTombstoned ) {
					snapKids.Add( (childIdx, current.GetName( childIdx ), childRec) );
				}
				childIdx = childRec.NextSibling;
			}
		}

		if( snapKids.Count == 0 && localKidIds is null ) {
			return null;
		}

		List<OverlayChild> result = new( snapKids.Count + ( localKidIds?.Count ?? 0 ) );

		if( localKidIds is null ) {
			for( int i = 0; i < snapKids.Count; i++ ) {
				token.ThrowIfCancellationRequested();
				(int sIdx, string sName, TreeNodeRecord sRec) = snapKids[ i ];
				if( !sRec.IsRemote ) {
					continue;
				}
				FolderNodeFlags flags = ( sRec.Flags & ~FolderNodeFlags.Tombstone & ~FolderNodeFlags.ExistsLocally );
				result.Add( new OverlayChild(
					FolderTreeSnapshot.DedupName( namePool, sName ),
					sRec.DirectoryId,
					sIdx,
					-2,
					flags ) );
			}
			if( result.Count > 1 ) {
				result.Sort( static ( a, b ) => {
					int cmp = FolderTreeSnapshot.CompareNamesDeterministic( a.Name, b.Name );
					return cmp != 0 ? cmp : a.DirectoryId.CompareTo( b.DirectoryId );
				} );
			}
			return result.Count == 0 ? null : result;
		}

		if( snapKids.Count == 0 ) {
			for( int i = 0; i < localKidIds.Count; i++ ) {
				int localIdx = localKidIds[ i ];
				result.Add( new OverlayChild(
					FolderTreeSnapshot.DedupName( namePool, localDirs[ localIdx ].Name ),
					0,
					-1,
					localIdx,
					FolderNodeFlags.ExistsLocally ) );
			}
			if( result.Count > 1 ) {
				result.Sort( static ( a, b ) => FolderTreeSnapshot.CompareNamesDeterministic( a.Name, b.Name ) );
			}
			return result.Count == 0 ? null : result;
		}

		bool checkRemoteCiFallback = !OperatingSystem.IsWindows();
		int existingCount = snapKids.Count;
		int[] matchedLocalIdx = ArrayPool<int>.Shared.Rent( existingCount );
		Array.Fill( matchedLocalIdx, -1, 0, existingCount );

		try {
			Dictionary<string, int>? exactMap = null;
			Dictionary<string, int>? remoteCi = null;
			if( existingCount > 16 ) {
				exactMap = new Dictionary<string, int>( existingCount, PwaPaths.PathComparer );
				for( int i = 0; i < existingCount; i++ ) {
					exactMap.TryAdd( snapKids[ i ].Name, i );
					if( checkRemoteCiFallback && snapKids[ i ].Record.IsRemote ) {
						remoteCi ??= new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
						remoteCi.TryAdd( snapKids[ i ].Name, i );
					}
				}
			}

			bool canFallbackToRemoteCi = checkRemoteCiFallback && ( exactMap is null || remoteCi is not null );
			List<int>? nonExact = null;

			for( int i = 0; i < localKidIds.Count; i++ ) {
				int localIdx = localKidIds[ i ];
				string localName = localDirs[ localIdx ].Name;
				int matchIdx = exactMap is not null
					? ( exactMap.TryGetValue( localName, out int foundIdx ) ? foundIdx : -1 )
					: FindExactSnapKidIndex( snapKids, localName );

				if( matchIdx >= 0 ) {
					if( matchedLocalIdx[ matchIdx ] < 0 ) {
						matchedLocalIdx[ matchIdx ] = localIdx;
					}
				} else if( canFallbackToRemoteCi ) {
					( nonExact ??= [] ).Add( localIdx );
				} else {
					result.Add( new OverlayChild(
						FolderTreeSnapshot.DedupName( namePool, localName ),
						0,
						-1,
						localIdx,
						FolderNodeFlags.ExistsLocally ) );
				}
			}

			if( nonExact is not null ) {
				for( int i = 0; i < nonExact.Count; i++ ) {
					int localIdx = nonExact[ i ];
					string localName = localDirs[ localIdx ].Name;
					int matchIdx = -1;
					if( remoteCi is not null ) {
						if( remoteCi.TryGetValue( localName, out int foundIdx ) && matchedLocalIdx[ foundIdx ] < 0 ) {
							matchIdx = foundIdx;
						}
					} else {
						for( int j = 0; j < existingCount; j++ ) {
							if( matchedLocalIdx[ j ] < 0 && snapKids[ j ].Record.IsRemote
								&& string.Equals( snapKids[ j ].Name, localName, StringComparison.OrdinalIgnoreCase ) ) {
								matchIdx = j;
								break;
							}
						}
					}

					if( matchIdx >= 0 ) {
						matchedLocalIdx[ matchIdx ] = localIdx;
					} else {
						result.Add( new OverlayChild(
							FolderTreeSnapshot.DedupName( namePool, localName ),
							0,
							-1,
							localIdx,
							FolderNodeFlags.ExistsLocally ) );
					}
				}
			}

			for( int i = 0; i < existingCount; i++ ) {
				(int sIdx, string sName, TreeNodeRecord sRec) = snapKids[ i ];
				int matchedLocal = matchedLocalIdx[ i ];
				if( matchedLocal >= 0 ) {
					FolderNodeFlags flags = ( sRec.Flags & ~FolderNodeFlags.Tombstone ) | FolderNodeFlags.ExistsLocally;
					result.Add( new OverlayChild(
						FolderTreeSnapshot.DedupName( namePool, sName ),
						sRec.DirectoryId,
						sIdx,
						matchedLocal,
						flags ) );
				} else if( sRec.IsRemote ) {
					FolderNodeFlags flags = sRec.Flags & ~FolderNodeFlags.Tombstone & ~FolderNodeFlags.ExistsLocally;
					result.Add( new OverlayChild(
						FolderTreeSnapshot.DedupName( namePool, sName ),
						sRec.DirectoryId,
						sIdx,
						-2,
						flags ) );
				}
			}
		} finally {
			ArrayPool<int>.Shared.Return( matchedLocalIdx );
		}

		if( result.Count == 0 ) {
			return null;
		}
		if( result.Count > 1 ) {
			result.Sort( static ( a, b ) => {
				int cmp = FolderTreeSnapshot.CompareNamesDeterministic( a.Name, b.Name );
				return cmp != 0 ? cmp : a.DirectoryId.CompareTo( b.DirectoryId );
			} );
		}
		return result;
	}

	private static int FindExactRemoteIndex( List<MergedChild> merged, int remoteCount, string localName )
	{
		for( int i = 0; i < remoteCount; i++ ) {
			if( string.Equals( merged[ i ].Name, localName, PwaPaths.PathComparison ) ) {
				return i;
			}
		}
		return -1;
	}

	private static int FindCiRemoteIndex( List<MergedChild> merged, int remoteCount, string localName )
	{
		for( int i = 0; i < remoteCount; i++ ) {
			if( string.Equals( merged[ i ].Name, localName, StringComparison.OrdinalIgnoreCase ) ) {
				return i;
			}
		}
		return -1;
	}

	private static int FindExactSnapKidIndex( List<(int SnapIdx, string Name, TreeNodeRecord Record)> snapKids, string localName )
	{
		for( int i = 0; i < snapKids.Count; i++ ) {
			if( string.Equals( snapKids[ i ].Name, localName, PwaPaths.PathComparison ) ) {
				return i;
			}
		}
		return -1;
	}

	private static int FindUnmatchedRemoteCiSnapKidIndex(
		List<(int SnapIdx, string Name, TreeNodeRecord Record)> snapKids,
		string localName,
		bool[] matched )
	{
		for( int i = 0; i < snapKids.Count; i++ ) {
			if( !matched[ i ] && snapKids[ i ].Record.IsRemote
				&& string.Equals( snapKids[ i ].Name, localName, StringComparison.OrdinalIgnoreCase ) ) {
				return i;
			}
		}
		return -1;
	}

	private readonly record struct MergedChild( string Name, int DirectoryId, int LocalIdx, FolderNodeFlags Flags );

	private readonly record struct OverlayChild( string Name, int DirectoryId, int OldSnapIdx, int LocalIdx, FolderNodeFlags Flags );

	private struct BuildFrame
	{
		public int NodeIdx;
		public List<MergedChild>? Children;
		public int NextChildPos;
		public int FirstNewChild;
		public int LastNewChild;
		public int SubtreeSize;
		public ushort Depth;
	}

	private struct OverlayBuildFrame
	{
		public int NodeIdx;
		public List<OverlayChild>? Children;
		public int NextChildPos;
		public int FirstNewChild;
		public int LastNewChild;
		public int SubtreeSize;
		public ushort Depth;
	}
}