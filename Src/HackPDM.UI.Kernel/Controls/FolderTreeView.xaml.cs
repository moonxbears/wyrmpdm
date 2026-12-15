using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using BindableAttribute = Microsoft.UI.Xaml.Data.BindableAttribute;

namespace HackPDM.Controls;

/// <summary>XAML-bindable breadcrumb item wrapping <see cref="FolderBreadcrumbItem"/> without <c>init</c>-only setters (avoids WinUI XamlTypeInfo CS8852).</summary>
[Bindable]
public sealed class FolderBreadcrumbDisplayItem
{
	public FolderBreadcrumbDisplayItem(
		FolderNodeId nodeId,
		string name,
		int depth,
		bool isLastSibling,
		bool isRoot,
		FolderOriginKind origin )
	{
		this.NodeId = nodeId;
		this.Name = name;
		this.Depth = depth;
		this.IsLastSibling = isLastSibling;
		this.IsRoot = isRoot;
		this.Origin = origin;
	}

	public FolderNodeId NodeId { get; }
	public string Name { get; }
	public int Depth { get; }
	public bool IsLastSibling { get; }
	public bool IsRoot { get; }
	public FolderOriginKind Origin { get; }
}

/// <summary>
/// Reusable folder-tree pane card with reactive header slot toolbar, virtualized
/// <see cref="FolderTreeViewport"/>, viewport adorner composition, and loading overlay.
/// </summary>
public sealed partial class FolderTreeView : UserControl
{
	public static readonly DependencyProperty IsLoadingProperty =
		PageHelpers.RegisterBoolDp<FolderTreeView>( nameof( IsLoading ) );

	public static readonly DependencyProperty LoadingStatusProperty = DependencyProperty.Register(
		nameof( LoadingStatus ), typeof( string ), typeof( FolderTreeView ),
		new PropertyMetadata( string.Empty, static ( d, _ ) => ( ( FolderTreeView )d ).UpdateLoadingStatusVisibility() ) );

	private readonly UiSubscriptionScope _loadedScope = new();
	private readonly UiSubscriptionScope _slotScope = new();
	private SlotToolbarHost<FolderSelectionContext>? _headerToolbarHost;
	private IList<FolderBreadcrumbItem>? _rawBreadcrumbTarget;

	public FolderTreeView()
	{
		this.InitializeComponent();
		this.FolderTree.SelectionChanged += this.OnViewportSelectionChanged;
		this.FolderTree.NodeExpansionChanged += this.OnViewportNodeExpansionChanged;
		this.FolderTree.AllExpandedChanged += this.OnViewportAllExpandedChanged;
		this.Loaded += this.OnControlLoaded;
		this.Unloaded += this.OnControlUnloaded;
	}

	public event Action<FolderNodeId>? SelectionChanged;
	public event Action<FolderNodeId, bool>? NodeExpansionChanged;
	public event Action? AllExpandedChanged;

	public FolderTreeViewport Viewport => this.FolderTree;
	public FolderTreeViewport Tree => this.FolderTree;
	public FolderNodeId SelectedNodeId => this.FolderTree.SelectedNodeId;
	public FolderTreeProjection? TreeProjection => this.FolderTree.TreeProjection;
	public RangeObservableCollection<FolderBreadcrumbDisplayItem>? BreadcrumbTarget { get; set; }

	public void SetBreadcrumbTarget( IList<FolderBreadcrumbItem>? target )
	{
		this._rawBreadcrumbTarget = target;
		this.SyncSelection();
	}

	public object? HeaderContent {
		get => this.HeaderHost.Content;
		set {
			SetSlot( this.HeaderHost, value );
			this.DefaultTitleText.Visibility = ( value is null ).ToVisibility();
		}
	}

	public object? ExtraHeaderActions {
		get => this.ExtraActionsHost.Content;
		set => SetSlot( this.ExtraActionsHost, value );
	}

	public object? FilterContent {
		get => this.FilterHost.Content;
		set => SetSlot( this.FilterHost, value );
	}

	public object? EmptyContent {
		get => this.EmptyHost.Content;
		set => SetSlot( this.EmptyHost, value );
	}

	public object? FooterContent {
		get => this.FooterHost.Content;
		set => SetSlot( this.FooterHost, value );
	}

