using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Presentation.Pipelines;

namespace HackPDM.Presentation.FileManager;

/// <summary>Viewport-materialized row snapshot for a single visible folder node (0 per-node allocation in projection).</summary>
public readonly record struct FolderRowSnapshot(
	FolderNodeId NodeId,
	int VisibleRow,
	string Name,
	string FullPath,
	int DirectoryId,
	FolderOriginKind Origin,
	int Depth,
	bool IsDeleted,
	bool ExistsLocally,
	bool HasChildren,
	bool IsExpanded,
	bool IsLastSibling,
	bool IsSelected,
	bool IsDirectMatch );

/// <summary>Breadcrumb ancestor entry for the currently selected folder.</summary>
public readonly record struct FolderBreadcrumbItem(
	FolderNodeId NodeId,
	string Name,
	int Depth,
	bool IsLastSibling );

/// <summary>Read-only viewport topology contract for virtualized folder trees.</summary>
public interface ITreeViewportTopology
{
	int VisibleSlotCount { get; }
	FolderNodeId SelectedNode { get; }
	int SelectedVisibleRow { get; }
	IReadOnlyList<FolderBreadcrumbItem> SelectedAncestorChain { get; }
	FolderRowSnapshot GetSlot( int visibleRow );
	FolderNodeId GetParent( FolderNodeId nodeId );
	bool TryResolveAncestorAtDepth( FolderNodeId nodeId, int targetDepth, out FolderNodeId ancestorId );
	bool IsLastSibling( FolderNodeId nodeId );
}

/// <summary>Bounded folder expansion state with base depth and capped explicit path overrides.</summary>
public sealed record FolderExpansionIntent
{
	public const int MaxExplicitOverrides = 2_000;

	public FolderExpansionIntent(
		int baseExpandDepth,
		HashSet<string> explicitExpanded,
		HashSet<string> explicitCollapsed )
	{
		ArgumentNullException.ThrowIfNull( explicitExpanded );
		ArgumentNullException.ThrowIfNull( explicitCollapsed );
		if( baseExpandDepth < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( baseExpandDepth ) );
		}

		this.BaseExpandDepth = baseExpandDepth;
		this.ExplicitExpanded = explicitExpanded;
		this.ExplicitCollapsed = explicitCollapsed;
		EnforceCombinedCap( this.ExplicitExpanded, this.ExplicitCollapsed, MaxExplicitOverrides );
	}

	public int BaseExpandDepth { get; set; }
	public HashSet<string> ExplicitExpanded { get; }
	public HashSet<string> ExplicitCollapsed { get; }
	public bool IsAllExpanded => this.BaseExpandDepth == int.MaxValue && this.ExplicitCollapsed.Count == 0;
	public int TotalExplicitCount => this.ExplicitExpanded.Count + this.ExplicitCollapsed.Count;

	public static FolderExpansionIntent CreateDefault( int baseExpandDepth = 1 )
	{
		return new FolderExpansionIntent(
			baseExpandDepth,
			new HashSet<string>( StringComparer.OrdinalIgnoreCase ),
			new HashSet<string>( StringComparer.OrdinalIgnoreCase ) );
	}

	public static FolderExpansionIntent CreateAllExpanded()
	{
		return CreateDefault( int.MaxValue );
	}

	public void SetExpanded( string path, bool expanded )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		if( expanded ) {
			this.ExplicitCollapsed.Remove( path );
			if( !this.ExplicitExpanded.Contains( path ) ) {
				this.MakeRoomForOverride( preferEvicting: this.ExplicitExpanded );
				this.ExplicitExpanded.Add( path );
			}
		} else {
			this.ExplicitExpanded.Remove( path );
			if( !this.ExplicitCollapsed.Contains( path ) ) {
				this.MakeRoomForOverride( preferEvicting: this.ExplicitCollapsed );
				this.ExplicitCollapsed.Add( path );
			}
		}
	}

	public void ClearOverrides()
	{
		this.ExplicitExpanded.Clear();
		this.ExplicitCollapsed.Clear();
	}

	private void MakeRoomForOverride( HashSet<string> preferEvicting )
	{
		while( this.TotalExplicitCount >= MaxExplicitOverrides ) {
			if( !RemoveFirst( preferEvicting ) ) {
				HashSet<string> other = ReferenceEquals( preferEvicting, this.ExplicitExpanded )
					? this.ExplicitCollapsed
					: this.ExplicitExpanded;
				if( !RemoveFirst( other ) ) {
					break;
				}
			}
		}
	}

	private static void EnforceCombinedCap( HashSet<string> expanded, HashSet<string> collapsed, int maxTotal )
	{
		while( expanded.Count + collapsed.Count > maxTotal ) {
			if( expanded.Count >= collapsed.Count ) {
				if( !RemoveFirst( expanded ) ) {
					break;
				}
			} else if( !RemoveFirst( collapsed ) ) {
				break;
			}
		}
	}

	private static bool RemoveFirst( HashSet<string> set )
	{
		foreach( string item in set ) {
			return set.Remove( item );
		}
		return false;
	}
}

