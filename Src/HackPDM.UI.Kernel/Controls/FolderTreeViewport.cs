using System;
using System.Collections.Generic;
using System.Text;

using HackPDM.Core.Application;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.System;
using Windows.UI;

using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace HackPDM.Controls;

/// <summary>
/// 3-layer virtualized folder tree viewport (<c>O(K)</c> pooled <see cref="FolderTreeRow"/>s,
/// row-space <see cref="double"/> scroll offset, Layer 0 selection/hover/focus/context pills,
/// Layer 1 <see cref="IFolderTreeViewportAdorner"/> host, and full keyboard/touchpad/UIA parity).
/// </summary>
public sealed partial class FolderTreeViewport : UserControl, IFolderTreeAutomationTarget, ILogicalScrollTarget
{
	private const int MaxSyncExpandNodes = 5_000;
	private const long TypeAheadResetMs = 700;
	private const int BadgeTimerIntervalMs = 50;
	private const int PulseDurationMs = 650;
	private const double HorizontalWheelStepPx = 48.0;
	private const double FallbackWheelDetentRows = 3.0;
	private const int MaxTypeAheadScanRows = 200_000;

	private static readonly Brush s_transparentBrush = new SolidColorBrush( Colors.Transparent );
	private static readonly Color s_fallbackSelectedDark = UiColors.ToUiColor( 0xFF_4A4458 );
	private static readonly Color s_fallbackSelectedLight = UiColors.ToUiColor( 0xFF_E8DEF8 );
	private static readonly Color s_fallbackSelectedFgDark = UiColors.ToUiColor( 0xFF_E8DEF8 );
	private static readonly Color s_fallbackSelectedFgLight = UiColors.ToUiColor( 0xFF_1D192B );
	private static readonly Color s_fallbackHoverDark = UiColors.ToUiColor( 0x18_FFFFFF );
	private static readonly Color s_fallbackHoverLight = UiColors.ToUiColor( 0x12_000000 );
	private static readonly Color s_fallbackPrimaryDark = UiColors.ToUiColor( 0xFF_D0BCFF );
	private static readonly Color s_fallbackPrimaryLight = UiColors.ToUiColor( 0xFF_6750A4 );
	private static readonly Color s_fallbackNormalFgDark = UiColors.ToUiColor( 0xFF_E6E1E5 );
	private static readonly Color s_fallbackNormalFgLight = UiColors.ToUiColor( 0xFF_1C1B1F );
	private static readonly Color s_fallbackSubtleFgDark = UiColors.ToUiColor( 0xFF_CAC4D0 );
	private static readonly Color s_fallbackSubtleFgLight = UiColors.ToUiColor( 0xFF_49454F );
	private static readonly Color s_fallbackPillBgDark = UiColors.ToUiColor( 0xFF_282A2F );
	private static readonly Color s_fallbackPillBgLight = UiColors.ToUiColor( 0xFF_E8E7EF );
	private static readonly Color s_fallbackCreatedBadge = UiColors.ToUiColor( 0xFF_4ADE80 );
	private static readonly Color s_fallbackDeletedBadge = UiColors.ToUiColor( 0xFF_F87171 );
	private static readonly Color s_fallbackUpdatedBadge = UiColors.ToUiColor( 0xFF_F5B942 );

	private readonly Grid _rootGrid;
	private readonly Grid _viewportCanvas;
	private readonly RectangleGeometry _viewportClip;
	private readonly Canvas _pillLayer;
	private readonly Grid _overlayHost;
	private readonly Grid _rowPoolHost;
	private readonly ScrollBar _verticalScrollBar;
	private readonly ScrollBar _horizontalScrollBar;

	// Layer 0: 4 static pill slots (horizontally pinned TranslateX = 0)
	private readonly Border _selectedPill;
	private readonly Border _hoverPill;
	private readonly Border _focusRing;
	private readonly Border _contextTargetOutline;
	private readonly TranslateTransform _selectedPillTransform = new();
	private readonly TranslateTransform _hoverPillTransform = new();
	private readonly TranslateTransform _focusRingTransform = new();
	private readonly TranslateTransform _contextOutlineTransform = new();

	// Layer 1 & Layer 2 pools
	private readonly List<(IFolderTreeViewportAdorner Adorner, UIElement Layer)> _viewportAdorners = [];
	private readonly List<FolderTreeRow> _rowPool = [];
	private readonly List<TranslateTransform> _rowTransforms = [];
	private readonly List<FolderTreeRow> _activePoolRows = [];

	private readonly TouchpadSessionLatch _touchpadLatch = new();
	private readonly UiSubscriptionScope _loadedScope = new();
	private readonly StringBuilder _typeAheadBuffer = new( 16 );
	private readonly PointerEventHandler _fallbackWheelHandler;

	private FolderTreeProjection? _projection;
	private FolderBadgeStore? _badgeStore;
	private ITypographyController? _subscribedTypography;
	private FlyoutBase? _hookedContextFlyout;
	private IDisposable? _customScrollSubscription;
	private DispatcherQueueTimer? _badgeTimer;
	private DispatcherQueueTimer? _pulseTimer;

	private double _rowHeight = DisplaySettings.DefaultTreeHeight;
	private double _indentWidth = 16.0;
	private double _fontSize = DisplaySettings.DefaultListFont;
	private double _iconSize = 20.0;
	private FontFamily _fontFamily = new( "XamlAutoFontFamily" );
	private int _characterSpacing;

	private double _viewportWidth;
	private double _viewportHeight;
	private double _scrollRowOffset;
	private double _horizontalOffsetPx;
	private double _scrollableWidthPx;
	private double _maxVisibleRowWidthPx;

	private int _focusedVisibleIndex = -1;
	private int _hoveredVisibleRow = -1;
	private int _contextTargetVisibleRow = -1;
	private int _pulsedVisibleRow = -1;
	private bool _hasKeyboardFocus;
	private bool _isContextFlyoutOpen;
	private bool _updatingScrollBars;
	private bool _fallbackWheelHooked;
	private long _typeAheadLastTickMs = long.MinValue;
	private ulong _lastProcessedWheelTimestamp;
	private double _manipulationStartRowOffset;
	private double _manipulationStartHorizontalPx;
	private bool _isManipulating;

	// Cached resolved theme brushes
	private Brush? _selectedPillBrush;
	private Brush? _hoverPillBrush;
	private Brush? _focusRingBrush;
	private Brush? _contextOutlineBrush;
	private Brush? _normalFgBrush;
	private Brush? _selectedFgBrush;
	private Brush? _subtleFgBrush;
	private Brush? _pillBgBrush;
	private Brush? _directMatchFgBrush;
	private Brush? _createdBadgeBrush;
	private Brush? _deletedBadgeBrush;
	private Brush? _updatedBadgeBrush;
	private bool _brushesDirty = true;

	public FolderTreeViewport()
	{
		this.IsTabStop = true;
		this.UseSystemFocusVisuals = false;
		this.Background = s_transparentBrush;
		this.HorizontalAlignment = HorizontalAlignment.Stretch;
		this.VerticalAlignment = VerticalAlignment.Stretch;

		this._selectedPill = CreatePillBorder( 0, null, this._selectedPillTransform );
		this._hoverPill = CreatePillBorder( 0, null, this._hoverPillTransform );
		this._focusRing = CreatePillBorder( 1.5, null, this._focusRingTransform );
		this._contextTargetOutline = CreatePillBorder( 1.5, null, this._contextOutlineTransform );

		this._pillLayer = new Canvas { IsHitTestVisible = false };
		this._pillLayer.Children.Add( this._hoverPill );
		this._pillLayer.Children.Add( this._selectedPill );
		this._pillLayer.Children.Add( this._contextTargetOutline );
		this._pillLayer.Children.Add( this._focusRing );

		this._overlayHost = new Grid {
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed,
		};

		this._rowPoolHost = new Grid();

		this._viewportClip = new RectangleGeometry();
		this._viewportCanvas = new Grid {
			Background = s_transparentBrush,
			Clip = this._viewportClip,
			ManipulationMode = ManipulationModes.TranslateY | ManipulationModes.TranslateX | ManipulationModes.TranslateInertia,
		};
		this._viewportCanvas.Children.Add( this._pillLayer );
		this._viewportCanvas.Children.Add( this._overlayHost );
		this._viewportCanvas.Children.Add( this._rowPoolHost );

		this._verticalScrollBar = new ScrollBar {
			Orientation = Orientation.Vertical,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Stretch,
			IsTabStop = false,
			Visibility = Visibility.Collapsed,
		};
		this._horizontalScrollBar = new ScrollBar {
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Bottom,
			IsTabStop = false,
			Visibility = Visibility.Collapsed,
		};
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( "HackViewportScrollBarStyle", out object? styleObj )
			&& styleObj is Style sbStyle ) {
			this._verticalScrollBar.Style = sbStyle;
			this._horizontalScrollBar.Style = sbStyle;
		}