	public FlyoutBase? TreeContextFlyout {
		get => this.FolderTree.ContextFlyout;
		set => this.FolderTree.ContextFlyout = value;
	}

	public bool IsLoading {
		get => ( bool )this.GetValue( IsLoadingProperty );
		set => this.SetValue( IsLoadingProperty, value );
	}

	public string LoadingStatus {
		get => this.GetValue( LoadingStatusProperty ) as string ?? string.Empty;
		set => this.SetValue( LoadingStatusProperty, value );
	}

	public IDisposable Configure(
		IEditionServiceProvider services,
		Func<FolderSelectionContext>? headerContextFactory = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		this.DetachSlots();

		this.SetAdorners( services.GetAll<IFolderTreeViewportAdorner>() );
		if( services.GetOptional<IScrollBehavior>() is { } scrollBehavior ) {
			_ = this._slotScope.Add( this.FolderTree.AttachScrollBehavior( scrollBehavior ) );
		}

		if( headerContextFactory is not null ) {
			SlotToolbarOptions options = new(
				CompactIconButtons: true,
				IconOnlyButtonStyle: ResolveStyle( "PaneIconButtonStyle" ),
				DropdownButtonStyle: ResolveStyle( "PaneIconButtonStyle" ) );
			this._headerToolbarHost = SlotToolbarHost.Attach(
				this.HeaderActionsPanel,
				UiSlotKeys.FolderTreeHeaderActions,
				headerContextFactory,
				services,
				options,
				ct );
			_ = this._slotScope.Add( this._headerToolbarHost );
		}

		return DisposeAction.Create( this.DetachSlots );
	}

	public IDisposable Configure(
		IEnumerable<IFolderTreeViewportAdorner>? adorners,
		IScrollBehavior? scrollBehavior = null )
	{
		this.DetachSlots();
		if( adorners is not null ) {
			this.SetAdorners( adorners );
		} else {
			this.FolderTree.SetViewportAdorners( null );
		}
		if( scrollBehavior is not null ) {
			_ = this._slotScope.Add( this.FolderTree.AttachScrollBehavior( scrollBehavior ) );
		}
		return DisposeAction.Create( this.DetachSlots );
	}

	public void SetAdorners( IEnumerable<IFolderTreeViewportAdorner> adorners )
	{
		ArgumentNullException.ThrowIfNull( adorners );
		this.FolderTree.SetViewportAdorners( adorners );
	}

	public void DetachSlots()
	{
		this._headerToolbarHost = null;
		this._slotScope.Clear();
	}

	public void RefreshHeaderActions()
	{
		this._headerToolbarHost?.RefreshState();
	}

	public void BindSnapshot(
		FolderTreeSnapshot? snapshot,
		FolderTreeProjection? projection = null,
		FolderBadgeStore? badgeStore = null )
	{
		if( snapshot is null && projection is null ) {
			this.BindProjection( null, badgeStore );
			return;
		}
		if( projection is null ) {
			projection = new FolderTreeProjection( snapshot! );
		} else if( snapshot is not null && !ReferenceEquals( projection.Snapshot, snapshot ) ) {
			projection.UpdateSnapshot( snapshot );
		}
		this.BindProjection( projection, badgeStore );
	}

	public void BindProjection( FolderTreeProjection? projection, FolderBadgeStore? badgeStore = null )
	{
		this.FolderTree.BindProjection( projection, badgeStore );
		this.SyncSelection();
	}

	public void SelectNode( FolderNodeId nodeId, bool scrollIntoView = false )
	{
		this.FolderTree.SelectNode( nodeId, scrollIntoView );
	}

	public bool SelectByPath( string? path, bool scrollIntoView = false )
	{
		return this.FolderTree.SelectByPath( path, scrollIntoView );
	}

	public void ExpandAll()
	{
		this.FolderTree.ExpandAll();
	}

	public void CollapseAll()
	{
		this.FolderTree.CollapseAll();
	}

	public void ExpandSubtree( FolderNodeId nodeId )
	{
		this.FolderTree.ExpandSubtree( nodeId );
	}

	public void CollapseSubtree( FolderNodeId nodeId )
	{
		this.FolderTree.CollapseSubtree( nodeId );
	}

