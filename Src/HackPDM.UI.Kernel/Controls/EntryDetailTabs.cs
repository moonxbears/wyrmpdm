using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Pipelines;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>
/// Open, reactive entry-detail inspector <see cref="TabView"/> driven by <see cref="IInspectorTabReader"/>
/// and multi-registered <see cref="IInspectorTabViewProvider"/> implementations with per-tab context menus.
/// </summary>
public sealed partial class EntryDetailTabs : TabView
{
	private readonly record struct DetailCol(
		string Header,
		string TemplateKey,
		string SortMemberPath,
		double Width = 0,
		double CompactWidth = -1,
		double MinWidth = 0,
		double CompactMinWidth = -1 )
	{
		public TableColumnSpec ToSpec( bool compact, bool canSort )
		{
			return new(
				this.Header,
				this.TemplateKey,
				compact && this.CompactWidth >= 0 ? this.CompactWidth : this.Width,
				compact && this.CompactMinWidth >= 0 ? this.CompactMinWidth : this.MinWidth,
				SortMemberPath: this.SortMemberPath,
				CanSort: canSort );
		}
	}

	private sealed record BuiltInTableTabDef(
		string TabId,
		string Header,
		string TableName,
		Func<EntryDetailStore, object> Items,
		DetailCol[] Columns,
		bool CanSort = true,
		bool UseAlternatingRowColors = true );

	private static readonly Dictionary<string, BuiltInTableTabDef> s_builtInDefs = CreateBuiltInDefs();

	private readonly Dictionary<string, EntryTableView> _tables = new( StringComparer.Ordinal );
	private readonly Dictionary<string, UIElement> _customViews = new( StringComparer.Ordinal );
	private readonly Dictionary<string, IInspectorTabViewProvider> _customProviders = new( StringComparer.Ordinal );
	private readonly Dictionary<string, (string Field, bool Descending)> _activeSorts = new( StringComparer.Ordinal );
	private readonly UiSubscriptionScope _tabScope = new();
	private readonly UiSubscriptionScope _viewScope = new();
	private IEditionServiceProvider? _services;
	private IInspectorTabReader? _tabReader;
	private Func<string, FlyoutBase?>? _contextMenuResolver;
	private CheckBox? _whereUsedAllVersionsToggle;
	private EntryRow? _currentEntry;
	private CancellationTokenSource? _refreshCts;
	private long _refreshGeneration;
	private bool _whereUsedAllVersions;
	private bool _suppressSelectionChanged;
	private bool _suppressWhereUsedToggle;
	private bool _configured;

	public EntryDetailTabs()
	{
		this.VerticalAlignment = VerticalAlignment.Stretch;
		this.IsAddTabButtonVisible = false;
		this.TabWidthMode = TabViewWidthMode.SizeToContent;
		if( Application.Current.Resources.TryGetValue( "HackSecondaryTabForegroundSelectedBrush", out object? brush ) ) {
			this.Resources[ "TabViewItemHeaderForegroundSelected" ] = brush;
		}
		this.RebuildDefaultTabs();
		this.SelectionChanged += this.OnSelectionChanged;
	}

	public event Action<string?, bool>? TabSelectionChanged;
	public event Action<string, EntryTableView>? TableRealized;
	public event Action<bool>? WhereUsedAllVersionsChanged;

	public TabViewItem HistoryTabItem =>
		this.FindTabItem( PdmConstants.HistoryTab ) ?? ( TabViewItem )this.TabItems[ 0 ];

	public TabViewItem? SelectedTabItem => this.SelectedItem as TabViewItem;
	public string? SelectedTabName => this.SelectedTabItem?.Tag as string ?? this.SelectedTabItem?.Name;
	public EntryTableView? HistoryTable => this._tables.GetValueOrDefault( PdmConstants.HistoryTab );
	public EntryTableView? ParentsTable => this._tables.GetValueOrDefault( PdmConstants.ParentTab );
	public EntryTableView? ChildrenTable => this._tables.GetValueOrDefault( PdmConstants.ChildTab );

	public bool WhereUsedAllVersions {
		get => this._whereUsedAllVersions;
		set {
			if( this._whereUsedAllVersions == value ) {
				return;
			}
			this._whereUsedAllVersions = value;
			if( this._whereUsedAllVersionsToggle is { } toggle && toggle.IsChecked != value ) {
				UiGuards.RunSuppressed( ref this._suppressWhereUsedToggle, () => toggle.IsChecked = value );
			}
			this.DetailSource?.SetWhereUsedAllVersions( value );
			this.WhereUsedAllVersionsChanged?.Invoke( value );
		}
	}

