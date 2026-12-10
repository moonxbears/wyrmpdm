using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>
/// Reusable five-tab entry detail inspector (History, Where Used, Dependents, Properties, Info)
/// with lazy per-tab table creation and shared declarative column specs.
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
		public TableColumnSpec ToSpec( bool compact, bool canSort ) => new(
			Header,
			TemplateKey,
			compact && CompactWidth >= 0 ? CompactWidth : Width,
			compact && CompactMinWidth >= 0 ? CompactMinWidth : MinWidth,
			SortMemberPath: SortMemberPath,
			CanSort: canSort );
	}

	private sealed record TabSpec(
		string Name,
		string Header,
		string TableName,
		Func<EntryDetailStore, object> Items,
		DetailCol[] Columns,
		bool CanSort = true,
		bool UseAlternatingRowColors = true );

	private static readonly TabSpec[] Specs =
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

	private readonly Dictionary<string, EntryTableView> _tables = new( StringComparer.Ordinal );
	private readonly Dictionary<string, (string Field, bool Descending)> _activeSorts = new( StringComparer.Ordinal );
	private CheckBox? _whereUsedAllVersionsToggle;
	private bool _whereUsedAllVersions;
	private bool _suppressSelectionChanged;
	private bool _suppressWhereUsedToggle;

	public EntryDetailTabs()
	{
		VerticalAlignment = VerticalAlignment.Stretch;
		IsAddTabButtonVisible = false;
		TabWidthMode = TabViewWidthMode.SizeToContent;
		if( Application.Current.Resources.TryGetValue( "HackSecondaryTabForegroundSelectedBrush", out object? brush ) )
			Resources[ "TabViewItemHeaderForegroundSelected" ] = brush;
		foreach( TabSpec spec in Specs )
		{
			TabItems.Add( new TabViewItem
			{
				Name = spec.Name,
				Header = spec.Header,
				IsClosable = false,
				Content = new Grid(),
			} );
		}
		SelectionChanged += OnSelectionChanged;
	}

	public event Action<string?, bool>? TabSelectionChanged;
	public event Action<string, EntryTableView>? TableRealized;
	public event Action<bool>? WhereUsedAllVersionsChanged;

	public TabViewItem HistoryTabItem => (TabViewItem)TabItems[ 0 ];
	public TabViewItem? SelectedTabItem => SelectedItem as TabViewItem;
	public string? SelectedTabName => SelectedTabItem?.Name;
	public EntryTableView? HistoryTable => _tables.GetValueOrDefault( PdmConstants.HistoryTab );
	public EntryTableView? ParentsTable => _tables.GetValueOrDefault( PdmConstants.ParentTab );
	public EntryTableView? ChildrenTable => _tables.GetValueOrDefault( PdmConstants.ChildTab );

	public bool WhereUsedAllVersions
	{
		get => _whereUsedAllVersions;
		set
		{
			if( _whereUsedAllVersions == value )
				return;
			_whereUsedAllVersions = value;
			if( _whereUsedAllVersionsToggle is { } toggle && toggle.IsChecked != value )
				UiGuards.RunSuppressed( ref _suppressWhereUsedToggle, () => toggle.IsChecked = value );
			DetailSource?.SetWhereUsedAllVersions( value );
			WhereUsedAllVersionsChanged?.Invoke( value );
		}
	}

	public EntryDetailStore? DetailSource
	{
		get;
		set
		{
			field = value;
			value?.SetWhereUsedAllVersions( _whereUsedAllVersions );
			foreach( KeyValuePair<string, EntryTableView> pair in _tables )
				pair.Value.ItemsSource = value is { } store ? Specs[ FindSpecIndex( pair.Key ) ].Items( store ) : null;
		}
	}

	public FlyoutBase? HistoryContextFlyout
	{
		get;
		set
		{
			field = value;
			if( HistoryTable is { } table )
				table.ContextFlyout = value;
		}
	}

	public bool CompactLayout
	{
		get;
		set
		{
			if( field == value )
				return;
			field = value;
			if( value )
				Resources[ "TabViewItemHeaderPadding" ] = new Thickness( 12, 0, 12, 0 );
			else
				Resources.Remove( "TabViewItemHeaderPadding" );
			foreach( var (name, table) in _tables )
				PopulateColumns( Specs[ FindSpecIndex( name ) ], table );
		}
	}

	public bool AllowMultiSelectChildren
	{
		get;
		set
		{
			field = value;
			if( ChildrenTable is { } table )
				table.SelectionMode = value ? ListViewSelectionMode.Extended : ListViewSelectionMode.Single;
		}
	}

	public EntryTableView? EnsureTabLoaded( string? tabName )
	{
		int idx = tabName is null ? -1 : FindSpecIndex( tabName );
		if( idx < 0 )
			return null;
		if( _tables.TryGetValue( tabName!, out EntryTableView? existing ) )
			return existing;

		TabSpec spec = Specs[ idx ];
		EntryTableView table = new()
		{
			Name = spec.TableName,
			CanSortColumns = spec.CanSort,
			UseAlternatingRowColors = spec.UseAlternatingRowColors,
			SelectionMode = spec.Name == PdmConstants.ChildTab && AllowMultiSelectChildren
				? ListViewSelectionMode.Extended
				: ListViewSelectionMode.Single,
		};
		if( Application.Current.Resources.TryGetValue( "HackReadOnlyEntryTableStyle", out object? s ) && s is Style style )
			table.Style = style;
		if( spec.Name == PdmConstants.HistoryTab )
			table.ContextFlyout = HistoryContextFlyout;
		table.Sorting += ( _, e ) => HandleDetailTableSorting( spec.Name, table, e );
		PopulateColumns( spec, table );
		if( DetailSource is { } store )
			table.ItemsSource = spec.Items( store );

		_tables[ tabName! ] = table;
		if( TabItems[ idx ] is TabViewItem { Content: Grid host } )
		{
			if( spec.Name == PdmConstants.ParentTab )
			{
				host.RowDefinitions.Clear();
				host.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
				host.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
				CheckBox toggle = CreateWhereUsedAllVersionsToggle();
				Grid.SetRow( toggle, 0 );
				host.Children.Add( toggle );
				Grid.SetRow( table, 1 );
				host.Children.Add( table );
			}
			else
			{
				host.Children.Add( table );
			}
		}
		else
		{
			( (TabViewItem)TabItems[ idx ] ).Content = table;
		}
		TableRealized?.Invoke( tabName!, table );
		return table;
	}

	public void SelectTab( TabViewItem? item, bool notify = true )
	{
		if( item is null )
			return;
		EnsureTabLoaded( item.Name );
		if( notify )
			SelectedItem = item;
		else
			UiGuards.RunSuppressed( ref _suppressSelectionChanged, () => SelectedItem = item );
	}

	public bool SelectTabByName( string? tabName, bool notify = false )
		=> SelectMatching( t => t.Name == tabName, notify );

	public bool SelectTabByHeader( string header, bool notify = true )
		=> SelectMatching( t => t.Header as string == header, notify );

	public bool SelectTabByIndex( int index, bool notify = false )
	{
		if( index < 0 || index >= TabItems.Count || TabItems[ index ] is not TabViewItem item )
			return false;
		SelectTab( item, notify );
		return true;
	}

	private bool SelectMatching( Func<TabViewItem, bool> match, bool notify )
	{
		if( TabItems.OfType<TabViewItem>().FirstOrDefault( match ) is not { } item )
			return false;
		SelectTab( item, notify );
		return true;
	}

	private void OnSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		TabViewItem? selected = SelectedTabItem;
		EnsureTabLoaded( selected?.Name );
		if( !_suppressSelectionChanged )
			TabSelectionChanged?.Invoke( selected?.Name, e.AddedItems.Count > 0 );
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
			IsChecked = _whereUsedAllVersions,
		};
		ToolTipService.SetToolTip(
			toggle,
			"Include parent assemblies referencing any historical version of this file" );
		toggle.Checked += OnWhereUsedAllVersionsToggleChanged;
		toggle.Unchecked += OnWhereUsedAllVersionsToggleChanged;
		_whereUsedAllVersionsToggle = toggle;
		return toggle;
	}

	private void OnWhereUsedAllVersionsToggleChanged( object sender, RoutedEventArgs e )
	{
		if( _suppressWhereUsedToggle || sender is not CheckBox toggle )
			return;
		WhereUsedAllVersions = toggle.IsChecked == true;
	}

	private void HandleDetailTableSorting( string tabName, EntryTableView table, TableViewSortingEventArgs e )
	{
		e.Handled = true;
		if( !e.Column.CanSort || string.IsNullOrEmpty( e.Column.SortMemberPath ) || DetailSource is not { } store )
			return;

		foreach( TableViewColumn column in table.Columns )
		{
			if( !ReferenceEquals( column, e.Column ) )
				column.SortDirection = null;
		}
		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
		_activeSorts[ tabName ] = ( e.Column.SortMemberPath, descending );
		store.SortTab( tabName, e.Column.SortMemberPath, descending );
	}

	private void PopulateColumns( TabSpec spec, EntryTableView table )
	{
		bool compact = CompactLayout;
		TableColumnSpec[] resolved = new TableColumnSpec[ spec.Columns.Length ];
		for( int i = 0; i < spec.Columns.Length; i++ )
			resolved[ i ] = spec.Columns[ i ].ToSpec( compact, spec.CanSort );
		TableColumns.Populate( table, null, resolved );
		if( _activeSorts.TryGetValue( spec.Name, out (string Field, bool Descending) activeSort ) )
		{
			foreach( TableViewColumn column in table.Columns )
			{
				column.SortDirection = string.Equals( column.SortMemberPath, activeSort.Field, StringComparison.Ordinal )
					? ( activeSort.Descending ? SortDirection.Descending : SortDirection.Ascending )
					: null;
			}
		}
	}

	private static int FindSpecIndex( string tabName )
		=> Array.FindIndex( Specs, s => s.Name == tabName );
}
