using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;
using Windows.UI;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.Controls;

/// <summary>
/// Draws continuous branching guide lines (<c>│</c>, <c>├─</c>, <c>└─</c>) and expanded-parent stubs
/// into the indent gutter to the left of each <see cref="TreeViewItem"/> row, highlighting the selected path.
/// </summary>
public sealed partial class TreeBranchGuides : Canvas
{
	private readonly record struct CachedDrawKey(
		object? Node,
		int BranchRevision,
		BranchRowGeometryInput Geometry,
		int ActiveTrunkMask,
		Brush PassiveBrush,
		Brush ActiveBrush );

	private sealed class TreeRenderState
	{
		private const long RedrawSliceBudgetMs = 5;

		private static readonly object ActiveSentinel = new();

		private bool _treeRefreshQueued;
		private int _redrawGeneration;
		private int _redrawCursor;
		private readonly List<TreeBranchGuides> _redrawSnapshot = [];

		public bool ShowLines { get; set; } = true;
		public double? BaseChevronCenterX { get; set; }
		public double? BaseContentOriginX { get; set; }
		public double? DetectedIndent { get; set; }
		public TreeViewNode? SelectedNode { get; private set; }
		public BranchAncestorNode[] SelectedAncestors { get; private set; } = [];
		public Brush? PassiveBrush { get; set; }
		public Brush? ActiveBrush { get; set; }
		public readonly ConditionalWeakTable<TreeBranchGuides, object> ActiveControls = new();

		public void AddControl( TreeBranchGuides control ) => ActiveControls.AddOrUpdate( control, ActiveSentinel );
		public void RemoveControl( TreeBranchGuides control ) => ActiveControls.Remove( control );

		public void SetSelectedNode( TreeViewNode? selected )
		{
			SelectedNode = selected;
			SelectedAncestors = selected is { Depth: >= 0 } ? BuildAncestorChain( selected ) : [];
		}

		public void QueueTreeRedraw( DispatcherQueue? dispatcherQueue )
		{
			_redrawGeneration++;
			_redrawCursor = 0;
			_redrawSnapshot.Clear();
			if( !_treeRefreshQueued )
				EnqueueSlice( dispatcherQueue );
		}

		private void EnqueueSlice( DispatcherQueue? dispatcherQueue )
		{
			_treeRefreshQueued = true;
			void Flush()
			{
				_treeRefreshQueued = false;
				RedrawAllControlsSliced( dispatcherQueue, _redrawGeneration );
			}
			if( dispatcherQueue is null )
				Flush();
			else if( !dispatcherQueue.TryEnqueue( DispatcherQueuePriority.Low, Flush ) )
				_treeRefreshQueued = false;
		}

		private void RedrawAllControlsSliced( DispatcherQueue? dispatcherQueue, int generation )
		{
			if( generation != _redrawGeneration )
				return;
			if( _redrawCursor == 0 && _redrawSnapshot.Count == 0 )
			{
				foreach( KeyValuePair<TreeBranchGuides, object> kv in ActiveControls )
					_redrawSnapshot.Add( kv.Key );
			}

			Stopwatch sw = Stopwatch.StartNew();
			int processed = 0;
			while( _redrawCursor < _redrawSnapshot.Count )
			{
				if( generation != _redrawGeneration )
					return;
				if( processed > 0 && dispatcherQueue is not null && sw.ElapsedMilliseconds >= RedrawSliceBudgetMs )
				{
					EnqueueSlice( dispatcherQueue );
					return;
				}
				TreeBranchGuides control = _redrawSnapshot[ _redrawCursor++ ];
				if( control.IsLoaded )
				{
					control.RedrawFromTree();
					processed++;
				}
			}
			_redrawSnapshot.Clear();
		}
	}

	private static readonly ConditionalWeakTable<TreeView, TreeRenderState> TreeStates = new();
	private static readonly ConditionalWeakTable<TreeViewItem, object> ChevronCache = new();
	private static readonly object NoChevronSentinel = new();
	private static readonly SolidColorBrush PassiveFallbackBrush = new( Color.FromArgb( 255, 140, 140, 140 ) );
	private static readonly SolidColorBrush ActiveFallbackBrush = new( Color.FromArgb( 255, 76, 194, 255 ) );

