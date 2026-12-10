using System;
using System.Collections.ObjectModel;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.Controls;

/// <summary>
/// Reusable folder-tree pane card with pluggable tree decorator toggle, expand/collapse controls,
/// shared node template, loading overlay, and optional header/filter/empty/footer slots.
/// </summary>
public sealed partial class FolderTreeView : UserControl
{
	public static readonly DependencyProperty IsLoadingProperty =
		PageHelpers.RegisterBoolDp<FolderTreeView>( nameof( IsLoading ) );

	public static readonly DependencyProperty LoadingStatusProperty = DependencyProperty.Register(
		nameof( LoadingStatus ), typeof( string ), typeof( FolderTreeView ),
		new PropertyMetadata( string.Empty, static ( d, _ ) => ( (FolderTreeView)d ).UpdateLoadingStatusVisibility() ) );

	private readonly ObservableCollection<TreeData> _treeItems = [];
	private readonly IFolderTreeDecorator? _decorator;
	private readonly IThemeController? _theme;
	private TreeData? _selectedData;
	private bool _suppressExpansionEvents;
	private bool _themeSubscribed;

	public FolderTreeView()
	{
		InitializeComponent();
		FolderTree.ItemsSource = _treeItems;
		FolderTree.Expanding += ( _, e ) => HandleNodeExpansionChanged( e.Node, expanded: true );
		FolderTree.Collapsed += ( _, e ) => HandleNodeExpansionChanged( e.Node, expanded: false );

		if( HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) && sp is not null )
		{
			_decorator = sp.GetOptional<IFolderTreeDecorator>();
			_theme = sp.GetOptional<IThemeController>();
		}
		if( _decorator?.CreateHeaderToggle( FolderTree, () => CurrentSelectedNode ) is { } toggle )
			SetSlot( DecoratorToggleSlot, toggle );