	public EntryDetailStore? DetailSource {
		get;
		set {
			field = value;
			value?.SetWhereUsedAllVersions( this._whereUsedAllVersions );
			foreach( KeyValuePair<string, EntryTableView> pair in this._tables ) {
				if( s_builtInDefs.TryGetValue( pair.Key, out BuiltInTableTabDef? def ) ) {
					pair.Value.ItemsSource = value is { } store ? def.Items( store ) : null;
				}
			}
		}
	}

	public FlyoutBase? HistoryContextFlyout {
		get;
		set {
			field = value;
			if( this.HistoryTable is { } table ) {
				table.ContextFlyout = value;
			}
		}
	}

	public bool CompactLayout {
		get;
		set {
			if( field == value ) {
				return;
			}
			field = value;
			if( value ) {
				this.Resources[ "TabViewItemHeaderPadding" ] = new Thickness( 12, 0, 12, 0 );
			} else {
				this.Resources.Remove( "TabViewItemHeaderPadding" );
			}
			foreach( KeyValuePair<string, EntryTableView> pair in this._tables ) {
				if( s_builtInDefs.TryGetValue( pair.Key, out BuiltInTableTabDef? def ) ) {
					this.PopulateColumns( def, pair.Value );
				}
			}
			foreach( KeyValuePair<string, UIElement> pair in this._customViews ) {
				if( this._customProviders.TryGetValue( pair.Key, out IInspectorTabViewProvider? provider ) ) {
					provider.ApplyLayout( pair.Value, value );
				}
			}
		}
	}

	public bool AllowMultiSelectChildren {
		get;
		set {
			field = value;
			if( this.ChildrenTable is { } table ) {
				table.SelectionMode = value ? ListViewSelectionMode.Extended : ListViewSelectionMode.Single;
			}
		}
	}

	/// <summary>
	/// Wires this inspector onto reactive <see cref="IInspectorTabReader"/> tabs, multi-registered
	/// <see cref="IInspectorTabViewProvider"/> bodies, and per-tab context menus.
	/// </summary>
	public IDisposable Configure(
		IEditionServiceProvider services,
		Func<string, FlyoutBase?>? contextMenuResolver = null,
		string? initialTabId = null )
	{
		ArgumentNullException.ThrowIfNull( services );
		this.Detach();

		this._services = services;
		this._tabReader = services.InspectorTabs;
		this._contextMenuResolver = contextMenuResolver;
		this._configured = true;

		this._customProviders.Clear();
		IReadOnlyList<IInspectorTabViewProvider> providers = services.GetAll<IInspectorTabViewProvider>();
		for( int i = 0; i < providers.Count; i++ ) {
			this._customProviders[ providers[ i ].TabId ] = providers[ i ];
		}

		Action<SlotChangeEvent> onTabsChanged = _ => UiDispatcher.RunOrPost( () => this.RebuildFromReader( this.SelectedTabName ) );
		this._tabReader.TabsChanged += onTabsChanged;
		this._tabScope.Add( () => this._tabReader.TabsChanged -= onTabsChanged );

		this.RebuildFromReader( initialTabId ?? this.SelectedTabName );
		return DisposeAction.Create( this.Detach );
	}

	/// <summary>Detaches reactive slot subscriptions and per-view event handlers cleanly.</summary>
	public void Detach()
	{
		Interlocked.Increment( ref this._refreshGeneration );
		CtsHelper.CancelAndDispose( ref this._refreshCts );
		this._tabScope.Clear();
		this._viewScope.Clear();
		this._whereUsedAllVersionsToggle = null;
		this._tables.Clear();
		this._customViews.Clear();
		this._configured = false;
	}

