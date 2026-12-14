using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Threading;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.Controls;

/// <summary>
/// Reusable folder-tree pane card with reactive header slot toolbar, multi-registered
/// <see cref="IFolderTreeNodeAdorner"/> composition, shared node template, and loading overlay.
/// </summary>
public sealed partial class FolderTreeView : UserControl
{
	public static readonly DependencyProperty IsLoadingProperty =
		PageHelpers.RegisterBoolDp<FolderTreeView>( nameof( IsLoading ) );

	public static readonly DependencyProperty LoadingStatusProperty = DependencyProperty.Register(
		nameof( LoadingStatus ), typeof( string ), typeof( FolderTreeView ),
		new PropertyMetadata( string.Empty, static ( d, _ ) => ( (FolderTreeView)d ).UpdateLoadingStatusVisibility() ) );

	private sealed class AdornerSlotCache
	{
		public bool PanelsResolved;
		public StackPanel? Leading;
		public StackPanel? Trailing;
		public TreeData? AppliedData;
	}

	private readonly ObservableCollection<TreeData> _treeItems = [];
	private readonly UiSubscriptionScope _loadedScope = new();
	private readonly UiSubscriptionScope _slotScope = new();
	private readonly List<IFolderTreeNodeAdorner> _adorners = [];
	private readonly ConditionalWeakTable<TreeViewItem, AdornerSlotCache> _adornerSlots = new();
	private SlotToolbarHost<FolderSelectionContext>? _headerToolbarHost;
	private TreeData? _selectedData;
	private bool _suppressExpansionEvents;

	public FolderTreeView()
	{
		this.InitializeComponent();
		this.FolderTree.ItemsSource = this._treeItems;
		this.FolderTree.Expanding += this.OnTreeExpanding;
		this.FolderTree.Collapsed += this.OnTreeCollapsed;
		this.Loaded += this.OnControlLoaded;
		this.Unloaded += this.OnControlUnloaded;
	}

	public event Action<TreeViewNode?, bool>? NodeExpansionChanged;
	public event Action? AllExpandedChanged;
	public event Action<TreeViewItem>? ItemLoaded;

	public TreeView Tree => this.FolderTree;
	public TreeViewNode? SelectedNode { get; private set; }
	public RangeObservableCollection<TreeData>? BreadcrumbTarget { get; set; }

	private TreeViewNode? CurrentSelectedNode => this.SelectedNode ?? this.FolderTree.SelectedNode;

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

	/// <summary>
	/// Attaches multi-registered <see cref="IFolderTreeNodeAdorner"/> instances and optionally binds
	/// <see cref="UiSlotKeys.FolderTreeHeaderActions"/> onto the unified header action toolbar.
	/// </summary>
	public IDisposable Configure(
		IEditionServiceProvider services,
		Func<FolderSelectionContext>? headerContextFactory = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		this.DetachSlots();

		this.SetAdorners( services.GetAll<IFolderTreeNodeAdorner>() );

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

	/// <summary>Replaces the active ordered <see cref="IFolderTreeNodeAdorner"/> list.</summary>
	public void SetAdorners( IEnumerable<IFolderTreeNodeAdorner> adorners )
	{
		ArgumentNullException.ThrowIfNull( adorners );
		this._adorners.Clear();
		this._adornerSlots.Clear();
		this._adorners.AddRange( adorners );
		this._adorners.Sort( static ( a, b ) => {
			int cmp = a.Priority.CompareTo( b.Priority );
			return cmp != 0 ? cmp : string.Compare( a.AdornerId, b.AdornerId, StringComparison.Ordinal );
		} );
	}

	/// <summary>Detaches any reactive header slot host attached via <see cref="Configure"/>.</summary>
	public void DetachSlots()
	{
		this._headerToolbarHost = null;
		this._slotScope.Clear();
	}

	/// <summary>Refreshes enabled/visible state of the reactive folder-tree header actions toolbar.</summary>
	public void RefreshHeaderActions()
	{
		this._headerToolbarHost?.RefreshState();
	}

	public void ExpandAll()
	{
		this.SetAllExpanded( true );
	}

	public void CollapseAll()
	{
		this.SetAllExpanded( false );
	}

	public void SyncSelection( TreeViewNode? node )
	{
		this.SelectedNode = node;
		if( this._selectedData is not null && !ReferenceEquals( this._selectedData.Node, node ) ) {
			this._selectedData.IsSelectedInTree = false;
		}
		this._selectedData = node?.LinkedData;
		if( this._selectedData is not null ) {
			this._selectedData.IsSelectedInTree = true;
		}
		if( this.BreadcrumbTarget is { } breadcrumb ) {
			node?.UpdateBreadCrumbCollection( breadcrumb );
		}
		for( int i = 0; i < this._adorners.Count; i++ ) {
			this._adorners[ i ].OnSelectionChanged( this.FolderTree, node );
		}
		this.RefreshHeaderActions();
	}

	public void SyncThemeLayout( bool refreshBrushes = true )
	{
		TreeViewNode? current = this.CurrentSelectedNode;
		for( int i = 0; i < this._adorners.Count; i++ ) {
			this._adorners[ i ].OnThemeOrLayoutChanged( this.FolderTree, current, refreshBrushes );
		}
	}

	public void NotifyBranchStructureChanged()
	{
		TreeViewNode? current = this.CurrentSelectedNode;
		for( int i = 0; i < this._adorners.Count; i++ ) {
			this._adorners[ i ].OnBranchStructureChanged( this.FolderTree, current );
		}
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

	private void OnTreeExpanding( TreeView sender, TreeViewExpandingEventArgs e )
	{
		this.HandleNodeExpansionChanged( e.Node, expanded: true );
	}

	private void OnTreeCollapsed( TreeView sender, TreeViewCollapsedEventArgs e )
	{
		this.HandleNodeExpansionChanged( e.Node, expanded: false );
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

	private void HandleNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( this._suppressExpansionEvents ) {
			return;
		}
		node?.LinkedData.NotifyBranchChanged();
		this.NodeExpansionChanged?.Invoke( node, expanded );
		this.NotifyBranchStructureChanged();
	}

	private void ExpandAll_Click( object sender, RoutedEventArgs e )
	{
		this.SetAllExpanded( true );
	}

	private void CollapseAll_Click( object sender, RoutedEventArgs e )
	{
		this.SetAllExpanded( false );
	}

	private void SetAllExpanded( bool expanded )
	{
		UiGuards.RunSuppressed( ref this._suppressExpansionEvents, () => {
			foreach( TreeViewNode root in this.FolderTree.RootNodes ) {
				SetSubtreeExpanded( root, expanded, keepRootOpen: !expanded );
			}
			this.AllExpandedChanged?.Invoke();
			this.NotifyBranchStructureChanged();
		} );
	}

	private static void SetSubtreeExpanded( TreeViewNode node, bool expanded, bool keepRootOpen )
	{
		bool targetExpanded = ( keepRootOpen && node.Depth == 0 ) || expanded;
		if( node.Children.Count > 0 && node.IsExpanded != targetExpanded ) {
			node.IsExpanded = targetExpanded;
			node.LinkedData?.NotifyBranchChanged();
		}
		foreach( TreeViewNode child in node.Children ) {
			SetSubtreeExpanded( child, expanded, keepRootOpen: false );
		}
	}

	private void TreeViewItem_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is not TreeViewItem item ) {
			return;
		}

		this.RefreshItemAdorners( item );
		this.ItemLoaded?.Invoke( item );
	}