		this._rootGrid = new Grid { Background = s_transparentBrush };
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		this._rootGrid.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
		this._rootGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );

		Grid.SetColumn( this._viewportCanvas, 0 );
		Grid.SetRow( this._viewportCanvas, 0 );
		Grid.SetColumn( this._verticalScrollBar, 1 );
		Grid.SetRow( this._verticalScrollBar, 0 );
		Grid.SetColumn( this._horizontalScrollBar, 0 );
		Grid.SetRow( this._horizontalScrollBar, 1 );

		this._rootGrid.Children.Add( this._viewportCanvas );
		this._rootGrid.Children.Add( this._verticalScrollBar );
		this._rootGrid.Children.Add( this._horizontalScrollBar );

		this.Content = this._rootGrid;

		this._fallbackWheelHandler = new PointerEventHandler( this.OnFallbackPointerWheelChanged );

		// Attach ScrollBehaviorHost before Loaded hook so external IScrollBehavior receives wheel events first.
		ScrollBehaviorHost.SetProfile( this, ScrollProfile.FolderTree );

		this.Loaded += this.OnViewportLoaded;
		this.Unloaded += this.OnViewportUnloaded;
		this.ActualThemeChanged += this.OnViewportActualThemeChanged;
		this.GotFocus += this.OnViewportGotFocus;
		this.LostFocus += this.OnViewportLostFocus;
		this.ContextRequested += this.OnViewportContextRequested;

		this._viewportCanvas.SizeChanged += this.OnViewportCanvasSizeChanged;
		this._viewportCanvas.PointerMoved += this.OnViewportPointerMoved;
		this._viewportCanvas.PointerExited += this.OnViewportPointerExited;
		this._viewportCanvas.PointerPressed += this.OnViewportPointerPressed;
		this._viewportCanvas.PointerWheelChanged += this.OnCanvasPointerWheelPreLatch;
		this._viewportCanvas.PointerCaptureLost += this.OnViewportPointerLostOrCanceled;
		this._viewportCanvas.PointerCanceled += this.OnViewportPointerLostOrCanceled;
		this._viewportCanvas.ManipulationStarted += this.OnViewportManipulationStarted;
		this._viewportCanvas.ManipulationDelta += this.OnViewportManipulationDelta;
		this._viewportCanvas.ManipulationCompleted += this.OnViewportManipulationCompleted;

		this._verticalScrollBar.ValueChanged += this.OnVerticalScrollBarValueChanged;
		this._horizontalScrollBar.ValueChanged += this.OnHorizontalScrollBarValueChanged;

		this.SyncTypographyMetrics();
	}

	public event Action<FolderNodeId>? SelectionChanged;
	public event Action<FolderNodeId, bool>? NodeExpansionChanged;
	public event Action? AllExpandedChanged;
	public event Action? ScrollInterrupted;

	public FolderTreeProjection? TreeProjection => this._projection;
	public FolderBadgeStore? BadgeStore => this._badgeStore;
	public FolderNodeId SelectedNodeId => this._projection?.SelectedNode ?? FolderNodeId.None;
	public int FocusedVisibleIndex => this._focusedVisibleIndex;

	public int TotalNodeCount => this._projection?.TotalCount ?? 0;
	public int VisibleRowCount => this._projection?.VisibleCount ?? 0;
	public string? SelectedNodeName => this._projection is { SelectedNode.IsValid: true } p
		? p.Snapshot.GetName( p.SelectedNode.Index )
		: null;
	public string? SelectedNodePath => this._projection is { SelectedNode.IsValid: true } p
		? p.Snapshot.MaterializeFullPath( p.SelectedNode.Index )
		: null;

	public double VerticalOffsetPx => this._scrollRowOffset * this._rowHeight;
	public double HorizontalOffsetPx => this._horizontalOffsetPx;
	public double ScrollableHeightPx => this.ComputeMaxRowOffset() * this._rowHeight;
	public double ScrollableWidthPx => this._scrollableWidthPx;
	public double ViewportWidthPx => this._viewportWidth;
	public double ViewportHeightPx => this._viewportHeight;
	public double RowHeightPx => this._rowHeight;
	public bool IsTouchpadSessionActive => this._touchpadLatch.IsLatched( Environment.TickCount64 );

	public bool TryGetSelectedRow( out FolderRowSnapshot row )
	{
		if( this._projection is { SelectedVisibleRow: >= 0 } proj && proj.SelectedVisibleRow < proj.VisibleCount ) {
			row = proj.GetSlot( proj.SelectedVisibleRow );
			return true;
		}
		if( this._projection is { SelectedNode.IsValid: true } selProj ) {
			int idx = selProj.SelectedNode.Index;
			ref readonly TreeNodeRecord rec = ref selProj.Snapshot.GetRecord( idx );
			row = new FolderRowSnapshot(
				selProj.SelectedNode,
				selProj.SelectedVisibleRow,
				selProj.Snapshot.GetName( idx ),
				selProj.Snapshot.MaterializeFullPath( idx ),
				rec.DirectoryId,
				FolderTreeProjection.ResolveOrigin( in rec ),
				rec.Depth,
				rec.IsDeleted,
				rec.ExistsLocally,
				rec.ChildCount > 0,
				selProj.IsNodeExpanded( selProj.SelectedNode ),
				selProj.IsLastSibling( selProj.SelectedNode ),
				IsSelected: true,
				IsDirectMatch: false );
			return true;
		}
		row = default;
		return false;
	}

	public IReadOnlyList<FolderRowSnapshot> GetSelectedChildren()
	{
		if( this._projection is not { SelectedNode.IsValid: true } proj ) {
			return [];
		}
		FolderTreeSnapshot snapshot = proj.Snapshot;
		ref readonly TreeNodeRecord parentRec = ref snapshot.GetRecord( proj.SelectedNode.Index );
		if( parentRec.FirstChild < 0 ) {
			return [];
		}

		List<FolderRowSnapshot> children = new( Math.Max( 0, parentRec.ChildCount ) );
		int childIdx = parentRec.FirstChild;
		while( childIdx >= 0 ) {
			ref readonly TreeNodeRecord childRec = ref snapshot.GetRecord( childIdx );
			if( !childRec.IsTombstoned ) {
				FolderNodeId childId = new( childIdx );
				children.Add( new FolderRowSnapshot(
					childId,
					proj.FindVisibleRow( childId ),
					snapshot.GetName( childIdx ),
					snapshot.MaterializeFullPath( childIdx ),
					childRec.DirectoryId,
					FolderTreeProjection.ResolveOrigin( in childRec ),
					childRec.Depth,
					childRec.IsDeleted,
					childRec.ExistsLocally,
					childRec.ChildCount > 0,
					proj.IsNodeExpanded( childId ),
					proj.IsLastSibling( childId ),
					IsSelected: false,
					IsDirectMatch: false ) );
			}
			childIdx = childRec.NextSibling;
		}
		return children;
	}

	public void BindProjection( FolderTreeProjection? projection, FolderBadgeStore? badgeStore = null )
	{
		this._projection = projection;
		this._badgeStore = badgeStore;
		this._hoveredVisibleRow = -1;
		this._contextTargetVisibleRow = -1;

		if( projection is not null ) {
			if( projection.SelectedVisibleRow >= 0 ) {
				this._focusedVisibleIndex = projection.SelectedVisibleRow;
			} else if( projection.VisibleCount > 0 ) {
				this._focusedVisibleIndex = Math.Clamp( Math.Max( 0, this._focusedVisibleIndex ), 0, projection.VisibleCount - 1 );
			} else {
				this._focusedVisibleIndex = -1;
			}
		} else {
			this._focusedVisibleIndex = -1;
			this._scrollRowOffset = 0.0;
			this._horizontalOffsetPx = 0.0;
		}

		this.UpdateBadgeTimerState();
		this.RenderViewport();
	}

	public void RefreshViewport()
	{
		this.RenderViewport();
	}

	public void SetViewportAdorners( IEnumerable<IFolderTreeViewportAdorner>? adorners )
	{
		this._viewportAdorners.Clear();
		this._overlayHost.Children.Clear();

		if( adorners is not null ) {
			List<IFolderTreeViewportAdorner> sorted = [ .. adorners ];
			sorted.Sort( static ( a, b ) => {
				int cmp = a.Priority.CompareTo( b.Priority );
				return cmp != 0 ? cmp : string.Compare( a.AdornerId, b.AdornerId, StringComparison.Ordinal );
			} );

			for( int i = 0; i < sorted.Count; i++ ) {
				IFolderTreeViewportAdorner adorner = sorted[ i ];
				UIElement layer = adorner.CreateOverlayLayer();
				this._viewportAdorners.Add( (adorner, layer) );
				this._overlayHost.Children.Add( layer );
			}
		}

		this._overlayHost.Visibility = ( this._viewportAdorners.Count > 0 ).ToVisibility();
		this.RenderViewport();
	}

	public void NotifyThemeChanged()
	{
		this._brushesDirty = true;
		for( int i = 0; i < this._viewportAdorners.Count; i++ ) {
			(IFolderTreeViewportAdorner adorner, UIElement layer) = this._viewportAdorners[ i ];
			adorner.OnThemeChanged( layer );
		}
		this.RenderViewport();
	}

	public void NotifyBadgesUpdated()
	{
		this.UpdateBadgeTimerState();
		this.RenderViewport();
	}

	public IDisposable AttachScrollBehavior( IScrollBehavior? scrollBehavior )
	{
		this._customScrollSubscription?.Dispose();
		this._customScrollSubscription = null;
		if( scrollBehavior is null ) {
			return DisposeAction.NoOp;
		}
		this._customScrollSubscription = scrollBehavior.Attach( this, ScrollProfile.FolderTree );
		this.EnsureFallbackWheelHandlerOrder();
		return DisposeAction.Create( () => {
			this._customScrollSubscription?.Dispose();
			this._customScrollSubscription = null;
		} );
	}

	public void SelectNode( FolderNodeId nodeId, bool scrollIntoView = false )
	{
		if( this._projection is null ) {
			return;
		}
		FolderNodeId previous = this._projection.SelectedNode;
		this._projection.SetSelectedNode( nodeId );
		if( this._projection.SelectedVisibleRow >= 0 ) {
			this._focusedVisibleIndex = this._projection.SelectedVisibleRow;
			if( scrollIntoView ) {
				this.ScrollVisibleRowIntoViewCore( this._focusedVisibleIndex, center: false );
			}
		}
		this.RenderViewport();
		if( previous != this._projection.SelectedNode ) {
			this.RaiseAutomationSelectionAndFocus( selectionChanged: true, focusChanged: this._hasKeyboardFocus );
			this.SelectionChanged?.Invoke( this._projection.SelectedNode );
		}
	}

	public bool SelectByPath( string? path, bool scrollIntoView = false )
	{
		if( this._projection is null ) {
			return false;
		}
		FolderNodeId previous = this._projection.SelectedNode;
		bool matched = this._projection.SelectByPath( path );
		if( matched && this._projection.SelectedVisibleRow >= 0 ) {
			this._focusedVisibleIndex = this._projection.SelectedVisibleRow;
			if( scrollIntoView ) {
				this.ScrollVisibleRowIntoViewCore( this._focusedVisibleIndex, center: false );
			}
		}
		this.RenderViewport();
		if( previous != this._projection.SelectedNode ) {
			this.RaiseAutomationSelectionAndFocus( selectionChanged: true, focusChanged: this._hasKeyboardFocus );
			this.SelectionChanged?.Invoke( this._projection.SelectedNode );
		}
		return matched;
	}

	public void SetNodeExpanded( FolderNodeId nodeId, bool expanded )
	{
		if( this._projection is null || !nodeId.IsValid || nodeId.Index >= this._projection.Snapshot.Count ) {
			return;
		}
		if( this._projection.IsNodeExpanded( nodeId ) == expanded ) {
			return;
		}
		this._projection.SetExpanded( nodeId, expanded );
		if( this._projection.SelectedVisibleRow >= 0 ) {
			this._focusedVisibleIndex = this._projection.SelectedVisibleRow;
		}
		this.RenderViewport();
		this.NodeExpansionChanged?.Invoke( nodeId, expanded );
	}

	public void ExpandSubtree( FolderNodeId nodeId )
	{
		if( this._projection is null || !nodeId.IsValid || nodeId.Index >= this._projection.Snapshot.Count ) {
			return;
		}
		FolderTreeSnapshot snapshot = this._projection.Snapshot;
		Queue<int> queue = new();
		queue.Enqueue( nodeId.Index );
		int visited = 0;
		while( queue.Count > 0 && visited < MaxSyncExpandNodes ) {
			int current = queue.Dequeue();
			ref readonly TreeNodeRecord rec = ref snapshot.GetRecord( current );
			if( rec.IsTombstoned || rec.FirstChild < 0 ) {
				continue;
			}
			visited++;
			this._projection.ExpansionIntent.SetExpanded( snapshot.MaterializeFullPath( current ), true );
			int child = rec.FirstChild;
			while( child >= 0 ) {
				ref readonly TreeNodeRecord childRec = ref snapshot.GetRecord( child );
				if( !childRec.IsTombstoned && childRec.FirstChild >= 0 ) {
					queue.Enqueue( child );
				}
				child = childRec.NextSibling;
			}
		}
		this._projection.Rebuild();
		this.RenderViewport();
		this.NodeExpansionChanged?.Invoke( nodeId, true );
	}

	public void CollapseSubtree( FolderNodeId nodeId )
	{
		if( this._projection is null || !nodeId.IsValid || nodeId.Index >= this._projection.Snapshot.Count ) {
			return;
		}
		FolderTreeSnapshot snapshot = this._projection.Snapshot;
		Stack<int> stack = new();
		stack.Push( nodeId.Index );
		while( stack.Count > 0 ) {
			int current = stack.Pop();
			ref readonly TreeNodeRecord rec = ref snapshot.GetRecord( current );
			if( rec.IsTombstoned || rec.FirstChild < 0 ) {
				continue;
			}
			this._projection.ExpansionIntent.SetExpanded( snapshot.MaterializeFullPath( current ), false );
			int child = rec.FirstChild;
			while( child >= 0 ) {
				ref readonly TreeNodeRecord childRec = ref snapshot.GetRecord( child );
				if( !childRec.IsTombstoned && childRec.FirstChild >= 0 ) {
					stack.Push( child );
				}
				child = childRec.NextSibling;
			}
		}
		this._projection.Rebuild();
		this.RenderViewport();
		this.NodeExpansionChanged?.Invoke( nodeId, false );
	}

	public void ExpandAll()
	{
		if( this._projection is null ) {
			return;
		}
		this._projection.ExpandAll();
		this.RenderViewport();
		this.AllExpandedChanged?.Invoke();
	}

	public void CollapseAll()
	{
		if( this._projection is null ) {
			return;
		}
		this._projection.CollapseAll( baseExpandDepth: 1 );
		this.RenderViewport();
		this.AllExpandedChanged?.Invoke();
	}

	public void ScrollToNode( FolderNodeId nodeId, bool center = true )
	{
		if( this._projection is null || !nodeId.IsValid ) {
			return;
		}
		int visibleRow = this._projection.FindVisibleRow( nodeId );
		if( visibleRow < 0 ) {
			return;
		}
		this.ScrollVisibleRowIntoViewCore( visibleRow, center );
		this.RenderViewport();
	}

	public void PulseNode( FolderNodeId nodeId )
	{
		if( this._projection is null || !nodeId.IsValid ) {
			return;
		}
		int visibleRow = this._projection.FindVisibleRow( nodeId );
		if( visibleRow < 0 ) {
			return;
		}

		this._pulsedVisibleRow = visibleRow;
		this.EnsurePulseTimer();
		this._pulseTimer?.Stop();
		this._pulseTimer?.Start();
		this.RenderViewport();
	}

	public (string? AnchorPath, double AnchorPixelOffset) CaptureScrollAnchor()
	{
		if( this._projection is null || this._projection.VisibleCount == 0 ) {
			return (null, 0.0);
		}
		int firstRow = Math.Clamp( ( int )Math.Floor( this._scrollRowOffset ), 0, this._projection.VisibleCount - 1 );
		double subRowPx = ( this._scrollRowOffset - firstRow ) * this._rowHeight;
		string path = this._projection.Snapshot.MaterializeFullPath( this._projection.GetSnapshotIndex( firstRow ) );
		return (path, subRowPx);
	}

	public void RestoreScrollAnchor( string? anchorPath, double anchorPixelOffset )
	{
		if( this._projection is null || this._projection.VisibleCount == 0 ) {
			this._scrollRowOffset = 0.0;
			this.RenderViewport();
			return;
		}

		double maxOffset = this.ComputeMaxRowOffset();
		if( !string.IsNullOrEmpty( anchorPath )
			&& this._projection.Snapshot.TryFindByPath( anchorPath, out FolderNodeId anchorId ) ) {
			int visRow = this._projection.FindVisibleRow( anchorId );
			if( visRow >= 0 ) {
				double subRows = this._rowHeight > 0.0 ? anchorPixelOffset / this._rowHeight : 0.0;
				this._scrollRowOffset = Math.Clamp( visRow + subRows, 0.0, maxOffset );
				this.RenderViewport();
				return;
			}
		}

		this._scrollRowOffset = Math.Clamp( this._scrollRowOffset, 0.0, maxOffset );
		this.RenderViewport();
	}

	public void ScrollToPx( double horizontalOffsetPx, double verticalOffsetPx )
	{
		if( !double.IsFinite( horizontalOffsetPx ) || !double.IsFinite( verticalOffsetPx ) ) {
			return;
		}
		double maxRow = this.ComputeMaxRowOffset();
		double targetRow = this._rowHeight > 0.0 ? verticalOffsetPx / this._rowHeight : 0.0;
		this._scrollRowOffset = Math.Clamp( targetRow, 0.0, maxRow );
		this._horizontalOffsetPx = Math.Clamp( horizontalOffsetPx, 0.0, this._scrollableWidthPx );
		this.RenderViewport();
	}

	public bool TrySelectByNameOrPath( string nameOrPath, out string? resolved )
	{
		if( !this.TryResolveNodeByNameOrPath( nameOrPath, out FolderNodeId nodeId, out resolved ) ) {
			return false;
		}
		this.EnsureAncestorsExpanded( nodeId );
		this.SelectNode( nodeId, scrollIntoView: true );
		return true;
	}

	public bool TrySetExpandedByNameOrPath( string nameOrPath, bool expanded, out string? resolved )
	{
		if( !this.TryResolveNodeByNameOrPath( nameOrPath, out FolderNodeId nodeId, out resolved ) ) {
			return false;
		}
		this.SetNodeExpanded( nodeId, expanded );
		return true;
	}

	internal IReadOnlyList<FolderTreeRow> GetActivePoolRows() => this._activePoolRows;

	internal bool TryGetActiveSelectedRow( out FolderTreeRow? row )
	{
		for( int i = 0; i < this._activePoolRows.Count; i++ ) {
			if( this._activePoolRows[ i ].IsSelected ) {
				row = this._activePoolRows[ i ];
				return true;
			}
		}
		row = null;
		return false;
	}

	protected override AutomationPeer OnCreateAutomationPeer()
	{
		return new FolderTreeViewportAutomationPeer( this );
	}

	private void OnCanvasPointerWheelPreLatch( object sender, PointerRoutedEventArgs e )
	{
		if( KeyboardHelper.IsDown( VirtualKey.Control ) ) {
			return;
		}
		PointerPoint pt = e.GetCurrentPoint( this );
		if( pt.Properties.IsHorizontalMouseWheel || KeyboardHelper.IsDown( VirtualKey.Shift ) || this.IsPointerOverHorizontalScrollBar( e ) ) {
			return;
		}
		if( this._lastProcessedWheelTimestamp != pt.Timestamp ) {
			this._lastProcessedWheelTimestamp = pt.Timestamp;
			_ = this._touchpadLatch.RecordWheelEvent( pt.Properties.MouseWheelDelta, Environment.TickCount64 );
		}
	}

	protected override void OnKeyDown( KeyRoutedEventArgs e )
	{
		base.OnKeyDown( e );
		if( e.Handled || this._projection is null || this._projection.VisibleCount == 0 ) {
			return;
		}

		int total = this._projection.VisibleCount;
		int current = this._focusedVisibleIndex >= 0 && this._focusedVisibleIndex < total
			? this._focusedVisibleIndex
			: Math.Clamp( Math.Max( 0, this._projection.SelectedVisibleRow ), 0, total - 1 );

		bool altDown = KeyboardHelper.IsDown( VirtualKey.Menu );
		bool shiftDown = KeyboardHelper.IsDown( VirtualKey.Shift );

		switch( e.Key ) {
			case VirtualKey.Down:
			this.MoveFocusAndSelect( Math.Min( total - 1, current + 1 ) );
			e.Handled = true;
			break;
			case VirtualKey.Up:
			if( altDown ) {
				this.NavigateFocusToParent( current );
			} else {
				this.MoveFocusAndSelect( Math.Max( 0, current - 1 ) );
			}
			e.Handled = true;
			break;
			case VirtualKey.Home:
			this.MoveFocusAndSelect( 0 );
			e.Handled = true;
			break;
			case VirtualKey.End:
			this.MoveFocusAndSelect( total - 1 );
			e.Handled = true;
			break;
			case VirtualKey.PageUp: {
				int pageRows = Math.Max( 1, ( int )Math.Floor( this._viewportHeight / this._rowHeight ) );
				this.MoveFocusAndSelect( Math.Max( 0, current - pageRows ) );
				e.Handled = true;
				break;
			}
			case VirtualKey.PageDown: {
				int pageRows = Math.Max( 1, ( int )Math.Floor( this._viewportHeight / this._rowHeight ) );
				this.MoveFocusAndSelect( Math.Min( total - 1, current + pageRows ) );
				e.Handled = true;
				break;
			}
			case VirtualKey.Right:
			this.HandleRightArrow( current );
			e.Handled = true;
			break;
			case VirtualKey.Left:
			this.HandleLeftArrow( current );
			e.Handled = true;
			break;
			case VirtualKey.Enter:
			case VirtualKey.Space:
			this.MoveFocusAndSelect( current );
			e.Handled = true;
			break;
			case VirtualKey.Escape:
			if( this._typeAheadBuffer.Length > 0 ) {
				this._typeAheadBuffer.Clear();
				e.Handled = true;
			}
			break;
			case VirtualKey.Application:
			this.OpenContextFlyoutForFocusedRow( current );
			e.Handled = true;
			break;
			case VirtualKey.F10 when shiftDown:
			this.OpenContextFlyoutForFocusedRow( current );
			e.Handled = true;
			break;
		}
	}

	protected override void OnCharacterReceived( CharacterReceivedRoutedEventArgs args )
	{
		base.OnCharacterReceived( args );
		if( args.Handled || this._projection is null || this._projection.VisibleCount == 0 ) {
			return;
		}
		if( KeyboardHelper.IsDown( VirtualKey.Control ) || KeyboardHelper.IsDown( VirtualKey.Menu ) ) {
			return;
		}
		char ch = args.Character;
		if( char.IsControl( ch ) ) {
			return;
		}

		long now = Environment.TickCount64;
		if( ( now - this._typeAheadLastTickMs ) > TypeAheadResetMs ) {
			this._typeAheadBuffer.Clear();
		}
		this._typeAheadLastTickMs = now;
		this._typeAheadBuffer.Append( ch );

		string prefix = this._typeAheadBuffer.ToString();
		if( this.TryFindTypeAheadMatch( prefix, out int matchRow ) ) {
			this.MoveFocusAndSelect( matchRow );
			args.Handled = true;
		}
	}

	private static Border CreatePillBorder( double borderThickness, Brush? borderBrush, TranslateTransform transform )
	{
		return new Border {
			CornerRadius = new CornerRadius( 16 ),
			BorderThickness = new Thickness( borderThickness ),
			BorderBrush = borderBrush,
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed,
			RenderTransform = transform,
		};
	}

	private void OnViewportLoaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			_ = this._loadedScope.Add( cache.Subscribe( this.NotifyThemeChanged ) );
		}

		ITypographyController typography = RowSizing.Typography;
		this._subscribedTypography = typography;
		typography.TypographyChanged += this.OnTypographyChanged;
		this._loadedScope.Add( () => {
			if( this._subscribedTypography is not null ) {
				this._subscribedTypography.TypographyChanged -= this.OnTypographyChanged;
				this._subscribedTypography = null;
			}
		} );

		this.EnsureFallbackWheelHandlerOrder();

		this.SyncTypographyMetrics();
		this._brushesDirty = true;
		this.UpdateBadgeTimerState();
		this.RenderViewport();
	}

	private void EnsureFallbackWheelHandlerOrder()
	{
		if( this._fallbackWheelHooked ) {
			this._fallbackWheelHooked = false;
			this.RemoveHandler( PointerWheelChangedEvent, this._fallbackWheelHandler );
		}
		this._fallbackWheelHooked = true;
		this.AddHandler( PointerWheelChangedEvent, this._fallbackWheelHandler, handledEventsToo: false );
	}

	private void OnViewportUnloaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
		this._customScrollSubscription?.Dispose();
		this._customScrollSubscription = null;
		if( this._fallbackWheelHooked ) {
			this._fallbackWheelHooked = false;
			this.RemoveHandler( PointerWheelChangedEvent, this._fallbackWheelHandler );
		}
		this._badgeTimer?.Stop();
		this._pulseTimer?.Stop();
		this._touchpadLatch.Reset();
		this._isManipulating = false;
		this._hoveredVisibleRow = -1;
		this._contextTargetVisibleRow = -1;
		this._pulsedVisibleRow = -1;
		this._isContextFlyoutOpen = false;
	}

	private void OnViewportActualThemeChanged( FrameworkElement sender, object args )
	{
		this.NotifyThemeChanged();
	}

	private void OnTypographyChanged()
	{
		double oldHeight = this._rowHeight;
		this.SyncTypographyMetrics();
		double maxRow = this.ComputeMaxRowOffset();
		if( Math.Abs( oldHeight - this._rowHeight ) > 0.01 && oldHeight > 0.0 ) {
			double oldPx = this._scrollRowOffset * oldHeight;
			double remappedPx = FolderTreeScrollRules.RemapScrollOffsetForRowHeightChange(
				oldPx, oldHeight, this._rowHeight, this._viewportHeight, this._projection?.VisibleCount ?? 0 );
			this._scrollRowOffset = Math.Clamp( remappedPx / this._rowHeight, 0.0, maxRow );
		} else {
			this._scrollRowOffset = Math.Clamp( this._scrollRowOffset, 0.0, maxRow );
		}
		this.RenderViewport();
		this.NotifyAdornersThemeOrLayout();
	}

	private void NotifyAdornersThemeOrLayout()
	{
		for( int i = 0; i < this._viewportAdorners.Count; i++ ) {
			(IFolderTreeViewportAdorner adorner, UIElement layer) = this._viewportAdorners[ i ];
			adorner.OnThemeChanged( layer );
		}
	}

	private void SyncTypographyMetrics()
	{
		ITypographyController typography = RowSizing.Typography;
		this._rowHeight = Math.Max( 18.0, typography.ComputeTreeRowHeight() );
		this._fontSize = Math.Max( DisplaySettings.MinListFont, typography.EffectiveListFontSize );
		this._iconSize = Math.Clamp( Math.Round( this._rowHeight - 10.0 ), 14.0, 28.0 );
		this._fontFamily = typography.CurrentFontFamily;
		this._characterSpacing = typography.CharacterSpacing;
	}

	private void OnViewportCanvasSizeChanged( object sender, SizeChangedEventArgs e )
	{
		this._viewportWidth = Math.Max( 0.0, e.NewSize.Width );
		this._viewportHeight = Math.Max( 0.0, e.NewSize.Height );
		this._viewportClip.Rect = new Rect( 0, 0, this._viewportWidth, this._viewportHeight );
		this._scrollRowOffset = Math.Clamp( this._scrollRowOffset, 0.0, this.ComputeMaxRowOffset() );
		this.RenderViewport();
	}

	private void OnFallbackPointerWheelChanged( object sender, PointerRoutedEventArgs e )
	{
		if( e.Handled || KeyboardHelper.IsDown( VirtualKey.Control ) ) {
			return;
		}

		PointerPoint pt = e.GetCurrentPoint( this );
		int delta = pt.Properties.MouseWheelDelta;
		if( delta == 0 ) {
			return;
		}

		bool isHorizontal = pt.Properties.IsHorizontalMouseWheel
			|| KeyboardHelper.IsDown( VirtualKey.Shift )
			|| this.IsPointerOverHorizontalScrollBar( e );

		this.ScrollInterrupted?.Invoke();

		if( isHorizontal ) {
			double hDeltaPx = pt.Properties.IsHorizontalMouseWheel
				? ( delta / ( double )FolderTreeScrollRules.StandardWheelDetent ) * HorizontalWheelStepPx
				: ( -delta / ( double )FolderTreeScrollRules.StandardWheelDetent ) * HorizontalWheelStepPx;
			this._horizontalOffsetPx = Math.Clamp( this._horizontalOffsetPx + hDeltaPx, 0.0, this._scrollableWidthPx );
			this.RenderViewport();
			e.Handled = true;
			return;
		}

		bool isTouchpad = this._lastProcessedWheelTimestamp == pt.Timestamp
			? this.IsTouchpadSessionActive
			: this._touchpadLatch.RecordWheelEvent( delta, Environment.TickCount64 );
		this._lastProcessedWheelTimestamp = pt.Timestamp;

		double rowDelta = isTouchpad || Math.Abs( delta ) != FolderTreeScrollRules.StandardWheelDetent
			? ( -delta / this._rowHeight )
			: ( -( delta / ( double )FolderTreeScrollRules.StandardWheelDetent ) * FallbackWheelDetentRows );

		this._scrollRowOffset = Math.Clamp( this._scrollRowOffset + rowDelta, 0.0, this.ComputeMaxRowOffset() );
		this.RenderViewport();
		e.Handled = true;
	}

	private bool IsPointerOverHorizontalScrollBar( PointerRoutedEventArgs e )
	{
		if( this._horizontalScrollBar.Visibility != Visibility.Visible ) {
			return false;
		}
		Point pt = e.GetCurrentPoint( this._horizontalScrollBar ).Position;
		return pt.X >= 0 && pt.Y >= 0
			&& pt.X <= this._horizontalScrollBar.ActualWidth
			&& pt.Y <= this._horizontalScrollBar.ActualHeight;
	}

	private void OnViewportManipulationStarted( object sender, ManipulationStartedRoutedEventArgs e )
	{
		this._isManipulating = true;
		this._manipulationStartRowOffset = this._scrollRowOffset;
		this._manipulationStartHorizontalPx = this._horizontalOffsetPx;
		this.ScrollInterrupted?.Invoke();
	}

	private void OnViewportManipulationDelta( object sender, ManipulationDeltaRoutedEventArgs e )
	{
		if( !this._isManipulating || this._rowHeight <= 0.0 ) {
			return;
		}
		double deltaRows = -e.Cumulative.Translation.Y / this._rowHeight;
		double deltaHoriz = -e.Cumulative.Translation.X;
		this._scrollRowOffset = Math.Clamp( this._manipulationStartRowOffset + deltaRows, 0.0, this.ComputeMaxRowOffset() );
		this._horizontalOffsetPx = Math.Clamp( this._manipulationStartHorizontalPx + deltaHoriz, 0.0, this._scrollableWidthPx );
		this.RenderViewport();
		e.Handled = true;
	}

	private void OnViewportManipulationCompleted( object sender, ManipulationCompletedRoutedEventArgs e )
	{
		this._isManipulating = false;
	}

	private void OnViewportPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( this._projection is null || this._projection.VisibleCount == 0 ) {
			return;
		}
		Point pt = e.GetCurrentPoint( this._viewportCanvas ).Position;
		int hitRow = this.HitTestVisibleRow( pt.Y );
		if( hitRow != this._hoveredVisibleRow ) {
			this._hoveredVisibleRow = hitRow;
			this.RenderViewport();
		}
	}

	private void OnViewportPointerExited( object sender, PointerRoutedEventArgs e )
	{
		if( this._hoveredVisibleRow != -1 ) {
			this._hoveredVisibleRow = -1;
			this.RenderViewport();
		}
	}

	private void OnViewportPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		PointerPoint pt = e.GetCurrentPoint( this._viewportCanvas );
		if( !pt.Properties.IsLeftButtonPressed ) {
			return;
		}

		if( this.IsSourceInsideRowChevron( e.OriginalSource as DependencyObject ) ) {
			return;
		}

		_ = this.Focus( FocusState.Pointer );
		int hitRow = this.HitTestVisibleRow( pt.Position.Y );
		if( hitRow >= 0 ) {
			this._focusedVisibleIndex = hitRow;
			this.SelectVisibleRowCore( hitRow );
		}
	}

	private void OnViewportPointerLostOrCanceled( object sender, PointerRoutedEventArgs e )
	{
		this._isManipulating = false;
		if( this._hoveredVisibleRow != -1 ) {
			this._hoveredVisibleRow = -1;
			this.RenderViewport();
		}
	}

	private void OnViewportGotFocus( object sender, RoutedEventArgs e )
	{
		this._hasKeyboardFocus = true;
		if( this._projection is { VisibleCount: > 0 } proj && ( this._focusedVisibleIndex < 0 || this._focusedVisibleIndex >= proj.VisibleCount ) ) {
			this._focusedVisibleIndex = Math.Max( 0, proj.SelectedVisibleRow );
		}
		this.RenderViewport();
		this.RaiseAutomationSelectionAndFocus( selectionChanged: false, focusChanged: true );
	}

	private void OnViewportLostFocus( object sender, RoutedEventArgs e )
	{
		this._hasKeyboardFocus = false;
		this.RenderViewport();
	}

	private void OnViewportContextRequested( UIElement sender, ContextRequestedEventArgs args )
	{
		if( this._projection is null || this._projection.VisibleCount == 0 ) {
			return;
		}

		if( args.TryGetPosition( this._viewportCanvas, out Point pt ) ) {
			int hitRow = this.HitTestVisibleRow( pt.Y );
			if( hitRow < 0 ) {
				args.Handled = true;
				return;
			}
			this._focusedVisibleIndex = hitRow;
			this._contextTargetVisibleRow = hitRow;
			this.SelectVisibleRowCore( hitRow );
			this.HookContextFlyoutClosed();
			this._isContextFlyoutOpen = this.ContextFlyout is not null;
			this.RenderViewport();
			return;
		}

		int focused = this._focusedVisibleIndex >= 0 ? this._focusedVisibleIndex : this._projection.SelectedVisibleRow;
		if( focused >= 0 && focused < this._projection.VisibleCount ) {
			this.OpenContextFlyoutForFocusedRow( focused );
			args.Handled = true;
		}
	}

	private void OpenContextFlyoutForFocusedRow( int visibleRow )
	{
		if( this._projection is null || visibleRow < 0 || visibleRow >= this._projection.VisibleCount ) {
			return;
		}
		this.ScrollVisibleRowIntoViewCore( visibleRow, center: false );
		this._contextTargetVisibleRow = visibleRow;
		this._isContextFlyoutOpen = this.ContextFlyout is not null;
		this.RenderViewport();

		if( this.ContextFlyout is { } flyout ) {
			this.HookContextFlyoutClosed();
			double y = ( ( visibleRow - this._scrollRowOffset ) * this._rowHeight ) + ( this._rowHeight * 0.5 );
			double x = Math.Min( Math.Max( 24.0, this._viewportWidth * 0.35 ), Math.Max( 24.0, this._viewportWidth - 24.0 ) );
			flyout.ShowAt( this._viewportCanvas, new FlyoutShowOptions {
				Position = new Point( x, Math.Clamp( y, 4.0, Math.Max( 4.0, this._viewportHeight - 4.0 ) ) ),
			} );
		}
	}

	private void HookContextFlyoutClosed()
	{
		FlyoutBase? flyout = this.ContextFlyout;
		if( ReferenceEquals( this._hookedContextFlyout, flyout ) ) {
			return;
		}
		if( this._hookedContextFlyout is not null ) {
			this._hookedContextFlyout.Closed -= this.OnContextFlyoutClosed;
		}
		this._hookedContextFlyout = flyout;
		if( flyout is not null ) {
			flyout.Closed += this.OnContextFlyoutClosed;
		}
	}

	private void OnContextFlyoutClosed( object? sender, object e )
	{
		if( this._isContextFlyoutOpen || this._contextTargetVisibleRow != -1 ) {
			this._isContextFlyoutOpen = false;
			this._contextTargetVisibleRow = -1;
			this.RenderViewport();
		}
	}

	private void OnVerticalScrollBarValueChanged( object sender, RangeBaseValueChangedEventArgs e )
	{
		if( this._updatingScrollBars ) {
			return;
		}
		this.ScrollInterrupted?.Invoke();
		this._scrollRowOffset = Math.Clamp( e.NewValue, 0.0, this.ComputeMaxRowOffset() );
		this.RenderViewport();
	}

	private void OnHorizontalScrollBarValueChanged( object sender, RangeBaseValueChangedEventArgs e )
	{
		if( this._updatingScrollBars ) {
			return;
		}
		this.ScrollInterrupted?.Invoke();
		this._horizontalOffsetPx = Math.Clamp( e.NewValue, 0.0, this._scrollableWidthPx );
		this.RenderViewport();
	}

	private void MoveFocusAndSelect( int targetVisibleRow )
	{
		if( this._projection is null || this._projection.VisibleCount == 0 ) {
			return;
		}
		int clamped = Math.Clamp( targetVisibleRow, 0, this._projection.VisibleCount - 1 );
		this._focusedVisibleIndex = clamped;
		this.ScrollInterrupted?.Invoke();
		this.ScrollVisibleRowIntoViewCore( clamped, center: false );
		this.SelectVisibleRowCore( clamped );
	}

	private void NavigateFocusToParent( int visibleRow )
	{
		if( this._projection is null || visibleRow < 0 || visibleRow >= this._projection.VisibleCount ) {
			return;
		}
		FolderNodeId nodeId = new( this._projection.GetSnapshotIndex( visibleRow ) );
		FolderNodeId parentId = this._projection.GetParent( nodeId );
		if( parentId.IsValid ) {
			int parentRow = this._projection.FindVisibleRow( parentId );
			if( parentRow >= 0 ) {
				this.MoveFocusAndSelect( parentRow );
			}
		}
	}

	private void HandleRightArrow( int visibleRow )
	{
		if( this._projection is null || visibleRow < 0 || visibleRow >= this._projection.VisibleCount ) {
			return;
		}
		FolderRowSnapshot row = this._projection.GetSlot( visibleRow );
		if( row.HasChildren && !row.IsExpanded ) {
			this.SetNodeExpanded( row.NodeId, true );
			return;
		}
		if( row.HasChildren && row.IsExpanded && visibleRow + 1 < this._projection.VisibleCount ) {
			this.MoveFocusAndSelect( visibleRow + 1 );
		}
	}

	private void HandleLeftArrow( int visibleRow )
	{
		if( this._projection is null || visibleRow < 0 || visibleRow >= this._projection.VisibleCount ) {
			return;
		}
		FolderRowSnapshot row = this._projection.GetSlot( visibleRow );
		if( row.HasChildren && row.IsExpanded ) {
			this.SetNodeExpanded( row.NodeId, false );
			return;
		}
		this.NavigateFocusToParent( visibleRow );
	}

	private void SelectVisibleRowCore( int visibleRow )
	{
		if( this._projection is null || visibleRow < 0 || visibleRow >= this._projection.VisibleCount ) {
			return;
		}
		FolderNodeId previous = this._projection.SelectedNode;
		FolderNodeId next = new( this._projection.GetSnapshotIndex( visibleRow ) );
		if( previous != next ) {
			this._projection.SetSelectedNode( next );
		}
		this.RenderViewport();
		if( previous != next ) {
			this.RaiseAutomationSelectionAndFocus( selectionChanged: true, focusChanged: this._hasKeyboardFocus );
			this.SelectionChanged?.Invoke( next );
		} else if( this._hasKeyboardFocus ) {
			this.RaiseAutomationSelectionAndFocus( selectionChanged: false, focusChanged: true );
		}
	}

	private void ScrollVisibleRowIntoViewCore( int visibleRow, bool center )
	{
		if( this._projection is null || this._viewportHeight <= 0.0 || this._rowHeight <= 0.0 ) {
			return;
		}
		double visibleCapacity = this._viewportHeight / this._rowHeight;
		double maxOffset = this.ComputeMaxRowOffset();
		if( center ) {
			double centered = visibleRow - Math.Max( 0.0, ( visibleCapacity - 1.0 ) * 0.5 );
			this._scrollRowOffset = Math.Clamp( centered, 0.0, maxOffset );
			return;
		}

		if( visibleRow < this._scrollRowOffset ) {
			this._scrollRowOffset = Math.Clamp( visibleRow, 0.0, maxOffset );
		} else if( visibleRow + 1.0 > this._scrollRowOffset + visibleCapacity ) {
			this._scrollRowOffset = Math.Clamp( visibleRow + 1.0 - visibleCapacity, 0.0, maxOffset );
		}
	}

	private int HitTestVisibleRow( double y )
	{
		if( this._projection is null || this._projection.VisibleCount == 0 || this._rowHeight <= 0.0 || y < 0.0 || y >= this._viewportHeight ) {
			return -1;
		}
		int row = ( int )Math.Floor( this._scrollRowOffset + ( y / this._rowHeight ) );
		return row >= 0 && row < this._projection.VisibleCount ? row : -1;
	}

	private bool IsSourceInsideRowChevron( DependencyObject? source )
	{
		for( int i = 0; i < this._activePoolRows.Count; i++ ) {
			if( this._activePoolRows[ i ].IsChevronSource( source ) ) {
				return true;
			}
		}
		return false;
	}

	private bool TryFindTypeAheadMatch( string prefix, out int matchRow )
	{
		if( this._projection is null || string.IsNullOrEmpty( prefix ) ) {
			matchRow = -1;
			return false;
		}

		int total = this._projection.VisibleCount;
		if( total == 0 ) {
			matchRow = -1;
			return false;
		}

		int start = Math.Clamp( this._focusedVisibleIndex + 1, 0, total - 1 );
		int scanLimit = Math.Min( total, MaxTypeAheadScanRows );
		FolderTreeSnapshot snapshot = this._projection.Snapshot;
		for( int offset = 0; offset < scanLimit; offset++ ) {
			int row = ( start + offset ) % total;
			string name = snapshot.GetName( this._projection.GetSnapshotIndex( row ) );
			if( name.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) {
				matchRow = row;
				return true;
			}
		}

		matchRow = -1;
		return false;
	}

	private bool TryResolveNodeByNameOrPath( string nameOrPath, out FolderNodeId nodeId, out string? resolved )
	{
		if( this._projection is null || string.IsNullOrWhiteSpace( nameOrPath ) ) {
			nodeId = FolderNodeId.None;
			resolved = null;
			return false;
		}

		FolderTreeSnapshot snapshot = this._projection.Snapshot;
		if( snapshot.TryFindByPath( nameOrPath, out nodeId ) ) {
			resolved = snapshot.MaterializeFullPath( nodeId.Index );
			return true;
		}

		string trimmed = nameOrPath.Trim();
		if( !trimmed.Contains( '\\', StringComparison.Ordinal ) && !trimmed.Contains( '/', StringComparison.Ordinal ) ) {
			int visCount = this._projection.VisibleCount;
			for( int i = 0; i < visCount; i++ ) {
				int idx = this._projection.GetSnapshotIndex( i );
				if( string.Equals( snapshot.GetName( idx ), trimmed, StringComparison.OrdinalIgnoreCase ) ) {
					nodeId = new FolderNodeId( idx );
					resolved = snapshot.MaterializeFullPath( idx );
					return true;
				}
			}

			for( int i = 0; i < snapshot.Count; i++ ) {
				if( !snapshot.IsTombstoned( i ) && string.Equals( snapshot.GetName( i ), trimmed, StringComparison.OrdinalIgnoreCase ) ) {
					nodeId = new FolderNodeId( i );
					resolved = snapshot.MaterializeFullPath( i );
					return true;
				}
			}
		}

		nodeId = FolderNodeId.None;
		resolved = null;
		return false;
	}

	private void EnsureAncestorsExpanded( FolderNodeId nodeId )
	{
		if( this._projection is null || !nodeId.IsValid ) {
			return;
		}
		FolderTreeSnapshot snapshot = this._projection.Snapshot;
		int cursor = snapshot.GetRecord( nodeId.Index ).Parent;
		bool changed = false;
		int steps = 0;
		while( cursor >= 0 && steps <= snapshot.Count ) {
			FolderNodeId ancestorId = new( cursor );
			if( !this._projection.IsNodeExpanded( ancestorId ) ) {
				this._projection.ExpansionIntent.SetExpanded( snapshot.MaterializeFullPath( cursor ), true );
				changed = true;
			}
			cursor = snapshot.GetRecord( cursor ).Parent;
			steps++;
		}
		if( changed ) {
			this._projection.Rebuild();
		}
	}

	private double ComputeMaxRowOffset()
	{
		if( this._projection is null || this._rowHeight <= 0.0 ) {
			return 0.0;
		}
		int total = this._projection.VisibleCount;
		if( total == 0 || this._viewportHeight <= 0.0 ) {
			return 0.0;
		}
		return Math.Max( 0.0, total - ( this._viewportHeight / this._rowHeight ) );
	}

	private void RenderViewport()
	{
		this.EnsureBrushes();

		int totalRows = this._projection?.VisibleCount ?? 0;
		double maxRowOffset = this.ComputeMaxRowOffset();
		this._scrollRowOffset = Math.Clamp( this._scrollRowOffset, 0.0, maxRowOffset );

		double rasterScale = this.XamlRoot?.RasterizationScale is double s && s > 0.0 ? s : 1.0;
		int poolTarget = totalRows > 0 && this._viewportHeight > 0.0
			? FolderTreeScrollRules.ComputePoolSize( this._viewportHeight, this._rowHeight )
			: 0;
		this.EnsureRowPoolSize( poolTarget );

		int firstVisibleRow = totalRows == 0 || this._viewportHeight <= 0.0
			? 0
			: Math.Clamp( ( int )Math.Floor( this._scrollRowOffset ), 0, totalRows - 1 );
		double fracRows = this._scrollRowOffset - firstVisibleRow;
		double snappedFracY = FolderTreeScrollRules.SnapToPhysicalPixel( -( fracRows * this._rowHeight ), rasterScale );

		this._activePoolRows.Clear();
		this._maxVisibleRowWidthPx = 0.0;

		FolderTreeRowRenderStyle rowStyle = new(
			this._rowHeight,
			this._indentWidth,
			this._fontSize,
			this._iconSize,
			this._fontFamily,
			this._characterSpacing,
			this._normalFgBrush!,
			this._selectedFgBrush!,
			this._subtleFgBrush!,
			this._pillBgBrush!,
			this._directMatchFgBrush! );

		long nowTick = Environment.TickCount64;
		bool animationsEnabled = this.ResolveAnimationsEnabled();
		int visibleBoundSlots = 0;

		if( this._projection is { } projection && totalRows > 0 ) {
			FolderTreeSnapshot snapshot = projection.Snapshot;
			for( int slot = 0; slot < this._rowPool.Count; slot++ ) {
				int visRow = firstVisibleRow + slot;
				FolderTreeRow rowControl = this._rowPool[ slot ];
				if( visRow < totalRows ) {
					FolderRowSnapshot rowSnap = projection.GetSlot( visRow );
					ref readonly TreeNodeRecord rec = ref snapshot.GetRecord( rowSnap.NodeId.Index );
					int subfolderCount = rowSnap.HasChildren ? rec.ChildCount : 0;
					(int posInSet, int sizeOfSet) = ComputeAutomationSetInfo( snapshot, in rec, rowSnap.NodeId.Index );

					string? badgeText = null;
					Brush? badgeBrush = null;
					double badgeOpacity = 0.0;
					if( this._badgeStore is { Count: > 0 } store
						&& store.TryGetEntry( rowSnap.FullPath, out FolderBadgeEntry badgeEntry )
						&& ( nowTick - badgeEntry.FadeStartTickMs ) < FolderBadgeStore.TotalDurationMs ) {
						badgeOpacity = FolderBadgeStore.ComputeOpacity( in badgeEntry, nowTick, animationsEnabled );
						if( badgeOpacity > 0.001 ) {
							badgeText = badgeEntry.DisplayText;
							badgeBrush = this.ResolveBadgeBrush( badgeEntry.Kind );
						}
					}

					rowControl.Bind(
						in rowSnap,
						subfolderCount,
						in rowStyle,
						badgeText,
						badgeBrush,
						badgeOpacity,
						posInSet,
						sizeOfSet );

					if( rowControl.Visibility != Visibility.Visible ) {
						rowControl.Visibility = Visibility.Visible;
					}
					this._maxVisibleRowWidthPx = Math.Max( this._maxVisibleRowWidthPx, rowControl.CachedDesiredWidth );
					this._activePoolRows.Add( rowControl );
					visibleBoundSlots++;
				} else {
					rowControl.ClearBinding();
					if( rowControl.Visibility != Visibility.Collapsed ) {
						rowControl.Visibility = Visibility.Collapsed;
					}
				}
			}
		} else {
			for( int slot = 0; slot < this._rowPool.Count; slot++ ) {
				FolderTreeRow rowControl = this._rowPool[ slot ];
				rowControl.ClearBinding();
				if( rowControl.Visibility != Visibility.Collapsed ) {
					rowControl.Visibility = Visibility.Collapsed;
				}
			}
		}

		this._scrollableWidthPx = Math.Max( 0.0, this._maxVisibleRowWidthPx - this._viewportWidth );
		this._horizontalOffsetPx = Math.Clamp( this._horizontalOffsetPx, 0.0, this._scrollableWidthPx );
		double snappedHorizX = FolderTreeScrollRules.SnapToPhysicalPixel( -this._horizontalOffsetPx, rasterScale );

		for( int slot = 0; slot < this._rowPool.Count; slot++ ) {
			if( this._rowPool[ slot ].Visibility == Visibility.Visible ) {
				TranslateTransform transform = this._rowTransforms[ slot ];
				transform.X = snappedHorizX;
				transform.Y = snappedFracY + ( slot * this._rowHeight );
			}
		}

		this.UpdateLayer0Pills( firstVisibleRow, visibleBoundSlots, snappedFracY, totalRows );
		this.UpdateLayer1Overlays( firstVisibleRow, visibleBoundSlots, snappedFracY, rasterScale );
		this.UpdateScrollBars( maxRowOffset );
	}

	private void UpdateLayer0Pills( int firstVisibleRow, int visibleBoundSlots, double snappedFracY, int totalRows )
	{
		int selectedRow = this._projection?.SelectedVisibleRow ?? -1;
		int maxEnd = firstVisibleRow + visibleBoundSlots;

		UpdateSinglePill(
			this._selectedPill,
			this._selectedPillTransform,
			selectedRow >= firstVisibleRow && selectedRow < maxEnd && selectedRow < totalRows,
			selectedRow - firstVisibleRow,
			this._viewportWidth,
			this._rowHeight,
			snappedFracY );

		bool showHover = this._hoveredVisibleRow >= firstVisibleRow
			&& this._hoveredVisibleRow < maxEnd
			&& this._hoveredVisibleRow < totalRows
			&& this._hoveredVisibleRow != selectedRow;
		UpdateSinglePill(
			this._hoverPill,
			this._hoverPillTransform,
			showHover,
			this._hoveredVisibleRow - firstVisibleRow,
			this._viewportWidth,
			this._rowHeight,
			snappedFracY );

		bool showFocus = this._hasKeyboardFocus
			&& this._focusedVisibleIndex >= firstVisibleRow
			&& this._focusedVisibleIndex < maxEnd
			&& this._focusedVisibleIndex < totalRows;
		UpdateSinglePill(
			this._focusRing,
			this._focusRingTransform,
			showFocus,
			this._focusedVisibleIndex - firstVisibleRow,
			this._viewportWidth,
			this._rowHeight,
			snappedFracY );

		int contextOrPulseRow = this._isContextFlyoutOpen
			? this._contextTargetVisibleRow
			: this._pulsedVisibleRow;
		bool showContextOrPulse = contextOrPulseRow >= firstVisibleRow
			&& contextOrPulseRow < maxEnd
			&& contextOrPulseRow < totalRows;
		UpdateSinglePill(
			this._contextTargetOutline,
			this._contextOutlineTransform,
			showContextOrPulse,
			contextOrPulseRow - firstVisibleRow,
			this._viewportWidth,
			this._rowHeight,
			snappedFracY );
	}

	private static void UpdateSinglePill(
		Border pill,
		TranslateTransform transform,
		bool visible,
		int slotIndex,
		double viewportWidth,
		double rowHeight,
		double snappedFracY )
	{
		if( !visible || viewportWidth <= 0.0 ) {
			if( pill.Visibility != Visibility.Collapsed ) {
				pill.Visibility = Visibility.Collapsed;
			}
			return;
		}
		pill.Width = viewportWidth;
		pill.Height = rowHeight;
		transform.X = 0.0;
		transform.Y = snappedFracY + ( slotIndex * rowHeight );
		if( pill.Visibility != Visibility.Visible ) {
			pill.Visibility = Visibility.Visible;
		}
	}

	private void UpdateLayer1Overlays( int firstVisibleRow, int visibleSlotCount, double snappedFracY, double rasterScale )
	{
		if( this._viewportAdorners.Count == 0 || this._projection is null ) {
			return;
		}
		FolderTreeViewportFrame frame = new(
			this._viewportWidth,
			this._viewportHeight,
			this._rowHeight,
			this._indentWidth,
			FolderTreeRow.ChevronCenterOffsetPx,
			this._horizontalOffsetPx,
			snappedFracY,
			firstVisibleRow,
			visibleSlotCount,
			rasterScale,
			this._projection );
		for( int i = 0; i < this._viewportAdorners.Count; i++ ) {
			(IFolderTreeViewportAdorner adorner, UIElement layer) = this._viewportAdorners[ i ];
			adorner.RenderViewport( layer, in frame );
		}
	}

	private void UpdateScrollBars( double maxRowOffset )
	{
		this._updatingScrollBars = true;
		try {
			bool showV = maxRowOffset > 0.001 && this._viewportHeight > 0.0;
			this._verticalScrollBar.Visibility = showV.ToVisibility();
			if( showV ) {
				double visibleRows = this._rowHeight > 0.0 ? this._viewportHeight / this._rowHeight : 1.0;
				this._verticalScrollBar.Minimum = 0.0;
				this._verticalScrollBar.Maximum = maxRowOffset;
				this._verticalScrollBar.ViewportSize = Math.Max( 1.0, visibleRows );
				this._verticalScrollBar.SmallChange = 1.0;
				this._verticalScrollBar.LargeChange = Math.Max( 1.0, Math.Floor( visibleRows ) );
				this._verticalScrollBar.Value = this._scrollRowOffset;
			}

			bool showH = this._scrollableWidthPx > 0.5 && this._viewportWidth > 0.0;
			this._horizontalScrollBar.Visibility = showH.ToVisibility();
			if( showH ) {
				this._horizontalScrollBar.Minimum = 0.0;
				this._horizontalScrollBar.Maximum = this._scrollableWidthPx;
				this._horizontalScrollBar.ViewportSize = Math.Max( 1.0, this._viewportWidth );
				this._horizontalScrollBar.SmallChange = 24.0;
				this._horizontalScrollBar.LargeChange = Math.Max( 24.0, this._viewportWidth * 0.8 );
				this._horizontalScrollBar.Value = this._horizontalOffsetPx;
			}
		} finally {
			this._updatingScrollBars = false;
		}
	}

	private void EnsureRowPoolSize( int targetSize )
	{
		while( this._rowPool.Count < targetSize ) {
			FolderTreeRow row = new();
			row.ConfigureCallbacks(
				this.OnRowChevronClicked,
				this.OnRowAutomationSelect,
				this.OnRowAutomationSetExpanded,
				this.OnRowAutomationScrollIntoView );
			TranslateTransform transform = new();
			row.RenderTransform = transform;
			this._rowPool.Add( row );
			this._rowTransforms.Add( transform );
			this._rowPoolHost.Children.Add( row );
		}

		while( this._rowPool.Count > targetSize ) {
			int last = this._rowPool.Count - 1;
			FolderTreeRow removed = this._rowPool[ last ];
			removed.ConfigureCallbacks( null, null, null, null );
			this._rowPool.RemoveAt( last );
			this._rowTransforms.RemoveAt( last );
			_ = this._rowPoolHost.Children.Remove( removed );
		}
	}

	private void OnRowChevronClicked( FolderTreeRow row )
	{
		if( row.NodeId.IsValid ) {
			this.SetNodeExpanded( row.NodeId, !row.IsExpanded );
		}
	}

	private void OnRowAutomationSelect( FolderTreeRow row )
	{
		if( row.VisibleRow >= 0 ) {
			this._focusedVisibleIndex = row.VisibleRow;
			this.SelectVisibleRowCore( row.VisibleRow );
		} else if( row.NodeId.IsValid ) {
			this.SelectNode( row.NodeId );
		}
	}

	private void OnRowAutomationSetExpanded( FolderTreeRow row, bool expanded )
	{
		if( row.NodeId.IsValid ) {
			this.SetNodeExpanded( row.NodeId, expanded );
		}
	}

	private void OnRowAutomationScrollIntoView( FolderTreeRow row )
	{
		if( row.VisibleRow >= 0 ) {
			this.ScrollVisibleRowIntoViewCore( row.VisibleRow, center: false );
			this.RenderViewport();
		}
	}

	private void RaiseAutomationSelectionAndFocus( bool selectionChanged, bool focusChanged )
	{
		if( !selectionChanged && !focusChanged ) {
			return;
		}
		if( FrameworkElementAutomationPeer.FromElement( this ) is not FolderTreeViewportAutomationPeer peer ) {
			return;
		}
		FolderTreeRow? target = null;
		if( selectionChanged ) {
			_ = this.TryGetActiveSelectedRow( out target );
		} else {
			for( int i = 0; i < this._activePoolRows.Count; i++ ) {
				if( this._activePoolRows[ i ].VisibleRow == this._focusedVisibleIndex ) {
					target = this._activePoolRows[ i ];
					break;
				}
			}
		}
		peer.RaiseSelectionOrFocusEvents( target, selectionChanged, focusChanged );
	}

	private static (int PositionInSet, int SizeOfSet) ComputeAutomationSetInfo(
		FolderTreeSnapshot snapshot,
		in TreeNodeRecord rec,
		int nodeIdx )
	{
		if( rec.Parent < 0 ) {
			return (1, 1);
		}
		ref readonly TreeNodeRecord parentRec = ref snapshot.GetRecord( rec.Parent );
		int size = Math.Max( 1, parentRec.ChildCount );
		if( size > 128 ) {
			return (1, size);
		}
		int pos = 1;
		int sibling = parentRec.FirstChild;
		while( sibling >= 0 ) {
			if( sibling == nodeIdx ) {
				return (pos, size);
			}
			if( !snapshot.IsTombstoned( sibling ) ) {
				pos++;
			}
			sibling = snapshot.GetRecord( sibling ).NextSibling;
		}
		return (1, size);
	}

	private void UpdateBadgeTimerState()
	{
		bool needsTimer = this.IsLoaded && this._badgeStore is { Count: > 0 };
		if( !needsTimer ) {
			this._badgeTimer?.Stop();
			return;
		}

		if( this._badgeTimer is null && this.DispatcherQueue is { } queue ) {
			this._badgeTimer = queue.CreateTimer();
			this._badgeTimer.Interval = TimeSpan.FromMilliseconds( BadgeTimerIntervalMs );
			this._badgeTimer.Tick += this.OnBadgeTimerTick;
		}
		if( this._badgeTimer is { IsRunning: false } ) {
			this._badgeTimer.Start();
		}
	}

	private void OnBadgeTimerTick( DispatcherQueueTimer sender, object args )
	{
		if( this._badgeStore is null ) {
			sender.Stop();
			return;
		}
		_ = this._badgeStore.PruneExpired( Environment.TickCount64 );
		this.RenderViewport();
		if( this._badgeStore.Count == 0 ) {
			sender.Stop();
		}
	}

	private void EnsurePulseTimer()
	{
		if( this._pulseTimer is not null || this.DispatcherQueue is not { } queue ) {
			return;
		}
		this._pulseTimer = queue.CreateTimer();
		this._pulseTimer.Interval = TimeSpan.FromMilliseconds( PulseDurationMs );
		this._pulseTimer.Tick += this.OnPulseTimerTick;
	}

	private void OnPulseTimerTick( DispatcherQueueTimer sender, object args )
	{
		sender.Stop();
		if( this._pulsedVisibleRow != -1 ) {
			this._pulsedVisibleRow = -1;
			this.RenderViewport();
		}
	}

	private bool ResolveAnimationsEnabled()
	{
#if WINDOWS
		return true;
#else
		return true;
#endif
	}

	private void EnsureBrushes()
	{
		if( !this._brushesDirty ) {
			return;
		}
		this._brushesDirty = false;

		ThemeBrushCache? cache = ThemeBrushCache.ActiveInstance;
		bool isDark = cache?.IsDarkActive ?? KernelThemeBrushes.IsDarkActive( this );

		this._selectedPillBrush = ResolveSolid( cache, "TreeViewItemBackgroundSelected", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackSelectedDark : s_fallbackSelectedLight );
		this._hoverPillBrush = ResolveSolid( cache, "SubtleFillColorSecondaryBrush", isDark )
			?? ResolveSolid( cache, "TableViewRowBackgroundPointerOver", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackHoverDark : s_fallbackHoverLight );
		this._focusRingBrush = ResolveSolid( cache, "FocusStrokeColorOuterBrush", isDark )
			?? ResolveSolid( cache, "PrimaryBrush", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackPrimaryDark : s_fallbackPrimaryLight );
		this._contextOutlineBrush = ResolveSolid( cache, "PrimaryBrush", isDark )
			?? this._focusRingBrush;

		this._normalFgBrush = ResolveSolid( cache, "OnSurfaceBrush", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackNormalFgDark : s_fallbackNormalFgLight );
		this._selectedFgBrush = ResolveSolid( cache, "TreeViewItemForegroundSelected", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackSelectedFgDark : s_fallbackSelectedFgLight );
		this._subtleFgBrush = ResolveSolid( cache, "OnSurfaceVariantBrush", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackSubtleFgDark : s_fallbackSubtleFgLight );
		this._pillBgBrush = ResolveSolid( cache, "HackSurfaceContainerHighBrush", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackPillBgDark : s_fallbackPillBgLight );
		this._directMatchFgBrush = ResolveSolid( cache, "PrimaryBrush", isDark )
			?? new SolidColorBrush( isDark ? s_fallbackPrimaryDark : s_fallbackPrimaryLight );

		this._createdBadgeBrush = ResolveSolid( cache, "HackBadgeCreatedBrush", isDark )
			?? new SolidColorBrush( s_fallbackCreatedBadge );
		this._deletedBadgeBrush = ResolveSolid( cache, "HackBadgeDeletedBrush", isDark )
			?? new SolidColorBrush( s_fallbackDeletedBadge );
		this._updatedBadgeBrush = ResolveSolid( cache, "HackBadgeUpdatedBrush", isDark )
			?? new SolidColorBrush( s_fallbackUpdatedBadge );

		this._selectedPill.Background = this._selectedPillBrush;
		this._hoverPill.Background = this._hoverPillBrush;
		this._focusRing.BorderBrush = this._focusRingBrush;
		this._contextTargetOutline.BorderBrush = this._contextOutlineBrush;
	}

	private Brush ResolveBadgeBrush( LocalChangeKind kind )
	{
		return kind switch {
			LocalChangeKind.Created => this._createdBadgeBrush!,
			LocalChangeKind.Deleted => this._deletedBadgeBrush!,
			_ => this._updatedBadgeBrush!,
		};
	}

	private static SolidColorBrush? ResolveSolid( ThemeBrushCache? cache, string key, bool isDark )
	{
		return cache is not null
			? cache.TryGetSolid( key, isDark )
			: KernelThemeBrushes.TryGetSolid( key, isDark );
	}
}