	/// <summary>Refreshes visibility of conditional tabs and updates custom <see cref="IInspectorTabViewProvider"/> bodies.</summary>
	public async Task RefreshActiveTabAsync( EntryRow? selectedEntry, CancellationToken ct = default )
	{
		long generation = Interlocked.Increment( ref this._refreshGeneration );
		CancellationTokenSource selectionCts = CtsHelper.Replace( ref this._refreshCts );
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( selectionCts.Token, ct );
		CancellationToken token = linkedCts.Token;

		this._currentEntry = selectedEntry;
		this.RefreshTabVisibility( selectedEntry );

		string? tabId = this.SelectedTabName;
		if( string.IsNullOrWhiteSpace( tabId )
			|| token.IsCancellationRequested
			|| Volatile.Read( ref this._refreshGeneration ) != generation ) {
			return;
		}
		if( this._customProviders.TryGetValue( tabId, out IInspectorTabViewProvider? provider ) ) {
			UIElement? view = this.EnsureCustomTabLoaded( tabId, provider );
			if( view is not null ) {
				try {
					await provider.RefreshAsync( view, selectedEntry, token );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				} catch( Exception ex ) when( Volatile.Read( ref this._refreshGeneration ) == generation ) {
					HackLogger.Warn( nameof( EntryDetailTabs ), $"Custom inspector tab '{tabId}' refresh failed: {ex.Message}", ex );
				} catch( Exception ) {
				}
			}
		}
	}

	/// <summary>Clears all realized custom <see cref="IInspectorTabViewProvider"/> views.</summary>
	public void ClearCustomViews()
	{
		Interlocked.Increment( ref this._refreshGeneration );
		CtsHelper.CancelAndDispose( ref this._refreshCts );
		this._currentEntry = null;
		foreach( KeyValuePair<string, UIElement> pair in this._customViews ) {
			if( this._customProviders.TryGetValue( pair.Key, out IInspectorTabViewProvider? provider ) ) {
				provider.Clear( pair.Value );
			}
		}
	}

	public EntryTableView? EnsureTabLoaded( string? tabName )
	{
		if( string.IsNullOrWhiteSpace( tabName ) ) {
			return null;
		}
		if( this._customProviders.TryGetValue( tabName, out IInspectorTabViewProvider? customProvider ) ) {
			UIElement? custom = this.EnsureCustomTabLoaded( tabName, customProvider );
			return custom as EntryTableView;
		}
		if( this._tables.TryGetValue( tabName, out EntryTableView? existing ) ) {
			return existing;
		}
		if( !s_builtInDefs.TryGetValue( tabName, out BuiltInTableTabDef? def ) ) {
			return null;
		}
		TabViewItem? tabItem = this.FindTabItem( tabName );
		if( tabItem is null ) {
			return null;
		}

		EntryTableView table = new()
		{
			Name = def.TableName,
			CanSortColumns = def.CanSort,
			UseAlternatingRowColors = def.UseAlternatingRowColors,
			SelectionMode = def.TabId == PdmConstants.ChildTab && this.AllowMultiSelectChildren
				? ListViewSelectionMode.Extended
				: ListViewSelectionMode.Single,
		};
		if( Application.Current.Resources.TryGetValue( "HackReadOnlyEntryTableStyle", out object? s ) && s is Style style ) {
			table.Style = style;
		}

		FlyoutBase? flyout = this._contextMenuResolver?.Invoke( def.TabId )
			?? ( def.TabId == PdmConstants.HistoryTab ? this.HistoryContextFlyout : null );
		if( flyout is not null ) {
			table.ContextFlyout = flyout;
		}

		EventHandler<TableViewSortingEventArgs> sortHandler = ( _, e ) => this.HandleDetailTableSorting( def.TabId, table, e );
		table.Sorting += sortHandler;
		this._viewScope.Add( () => table.Sorting -= sortHandler );

		this.PopulateColumns( def, table );
		if( this.DetailSource is { } store ) {
			table.ItemsSource = def.Items( store );
		}

		this._tables[ tabName ] = table;
		if( tabItem.Content is Grid host ) {
			host.Children.Clear();
			host.RowDefinitions.Clear();
			if( def.TabId == PdmConstants.ParentTab ) {
				host.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
				host.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
				CheckBox toggle = this.CreateWhereUsedAllVersionsToggle();
				Grid.SetRow( toggle, 0 );
				host.Children.Add( toggle );
				Grid.SetRow( table, 1 );
				host.Children.Add( table );
			} else {
				host.Children.Add( table );
			}
		} else {
			tabItem.Content = table;
		}

		this.TableRealized?.Invoke( tabName, table );
		return table;
	}

