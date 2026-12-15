using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.FileManager;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const int TreeRebuildCooldownMs = 50;
	private const int FolderFilterDebounceMs = 150;
	private const int TreeSelectionDebounceMs = 75;

	private static readonly Windows.UI.Color s_fallbackSyncedDotColor = UiColors.ToUiColor( 0xFF_F0AD32 );
	private static readonly Windows.UI.Color s_fallbackLocalDotColor = UiColors.ToUiColor( 0xFF_28BD60 );
	private static readonly Windows.UI.Color s_fallbackRemoteDotColor = UiColors.ToUiColor( 0xFF_2998E6 );

	private readonly Lock _filterWorkerGate = new();
	private CancellationTokenSource? _treeSelectionCancellation;
	private CancellationTokenSource? _treeRebuildCts;
	private CancellationTokenSource? _filterWorkerRunCts;
	private Task? _treeFilterTask;
	private FolderTreeSnapshot? _pendingFilterSnapshot;
	private string? _pendingFilterQuery;
	private bool _hasPendingFilterWork;
	private bool _filterWorkerRunning;

	private long _lastTreeRebuildTick = long.MinValue / 2;
	private long _lastTreeSelectionTick = long.MinValue / 2;
	private FolderTreeSnapshot? _currentSnapshot;
	private FolderTreeProjection? _projection;
	private FolderTreeProjection? _standbyProjection;
	private FolderExpansionIntent? _expansionIntent;
	private FolderNodeId _selectedNodeId = FolderNodeId.None;
	private int _totalTreeFolderCount;
	private bool _isFilteringTree;
	private bool _suppressFilterTextChanged;
	private FolderNodeId _loadingNodeId = FolderNodeId.None;
	private string? _loadingTreePath;
	private int? _loadingDirectoryId;
	private int _locateDepth;
	private FolderNodeId _locateTargetNodeId = FolderNodeId.None;

	public Task? TreeSelectionTask { get; private set; }
	internal int BadgesShown { get; private set; }

	internal bool CanNavigateUp => this._projection is not null
		&& this._selectedNodeId.IsValid
		&& this._projection.GetParent( this._selectedNodeId ).IsValid;

	internal bool CanClearFolderFilter => !string.IsNullOrEmpty( this.FolderFilterBox.Text );

	internal bool CanExpandOrCollapseSelectedSubtree => this.GetSelectedFolderSnapshot() is { HasChildren: true };

	internal int SubfolderCount {
		get {
			if( this._currentSnapshot is null || !this._selectedNodeId.IsValid || this._selectedNodeId.Index >= this._currentSnapshot.Count ) {
				return 0;
			}
			return Math.Max( 0, this._currentSnapshot.GetRecord( this._selectedNodeId.Index ).ChildCount );
		}
	}

	internal void NavigateUp()
	{
		if( this._projection is null || !this._selectedNodeId.IsValid ) {
			return;
		}
		FolderNodeId parent = this._projection.GetParent( this._selectedNodeId );
		if( parent.IsValid ) {
			this.JumpToNode( parent );
		}
	}

	internal void ClearFolderFilter()
	{
		this.FolderFilterBox.Text = string.Empty;
		this.ClearFilterButton.Visibility = Visibility.Collapsed;
	}

	internal void ExpandAllTreeFolders()
	{
		this.FoldersPaneCard.ExpandAll();
	}

	internal void CollapseAllTreeFolders()
	{
		this.FoldersPaneCard.CollapseAll();
	}

	internal void ExpandSelectedTreeSubtree()
	{
		if( this._selectedNodeId.IsValid ) {
			this.FoldersPaneCard.ExpandSubtree( this._selectedNodeId );
		}
	}

	internal void CollapseSelectedTreeSubtree()
	{
		if( this._selectedNodeId.IsValid ) {
			this.FoldersPaneCard.CollapseSubtree( this._selectedNodeId );
		}
	}

	internal FolderRowSnapshot? GetSelectedFolderSnapshot()
	{
		return this.OdooDirectoryTree.TryGetSelectedRow( out FolderRowSnapshot row ) ? row : null;
	}

	internal string? GetSelectedFolderPath()
	{
		return this._currentSnapshot is not null && this._selectedNodeId.IsValid && this._selectedNodeId.Index < this._currentSnapshot.Count
			? this._currentSnapshot.MaterializeFullPath( this._selectedNodeId.Index )
			: null;
	}

	internal IReadOnlyList<FolderRowSnapshot> GetSubfolderRows()
	{
		return this.OdooDirectoryTree.GetSelectedChildren();
	}

	internal void JumpToSubfolderNode( FolderNodeId nodeId )
	{
		if( nodeId.IsValid ) {
			this.JumpToNode( nodeId );
		}
	}

	internal Task LocateAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		return this.OnLocateRequestedAsync( segmentsBelowRoot, fileName, notifyOnFailure );
	}

	internal SolidColorBrush ResolveOriginBrush( FolderOriginKind origin )
	{
		(string key, Windows.UI.Color fallback) = origin switch {
			FolderOriginKind.LocalOnly => ("HackFolderOriginLocalBrush", s_fallbackLocalDotColor),
			FolderOriginKind.RemoteOnly => ("HackFolderOriginRemoteBrush", s_fallbackRemoteDotColor),
			_ => ("HackFolderOriginSyncedBrush", s_fallbackSyncedDotColor),
		};
		return this._themeBrushCache is not null
			? this._themeBrushCache.GetSolidOrFallback( key, fallback )
			: KernelThemeBrushes.GetSolidOrFallback( key, fallback, fallback: this );
	}

	private void DisposeTree()
	{
		this.ViewModel.BadgeStore.Clear();
		CtsHelper.CancelAndDispose( ref this._treeRebuildCts );
		CtsHelper.CancelAndDispose( ref this._treeSelectionCancellation );
		CancellationTokenSource? activeFilterCts;
		lock( this._filterWorkerGate ) {
			this._hasPendingFilterWork = false;
			this._pendingFilterSnapshot = null;
			this._pendingFilterQuery = null;
			activeFilterCts = this._filterWorkerRunCts;
			this._filterWorkerRunCts = null;
		}
		CtsHelper.CancelAndDispose( activeFilterCts );
	}

	private Task OnTreeLoadedAsync( FolderTreeSnapshot snapshot )
	{
		return this.RunTreeRebuildAsync( async token => {
			long elapsed = Environment.TickCount64 - this._lastTreeRebuildTick;
			if( this._currentSnapshot is not null && elapsed < TreeRebuildCooldownMs && this.DispatcherQueue is not null ) {
				if( !await CtsHelper.DelayAsync( ( int )Math.Max( 10, TreeRebuildCooldownMs - elapsed ), token ) || this._left ) {
					return;
				}
			}
			this._currentSnapshot = snapshot;
			await this.EnqueueProjectionWorkAsync( snapshot, this.FolderFilterBox.Text, token );
		}, "Rebuilding directory tree" );
	}

	private Task RebuildDisplayedTreeAsync( string? filterText, int debounceMs )
	{
		return this.RunTreeRebuildAsync( async token => {
			if( debounceMs > 0 && !await CtsHelper.DelayAsync( debounceMs, token ) ) {
				return;
			}
			if( !this._left && !token.IsCancellationRequested && this._currentSnapshot is { } snapshot ) {
				await this.EnqueueProjectionWorkAsync( snapshot, filterText, token );
			}
		}, "Filtering directory tree" );
	}

	private async Task RunTreeRebuildAsync( Func<CancellationToken, Task> work, string actionName )
	{
		if( this._left ) {
			return;
		}
		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) =
			CtsHelper.BeginLinked( ref this._treeRebuildCts, this._leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested ) {
			return;
		}
		try {
			await work( token );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"{actionName} failed: {ex.Message}", ex );
		}
	}

	private FolderExpansionIntent EnsureExpansionIntent()
	{
		if( this._expansionIntent is not null ) {
			return this._expansionIntent;
		}
		HashSet<string> saved = new( this.ViewModel.ExpandedPaths, StringComparer.OrdinalIgnoreCase );
		this._expansionIntent = new FolderExpansionIntent(
			baseExpandDepth: 1,
			explicitExpanded: saved,
			explicitCollapsed: new HashSet<string>( StringComparer.OrdinalIgnoreCase ) );
		return this._expansionIntent;
	}

	private Task EnqueueProjectionWorkAsync( FolderTreeSnapshot snapshot, string? filterText, CancellationToken token )
	{
		if( this._left || token.IsCancellationRequested ) {
			return Task.CompletedTask;
		}

		string query = filterText?.Trim() ?? string.Empty;
		CancellationTokenSource? toCancel = null;
		Task workerTask;
		lock( this._filterWorkerGate ) {
			this._pendingFilterSnapshot = snapshot;
			this._pendingFilterQuery = query;
			this._hasPendingFilterWork = true;
			toCancel = this._filterWorkerRunCts;
			if( !this._filterWorkerRunning ) {
				this._filterWorkerRunning = true;
				this._treeFilterTask = this.DrainFilterWorkerAsync();
			}
			workerTask = this._treeFilterTask!;
		}

		if( toCancel is not null ) {
			try {
				toCancel.Cancel();
			} catch( ObjectDisposedException ) {
			}
		}

		return workerTask;
	}

	private async Task DrainFilterWorkerAsync()
	{
		try {
			while( !this._left ) {
				FolderTreeSnapshot snapshot;
				string query;
				CancellationTokenSource? runCts;
				lock( this._filterWorkerGate ) {
					if( !this._hasPendingFilterWork || this._left || this._pendingFilterSnapshot is null ) {
						this._filterWorkerRunning = false;
						return;
					}
					snapshot = this._pendingFilterSnapshot;
					query = this._pendingFilterQuery ?? string.Empty;
					this._hasPendingFilterWork = false;
					runCts = CtsHelper.TryLink( CancellationToken.None, this._leaveCts );
					if( runCts is null ) {
						this._filterWorkerRunning = false;
						return;
					}
					this._filterWorkerRunCts = runCts;
				}

				bool completed = false;
				FolderTreeProjection? builtProjection = null;
				try {
					FolderExpansionIntent intentSnapshot = this.CloneExpansionIntent();
					FolderTreeProjection workerProj = this.AcquireStandbyProjection( snapshot, intentSnapshot );
					CancellationToken runToken = runCts.Token;

					completed = await Task.Run( () => {
						if( runToken.IsCancellationRequested ) {
							return false;
						}
						if( !ReferenceEquals( workerProj.Snapshot, snapshot ) ) {
							if( !workerProj.TryUpdateSnapshot( snapshot, runToken ) ) {
								return false;
							}
						}
						return workerProj.TryApplyFilter( query, this.ViewModel.FolderFilters, runToken );
					}, runToken );

					if( completed ) {
						builtProjection = workerProj;
					}
				} catch( OperationCanceledException ) {
					completed = false;
				} catch( ObjectDisposedException ) {
					completed = false;
				} finally {
					lock( this._filterWorkerGate ) {
						if( ReferenceEquals( this._filterWorkerRunCts, runCts ) ) {
							this._filterWorkerRunCts = null;
						}
					}
					runCts.Dispose();
				}

				if( !completed || builtProjection is null || this._left ) {
					continue;
				}

				bool superseded;
				lock( this._filterWorkerGate ) {
					superseded = this._hasPendingFilterWork;
				}
				if( superseded ) {
					this._standbyProjection = builtProjection;
					continue;
				}

				this.ApplyComputedProjection( builtProjection, snapshot, query );
			}
		} finally {
			lock( this._filterWorkerGate ) {
				this._filterWorkerRunning = false;
			}
		}
	}

	private FolderExpansionIntent CloneExpansionIntent()
	{
		FolderExpansionIntent current = this.EnsureExpansionIntent();
		return new FolderExpansionIntent(
			current.BaseExpandDepth,
			new HashSet<string>( current.ExplicitExpanded, StringComparer.OrdinalIgnoreCase ),
			new HashSet<string>( current.ExplicitCollapsed, StringComparer.OrdinalIgnoreCase ) );
	}

	private FolderTreeProjection AcquireStandbyProjection( FolderTreeSnapshot snapshot, FolderExpansionIntent intent )
	{
		FolderTreeProjection? standby = this._standbyProjection;
		this._standbyProjection = null;
		if( standby is not null ) {
			standby.ExpansionIntent.BaseExpandDepth = intent.BaseExpandDepth;
			standby.ExpansionIntent.ExplicitExpanded.Clear();
			foreach( string path in intent.ExplicitExpanded ) {
				_ = standby.ExpansionIntent.ExplicitExpanded.Add( path );
			}
			standby.ExpansionIntent.ExplicitCollapsed.Clear();
			foreach( string path in intent.ExplicitCollapsed ) {
				_ = standby.ExpansionIntent.ExplicitCollapsed.Add( path );
			}
			return standby;
		}
		return new FolderTreeProjection( snapshot, intent, this.ViewModel.FolderFilters );
	}

	private void ApplyComputedProjection( FolderTreeProjection nextProjection, FolderTreeSnapshot snapshot, string query )
	{
		if( this._left ) {
			return;
		}

		(string? anchorPath, double anchorSubRowPx) = this.OdooDirectoryTree.CaptureScrollAnchor();
		this._expansionIntent = nextProjection.ExpansionIntent;
		this._standbyProjection = this._projection;
		this._projection = nextProjection;
		this._currentSnapshot = snapshot;

		this._totalTreeFolderCount = snapshot.LiveCount;
		this._lastTreeRebuildTick = Environment.TickCount64;
		this._isFilteringTree = query.Length > 0;

		if( nextProjection.VisibleCount == 0 ) {
			this.FoldersPaneCard.BindProjection( nextProjection, this.ViewModel.BadgeStore );
			this.EmptyTreeFilterPanel.Visibility = Visibility.Visible;
			this.TreeSummaryText.Text = $"0 / {this._totalTreeFolderCount} folders matching \"{query}\"";
			return;
		}

		this.EmptyTreeFilterPanel.Visibility = Visibility.Collapsed;
		this.RestoreSelectionAfterTreeRebuild( nextProjection, snapshot );
		this.FoldersPaneCard.BindProjection( nextProjection, this.ViewModel.BadgeStore );
		this.OdooDirectoryTree.RestoreScrollAnchor( anchorPath, anchorSubRowPx );

		this.TreeSummaryText.Text = this._isFilteringTree
			? $"{nextProjection.ShownCount} / {this._totalTreeFolderCount} folders matching \"{query}\""
			: $"{this._totalTreeFolderCount} folder{( this._totalTreeFolderCount == 1 ? string.Empty : "s" )}";
	}

	private bool IsSameLoadingTarget( FolderNodeId nodeId, FolderTreeSnapshot snapshot )
	{
		if( this._loadingTreePath is null || !nodeId.IsValid || nodeId.Index >= snapshot.Count ) {
			return false;
		}
		string fullPath = snapshot.MaterializeFullPath( nodeId.Index );
		int dirId = snapshot.GetRecord( nodeId.Index ).DirectoryId;
		return PwaPaths.SameTreePath( fullPath, this._loadingTreePath ) && dirId == this._loadingDirectoryId;
	}

	private void RestoreSelectionAfterTreeRebuild( FolderTreeProjection projection, FolderTreeSnapshot snapshot )
	{
		string? desiredPath = this.ViewModel.LastSelectedNodePath;
		if( !string.IsNullOrEmpty( desiredPath ) && snapshot.TryFindByPath( desiredPath, out FolderNodeId targetId ) ) {
			if( !this._isFilteringTree ) {
				EnsureAncestorsExpandedInProjection( projection, targetId );
			}
			if( this._selectedNodeId != targetId || projection.SelectedNode != targetId ) {
				this.SelectDirectory( targetId, projection );
			} else {
				projection.SetSelectedNode( targetId );
				this.FoldersPaneCard.SyncSelection();
			}

			if( this._locateDepth == 0
				&& ( !this.IsSameLoadingTarget( targetId, snapshot )
					|| ( this.ViewModel.IsEntriesStale && this.TreeSelectionTask is not { IsCompleted: false } ) ) ) {
				this._loadingNodeId = targetId;
				_ = this.LoadSelectedEntriesAsync();
			}
			return;
		}

		if( this._isFilteringTree ) {
			if( this._selectedNodeId.IsValid && projection.SelectedNode != this._selectedNodeId ) {
				projection.SetSelectedNode( this._selectedNodeId );
			}
			return;
		}

		FolderNodeId fallbackId = FolderNodeId.None;
		if( !string.IsNullOrEmpty( desiredPath ) ) {
			int nearestIdx = snapshot.FindNearestAncestor( desiredPath );
			if( nearestIdx >= 0 ) {
				fallbackId = new FolderNodeId( nearestIdx );
			}
		} else if( snapshot.Count > 0 && !snapshot.IsTombstoned( 0 ) ) {
			fallbackId = FolderNodeId.Root;
		}

		this._loadingNodeId = FolderNodeId.None;
		this._loadingTreePath = null;
		this._loadingDirectoryId = null;

		if( fallbackId.IsValid ) {
			EnsureAncestorsExpandedInProjection( projection, fallbackId );
			this.SelectDirectory( fallbackId, projection );
			_ = this.LoadSelectedEntriesAsync();
			return;
		}

		bool hadSelection = this._selectedNodeId.IsValid || this.ViewModel.SelectedDirectory is not null;
		this.SelectDirectory( FolderNodeId.None, projection );
		if( hadSelection ) {
			CtsHelper.CancelAndDispose( ref this._treeSelectionCancellation );
			this.CancelPendingSelectionDetails();
			this.ViewModel.Entries.ClearIfNonEmpty();
			this.ViewModel.SelectedEntries = [];
			this.ViewModel.IsEmptyDirectory = false;
			this.ViewModel.IsListLoaded = false;
			this.VersionTabs?.ClearCustomViews();
			_ = this.ViewModel.ShowEntryDetailsAsync( null );
		}
	}

	private static void EnsureAncestorsExpandedInProjection( FolderTreeProjection projection, FolderNodeId nodeId )
	{
		if( !nodeId.IsValid ) {
			return;
		}
		FolderTreeSnapshot snapshot = projection.Snapshot;
		int cursor = snapshot.GetRecord( nodeId.Index ).Parent;
		bool changed = false;
		int steps = 0;
		while( cursor >= 0 && steps <= snapshot.Count ) {
			FolderNodeId ancestorId = new( cursor );
			if( !projection.IsNodeExpanded( ancestorId ) ) {
				projection.ExpansionIntent.SetExpanded( snapshot.MaterializeFullPath( cursor ), true );
				changed = true;
			}
			cursor = snapshot.GetRecord( cursor ).Parent;
			steps++;
		}
		if( changed ) {
			projection.Rebuild();
		}
	}

	private void SelectDirectory( FolderNodeId nodeId, FolderTreeProjection? projectionOverride = null )
	{
		FolderTreeProjection? projection = projectionOverride ?? this._projection;
		this._selectedNodeId = nodeId;
		if( projection is not null ) {
			if( projection.SelectedNode != nodeId ) {
				projection.SetSelectedNode( nodeId );
			}
		}

		if( nodeId.IsValid && projection is not null && nodeId.Index < projection.Snapshot.Count ) {
			FolderTreeSnapshot snapshot = projection.Snapshot;
			ref readonly TreeNodeRecord rec = ref snapshot.GetRecord( nodeId.Index );
			string name = snapshot.GetName( nodeId.Index );
			string fullPath = snapshot.MaterializeFullPath( nodeId.Index );
			FolderOriginKind origin = FolderTreeProjection.ResolveOrigin( in rec );
			this.ViewModel.SelectedDirectory = new DirectoryRef(
				name,
				rec.DirectoryId,
				fullPath,
				origin == FolderOriginKind.RemoteOnly );
		} else {
			this.ViewModel.SelectedDirectory = null;
		}

		this.FoldersPaneCard.SyncSelection();
		this._headerLeftHost?.RefreshState();
		this._headerRightHost?.RefreshState();
		this._controller.NotifyChromeStateChanged();
	}

	private void JumpToNode( FolderNodeId nodeId )
	{
		if( this._projection is null || !nodeId.IsValid ) {
			return;
		}
		EnsureAncestorsExpandedInProjection( this._projection, nodeId );
		if( this._selectedNodeId != nodeId ) {
			this.SelectDirectory( nodeId );
			_ = this.LoadSelectedEntriesAsync();
		}
		this.OdooDirectoryTree.SelectNode( nodeId, scrollIntoView: true );
		this.OdooDirectoryTree.ScrollToNode( nodeId, center: false );
	}

	private void OnTreeNodeExpansionChanged( FolderNodeId nodeId, bool expanded )
	{
		if( this._isFilteringTree || this._currentSnapshot is null || !nodeId.IsValid || nodeId.Index >= this._currentSnapshot.Count ) {
			return;
		}
		string path = this._currentSnapshot.MaterializeFullPath( nodeId.Index );
		this.ViewModel.SetExpanded( path, expanded );
		if( this._projection is not null ) {
			this._expansionIntent = this._projection.ExpansionIntent;
		}
	}

	private void RecordExpandedState()
	{
		if( this._isFilteringTree || this._projection is null ) {
			return;
		}
		this._expansionIntent = this._projection.ExpansionIntent;
		this.ViewModel.ReplaceExpandedPaths( this._projection.ExpansionIntent.ExplicitExpanded );
	}

	private void OnThemeChanged()
	{
		if( this._left ) {
			return;
		}
		this.FoldersPaneCard.SyncThemeLayout();
		this._controller.NotifyChromeStateChanged();
		this.RefreshGroupedAlternateRows();
		this.ApplyGroupedColumnVisuals();
	}

	private void OdooDirectoryBreadcrumb_ItemClicked( BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args )
	{
		if( args.Item is FolderBreadcrumbDisplayItem item && item.NodeId.IsValid ) {
			this.JumpToNode( item.NodeId );
		}
	}

	private void FolderFilterBox_TextChanged( object sender, TextChangedEventArgs e )
	{
		if( this._suppressFilterTextChanged ) {
			return;
		}
		string text = this.FolderFilterBox.Text;
		bool empty = string.IsNullOrWhiteSpace( text );
		this.ClearFilterButton.Visibility = ( !empty ).ToVisibility();
		_ = this.RebuildDisplayedTreeAsync( text, debounceMs: empty ? 0 : FolderFilterDebounceMs );
	}

	private void ClearFilterButton_Click( object sender, RoutedEventArgs e )
	{
		this.ClearFolderFilter();
	}

	private void HandleTreeSelectionChanged( FolderNodeId nodeId )
	{
		try {
			if( !nodeId.IsValid || this._currentSnapshot is null || nodeId.Index >= this._currentSnapshot.Count ) {
				return;
			}
			if( ( this._locateDepth > 0 && nodeId != this._locateTargetNodeId ) || nodeId == this._loadingNodeId ) {
				return;
			}
			if( this.IsSameLoadingTarget( nodeId, this._currentSnapshot )
				&& ( this.TreeSelectionTask is { IsCompleted: false } || !this.ViewModel.IsEntriesStale ) ) {
				this._loadingNodeId = nodeId;
				if( this._selectedNodeId != nodeId ) {
					this.SelectDirectory( nodeId );
				}
				return;
			}

			long now = Environment.TickCount64;
			int debounceMs = now - this._lastTreeSelectionTick < TreeSelectionDebounceMs
				? TreeSelectionDebounceMs
				: 0;
			this._lastTreeSelectionTick = now;
			this.SelectDirectory( nodeId );
			_ = this.LoadSelectedEntriesAsync( debounceMs: debounceMs );
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Tree selection failed: {ex.Message}", ex );
		}
	}

	private async Task ReloadEntriesAsync()
	{
		try {
			if( this.ViewModel.SelectedDirectory is null && !this.OdooDirectoryTree.SelectedNodeId.IsValid ) {
				return;
			}
			if( !this._selectedNodeId.IsValid && this.OdooDirectoryTree.SelectedNodeId.IsValid ) {
				this.SelectDirectory( this.OdooDirectoryTree.SelectedNodeId );
			}
			await this.LoadSelectedEntriesAsync();
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Reloading entries failed: {ex.Message}", ex );
		}

		if( this._left ) {
			return;
		}
		ListViewBase activeList = this.IsUsingGroupedList ? this.GroupedEntryList : this.OdooEntryList;
		if( activeList.SelectedItems.FirstSelected<EntryRow>() is { } selectedRow ) {
			activeList.ScrollIntoView( selectedRow );
		}
	}

	private Task LoadSelectedEntriesAsync( int debounceMs = 0 )
	{
		this._loadingNodeId = this._selectedNodeId;
		this._loadingTreePath = this.ViewModel.LastSelectedNodePath;
		this._loadingDirectoryId = this.ViewModel.SelectedDirectory?.DirectoryId;
		CancellationTokenSource next = CtsHelper.Replace( ref this._treeSelectionCancellation );
		this.CancelPendingSelectionDetails();
		if( this.ViewModel.SelectedEntries.Count > 0 ) {
			this.ViewModel.SelectedEntries = [];
		}
		this.ViewModel.IsListLoaded = false;
		this.VersionTabs?.ClearCustomViews();
		_ = this.ViewModel.ShowEntryDetailsAsync( null );
		return this.TreeSelectionTask = this.LoadAndRestoreAsync( next.Token, debounceMs );
	}

	private async Task LoadAndRestoreAsync( CancellationToken token, int debounceMs )
	{
		try {
			if( debounceMs > 0 && !await CtsHelper.DelayAsync( debounceMs, token ) ) {
				return;
			}
			if( this._left || token.IsCancellationRequested ) {
				return;
			}
			await this.ViewModel.LoadEntriesAsync( token );

			bool restorePending = this._restorePending;
			this._restorePending = false;
			if( !restorePending || token.IsCancellationRequested || this._left ) {
				return;
			}

			this.RestoreSortArrow();
			if( this.IsUsingGroupedList && this.CurrentGroupingTask is { IsCompleted: false } gt ) {
				await gt;
			}
			if( token.IsCancellationRequested || this._left ) {
				return;
			}

			IReadOnlyList<EntryRow> rows = this.ViewModel.TakeSelectionToRestore();
			if( rows.Count > 0 ) {
				this.SelectEntryRows( rows );
			}
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Loading folder entries failed: {ex.Message}", ex );
		}
	}

	private async Task WaitWithTimeoutAsync( Func<CancellationToken, Task> wait, int seconds )
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource( this._leaveCts.Token );
		timeout.CancelAfter( TimeSpan.FromSeconds( seconds ) );
		await wait( timeout.Token );
	}

	private async Task OnLocateRequestedAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		this._locateDepth++;
		this._locateTargetNodeId = FolderNodeId.None;
		try {
			await this.WaitWithTimeoutAsync( this.ViewModel.WaitForTreeLoadedAsync, seconds: 30 );

			if( !string.IsNullOrEmpty( this.FolderFilterBox.Text ) || this._isFilteringTree ) {
				UiGuards.RunSuppressed(
					ref this._suppressFilterTextChanged,
					this.ClearFolderFilter );
				_ = this.RebuildDisplayedTreeAsync( string.Empty, debounceMs: 0 );
			}

			if( this._treeFilterTask is { IsCompleted: false } filterTask ) {
				await filterTask;
			}
			if( this._left || this._currentSnapshot is not { Count: > 0 } snapshot || this._projection is null ) {
				return;
			}

			string[] normalizedSegments = segmentsBelowRoot.Where( static p => p.Length > 0 ).ToArray();
			if( !snapshot.TryFindBySegments( normalizedSegments, out FolderNodeId targetId ) ) {
				string missing = normalizedSegments.Length > 0 ? normalizedSegments[ ^1 ] : string.Empty;
				throw new ArgumentException( $"Directory '{missing}' not found in folder tree.", nameof( segmentsBelowRoot ) );
			}

			this._locateTargetNodeId = targetId;
			EnsureAncestorsExpandedInProjection( this._projection, targetId );

			bool changedFolder = this._selectedNodeId != targetId;
			if( changedFolder ) {
				this.SelectDirectory( targetId );
				Task loadTask = this.LoadSelectedEntriesAsync();
				this.OdooDirectoryTree.SelectNode( targetId, scrollIntoView: false );
				this.OdooDirectoryTree.ScrollToNode( targetId, center: true );
				this.OdooDirectoryTree.PulseNode( targetId );
				await loadTask;
			} else {
				this.OdooDirectoryTree.SelectNode( targetId, scrollIntoView: false );
				this.OdooDirectoryTree.ScrollToNode( targetId, center: true );
				this.OdooDirectoryTree.PulseNode( targetId );
				if( this.TreeSelectionTask is { } inFlight ) {
					await inFlight;
				} else if( !this.ViewModel.IsListLoaded ) {
					await this.LoadSelectedEntriesAsync();
				}
			}

			await this.WaitWithTimeoutAsync( this.ViewModel.WaitForListLoadedAsync, seconds: 60 );
			if( this.IsUsingGroupedList && this.CurrentGroupingTask is { IsCompleted: false } gt ) {
				await gt;
			}
			if( this._left || fileName is null || this._selectedNodeId != targetId ) {
				return;
			}

			string targetPath = snapshot.MaterializeFullPath( targetId.Index );
			EntryRow entry = this.ViewModel.Entries.FirstOrDefault( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) )
				?? throw new ArgumentException( $"Entry '{fileName}' was not found in '{targetPath}'.", nameof( fileName ) );
			this.SelectEntryRows( [ entry ], focus: true, scroll: true );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Unable to find search selection '{fileName}': {ex.Message}", ex );
			if( notifyOnFailure ) {
				await this.ViewModel.NotifyLocateFailedAsync( ex.Message );
			}
		} finally {
			this._locateTargetNodeId = FolderNodeId.None;
			this._locateDepth--;
		}
	}

	private void ShowFolderBadge( string treePath, LocalChangeKind kind )
	{
		if( this._left || this._projection is null ) {
			return;
		}
		if( this.ViewModel.BadgeStore.RecordChange( treePath, kind, this._projection, Environment.TickCount64 ) ) {
			this.BadgesShown++;
			this.FoldersPaneCard.NotifyBadgesUpdated();
		}
	}
}