	private void TreeViewItem_DataContextChanged( FrameworkElement sender, DataContextChangedEventArgs args )
	{
		if( sender is TreeViewItem item ) {
			this.RefreshItemAdorners( item );
		}
	}

	private void RefreshItemAdorners( TreeViewItem item )
	{
		if( this._adorners.Count == 0 ) {
			return;
		}
		TreeData? nodeData = item.DataContext as TreeData ?? this.FolderTree.NodeFromContainer( item )?.LinkedData;
		if( nodeData is null ) {
			return;
		}

		AdornerSlotCache cache = this._adornerSlots.GetOrCreateValue( item );
		if( cache.PanelsResolved && ReferenceEquals( cache.AppliedData, nodeData ) ) {
			return;
		}
		if( !cache.PanelsResolved ) {
			(cache.Leading, cache.Trailing) = FindAdornerPanels( item );
			cache.PanelsResolved = true;
		}
		cache.AppliedData = nodeData;

		StackPanel? leadingPanel = cache.Leading;
		StackPanel? trailingPanel = cache.Trailing;
		if( leadingPanel is not null && !ReferenceEquals( leadingPanel.Tag, nodeData ) ) {
			leadingPanel.Tag = nodeData;
			leadingPanel.Children.Clear();
			for( int i = 0; i < this._adorners.Count; i++ ) {
				if( this._adorners[ i ].CreateLeadingElement( nodeData ) is { } leading ) {
					leadingPanel.Children.Add( leading );
				}
			}
			leadingPanel.Visibility = ( leadingPanel.Children.Count > 0 ).ToVisibility();
		}

		if( trailingPanel is not null && !ReferenceEquals( trailingPanel.Tag, nodeData ) ) {
			trailingPanel.Tag = nodeData;
			trailingPanel.Children.Clear();
			for( int i = 0; i < this._adorners.Count; i++ ) {
				if( this._adorners[ i ].CreateTrailingElement( nodeData ) is { } trailing ) {
					trailingPanel.Children.Add( trailing );
				}
			}
			trailingPanel.Visibility = ( trailingPanel.Children.Count > 0 ).ToVisibility();
		}
	}

	private static (StackPanel? Leading, StackPanel? Trailing) FindAdornerPanels( DependencyObject root )
	{
		StackPanel? leading = null;
		StackPanel? trailing = null;
		VisualTreeWalker.Walk( root, node => {
			if( leading is not null && trailing is not null ) {
				return false;
			}
			if( !ReferenceEquals( node, root ) && node is TreeViewItem or FolderIcon ) {
				return false;
			}
			if( node is StackPanel panel ) {
				if( string.Equals( panel.Name, "LeadingAdornersPanel", StringComparison.Ordinal ) ) {
					leading = panel;
					return false;
				}
				if( string.Equals( panel.Name, "TrailingAdornersPanel", StringComparison.Ordinal ) ) {
					trailing = panel;
					return false;
				}
			}
			return true;
		} );
		return (leading, trailing);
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