		Loaded += ( _, _ ) => SetThemeSubscription( true );
		Unloaded += ( _, _ ) => SetThemeSubscription( false );
	}

	public event Action<TreeViewNode?, bool>? NodeExpansionChanged;
	public event Action? AllExpandedChanged;
	public event Action<TreeViewItem>? ItemLoaded;

	public TreeView Tree => FolderTree;
	public TreeViewNode? SelectedNode { get; private set; }
	public RangeObservableCollection<TreeData>? BreadcrumbTarget { get; set; }

	private TreeViewNode? CurrentSelectedNode => SelectedNode ?? FolderTree.SelectedNode;

	public object? HeaderContent
	{
		get => HeaderHost.Content;
		set
		{
			SetSlot( HeaderHost, value );
			DefaultTitleText.Visibility = ( value is null ).ToVisibility();
		}
	}

	public object? ExtraHeaderActions
	{
		get => ExtraActionsHost.Content;
		set => SetSlot( ExtraActionsHost, value );
	}

	public object? FilterContent
	{
		get => FilterHost.Content;
		set => SetSlot( FilterHost, value );
	}

	public object? EmptyContent
	{
		get => EmptyHost.Content;
		set => SetSlot( EmptyHost, value );
	}

	public object? FooterContent
	{
		get => FooterHost.Content;
		set => SetSlot( FooterHost, value );
	}

	public FlyoutBase? TreeContextFlyout
	{
		get => FolderTree.ContextFlyout;
		set => FolderTree.ContextFlyout = value;
	}

	public bool IsLoading
	{
		get => (bool)GetValue( IsLoadingProperty );
		set => SetValue( IsLoadingProperty, value );
	}

	public string LoadingStatus
	{
		get => GetValue( LoadingStatusProperty ) as string ?? string.Empty;
		set => SetValue( LoadingStatusProperty, value );
	}

	public void SyncSelection( TreeViewNode? node )
	{
		SelectedNode = node;
		if( _selectedData is not null && !ReferenceEquals( _selectedData.Node, node ) )
			_selectedData.IsSelectedInTree = false;
		_selectedData = node?.LinkedData;
		if( _selectedData is not null )
			_selectedData.IsSelectedInTree = true;
		if( BreadcrumbTarget is { } breadcrumb )
			node?.UpdateBreadCrumbCollection( breadcrumb );
		_decorator?.OnSelectionChanged( FolderTree, node );
	}

	public void SyncThemeLayout( bool refreshBrushes = true )
		=> _decorator?.OnThemeOrLayoutChanged( FolderTree, CurrentSelectedNode, refreshBrushes );

	public void NotifyBranchStructureChanged()
		=> _decorator?.OnBranchStructureChanged( FolderTree, CurrentSelectedNode );

	private void SetThemeSubscription( bool subscribe )
	{
		if( _themeSubscribed == subscribe || Application.Current is null || _theme is null )
			return;
		_themeSubscribed = subscribe;
		if( subscribe )
		{
			_theme.ThemeChanged += OnThemeChanged;
			SyncThemeLayout( refreshBrushes: false );
		}
		else
			_theme.ThemeChanged -= OnThemeChanged;
	}

	private void OnThemeChanged() => SyncThemeLayout( refreshBrushes: false );

	private static void SetSlot( ContentPresenter host, object? content )
	{
		host.Content = content;
		host.Visibility = ( content is not null ).ToVisibility();
	}

	private void UpdateLoadingStatusVisibility()
	{
		if( LoadingStatusText is { } text )
			text.Visibility = ( !string.IsNullOrEmpty( LoadingStatus ) ).ToVisibility();
	}

	private void TreeLoadingOverlay_Loaded( object sender, RoutedEventArgs e ) => UpdateLoadingStatusVisibility();

	private void HandleNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( _suppressExpansionEvents )
			return;
		node?.LinkedData.NotifyBranchChanged();
		NodeExpansionChanged?.Invoke( node, expanded );
		_decorator?.OnBranchStructureChanged( FolderTree, CurrentSelectedNode );
	}

	private void ExpandAll_Click( object sender, RoutedEventArgs e ) => SetAllExpanded( true );
	private void CollapseAll_Click( object sender, RoutedEventArgs e ) => SetAllExpanded( false );

	private void SetAllExpanded( bool expanded )
	{
		UiGuards.RunSuppressed( ref _suppressExpansionEvents, () =>
		{
			foreach( TreeViewNode root in FolderTree.RootNodes )
				SetSubtreeExpanded( root, expanded, keepRootOpen: !expanded );
			AllExpandedChanged?.Invoke();
			_decorator?.OnBranchStructureChanged( FolderTree, CurrentSelectedNode );
		} );
	}

	private static void SetSubtreeExpanded( TreeViewNode node, bool expanded, bool keepRootOpen )
	{
		bool targetExpanded = ( keepRootOpen && node.Depth == 0 ) || expanded;
		if( node.Children.Count > 0 && node.IsExpanded != targetExpanded )
		{
			node.IsExpanded = targetExpanded;
			node.LinkedData?.NotifyBranchChanged();
		}
		foreach( TreeViewNode child in node.Children )
			SetSubtreeExpanded( child, expanded, keepRootOpen: false );
	}

	private void TreeViewItem_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is not TreeViewItem item )
			return;

		RefreshItemDecorator( item );
		ItemLoaded?.Invoke( item );
	}

	private void TreeViewItem_DataContextChanged( FrameworkElement sender, DataContextChangedEventArgs args )
	{
		if( sender is TreeViewItem item )
			RefreshItemDecorator( item );
	}

	private void RefreshItemDecorator( TreeViewItem item )
	{
		if( _decorator is null )
			return;
		TreeData? nodeData = item.DataContext as TreeData ?? FolderTree.NodeFromContainer( item )?.LinkedData;
		if( nodeData is null )
			return;
		ContentPresenter? leadingHost = FindLeadingDecoratorHost( item );
		if( leadingHost is not null && !ReferenceEquals( leadingHost.Tag, nodeData ) )
		{
			leadingHost.Tag = nodeData;
			UIElement? leading = _decorator.CreateItemLeadingElement( nodeData );
			SetSlot( leadingHost, leading );
		}
	}

	private static ContentPresenter? FindLeadingDecoratorHost( DependencyObject root )
	{
		ContentPresenter? match = null;
		VisualTreeWalker.Walk( root, node =>
		{
			if( match is not null )
				return false;
			if( node is ContentPresenter cp && string.Equals( cp.Name, "LeadingDecoratorHost", StringComparison.Ordinal ) )
			{
				match = cp;
				return false;
			}
			return true;
		} );
		return match;
	}
}