	public void ScrollToNode( FolderNodeId nodeId, bool center = true )
	{
		this.FolderTree.ScrollToNode( nodeId, center );
	}

	public void PulseNode( FolderNodeId nodeId )
	{
		this.FolderTree.PulseNode( nodeId );
	}

	public void NotifyBadgesUpdated()
	{
		this.FolderTree.NotifyBadgesUpdated();
	}

	public void SyncSelection()
	{
		FolderTreeProjection? projection = this.FolderTree.TreeProjection;
		IReadOnlyList<FolderBreadcrumbItem> chain = projection?.SelectedAncestorChain ?? [];

		if( this.BreadcrumbTarget is { } breadcrumb ) {
			if( chain.Count == 0 || projection is null ) {
				breadcrumb.ClearIfNonEmpty();
			} else {
				FolderTreeSnapshot snapshot = projection.Snapshot;
				List<FolderBreadcrumbDisplayItem> displayItems = new( chain.Count );
				for( int i = 0; i < chain.Count; i++ ) {
					FolderBreadcrumbItem item = chain[ i ];
					FolderOriginKind origin = item.NodeId.IsValid && item.NodeId.Index < snapshot.Count
						? FolderTreeProjection.ResolveOrigin( in snapshot.GetRecord( item.NodeId.Index ) )
						: FolderOriginKind.Synced;
					displayItems.Add( new FolderBreadcrumbDisplayItem(
						item.NodeId,
						item.Name,
						item.Depth,
						item.IsLastSibling,
						item.Depth == 0,
						origin ) );
				}
				breadcrumb.ReplaceAll( displayItems );
			}
		}

		if( this._rawBreadcrumbTarget is { } rawTarget ) {
			if( rawTarget is RangeObservableCollection<FolderBreadcrumbItem> rangeRaw ) {
				if( chain.Count == 0 ) {
					rangeRaw.ClearIfNonEmpty();
				} else {
					rangeRaw.ReplaceAll( chain );
				}
			} else {
				rawTarget.Clear();
				for( int i = 0; i < chain.Count; i++ ) {
					rawTarget.Add( chain[ i ] );
				}
			}
		}

		this.RefreshHeaderActions();
	}

	public void SyncThemeLayout( bool refreshBrushes = true )
	{
		_ = refreshBrushes;
		this.FolderTree.NotifyThemeChanged();
	}

	private void OnControlLoaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			_ = this._loadedScope.Add( cache.Subscribe( this.OnThemeInvalidated ) );
		}
		this.SyncThemeLayout( refreshBrushes: false );
	}

	private void OnControlUnloaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
	}

	private void OnThemeInvalidated()
	{
		this.SyncThemeLayout( refreshBrushes: false );
	}

	private void OnViewportSelectionChanged( FolderNodeId selectedNode )
	{
		this.SyncSelection();
		this.SelectionChanged?.Invoke( selectedNode );
	}

	private void OnViewportNodeExpansionChanged( FolderNodeId nodeId, bool expanded )
	{
		this.NodeExpansionChanged?.Invoke( nodeId, expanded );
	}

	private void OnViewportAllExpandedChanged()
	{
		this.AllExpandedChanged?.Invoke();
	}

	private static void SetSlot( ContentPresenter host, object? content )
	{
		host.Content = content;
		host.Visibility = ( content is not null ).ToVisibility();
	}

	private void UpdateLoadingStatusVisibility()
	{
		if( this.LoadingStatusText is { } text ) {
			text.Visibility = ( !string.IsNullOrEmpty( this.LoadingStatus ) ).ToVisibility();
		}
	}

	private void TreeLoadingOverlay_Loaded( object sender, RoutedEventArgs e )
	{
		this.UpdateLoadingStatusVisibility();
	}

	private void ExpandAll_Click( object sender, RoutedEventArgs e )
	{
		this.ExpandAll();
	}

	private void CollapseAll_Click( object sender, RoutedEventArgs e )
	{
		this.CollapseAll();
	}

	private static Style? ResolveStyle( string key )
	{
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( key, out object? value )
			&& value is Style style ) {
			return style;
		}
		return null;
	}
}