	public static readonly DependencyProperty NodeDataProperty = DependencyProperty.Register(
		nameof( NodeData ), typeof( TreeData ), typeof( TreeBranchGuides ),
		new PropertyMetadata( null, OnNodeDataChanged ) );

	public static readonly DependencyProperty BranchRevisionProperty = DependencyProperty.Register(
		nameof( BranchRevision ), typeof( int ), typeof( TreeBranchGuides ),
		new PropertyMetadata( 0, static ( d, _ ) => ( (TreeBranchGuides)d ).QueueRedraw() ) );

	public static readonly DependencyProperty IndentWidthProperty = DependencyProperty.Register(
		nameof( IndentWidth ), typeof( double ), typeof( TreeBranchGuides ),
		new PropertyMetadata( 18.0, static ( d, _ ) => ( (TreeBranchGuides)d ).QueueRedraw() ) );

	private TreeData? _subscribed;
	private bool _isSubscribed;
	private TreeView? _registeredTree;
	private TreeViewItem? _cachedItem;
	private readonly List<Rectangle> _rectPool = [];
	private readonly List<BranchRectSpec> _segmentScratch = [];
	private readonly List<BranchAncestorNode> _rowAncestorsScratch = [];
	private CachedDrawKey? _lastDrawKey;
	private bool _redrawQueued;

	public TreeData? NodeData
	{
		get => (TreeData?)GetValue( NodeDataProperty );
		set => SetValue( NodeDataProperty, value );
	}

	public int BranchRevision
	{
		get => (int)GetValue( BranchRevisionProperty );
		set => SetValue( BranchRevisionProperty, value );
	}

	public double IndentWidth
	{
		get => (double)GetValue( IndentWidthProperty );
		set => SetValue( IndentWidthProperty, value );
	}

	public TreeBranchGuides()
	{
		Width = 0;
		HorizontalAlignment = HorizontalAlignment.Left;
		VerticalAlignment = VerticalAlignment.Stretch;
		IsHitTestVisible = false;

		Loaded += ( _, _ ) =>
		{
			_cachedItem = this.FindAncestor<TreeViewItem>();
			SetSubscribed( true );
			RegisterInTreeState();
			QueueRedraw();
		};
		Unloaded += ( _, _ ) =>
		{
			_cachedItem = null;
			_lastDrawKey = null;
			SetSubscribed( false );
			UnregisterFromTreeState();
		};
		SizeChanged += ( _, _ ) => QueueRedraw();
	}

	/// <summary>Updates branch-line visibility and selected-path highlighting on realized items in <paramref name="tree"/>.</summary>
	public static void RefreshTree(
		TreeView? tree,
		bool? showLines = null,
		TreeViewNode? selectedNode = null,
		bool updateSelection = false,
		bool refreshBrushes = false )
	{
		if( tree is null )
			return;
		TreeRenderState state = TreeStates.GetOrCreateValue( tree );
		bool wasShowing = state.ShowLines;
		if( showLines is bool show )
			state.ShowLines = show;
		if( updateSelection )
			state.SetSelectedNode( selectedNode );
		if( refreshBrushes )
			RefreshThemeBrushes( state, force: true );
		if( wasShowing || state.ShowLines )
			state.QueueTreeRedraw( tree.DispatcherQueue );
	}

	private static (Brush Passive, Brush Active) RefreshThemeBrushes( TreeRenderState state, bool force )
	{
		if( force || state.PassiveBrush is null )
		{
			state.PassiveBrush = ThemeResources.GetBrush(
				"TextFillColorSecondaryBrush", PassiveFallbackBrush, "DividerStrokeColorDefaultBrush" );
		}
		if( force || state.ActiveBrush is null )
		{
			state.ActiveBrush = ThemeResources.GetBrush(
				"AccentTextFillColorPrimaryBrush", ActiveFallbackBrush, "AccentFillColorDefaultBrush" );
		}
		return (state.PassiveBrush, state.ActiveBrush);
	}