/// <summary>Zero-LOH SOH-paged projection of <see cref="FolderTreeSnapshot"/> with stackless filtering and incremental prefix narrowing.</summary>
public sealed class FolderTreeProjection : ITreeViewportTopology
{
	public const int VisibleRowPageShift = 14;
	public const int VisibleRowPageSize = 16_384;

	private FolderTreeSnapshot _snapshot;
	private IFolderFilterPipeline? _folderFilters;
	private IReadOnlyList<IFolderFilter>? _lastOrderedFilters;
	private string? _filterQuery;
	private string _activeTerm = string.Empty;
	private long _incrementalSnapshotVersion = -1;
	private bool _hasIncrementalBase;
	private bool _hasTextFilter;
	private bool _hasAnyFilter;

	private PagedIntArray _visibleRowIndex = new();
	private PagedIntArray _standbyVisibleRowIndex = new();
	private PagedIntArray _directMatchIndices = new();
	private PagedIntArray _scratchDirectMatchIndices = new();

	private readonly PagedBitSet _directMatchBits = new();
	private readonly PagedBitSet _includeBits = new();
	private readonly PagedBitSet _autoExpandBits = new();
	private readonly PagedBitSet _visibleNodeBits = new();
	private readonly PagedBitSet _explicitExpandedBits = new();
	private readonly PagedBitSet _explicitCollapsedBits = new();

	private FolderNodeId _selectedNode = FolderNodeId.None;
	private int _selectedVisibleRow = -1;
	private FolderBreadcrumbItem[] _selectedAncestorChain = [];

	public FolderTreeProjection(
		FolderTreeSnapshot snapshot,
		FolderExpansionIntent? expansionIntent = null,
		IFolderFilterPipeline? folderFilters = null )
	{
		ArgumentNullException.ThrowIfNull( snapshot );
		this._snapshot = snapshot;
		this.ExpansionIntent = expansionIntent ?? FolderExpansionIntent.CreateDefault();
		this._folderFilters = folderFilters;
		this.Rebuild( CancellationToken.None );
	}

	public FolderTreeSnapshot Snapshot => this._snapshot;
	public FolderExpansionIntent ExpansionIntent { get; }
	public string? FilterQuery => this._filterQuery;
	public bool HasActiveFilter => this._hasAnyFilter;
	public bool IsAllExpanded => this.ExpansionIntent.IsAllExpanded;
	public bool IsIdentityMode => this._snapshot.IsCanonical && !this.HasActiveFilter && this.IsAllExpanded;
	public int TotalCount => this._snapshot.LiveCount;
	public int ShownCount { get; private set; }
	public int DirectMatchCount { get; private set; }
	public int VisibleCount => this.IsIdentityMode ? this._snapshot.Count : this._visibleRowIndex.Count;
	public int VisibleSlotCount => this.VisibleCount;
	public FolderNodeId SelectedNode => this._selectedNode;
	public int SelectedVisibleRow => this._selectedVisibleRow;
	public IReadOnlyList<FolderBreadcrumbItem> SelectedAncestorChain => this._selectedAncestorChain;
	public int AllocatedVisiblePageCount => this._visibleRowIndex.PageCount;

	public static FolderOriginKind ResolveOrigin( in TreeNodeRecord record )
	{
		return !record.IsRemote ? FolderOriginKind.LocalOnly
			: record.ExistsLocally ? FolderOriginKind.Synced
			: FolderOriginKind.RemoteOnly;
	}

