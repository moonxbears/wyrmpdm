using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.FileManager;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const int TreeRebuildCooldownMs = 50;
	private const int FolderFilterDebounceMs = 150;
	private const int TreeSelectionDebounceMs = 75;
	private const string ChangeBadgeTag = "change-badge";

	private static readonly Windows.UI.Color s_fallbackSyncedDotColor = UiColors.ToUiColor( 0xFF_F0AD32 );
	private static readonly Windows.UI.Color s_fallbackLocalDotColor = UiColors.ToUiColor( 0xFF_28BD60 );
	private static readonly Windows.UI.Color s_fallbackRemoteDotColor = UiColors.ToUiColor( 0xFF_2998E6 );
	private static readonly Windows.UI.Color s_fallbackCreatedBadgeColor = UiColors.ToUiColor( 0xFF_2E9E44 );
	private static readonly Windows.UI.Color s_fallbackDeletedBadgeColor = UiColors.ToUiColor( 0xFF_D13438 );
	private static readonly Windows.UI.Color s_fallbackUpdatedBadgeColor = UiColors.ToUiColor( 0xFF_C78400 );

	private readonly Dictionary<TreeViewNode, (long Tick, LocalChangeKind Kind)> _recentBadges = [];
	private readonly List<(Storyboard Story, Panel Panel, TextBlock Badge, EventHandler<object> Completed)> _activeBadgeStories = [];
	private long _badgeWindowStartTick;
	private int _badgesInWindow;

	private CancellationTokenSource? _treeSelectionCancellation;
	private CancellationTokenSource? _treeRebuildCts;
	private Task? _treeFilterTask;
	private long _lastTreeRebuildTick = long.MinValue / 2;
	private long _lastTreeSelectionTick = long.MinValue / 2;
	private DirectoryNode? _fullTreeRoot;
	private int _totalTreeFolderCount;
	private bool _isFilteringTree;
	private bool _suppressFilterTextChanged;
	private TreeViewNode? _loadingNode;
	private string? _loadingTreePath;
	private int? _loadingDirectoryId;
	private int _locateDepth;
	private TreeViewNode? _locateTargetNode;

	public TreeViewNode? LastSelectedNode { get; set; }
	public Task? TreeSelectionTask { get; private set; }
	internal int BadgesShown { get; private set; }

	internal bool CanNavigateUp => this.LastSelectedNode?.Parent is { Depth: >= 0 };

	internal bool CanClearFolderFilter => !string.IsNullOrEmpty( this.FolderFilterBox.Text );

	internal void NavigateUp()
	{
		if( this.LastSelectedNode?.Parent is { Depth: >= 0 } parent ) {
			this.JumpToTreeNode( parent );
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

	internal int SubfolderCount => this.LastSelectedNode?.Children.Count ?? 0;

	internal IReadOnlyList<TreeViewNode> GetSubfolderNodes()
	{
		if( this.LastSelectedNode is not { Children.Count: > 0 } node ) {
			return [];
		}
		if( node.Children is IReadOnlyList<TreeViewNode> readOnlyList ) {
			return readOnlyList;
		}
		List<TreeViewNode> children = new( node.Children.Count );
		for( int i = 0; i < node.Children.Count; i++ ) {
			children.Add( node.Children[ i ] );
		}
		return children;
	}

	internal void JumpToSubfolderNode( TreeViewNode node )
	{
		ArgumentNullException.ThrowIfNull( node );
		this.JumpToTreeNode( node );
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
		this.StopAllFolderBadges();
		CtsHelper.CancelAndDispose( ref this._treeRebuildCts );
		CtsHelper.CancelAndDispose( ref this._treeSelectionCancellation );
	}

	private Task OnTreeLoadedAsync( DirectoryNode root )
	{
		return this.RunTreeRebuildAsync( async token => {
			long elapsed = Environment.TickCount64 - this._lastTreeRebuildTick;
			if( this._fullTreeRoot is not null && elapsed < TreeRebuildCooldownMs && this.DispatcherQueue is not null ) {
				if( !await CtsHelper.DelayAsync( ( int )Math.Max( 10, TreeRebuildCooldownMs - elapsed ), token ) || this._left ) {
					return;
				}
			}
			this._fullTreeRoot = root;
			await this.RebuildDisplayedTreeCoreAsync( this.FolderFilterBox.Text, token );
		}, "Rebuilding directory tree" );
	}

	private Task RebuildDisplayedTreeAsync( string? filterText, int debounceMs )
	{
		return this.RunTreeRebuildAsync( async token => {
			if( debounceMs > 0 && !await CtsHelper.DelayAsync( debounceMs, token ) ) {
				return;
			}
			if( !this._left && !token.IsCancellationRequested ) {
				await this.RebuildDisplayedTreeCoreAsync( filterText, token );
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

	private bool IsSameLoadingTarget( TreeData data )
	{
		return this._loadingTreePath is not null
			&& PwaPaths.SameTreePath( data.FullPath, this._loadingTreePath )
			&& data.DirectoryId == this._loadingDirectoryId;
	}

	private async Task RebuildDisplayedTreeCoreAsync( string? filterText, CancellationToken token )
	{
		if( this._fullTreeRoot is not { } fullRoot || this._left || token.IsCancellationRequested ) {
			return;
		}

		string query = filterText?.Trim() ?? string.Empty;
		bool isFiltering = query.Length > 0;
		(TreePlanNode? plan, int shownCount, int totalCount) = await this.ViewModel.BuildTreePlanAsync( fullRoot, query, token );
		if( this._left || token.IsCancellationRequested ) {
			return;
		}

		this._totalTreeFolderCount = totalCount;
		this._lastTreeRebuildTick = Environment.TickCount64;
		this._recentBadges.Clear();
		this._isFilteringTree = isFiltering;

		if( plan is null ) {
			this.OdooDirectoryTree.RootNodes.Clear();
			this.EmptyTreeFilterPanel.Visibility = Visibility.Visible;
			this.TreeSummaryText.Text = $"0 / {this._totalTreeFolderCount} folders matching \"{query}\"";
			return;
		}

		this.EmptyTreeFilterPanel.Visibility = Visibility.Collapsed;
		await DirectoryTreeBuilder.BuildSlicedAsync( this.OdooDirectoryTree, plan, sliceBudgetMs: 8, token );
		if( this._left || token.IsCancellationRequested ) {
			return;
		}

		if( !this._isFilteringTree && this.ViewModel.ExpandedPaths.Count == 0 && this.OdooDirectoryTree.RootNodes.Count > 0 ) {
			TreeViewNode firstRoot = this.OdooDirectoryTree.RootNodes[ 0 ];
			firstRoot.LinkedData.IsExpanded = true;
			this.ViewModel.SetExpanded( firstRoot.LinkedData.FullPath, true );
		}

		this.RestoreSelectionAfterTreeRebuild( plan );

		this.TreeSummaryText.Text = this._isFilteringTree
			? $"{shownCount} / {this._totalTreeFolderCount} folders matching \"{query}\""
			: $"{this._totalTreeFolderCount} folder{( this._totalTreeFolderCount == 1 ? string.Empty : "s" )}";
	}

	private void RestoreSelectionAfterTreeRebuild( TreePlanNode plan )
	{
		if( this.OdooDirectoryTree.FindTreeNode( this.ViewModel.LastSelectedNodePath ?? string.Empty ) is { Node: { } node } data ) {
			data.EnsureVisible( this.OdooDirectoryTree );
			if( !ReferenceEquals( this.LastSelectedNode, node ) ) {
				this.SelectDirectory( node );
			}
			if( this._locateDepth == 0
				&& ( !this.IsSameLoadingTarget( data ) || ( this.ViewModel.IsEntriesStale && this.TreeSelectionTask is not { IsCompleted: false } ) ) ) {
				this._loadingNode = node;
				_ = this.LoadSelectedEntriesAsync();
			}
			return;
		}
		if( this._isFilteringTree ) {
			return;
		}

		TreeData? fallback = !string.IsNullOrEmpty( this.ViewModel.LastSelectedNodePath )
			&& TreeRules.FindNearestAncestorPath( this.ViewModel.LastSelectedNodePath, plan ) is { } ancestorPath
			? this.OdooDirectoryTree.FindTreeNode( ancestorPath )
			: null;
		this._loadingNode = null;
		this._loadingTreePath = null;
		this._loadingDirectoryId = null;

		if( fallback is { Node: { } fallbackNode } ) {
			this.SelectDirectory( fallbackNode );
			_ = this.LoadSelectedEntriesAsync();
			fallback.EnsureVisible( this.OdooDirectoryTree );
			return;
		}

		bool hadSelection = this.LastSelectedNode is not null || this.ViewModel.SelectedDirectory is not null;
		this.SelectDirectory( null );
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

	private void SelectDirectory( TreeViewNode? node )
	{
		this.LastSelectedNode = node;
		this.FoldersPaneCard.SyncSelection( node );
		this.ViewModel.SelectedDirectory = node?.LinkedData is { } data
			? new DirectoryRef(
				data.Name ?? string.Empty,
				data.DirectoryId ?? 0,
				data.FullPath ?? data.Name ?? string.Empty,
				data.Origin == FolderOriginKind.RemoteOnly )
			: null;
		this._headerLeftHost?.RefreshState();
		this._headerRightHost?.RefreshState();
		this._controller.NotifyChromeStateChanged();
	}

	private void JumpToTreeNode( TreeViewNode node )
	{
		node.LinkedData.EnsureVisible( this.OdooDirectoryTree );
		if( !ReferenceEquals( this.LastSelectedNode, node ) ) {
			this.SelectDirectory( node );
		}
	}

	private void OnTreeNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( !this._isFilteringTree ) {
			this.ViewModel.SetExpanded( node?.LinkedData.FullPath, expanded );
		}
	}

	private void RecordExpandedState()
	{
		if( this._isFilteringTree ) {
			return;
		}
		foreach( TreeViewNode root in this.OdooDirectoryTree.RootNodes ) {
			this.RecordExpandedRecursive( root );
		}
	}

	private void RecordExpandedRecursive( TreeViewNode node )
	{
		this.ViewModel.SetExpanded( node.LinkedData.FullPath, node.IsExpanded );
		foreach( TreeViewNode child in node.Children ) {
			this.RecordExpandedRecursive( child );
		}
	}

	private SolidColorBrush ResolveBadgeBrush( LocalChangeKind kind )
	{
		(string key, Windows.UI.Color fallback) = kind switch {
			LocalChangeKind.Created => ("HackBadgeCreatedBrush", s_fallbackCreatedBadgeColor),
			LocalChangeKind.Deleted => ("HackBadgeDeletedBrush", s_fallbackDeletedBadgeColor),
			_ => ("HackBadgeUpdatedBrush", s_fallbackUpdatedBadgeColor),
		};
		return this._themeBrushCache is not null
			? this._themeBrushCache.GetSolidOrFallback( key, fallback )
			: KernelThemeBrushes.GetSolidOrFallback( key, fallback, fallback: this );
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
		if( args.Item is TreeData { Node: { } node } ) {
			this.JumpToTreeNode( node );
		}
	}

	private void OnTreeViewItemLoaded( TreeViewItem item )
	{
		if( item.Content is Panel panel ) {
			this.RemoveFolderBadges( panel );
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
		this._treeFilterTask = this.RebuildDisplayedTreeAsync( text, debounceMs: empty ? 0 : FolderFilterDebounceMs );
	}

	private void ClearFilterButton_Click( object sender, RoutedEventArgs e )
	{
		this.ClearFolderFilter();
	}

	private void HandleTreeSelectionChanged( TreeView sender, TreeViewSelectionChangedEventArgs args )
	{
		try {
			if( args.AddedItems.FirstOrDefault() is not TreeData { Node: { } node } data ) {
				return;
			}
			if( ( this._locateDepth > 0 && !ReferenceEquals( node, this._locateTargetNode ) ) || node == this._loadingNode ) {
				return;
			}
			if( this.IsSameLoadingTarget( data ) && ( this.TreeSelectionTask is { IsCompleted: false } || !this.ViewModel.IsEntriesStale ) ) {
				this._loadingNode = node;
				if( !ReferenceEquals( this.LastSelectedNode, node ) ) {
					this.SelectDirectory( node );
				}
				return;
			}

			long now = Environment.TickCount64;
			int debounceMs = now - this._lastTreeSelectionTick < TreeSelectionDebounceMs
				? TreeSelectionDebounceMs
				: 0;
			this._lastTreeSelectionTick = now;
			this.SelectDirectory( node );
			_ = this.LoadSelectedEntriesAsync( debounceMs: debounceMs );
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Tree selection failed: {ex.Message}", ex );
		}
	}

	private void HandleTreeRightTapped( RightTappedRoutedEventArgs e )
	{
		if( ( e.OriginalSource as FrameworkElement )?.DataContext is not TreeData { Node: { } node } ) {
			return;
		}
		if( !ReferenceEquals( this.OdooDirectoryTree.SelectedNode, node ) ) {
			this.OdooDirectoryTree.SelectedNode = node;
		} else if( !ReferenceEquals( this.LastSelectedNode, node ) ) {
			this.SelectDirectory( node );
		}
	}

	private void HandleTreeLostFocus()
	{
		if( this.OdooDirectoryTree.SelectedNode is { } node && !ReferenceEquals( this.LastSelectedNode, node ) ) {
			this.SelectDirectory( node );
		}
	}

	private async Task ReloadEntriesAsync()
	{
		try {
			if( this.ViewModel.SelectedDirectory is null && this.OdooDirectoryTree.SelectedNode is null ) {
				return;
			}
			if( this.LastSelectedNode is null && this.OdooDirectoryTree.SelectedNode is { } treeSelected ) {
				this.SelectDirectory( treeSelected );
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
		this._loadingNode = this.LastSelectedNode;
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
		this._locateTargetNode = null;
		try {
			await this.WaitWithTimeoutAsync( this.ViewModel.WaitForTreeLoadedAsync, seconds: 30 );

			if( !string.IsNullOrEmpty( this.FolderFilterBox.Text ) || this._isFilteringTree ) {
				UiGuards.RunSuppressed(
					ref this._suppressFilterTextChanged,
					this.ClearFolderFilter );
				this._treeFilterTask = this.RebuildDisplayedTreeAsync( string.Empty, debounceMs: 0 );
			}

			if( this._treeFilterTask is { IsCompleted: false } filterTask ) {
				await filterTask;
			}
			if( this._left || this.OdooDirectoryTree.RootNodes.Count == 0 ) {
				return;
			}

			TreeViewNode node = this.OdooDirectoryTree.RootNodes[ 0 ];
			foreach( string part in segmentsBelowRoot.Where( static p => p.Length > 0 ) ) {
				node = node.Children.FirstOrDefault( n => string.Equals( n.LinkedData.Name, part, StringComparison.OrdinalIgnoreCase ) )
					?? throw new ArgumentException( $"Directory '{part}' not found in folder tree.", nameof( segmentsBelowRoot ) );
			}
			this._locateTargetNode = node;

			bool changedFolder = !ReferenceEquals( this.LastSelectedNode, node );
			if( changedFolder ) {
				this.SelectDirectory( node );
				Task loadTask = this.LoadSelectedEntriesAsync();
				node.LinkedData.EnsureVisible( this.OdooDirectoryTree );
				await loadTask;
			} else {
				node.LinkedData.EnsureVisible( this.OdooDirectoryTree );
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
			if( this._left || fileName is null || !ReferenceEquals( this.LastSelectedNode, node ) ) {
				return;
			}

			EntryRow entry = this.ViewModel.Entries.FirstOrDefault( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) )
				?? throw new ArgumentException( $"Entry '{fileName}' was not found in '{node.LinkedData.FullPath}'.", nameof( fileName ) );
			this.SelectEntryRows( [ entry ], focus: true, scroll: true );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Unable to find search selection '{fileName}': {ex.Message}", ex );
			if( notifyOnFailure ) {
				await this.ViewModel.NotifyLocateFailedAsync( ex.Message );
			}
		} finally {
			this._locateTargetNode = null;
			this._locateDepth--;
		}
	}

	private void ShowFolderBadge( string treePath, LocalChangeKind kind )
	{
		if( this._left || this.OdooDirectoryTree.RootNodes.Count == 0 ) {
			return;
		}
		TreeViewNode? node = FolderBadgeRules.ResolveVisibleNode(
			this.OdooDirectoryTree.RootNodes[ 0 ], PwaPaths.Segments( treePath ),
			static n => n.IsExpanded, static n => n.Children, static n => n.LinkedData.Name );
		if( node is null || this.OdooDirectoryTree.ContainerFromNode( node ) is not TreeViewItem { Content: Panel panel, IsLoaded: true } ) {
			return;
		}

		long now = Environment.TickCount64;
		(long Tick, LocalChangeKind Kind)? recent = this._recentBadges.TryGetValue( node, out (long Tick, LocalChangeKind Kind) prev ) ? prev : null;
		if( !FolderBadgeRules.ShouldShowBadge( now, recent, kind, ref this._badgeWindowStartTick, ref this._badgesInWindow ) ) {
			return;
		}
		this._recentBadges[ node ] = (now, kind);

		this.RemoveFolderBadges( panel );
		string text = kind switch
		{
			LocalChangeKind.Created => "( + ) created",
			LocalChangeKind.Deleted => "( - ) deleted",
			_ => "( . ) updated",
		};
		SolidColorBrush brush = this.ResolveBadgeBrush( kind );
		TextBlock badge = new()
		{
			Text = text,
			Tag = ChangeBadgeTag,
			FontSize = Math.Max( 9, RowSizing.Typography.EffectiveListFontSize - 2 ),
			Margin = new Thickness( 8, 0, 0, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			Foreground = brush,
			Opacity = 0,
		};
		panel.Children.Add( badge );

		DoubleAnimationUsingKeyFrames fade = new();
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 200 ), Value = 1 } );
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 2400 ), Value = 1 } );
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 3200 ), Value = 0 } );
		Storyboard.SetTarget( fade, badge );
		Storyboard.SetTargetProperty( fade, nameof( UIElement.Opacity ) );

		Storyboard story = new();
		story.Children.Add( fade );
		EventHandler<object>? onCompleted = null;
		onCompleted = ( _, _ ) => {
			story.Completed -= onCompleted;
			_ = this._activeBadgeStories.RemoveAll( e => ReferenceEquals( e.Story, story ) );
			_ = panel.Children.Remove( badge );
		};
		this._activeBadgeStories.Add( (story, panel, badge, onCompleted) );
		story.Completed += onCompleted;
		story.Begin();
		this.BadgesShown++;
	}

	private void RemoveFolderBadges( Panel panel )
	{
		for( int i = this._activeBadgeStories.Count - 1; i >= 0; i-- ) {
			if( ReferenceEquals( this._activeBadgeStories[ i ].Panel, panel ) ) {
				this.StopBadgeAt( i, removeFromList: true );
			}
		}
		for( int i = panel.Children.Count - 1; i >= 0; i-- ) {
			if( panel.Children[ i ] is TextBlock tb && ChangeBadgeTag.Equals( tb.Tag ) ) {
				panel.Children.RemoveAt( i );
			}
		}
	}

	private void StopAllFolderBadges()
	{
		for( int i = this._activeBadgeStories.Count - 1; i >= 0; i-- ) {
			this.StopBadgeAt( i, removeFromList: false );
		}
		this._activeBadgeStories.Clear();
		this._recentBadges.Clear();
	}

	private void StopBadgeAt( int index, bool removeFromList )
	{
		(Storyboard story, Panel panel, TextBlock badge, EventHandler<object> completed) = this._activeBadgeStories[ index ];
		story.Completed -= completed;
		story.Stop();
		_ = panel.Children.Remove( badge );
		if( removeFromList ) {
			this._activeBadgeStories.RemoveAt( index );
		}
	}
}