	/// <summary>Persists the branch-line preference and redraws <paramref name="tree"/> with it.</summary>
	public static void SaveShowLines( TreeView tree, bool show, TreeViewNode? selectedNode )
	{
		bool changed = AppComposition.Theme.ShowTreeBranchLines != show;
		AppComposition.Theme.SetShowTreeBranchLines( show );
		UIStorage.SaveSafe();
		if( !changed )
			RefreshTree( tree, showLines: show, selectedNode: selectedNode, updateSelection: true );
	}

	/// <summary>Expands or collapses every node of <paramref name="tree"/>, then redraws its guides.</summary>
	public static void SetAllExpanded( TreeView tree, bool expanded, TreeViewNode? selectedNode, Action? afterChange = null )
	{
		tree.SetAllExpanded( expanded );
		afterChange?.Invoke();
		RefreshTree( tree, selectedNode: selectedNode, updateSelection: true );
	}

	private static void OnNodeDataChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		TreeBranchGuides guide = (TreeBranchGuides)d;
		guide._lastDrawKey = null;
		guide.SetSubscribed( false );
		guide._subscribed = e.NewValue as TreeData;
		if( guide.IsLoaded )
			guide.SetSubscribed( true );
		guide.RegisterInTreeState();
		guide.QueueRedraw();
	}

	private void SetSubscribed( bool subscribe )
	{
		if( _isSubscribed == subscribe || _subscribed is null )
			return;
		if( subscribe )
			_subscribed.PropertyChanged += OnNodePropertyChanged;
		else
			_subscribed.PropertyChanged -= OnNodePropertyChanged;
		_isSubscribed = subscribe;
	}

	private void OnNodePropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is nameof( TreeData.BranchRevision ) or nameof( TreeData.IsExpanded )
			or nameof( TreeData.IsLastSibling ) or nameof( TreeData.AncestorContinuations ) )
		{
			QueueRedraw();
		}
	}

	private void RegisterInTreeState()
	{
		TreeView? tree = NodeData?.ParentTree ?? this.FindAncestor<TreeView>();
		if( ReferenceEquals( tree, _registeredTree ) )
			return;
		UnregisterFromTreeState();
		if( tree is null )
			return;
		_registeredTree = tree;
		TreeStates.GetOrCreateValue( tree ).AddControl( this );
	}

	private void UnregisterFromTreeState()
	{
		if( _registeredTree is null )
			return;
		if( TreeStates.TryGetValue( _registeredTree, out TreeRenderState? state ) )
			state.RemoveControl( this );
		_registeredTree = null;
	}

	private void QueueRedraw()
	{
		if( _redrawQueued )
			return;
		_redrawQueued = true;
		if( DispatcherQueue is null )
			RedrawFromTree();
		else if( !DispatcherQueue.TryEnqueue( DispatcherQueuePriority.Normal, RedrawFromTree ) )
			_redrawQueued = false;
	}

	private void RedrawFromTree()
	{
		_redrawQueued = false;
		Redraw();
	}

	private void ClearGuides()
	{
		_lastDrawKey = null;
		HideUnusedRects( 0 );
	}

	private void HideUnusedRects( int usedCount )
	{
		for( int i = usedCount; i < _rectPool.Count; i++ )
		{
			if( _rectPool[ i ].Visibility != Visibility.Collapsed )
				_rectPool[ i ].Visibility = Visibility.Collapsed;
		}
	}

	private void Redraw()
	{
		if( NodeData is not { Node: { } node } data )
		{
			ClearGuides();
			return;
		}
		TreeViewItem? item = _cachedItem ??= this.FindAncestor<TreeViewItem>();
		TreeView? tree = data.ParentTree ?? _registeredTree ?? ( item ?? (DependencyObject)this ).FindAncestor<TreeView>();
		double rowHeight = item is not null && item.ActualHeight > 0 ? item.ActualHeight : ActualHeight;
		if( item is null || tree is null || rowHeight <= 0 )
		{
			ClearGuides();
			return;
		}
		TreeRenderState state = TreeStates.GetOrCreateValue( tree );
		if( !state.ShowLines || !TryMeasureOrigin( item, out Point originInItem ) )
		{
			ClearGuides();
			return;
		}

		double contentStartX = originInItem.X;
		double topOffsetY = -originInItem.Y;
		int depth = Math.Max( 0, data.Depth );

		if( UpdateMeasuredGeometry( state, item, data, depth, contentStartX ) )
			state.QueueTreeRedraw( tree.DispatcherQueue ?? DispatcherQueue );

		double indent = state.DetectedIndent ?? Math.Max( 12.0, IndentWidth );
		double baseChevronCenterX = state.BaseChevronCenterX
			?? Math.Max( 12.0, ( state.BaseContentOriginX ?? ( contentStartX - depth * indent ) ) - 20.0 );

		(Brush passiveBrush, Brush activeBrush) = RefreshThemeBrushes( state, force: false );
		TreeViewNode? selectedNode = state.SelectedNode ?? tree.SelectedNode;
		if( selectedNode is not null && !ReferenceEquals( selectedNode, state.SelectedNode ) )
			state.SetSelectedNode( selectedNode );

		BranchAncestorNode[] selectedAncestors = state.SelectedAncestors;
		IReadOnlyList<BranchAncestorNode>? rowAncestors = depth >= 1 && selectedAncestors.Length > 0
			? FillAncestorChain( node, depth, _rowAncestorsScratch )
			: null;
		bool isSelected = ReferenceEquals( node, selectedNode );
		bool isSelectedAncestor = selectedAncestors.Length > depth + 1 && ReferenceEquals( selectedAncestors[ depth ].Node, node );
		bool[] continuations = data.AncestorContinuations;
		int activeTrunkMask = TreeBranchGeometry.ComputeActiveTrunkMask( depth, continuations, rowAncestors, selectedAncestors );

		BranchRowGeometryInput geometry = new(
			depth, data.SiblingIndex, data.IsLastSibling, data.HasSubfolders, data.IsExpanded, continuations,
			rowHeight, contentStartX, topOffsetY, baseChevronCenterX, indent, isSelected, isSelectedAncestor );
		CachedDrawKey drawKey = new( node, data.BranchRevision, geometry, activeTrunkMask, passiveBrush, activeBrush );
		if( _lastDrawKey is { } prevKey && prevKey.Equals( drawKey ) )
			return;
		_lastDrawKey = drawKey;

		TreeBranchGeometry.ComputeSegments( in geometry, rowAncestors, selectedAncestors, _segmentScratch );
		int usedRects = 0;
		for( int i = 0; i < _segmentScratch.Count; i++ )
		{
			BranchRectSpec seg = _segmentScratch[ i ];
			PlaceRect( ref usedRects, seg.Left, seg.Top, seg.Width, seg.Height, seg.IsActive ? activeBrush : passiveBrush, seg.Opacity );
		}
		HideUnusedRects( usedRects );
	}

	private bool TryMeasureOrigin( TreeViewItem item, out Point originInItem )
	{
		try
		{
			originInItem = TransformToVisual( item ).TransformPoint( default );
			return true;
		}
		catch
		{
			originInItem = default;
			return false;
		}
	}

	private static bool UpdateMeasuredGeometry( TreeRenderState state, TreeViewItem item, TreeData data, int depth, double contentStartX )
	{
		bool changed = false;
		if( depth == 0 )
		{
			if( state.BaseContentOriginX is null || Math.Abs( state.BaseContentOriginX.Value - contentStartX ) > 0.5 )
			{
				state.BaseContentOriginX = contentStartX;
				changed = true;
			}
			if( state.BaseChevronCenterX is null && data.HasSubfolders
				&& GetCachedChevron( item ) is { ActualWidth: > 0, Visibility: Visibility.Visible } chevron )
			{
				try
				{
					Point chevPos = chevron.TransformToVisual( item ).TransformPoint( default );
					state.BaseChevronCenterX = chevPos.X + chevron.ActualWidth / 2.0;
					changed = true;
				}
				catch { }
			}
		}
		else if( state.BaseContentOriginX is double baseOrig && contentStartX > baseOrig + 4.0 )
		{
			double detected = ( contentStartX - baseOrig ) / depth;
			if( state.DetectedIndent is null || Math.Abs( state.DetectedIndent.Value - detected ) > 0.5 )
			{
				state.DetectedIndent = detected;
				changed = true;
			}
		}
		return changed;
	}

	private static IReadOnlyList<BranchAncestorNode> FillAncestorChain( TreeViewNode node, int depth, List<BranchAncestorNode> buffer )
	{
		int required = depth + 1;
		buffer.Clear();
		if( buffer.Capacity < required )
			buffer.Capacity = required;
		for( int i = 0; i < required; i++ )
			buffer.Add( default );
		for( TreeViewNode? cur = node; cur is { Depth: >= 0 }; cur = cur.Parent )
		{
			if( cur.Depth <= depth )
				buffer[ cur.Depth ] = new BranchAncestorNode( cur, cur.Parent, cur.LinkedData.SiblingIndex );
		}
		return buffer;
	}

	private static BranchAncestorNode[] BuildAncestorChain( TreeViewNode node, int? maxDepth = null )
	{
		int depth = maxDepth ?? node.Depth;
		BranchAncestorNode[] chain = new BranchAncestorNode[ depth + 1 ];
		for( TreeViewNode? cur = node; cur is { Depth: >= 0 }; cur = cur.Parent )
		{
			if( cur.Depth <= depth )
				chain[ cur.Depth ] = new BranchAncestorNode( cur, cur.Parent, cur.LinkedData.SiblingIndex );
		}
		return chain;
	}

	private static FrameworkElement? GetCachedChevron( TreeViewItem item )
	{
		if( ChevronCache.TryGetValue( item, out object? cached ) )
			return cached as FrameworkElement;
		FrameworkElement? found = FindDescendantByName( item, "ExpandCollapseChevron" );
		ChevronCache.AddOrUpdate( item, (object?)found ?? NoChevronSentinel );
		return found;
	}

	private void PlaceRect( ref int usedCount, double left, double top, double width, double height, Brush brush, double opacity )
	{
		if( width <= 0 || height <= 0 )
			return;
		Rectangle rect;
		if( usedCount < _rectPool.Count )
		{
			rect = _rectPool[ usedCount ];
			rect.Visibility = Visibility.Visible;
		}
		else
		{
			rect = new Rectangle { IsHitTestVisible = false };
			_rectPool.Add( rect );
			Children.Add( rect );
		}
		usedCount++;
		if( Math.Abs( rect.Width - width ) > 0.01 )
			rect.Width = width;
		if( Math.Abs( rect.Height - height ) > 0.01 )
			rect.Height = height;
		if( !ReferenceEquals( rect.Fill, brush ) )
			rect.Fill = brush;
		if( Math.Abs( rect.Opacity - opacity ) > 0.005 )
			rect.Opacity = opacity;
		if( Math.Abs( GetLeft( rect ) - left ) > 0.01 )
			SetLeft( rect, left );
		if( Math.Abs( GetTop( rect ) - top ) > 0.01 )
			SetTop( rect, top );
	}

	private static FrameworkElement? FindDescendantByName( DependencyObject root, string name )
	{
		int count = VisualTreeHelper.GetChildrenCount( root );
		for( int i = 0; i < count; i++ )
		{
			DependencyObject child = VisualTreeHelper.GetChild( root, i );
			if( child is FrameworkElement fe && fe.Name == name )
				return fe;
			if( FindDescendantByName( child, name ) is { } nested )
				return nested;
		}
		return null;
	}
}