	public int GetSnapshotIndex( int visibleRow )
	{
		int count = this.VisibleCount;
		if( ( uint )visibleRow >= ( uint )count ) {
			throw new ArgumentOutOfRangeException( nameof( visibleRow ) );
		}
		return this.IsIdentityMode ? visibleRow : this._visibleRowIndex[ visibleRow ];
	}

	public bool IsNodeVisible( FolderNodeId nodeId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count ) {
			return false;
		}
		if( this._snapshot.IsTombstoned( nodeId.Index ) ) {
			return false;
		}
		return this.IsIdentityMode || this._visibleNodeBits.Get( nodeId.Index );
	}

	public bool IsNodeExpanded( FolderNodeId nodeId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count || this._snapshot.IsTombstoned( nodeId.Index ) ) {
			return false;
		}
		if( this.IsIdentityMode ) {
			return this._snapshot.GetRecord( nodeId.Index ).FirstChild >= 0;
		}
		ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( nodeId.Index );
		return this.IsNodeExpandedCore( nodeId.Index, in rec );
	}

	public int FindVisibleRow( FolderNodeId nodeId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count ) {
			return -1;
		}
		if( this.IsIdentityMode ) {
			return nodeId.Index;
		}
		if( !this._visibleNodeBits.Get( nodeId.Index ) ) {
			return -1;
		}

		int target = nodeId.Index;
		int count = this._visibleRowIndex.Count;
		if( this._snapshot.IsCanonical ) {
			int lo = 0;
			int hi = count - 1;
			while( lo <= hi ) {
				int mid = lo + ( ( hi - lo ) >> 1 );
				int val = this._visibleRowIndex[ mid ];
				if( val == target ) {
					return mid;
				}
				if( val < target ) {
					lo = mid + 1;
				} else {
					hi = mid - 1;
				}
			}
			return -1;
		}

		for( int i = 0; i < count; i++ ) {
			if( this._visibleRowIndex[ i ] == target ) {
				return i;
			}
		}
		return -1;
	}

	public FolderRowSnapshot GetSlot( int visibleRow )
	{
		int nodeIdx = this.GetSnapshotIndex( visibleRow );
		ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( nodeIdx );
		string name = this._snapshot.GetName( nodeIdx );
		string fullPath = this._snapshot.MaterializeFullPath( nodeIdx );
		bool hasChildren = this.ComputeHasIncludedChildren( in rec );
		bool isExpanded = hasChildren && this.IsNodeExpandedCore( nodeIdx, in rec );
		bool isLastSibling = this.ComputeIsLastSibling( nodeIdx, in rec );
		bool isSelected = this._selectedNode.IsValid && this._selectedNode.Index == nodeIdx;
		bool isDirectMatch = this._hasTextFilter && this._directMatchBits.Get( nodeIdx );

		return new FolderRowSnapshot(
			new FolderNodeId( nodeIdx ),
			visibleRow,
			name,
			fullPath,
			rec.DirectoryId,
			ResolveOrigin( in rec ),
			rec.Depth,
			rec.IsDeleted,
			rec.ExistsLocally,
			hasChildren,
			isExpanded,
			isLastSibling,
			isSelected,
			isDirectMatch );
	}

	public FolderNodeId GetParent( FolderNodeId nodeId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count ) {
			return FolderNodeId.None;
		}
		int parentIdx = this._snapshot.GetRecord( nodeId.Index ).Parent;
		return parentIdx >= 0 ? new FolderNodeId( parentIdx ) : FolderNodeId.None;
	}

	public bool TryResolveAncestorAtDepth( FolderNodeId nodeId, int targetDepth, out FolderNodeId ancestorId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count || this._snapshot.IsTombstoned( nodeId.Index ) ) {
			ancestorId = FolderNodeId.None;
			return false;
		}

		int cursor = nodeId.Index;
		ref readonly TreeNodeRecord startRec = ref this._snapshot.GetRecord( cursor );
		if( targetDepth < 0 || targetDepth > startRec.Depth ) {
			ancestorId = FolderNodeId.None;
			return false;
		}

		int steps = 0;
		while( cursor >= 0 ) {
			ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( cursor );
			if( rec.Depth == targetDepth ) {
				ancestorId = new FolderNodeId( cursor );
				return true;
			}
			cursor = rec.Parent;
			steps++;
			if( steps > this._snapshot.Count ) {
				break;
			}
		}

		ancestorId = FolderNodeId.None;
		return false;
	}

	public bool IsLastSibling( FolderNodeId nodeId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count || this._snapshot.IsTombstoned( nodeId.Index ) ) {
			return true;
		}
		ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( nodeId.Index );
		return this.ComputeIsLastSibling( nodeId.Index, in rec );
	}

	public void SetSelectedNode( FolderNodeId nodeId )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count || this._snapshot.IsTombstoned( nodeId.Index ) ) {
			this._selectedNode = FolderNodeId.None;
			this._selectedVisibleRow = -1;
			this._selectedAncestorChain = [];
			return;
		}

		this._selectedNode = nodeId;
		this.RefreshSelectionCache();
	}

	public bool SelectByPath( string? path )
	{
		if( this._snapshot.TryFindByPath( path, out FolderNodeId nodeId ) ) {
			this.SetSelectedNode( nodeId );
			return true;
		}
		this.SetSelectedNode( FolderNodeId.None );
		return false;
	}

	public void UpdateSnapshot( FolderTreeSnapshot snapshot, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( snapshot );
		_ = this.UpdateSnapshotCore( snapshot, token, throwOnCancel: true );
	}

	public bool TryUpdateSnapshot( FolderTreeSnapshot snapshot, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( snapshot );
		return this.UpdateSnapshotCore( snapshot, token, throwOnCancel: false );
	}

	public void ApplyFilter( string? query, IFolderFilterPipeline? folderFilters = null, CancellationToken token = default )
	{
		_ = this.ApplyFilterCore( query, folderFilters, token, throwOnCancel: true );
	}

	public bool TryApplyFilter( string? query, IFolderFilterPipeline? folderFilters = null, CancellationToken token = default )
	{
		return this.ApplyFilterCore( query, folderFilters, token, throwOnCancel: false );
	}

	public void SetExpanded( FolderNodeId nodeId, bool expanded, CancellationToken token = default )
	{
		if( !nodeId.IsValid || nodeId.Index >= this._snapshot.Count || this._snapshot.IsTombstoned( nodeId.Index ) ) {
			throw new ArgumentOutOfRangeException( nameof( nodeId ) );
		}

		string path = this._snapshot.MaterializeFullPath( nodeId.Index );
		this.ExpansionIntent.SetExpanded( path, expanded );
		if( !this._hasTextFilter ) {
			this.RebuildVisibleRowsOnly( token, throwOnCancel: true );
		}
	}

	public void ToggleExpanded( FolderNodeId nodeId, CancellationToken token = default )
	{
		bool currentlyExpanded = this.IsNodeExpanded( nodeId );
		this.SetExpanded( nodeId, !currentlyExpanded, token );
	}

	public void ExpandAll()
	{
		this.ExpansionIntent.BaseExpandDepth = int.MaxValue;
		this.ExpansionIntent.ClearOverrides();
		if( !this._hasTextFilter ) {
			this.RebuildVisibleRowsOnly( CancellationToken.None, throwOnCancel: true );
		}
	}

	public void CollapseAll( int baseExpandDepth = 1 )
	{
		if( baseExpandDepth < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( baseExpandDepth ) );
		}
		this.ExpansionIntent.BaseExpandDepth = baseExpandDepth;
		this.ExpansionIntent.ClearOverrides();
		if( !this._hasTextFilter ) {
			this.RebuildVisibleRowsOnly( CancellationToken.None, throwOnCancel: true );
		}
	}

	public void Rebuild( CancellationToken token = default )
	{
		_ = this.ApplyFilterCore( this._filterQuery, this._folderFilters, token, throwOnCancel: true, forceFullRebuild: true );
	}

	private bool UpdateSnapshotCore( FolderTreeSnapshot snapshot, CancellationToken token, bool throwOnCancel )
	{
		FolderTreeSnapshot previous = this._snapshot;
		string? previousSelectedPath = this._selectedNode.IsValid && this._selectedNode.Index < previous.Count
			? previous.MaterializeFullPath( this._selectedNode.Index )
			: null;

		this._snapshot = snapshot;
		this._hasIncrementalBase = false;
		this._incrementalSnapshotVersion = -1;

		if( !this.ApplyFilterCore( this._filterQuery, this._folderFilters, token, throwOnCancel, forceFullRebuild: true ) ) {
			this._snapshot = previous;
			return false;
		}

		if( previousSelectedPath is not null ) {
			_ = this.SelectByPath( previousSelectedPath );
		} else {
			this.SetSelectedNode( FolderNodeId.None );
		}
		return true;
	}

	private bool ApplyFilterCore(
		string? query,
		IFolderFilterPipeline? folderFilters,
		CancellationToken token,
		bool throwOnCancel,
		bool forceFullRebuild = false )
	{
		if( token.IsCancellationRequested ) {
			if( throwOnCancel ) {
				token.ThrowIfCancellationRequested();
			}
			return false;
		}

		string nextTerm = query?.Trim() ?? string.Empty;
		IReadOnlyList<IFolderFilter>? orderedFilters = folderFilters?.GetFilters();
		bool hasPipeline = orderedFilters is { Count: > 0 };
		bool hasText = nextTerm.Length > 0;
		bool hasAny = hasText || hasPipeline;

		if( !hasAny ) {
			this._filterQuery = query;
			this._folderFilters = folderFilters;
			this._lastOrderedFilters = orderedFilters;
			this._activeTerm = string.Empty;
			this._hasTextFilter = false;
			this._hasAnyFilter = false;
			this._hasIncrementalBase = false;
			this._incrementalSnapshotVersion = this._snapshot.Version;
			this.DirectMatchCount = 0;
			this.ShownCount = this._snapshot.LiveCount;
			return this.RebuildVisibleRowsOnly( token, throwOnCancel );
		}

		bool canIncrementalNarrow = !forceFullRebuild
			&& this._hasIncrementalBase
			&& this._incrementalSnapshotVersion == this._snapshot.Version
			&& ReferenceEquals( this._folderFilters, folderFilters )
			&& ReferenceEquals( this._lastOrderedFilters, orderedFilters )
			&& hasText
			&& this._activeTerm.Length > 0
			&& nextTerm.StartsWith( this._activeTerm, StringComparison.OrdinalIgnoreCase );

		int count = this._snapshot.Count;
		if( count == 0 || this._snapshot.IsTombstoned( 0 ) ) {
			this.CommitEmptyFilteredState( query, folderFilters, orderedFilters, nextTerm, hasText, hasAny );
			return true;
		}

		this._scratchDirectMatchIndices.Reset();
		if( canIncrementalNarrow ) {
			if( string.Equals( nextTerm, this._activeTerm, StringComparison.Ordinal ) ) {
				return true;
			}
			for( int i = 0; i < this._directMatchIndices.Count; i++ ) {
				if( ( i & 4095 ) == 0 && token.IsCancellationRequested ) {
					if( throwOnCancel ) {
						token.ThrowIfCancellationRequested();
					}
					return false;
				}
				int nodeIdx = this._directMatchIndices[ i ];
				if( this._snapshot.GetName( nodeIdx ).Contains( nextTerm, StringComparison.OrdinalIgnoreCase ) ) {
					this._scratchDirectMatchIndices.Add( nodeIdx );
				}
			}
		} else {
			for( int i = 0; i < count; i++ ) {
				if( ( i & 4095 ) == 0 && token.IsCancellationRequested ) {
					if( throwOnCancel ) {
						token.ThrowIfCancellationRequested();
					}
					return false;
				}
				ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( i );
				if( rec.IsTombstoned ) {
					continue;
				}
				if( hasText && !this._snapshot.GetName( i ).Contains( nextTerm, StringComparison.OrdinalIgnoreCase ) ) {
					continue;
				}
				if( hasPipeline && folderFilters is not null ) {
					FolderFilterNode filterNode = new(
						this._snapshot.GetName( i ),
						rec.DirectoryId,
						ResolveOrigin( in rec ),
						rec.IsDeleted,
						rec.ExistsLocally,
						this.HasAnyLiveChild( in rec ) );
					if( !folderFilters.ShouldInclude( in filterNode, nextTerm ) ) {
						continue;
					}
				}
				this._scratchDirectMatchIndices.Add( i );
			}
		}

		if( token.IsCancellationRequested ) {
			if( throwOnCancel ) {
				token.ThrowIfCancellationRequested();
			}
			return false;
		}

		this._directMatchBits.ClearAndEnsure( count );
		this._includeBits.ClearAndEnsure( count );
		this._autoExpandBits.ClearAndEnsure( count );

		int directCount = this._scratchDirectMatchIndices.Count;
		for( int i = 0; i < directCount; i++ ) {
			int nodeIdx = this._scratchDirectMatchIndices[ i ];
			this._directMatchBits.Set( nodeIdx );
			this._includeBits.Set( nodeIdx );
		}

		int shownCount = directCount;
		if( directCount > 0 ) {
			if( this._snapshot.IsCanonical && !canIncrementalNarrow && directCount > ( count >> 4 ) ) {
				for( int i = count - 1; i >= 1; i-- ) {
					if( this._includeBits.Get( i ) ) {
						int parentIdx = this._snapshot.GetRecord( i ).Parent;
						if( parentIdx >= 0 ) {
							if( !this._includeBits.Get( parentIdx ) ) {
								this._includeBits.Set( parentIdx );
								shownCount++;
							}
							this._autoExpandBits.Set( parentIdx );
						}
					}
				}
			} else {
				for( int i = 0; i < directCount; i++ ) {
					int parentIdx = this._snapshot.GetRecord( this._scratchDirectMatchIndices[ i ] ).Parent;
					while( parentIdx >= 0 && !this._autoExpandBits.Get( parentIdx ) ) {
						if( !this._includeBits.Get( parentIdx ) ) {
							this._includeBits.Set( parentIdx );
							shownCount++;
						}
						this._autoExpandBits.Set( parentIdx );
						parentIdx = this._snapshot.GetRecord( parentIdx ).Parent;
					}
				}
			}
		}

		(this._directMatchIndices, this._scratchDirectMatchIndices) = (this._scratchDirectMatchIndices, this._directMatchIndices);
		this._filterQuery = query;
		this._folderFilters = folderFilters;
		this._lastOrderedFilters = orderedFilters;
		this._activeTerm = nextTerm;
		this._hasTextFilter = hasText;
		this._hasAnyFilter = hasAny;
		this._hasIncrementalBase = hasText;
		this._incrementalSnapshotVersion = this._snapshot.Version;
		this.DirectMatchCount = directCount;
		this.ShownCount = shownCount;

		return this.RebuildVisibleRowsOnly( token, throwOnCancel );
	}

	private void CommitEmptyFilteredState(
		string? query,
		IFolderFilterPipeline? folderFilters,
		IReadOnlyList<IFolderFilter>? orderedFilters,
		string nextTerm,
		bool hasText,
		bool hasAny )
	{
		this._visibleRowIndex.Reset();
		this._directMatchIndices.Reset();
		this._filterQuery = query;
		this._folderFilters = folderFilters;
		this._lastOrderedFilters = orderedFilters;
		this._activeTerm = nextTerm;
		this._hasTextFilter = hasText;
		this._hasAnyFilter = hasAny;
		this._hasIncrementalBase = hasText;
		this._incrementalSnapshotVersion = this._snapshot.Version;
		this.DirectMatchCount = 0;
		this.ShownCount = 0;
		this.RefreshSelectionCache();
	}

	private bool RebuildVisibleRowsOnly( CancellationToken token, bool throwOnCancel )
	{
		if( token.IsCancellationRequested ) {
			if( throwOnCancel ) {
				token.ThrowIfCancellationRequested();
			}
			return false;
		}

		if( this.IsIdentityMode ) {
			this._visibleRowIndex.Reset();
			this.RefreshSelectionCache();
			return true;
		}

		int count = this._snapshot.Count;
		if( count == 0 || this._snapshot.IsTombstoned( 0 ) || ( this._hasAnyFilter && !this._includeBits.Get( 0 ) ) ) {
			this._standbyVisibleRowIndex.Reset();
			(this._visibleRowIndex, this._standbyVisibleRowIndex) = (this._standbyVisibleRowIndex, this._visibleRowIndex);
			this._visibleNodeBits.ClearAndEnsure( count );
			this.RefreshSelectionCache();
			return true;
		}

		if( !this._hasTextFilter ) {
			this.ResolveExplicitExpansionBits( count );
		}

		this._standbyVisibleRowIndex.Reset();
		this._visibleNodeBits.ClearAndEnsure( count );

		int current = 0;
		int visited = 0;
		while( current >= 0 ) {
			if( ( visited & 4095 ) == 0 && token.IsCancellationRequested ) {
				if( throwOnCancel ) {
					token.ThrowIfCancellationRequested();
				}
				return false;
			}
			visited++;

			ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( current );
			bool isIncluded = !rec.IsTombstoned && ( !this._hasAnyFilter || this._includeBits.Get( current ) );
			if( isIncluded ) {
				this._standbyVisibleRowIndex.Add( current );
				this._visibleNodeBits.Set( current );
			}

			if( isIncluded && rec.FirstChild >= 0 && this.IsNodeExpandedCore( current, in rec ) ) {
				current = rec.FirstChild;
				continue;
			}

			while( current >= 0 ) {
				ref readonly TreeNodeRecord walkRec = ref this._snapshot.GetRecord( current );
				if( walkRec.NextSibling >= 0 ) {
					current = walkRec.NextSibling;
					break;
				}
				current = walkRec.Parent;
			}
		}

		(this._visibleRowIndex, this._standbyVisibleRowIndex) = (this._standbyVisibleRowIndex, this._visibleRowIndex);
		this.RefreshSelectionCache();
		return true;
	}

	private void ResolveExplicitExpansionBits( int count )
	{
		this._explicitExpandedBits.ClearAndEnsure( count );
		this._explicitCollapsedBits.ClearAndEnsure( count );

		foreach( string path in this.ExpansionIntent.ExplicitExpanded ) {
			if( this._snapshot.TryFindByPath( path, out FolderNodeId id ) && id.Index < count ) {
				this._explicitExpandedBits.Set( id.Index );
			}
		}
		foreach( string path in this.ExpansionIntent.ExplicitCollapsed ) {
			if( this._snapshot.TryFindByPath( path, out FolderNodeId id ) && id.Index < count ) {
				this._explicitCollapsedBits.Set( id.Index );
			}
		}
	}

	private bool IsNodeExpandedCore( int index, in TreeNodeRecord rec )
	{
		if( this._hasTextFilter ) {
			return this._autoExpandBits.Get( index );
		}
		if( this._explicitCollapsedBits.Get( index ) ) {
			return false;
		}
		if( this._explicitExpandedBits.Get( index ) ) {
			return true;
		}
		return rec.Depth < this.ExpansionIntent.BaseExpandDepth;
	}

	private bool HasAnyLiveChild( in TreeNodeRecord rec )
	{
		if( this._snapshot.IsCanonical ) {
			return rec.ChildCount > 0;
		}
		int childIdx = rec.FirstChild;
		while( childIdx >= 0 ) {
			ref readonly TreeNodeRecord childRec = ref this._snapshot.GetRecord( childIdx );
			if( !childRec.IsTombstoned ) {
				return true;
			}
			childIdx = childRec.NextSibling;
		}
		return false;
	}

	private bool ComputeHasIncludedChildren( in TreeNodeRecord rec )
	{
		if( !this._hasAnyFilter && this._snapshot.IsCanonical ) {
			return rec.ChildCount > 0;
		}
		int childIdx = rec.FirstChild;
		while( childIdx >= 0 ) {
			ref readonly TreeNodeRecord childRec = ref this._snapshot.GetRecord( childIdx );
			if( !childRec.IsTombstoned && ( !this._hasAnyFilter || this._includeBits.Get( childIdx ) ) ) {
				return true;
			}
			childIdx = childRec.NextSibling;
		}
		return false;
	}

	private bool ComputeIsLastSibling( int nodeIdx, in TreeNodeRecord rec )
	{
		if( nodeIdx == 0 ) {
			return true;
		}
		if( !this._hasAnyFilter && this._snapshot.IsCanonical ) {
			return rec.NextSibling < 0;
		}
		int siblingIdx = rec.NextSibling;
		while( siblingIdx >= 0 ) {
			ref readonly TreeNodeRecord siblingRec = ref this._snapshot.GetRecord( siblingIdx );
			if( !siblingRec.IsTombstoned && ( !this._hasAnyFilter || this._includeBits.Get( siblingIdx ) ) ) {
				return false;
			}
			siblingIdx = siblingRec.NextSibling;
		}
		return true;
	}

	private void RefreshSelectionCache()
	{
		if( !this._selectedNode.IsValid
			|| this._selectedNode.Index >= this._snapshot.Count
			|| this._snapshot.IsTombstoned( this._selectedNode.Index ) ) {
			this._selectedNode = FolderNodeId.None;
			this._selectedVisibleRow = -1;
			this._selectedAncestorChain = [];
			return;
		}

		this._selectedVisibleRow = this.FindVisibleRow( this._selectedNode );

		int chainLen = 0;
		int cursor = this._selectedNode.Index;
		int maxSteps = this._snapshot.Count;
		while( cursor >= 0 && chainLen < maxSteps ) {
			chainLen++;
			cursor = this._snapshot.GetRecord( cursor ).Parent;
		}

		FolderBreadcrumbItem[] chain = new FolderBreadcrumbItem[ chainLen ];
		cursor = this._selectedNode.Index;
		for( int writeIdx = chainLen - 1; writeIdx >= 0; writeIdx-- ) {
			ref readonly TreeNodeRecord rec = ref this._snapshot.GetRecord( cursor );
			chain[ writeIdx ] = new FolderBreadcrumbItem(
				new FolderNodeId( cursor ),
				this._snapshot.GetName( cursor ),
				rec.Depth,
				this.ComputeIsLastSibling( cursor, in rec ) );
			cursor = rec.Parent;
		}
		this._selectedAncestorChain = chain;
	}

	private sealed class PagedIntArray
	{
		private const int PageShift = VisibleRowPageShift;
		private const int PageSize = VisibleRowPageSize;
		private const int PageMask = PageSize - 1;

		private readonly List<int[]> _pages = [];
		private int _count;

		public int Count => this._count;
		public int PageCount => this._pages.Count;

		public int this[ int index ] => this._pages[ index >> PageShift ][ index & PageMask ];

		public void Reset()
		{
			this._count = 0;
		}

		public void Add( int value )
		{
			int index = this._count;
			int pageIdx = index >> PageShift;
			int slotIdx = index & PageMask;
			if( pageIdx == this._pages.Count ) {
				this._pages.Add( new int[ PageSize ] );
			}
			this._pages[ pageIdx ][ slotIdx ] = value;
			this._count++;
		}
	}

	private sealed class PagedBitSet
	{
		private const int PageBitShift = 19;
		private const int WordsPerPage = 8_192;
		private const int BitsPerPage = WordsPerPage * 64;
		private const int BitInPageMask = BitsPerPage - 1;

		private readonly List<ulong[]> _pages = [];

		public void ClearAndEnsure( int bitCount )
		{
			if( bitCount <= 0 ) {
				for( int i = 0; i < this._pages.Count; i++ ) {
					Array.Clear( this._pages[ i ] );
				}
				return;
			}

			int requiredPages = ( bitCount + BitsPerPage - 1 ) >> PageBitShift;
			while( this._pages.Count < requiredPages ) {
				this._pages.Add( new ulong[ WordsPerPage ] );
			}

			int remainingBits = bitCount;
			for( int p = 0; p < requiredPages; p++ ) {
				int bitsInPage = Math.Min( BitsPerPage, remainingBits );
				int wordsInPage = ( bitsInPage + 63 ) >> 6;
				Array.Clear( this._pages[ p ], 0, wordsInPage );
				remainingBits -= bitsInPage;
			}
		}

		public bool Get( int bitIndex )
		{
			int pageIdx = bitIndex >> PageBitShift;
			if( ( uint )pageIdx >= ( uint )this._pages.Count ) {
				return false;
			}
			int localBit = bitIndex & BitInPageMask;
			int wordIdx = localBit >> 6;
			return ( this._pages[ pageIdx ][ wordIdx ] & ( 1UL << ( localBit & 63 ) ) ) != 0;
		}

		public void Set( int bitIndex )
		{
			int pageIdx = bitIndex >> PageBitShift;
			int localBit = bitIndex & BitInPageMask;
			int wordIdx = localBit >> 6;
			this._pages[ pageIdx ][ wordIdx ] |= 1UL << ( localBit & 63 );
		}
	}
}