	public void SelectTab( TabViewItem? item, bool notify = true )
	{
		if( item is null ) {
			return;
		}
		string? tabId = item.Tag as string ?? item.Name;
		_ = this.EnsureTabLoaded( tabId );
		if( notify ) {
			this.SelectedItem = item;
		} else {
			UiGuards.RunSuppressed( ref this._suppressSelectionChanged, () => this.SelectedItem = item );
		}
	}

	public bool SelectTabByName( string? tabName, bool notify = false )
	{
		return this.SelectMatching(
			t => string.Equals( t.Tag as string ?? t.Name, tabName, StringComparison.OrdinalIgnoreCase ),
			notify );
	}

	public bool SelectTabByHeader( string header, bool notify = true )
	{
		return this.SelectMatching( t => string.Equals( t.Header as string, header, StringComparison.Ordinal ), notify );
	}

	public bool SelectTabByIndex( int index, bool notify = false )
	{
		if( index < 0 || index >= this.TabItems.Count || this.TabItems[ index ] is not TabViewItem item ) {
			return false;
		}
		this.SelectTab( item, notify );
		return true;
	}

	private UIElement? EnsureCustomTabLoaded( string tabId, IInspectorTabViewProvider provider )
	{
		if( this._customViews.TryGetValue( tabId, out UIElement? existing ) ) {
			return existing;
		}
		if( this._services is null || this.FindTabItem( tabId ) is not { } tabItem ) {
			return null;
		}

		InspectorTabViewContext ctx = new(
			tabId,
			this._currentEntry,
			this.CompactLayout,
			this.AllowMultiSelectChildren,
			this._services );
		UIElement created = provider.CreateView( ctx );
		if( created is FrameworkElement fe && this._contextMenuResolver?.Invoke( tabId ) is { } flyout ) {
			fe.ContextFlyout = flyout;
		}

		this._customViews[ tabId ] = created;
		if( tabItem.Content is Grid host ) {
			host.Children.Clear();
			host.RowDefinitions.Clear();
			host.Children.Add( created );
		} else {
			tabItem.Content = created;
		}

		if( created is EntryTableView table ) {
			this._tables[ tabId ] = table;
			this.TableRealized?.Invoke( tabId, table );
		}
		return created;
	}

	private void RebuildDefaultTabs()
	{
		this._viewScope.Clear();
		this._tables.Clear();
		this._customViews.Clear();
		this.TabItems.Clear();

		foreach( BuiltInTableTabDef def in s_builtInDefs.Values ) {
			this.TabItems.Add( new TabViewItem {
				Name = def.TabId,
				Tag = def.TabId,
				Header = def.Header,
				IsClosable = false,
				Content = new Grid(),
			} );
		}
	}

	private void RebuildFromReader( string? preferredTabId )
	{
		if( !this._configured || this._tabReader is null ) {
			return;
		}

		IReadOnlyList<InspectorTabContribution> tabs = this._tabReader.GetTabs();
		if( tabs.Count == 0 ) {
			this.RebuildDefaultTabs();
			return;
		}

		UiGuards.RunSuppressed( ref this._suppressSelectionChanged, () => {
			this._viewScope.Clear();
			this._tables.Clear();
			this._customViews.Clear();
			this._whereUsedAllVersionsToggle = null;
			this.TabItems.Clear();

			for( int i = 0; i < tabs.Count; i++ ) {
				InspectorTabContribution spec = tabs[ i ];
				bool visible = spec.IsVisible is null || spec.IsVisible( this._currentEntry );
				TabViewItem item = new()
				{
					Name = spec.TabId,
					Tag = spec.TabId,
					Header = spec.Header,
					IconSource = SlotIconFactory.CreateIconSource( spec.IconKey ),
					IsClosable = false,
					Content = new Grid(),
					Visibility = visible.ToVisibility(),
				};
				this.TabItems.Add( item );
			}

			TabViewItem? target = !string.IsNullOrWhiteSpace( preferredTabId )
				? this.FindTabItem( preferredTabId )
				: null;
			if( target is null || target.Visibility != Visibility.Visible ) {
				target = this.TabItems.OfType<TabViewItem>().FirstOrDefault( static t => t.Visibility == Visibility.Visible );
			}
			if( target is not null ) {
				this.SelectedItem = target;
				_ = this.EnsureTabLoaded( target.Tag as string ?? target.Name );
			}
		} );
	}

	private void RefreshTabVisibility( EntryRow? entry )
	{
		if( this._tabReader is null ) {
			return;
		}
		IReadOnlyList<InspectorTabContribution> specs = this._tabReader.GetTabs();
		for( int i = 0; i < specs.Count; i++ ) {
			InspectorTabContribution spec = specs[ i ];
			if( this.FindTabItem( spec.TabId ) is { } item ) {
				bool visible = spec.IsVisible is null || spec.IsVisible( entry );
				item.Visibility = visible.ToVisibility();
			}
		}

		if( this.SelectedTabItem is { Visibility: Visibility.Visible } ) {
			return;
		}
		TabViewItem? fallback = this.TabItems.OfType<TabViewItem>().FirstOrDefault( static t => t.Visibility == Visibility.Visible );
		if( fallback is not null ) {
			this.SelectTab( fallback, notify: true );
		}
	}

	private TabViewItem? FindTabItem( string tabId )
	{
		for( int i = 0; i < this.TabItems.Count; i++ ) {
			if( this.TabItems[ i ] is TabViewItem item
				&& string.Equals( item.Tag as string ?? item.Name, tabId, StringComparison.OrdinalIgnoreCase ) ) {
				return item;
			}
		}
		return null;
	}

	private bool SelectMatching( Func<TabViewItem, bool> match, bool notify )
	{
		if( this.TabItems.OfType<TabViewItem>().FirstOrDefault( match ) is not { } item ) {
			return false;
		}
		this.SelectTab( item, notify );
		return true;
	}

	private void OnSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		TabViewItem? selected = this.SelectedTabItem;
		string? tabId = selected?.Tag as string ?? selected?.Name;
		_ = this.EnsureTabLoaded( tabId );
		if( !this._suppressSelectionChanged ) {
			this.TabSelectionChanged?.Invoke( tabId, e.AddedItems.Count > 0 );
		}
	}

	private CheckBox CreateWhereUsedAllVersionsToggle()
	{
		CheckBox toggle = new()
		{
			Name = "WhereUsedAllVersionsToggle",
			Content = "All versions",
			MinWidth = 0,
			Margin = new Thickness( 8, 2, 8, 2 ),
			HorizontalAlignment = HorizontalAlignment.Left,
			IsChecked = this._whereUsedAllVersions,
		};
		ToolTipService.SetToolTip(
			toggle,
			"Include parent assemblies referencing any historical version of this file" );
		toggle.Checked += this.OnWhereUsedAllVersionsToggleChanged;
		toggle.Unchecked += this.OnWhereUsedAllVersionsToggleChanged;
		this._viewScope.Add( () => {
			toggle.Checked -= this.OnWhereUsedAllVersionsToggleChanged;
			toggle.Unchecked -= this.OnWhereUsedAllVersionsToggleChanged;
		} );
		this._whereUsedAllVersionsToggle = toggle;
		return toggle;
	}

	private void OnWhereUsedAllVersionsToggleChanged( object sender, RoutedEventArgs e )
	{
		if( this._suppressWhereUsedToggle || sender is not CheckBox toggle ) {
			return;
		}
		this.WhereUsedAllVersions = toggle.IsChecked == true;
	}

	private void HandleDetailTableSorting( string tabName, EntryTableView table, TableViewSortingEventArgs e )
	{
		e.Handled = true;
		if( !e.Column.CanSort || string.IsNullOrEmpty( e.Column.SortMemberPath ) || this.DetailSource is not { } store ) {
			return;
		}

		foreach( TableViewColumn column in table.Columns ) {
			if( !ReferenceEquals( column, e.Column ) ) {
				column.SortDirection = null;
			}
		}
		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
		this._activeSorts[ tabName ] = (e.Column.SortMemberPath, descending);
		_ = store.SortTab( tabName, e.Column.SortMemberPath, descending );
	}

	private void PopulateColumns( BuiltInTableTabDef def, EntryTableView table )
	{
		bool compact = this.CompactLayout;
		TableColumnSpec[] resolved = new TableColumnSpec[ def.Columns.Length ];
		for( int i = 0; i < def.Columns.Length; i++ ) {
			resolved[ i ] = def.Columns[ i ].ToSpec( compact, def.CanSort );
		}
		TableColumns.Populate( table, null, resolved );
		if( this._activeSorts.TryGetValue( def.TabId, out (string Field, bool Descending) activeSort ) ) {
			foreach( TableViewColumn column in table.Columns ) {
				column.SortDirection = string.Equals( column.SortMemberPath, activeSort.Field, StringComparison.Ordinal )
					? ( activeSort.Descending ? SortDirection.Descending : SortDirection.Ascending )
					: null;
			}
		}
	}

	private static Dictionary<string, BuiltInTableTabDef> CreateBuiltInDefs()
	{
		BuiltInTableTabDef[] defs =
		[
			new( PdmConstants.HistoryTab, "History", "OdooHistory", static s => s.History,
			[
				new( "Version", "HistoryVersionCellTemplate", nameof( HistoryRow.Version ), 95, 80 ),
				new( "Mod User", "HistoryModUserCellTemplate", nameof( HistoryRow.ModUser ), 135, 96 ),
				new( "Mod Date", "HistoryModDateCellTemplate", nameof( HistoryRow.ModDate ), 180, 172 ),
				new( "Size", "HistorySizeCellTemplate", nameof( HistoryRow.Size ), 105, 80 ),
				new( "Rel Date", "HistoryRelDateCellTemplate", nameof( HistoryRow.RelDate ), 0, 0, 115, 88 ),
			] ),
			new( PdmConstants.ParentTab, "Where Used", "OdooParents", static s => s.Parents,
			[
				new( "Version", "ParentVersionCellTemplate", nameof( ParentRow.Version ), 95 ),
				new( "Name", "ParentNameCellTemplate", nameof( ParentRow.Name ), 220, 200 ),
				new( "Folder Path", "ParentPathCellTemplate", nameof( ParentRow.BasePath ) ),
			] ),
			new( PdmConstants.ChildTab, "Dependents", "OdooChildren", static s => s.Children,
			[
				new( "Version", "ChildVersionCellTemplate", nameof( ChildrenRow.Version ), 95 ),
				new( "Name", "ChildNameCellTemplate", nameof( ChildrenRow.Name ), 220, 200 ),
				new( "Folder Path", "ChildPathCellTemplate", nameof( ChildrenRow.BasePath ) ),
			] ),
			new( PdmConstants.PropertiesTab, "Properties", "OdooPropertiesTable", static s => s.Properties,
			[
				new( "Version", "PropertyVersionCellTemplate", nameof( PropertiesRow.Version ), 95 ),
				new( "Property", "PropertyNameCellTemplate", nameof( PropertiesRow.Name ), 160, 150 ),
				new( "Configuration", "PropertyConfigurationCellTemplate", nameof( PropertiesRow.Configuration ), 150, 140 ),
				new( "Type", "PropertyTypeCellTemplate", nameof( PropertiesRow.Type ), 95 ),
				new( "Value", "PropertyValueCellTemplate", nameof( PropertiesRow.ValueData ) ),
			] ),
			new( PdmConstants.InfoTab, "Info", "OdooInfoTable", static s => s.Versions,
			[
				new( "Version Id", "VersionIdCellTemplate", nameof( VersionRow.Id ), 105 ),
				new( "File Size", "VersionFileSizeCellTemplate", nameof( VersionRow.FileSize ), 105 ),
				new( "Directory Id", "VersionDirectoryIdCellTemplate", nameof( VersionRow.DirectoryId ), 115 ),
				new( "Node Id", "VersionNodeIdCellTemplate", nameof( VersionRow.NodeId ), 95 ),
				new( "Entry Id", "VersionEntryIdCellTemplate", nameof( VersionRow.EntryId ), 95 ),
				new( "Attachment Id", "VersionAttachmentIdCellTemplate", nameof( VersionRow.AttachmentId ), 125 ),
				new( "Modify Date", "VersionModifyDateCellTemplate", nameof( VersionRow.ModifyDate ), 180 ),
				new( "Checksum", "VersionChecksumCellTemplate", nameof( VersionRow.Checksum ), 180 ),
				new( "Odoo Complete Path", "VersionOdooPathCellTemplate", nameof( VersionRow.OdooCompletePath ), 260 ),
			], UseAlternatingRowColors: false ),
		];

		Dictionary<string, BuiltInTableTabDef> map = new( defs.Length, StringComparer.Ordinal );
		for( int i = 0; i < defs.Length; i++ ) {
			map[ defs[ i ].TabId ] = defs[ i ];
		}
		return map;
	}
}