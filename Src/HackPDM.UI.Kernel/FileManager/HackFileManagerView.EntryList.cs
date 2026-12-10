using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const int GroupedInitialSeedCount = 16;
	private const int GroupedSliceSize = 24;
	private const int GroupedSliceBudgetMs = 4;
	private const int SelectionDetailsDebounceMs = 50;

	private readonly RangeObservableCollection<object> _groupedItems = [];
	private readonly HashSet<string> _collapsedGroupKeys = new( StringComparer.Ordinal );
	private readonly HashSet<string> _expandedGroupKeys = new( StringComparer.Ordinal );
	private readonly List<(TableViewColumn Column, long Token)> _columnWidthCallbacks = [];
	private readonly HashSet<Control> _realizedGroupedContainers = [];
	private readonly Dictionary<string, int> _groupedColIndexByProperty = new( StringComparer.Ordinal );
	private IReadOnlyList<GroupedColumnLayoutItem> _groupedColumnLayout = ColumnRules.ResolveGroupedColumns( savedColumns: null );
	private HashSet<EntryRow> _alternateGroupedRows = new( ReferenceEqualityComparer.Instance );
	private List<EntryGroupHeader> _groups = [];
	private bool? _groupDefaultCollapsed;
	private bool _syncingGroupedSelection;
	private bool _suppressEntrySelectionSync;
	private bool _pendingHeaderToggle;
	private bool _applyingColumns;
	private bool _syncingGroupedColumns;
	private bool _columnTrackingAttached;
	private bool _groupedColumnsSubscribed;
	private bool _groupByFlyoutHooksAttached;
	private int _groupedUserSelectionVersion;
	private CancellationTokenSource? _groupingCts;
	private DispatcherQueueTimer? _selectionDetailsTimer;
	private EntryRow? _pendingDetailEntry;
	private bool _hasPendingDetailEntry;
#if !WINDOWS
	private bool _groupedListWired;
	private Task? _groupingTask;
	private Task? _flatSyncTask;
#endif

	private bool IsUsingGroupedList => GroupedEntryContainer?.Visibility == Visibility.Visible;

	private Task? CurrentGroupingTask
	{
		get
		{
#if !WINDOWS
			return _groupingTask;
#else
			return null;
#endif
		}
	}

	private static EntryRow? SingleOrNull( IReadOnlyList<EntryRow> rows ) => rows.Count == 1 ? rows[ 0 ] : null;

#if !WINDOWS
	private bool EnsureGroupedListLoaded()
	{
		ViewModel.IsGroupedListLoaded = true;
		EnsureFound( GroupedEntryContainer, nameof( GroupedEntryContainer ) );
		if( GroupedEntryContainer is null || GroupedEntryList is null )
			return false;
		if( _groupedListWired )
			return true;
		_groupedListWired = true;
		GroupedEntryList.ItemsSource = _groupedItems;
		GroupedEntryList.SelectionChanged += ( _, e ) => HandleGroupedSelectionChanged( e );
		GroupedEntryList.ItemClick += ( _, e ) => HandleGroupedItemClick( e );
		GroupedEntryList.DoubleTapped += ( _, e ) => HandleGroupedDoubleTapped( e );
		GroupedEntryList.RightTapped += ( _, e ) => HandleGroupedRightTapped( e );
		GroupedEntryList.ContainerContentChanging += GroupedEntryList_ContainerContentChanging;
		if( GroupByToolbarFlyout is { } toolbarFlyout )
			toolbarFlyout.Opening += OnGroupByFlyoutOpening;
		SyncGroupedColumnLayout();
		return true;
	}
#endif

	private void DisposeEntryList()
	{
		DetachColumns();
		_realizedGroupedContainers.Clear();
		_alternateGroupedRows.Clear();
		CtsHelper.CancelAndDispose( ref _groupingCts );
		CancelPendingSelectionDetails();
	}

	private void ScheduleSelectionDetails( EntryRow? entry )
	{
		if( _left )
			return;
		_pendingDetailEntry = entry;
		_hasPendingDetailEntry = true;
		if( DispatcherQueue is not { } queue )
		{
			_hasPendingDetailEntry = false;
			_ = ViewModel.ShowEntryDetailsAsync( entry );
			return;
		}
		if( _selectionDetailsTimer is null )
		{
			_selectionDetailsTimer = queue.CreateTimer();
			_selectionDetailsTimer.Interval = TimeSpan.FromMilliseconds( SelectionDetailsDebounceMs );
			_selectionDetailsTimer.IsRepeating = false;
			_selectionDetailsTimer.Tick += OnSelectionDetailsTimerTick;
		}
		_selectionDetailsTimer.Start();
	}

	private void OnSelectionDetailsTimerTick( DispatcherQueueTimer sender, object args )
	{
		if( _left || !_hasPendingDetailEntry )
			return;
		_hasPendingDetailEntry = false;
		EntryRow? entry = _pendingDetailEntry;
		_pendingDetailEntry = null;
		_ = ViewModel.ShowEntryDetailsAsync( entry );
	}

	private void CancelPendingSelectionDetails()
	{
		_hasPendingDetailEntry = false;
		_pendingDetailEntry = null;
		if( _selectionDetailsTimer is { } timer )
		{
			timer.Stop();
			timer.Tick -= OnSelectionDetailsTimerTick;
			_selectionDetailsTimer = null;
		}
	}

	private void AttachColumns()
	{
		if( !_groupedColumnsSubscribed )
		{
			RowSizing.GroupedColumnsChanged += OnGroupedColumnsChanged;
			_groupedColumnsSubscribed = true;
		}
		ApplyColumnSettings();
		SetGroupByFlyoutHooks( attach: true );
	}

	private void ApplyColumnSettings()
	{
		if( OdooEntryList is not { } table )
			return;

		OdooEntryColumns info = _configStore.GlobalData.ColumnsSettings;
		RowSizing.SetBaseFontSize( table, Math.Clamp( info.FontSize, DisplaySettings.MinListFont, DisplaySettings.MaxListFont ) );
		RowSizing.SetBaseHeight( table, Math.Clamp( info.RowHeight, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight ) );
		table.RowDetailsVisibilityMode = info.GroupCollapsed
			? TableViewRowDetailsVisibilityMode.VisibleWhenSelected
			: TableViewRowDetailsVisibilityMode.Collapsed;
#if WINDOWS
		table.DefaultGroupState = info.GroupCollapsed ? TableViewGroupState.Collapsed : TableViewGroupState.Expanded;
#endif

		bool migratedLegacyColumns = ColumnRules.MigrateLegacyColumns( info.Columns );

		UiGuards.RunSuppressed( ref _applyingColumns, () =>
		{
			Dictionary<string, OdooEntryColumnID?> defaults = new OdooEntryColumns().Columns;
			bool anyAuto = info.Columns.Values.Any( static c => c?.Column.AutoSize == true );
			foreach( TableViewColumn column in table.Columns )
			{
				if( column.SortMemberPath is not { } property )
					continue;

				ResolvedColumnSpec spec = ColumnRules.ResolveColumn(
					property,
					info.Columns.GetValueOrDefault( property ),
					defaults.GetValueOrDefault( property ) );
				bool autoSize = spec.AutoSize || ( !anyAuto && property == nameof( EntryRow.Name ) );

				column.Header = spec.Header;
				if( spec.DisplayIndex >= 0 )
					column.Order = spec.DisplayIndex;
				if( autoSize )
				{
					column.MinWidth = Math.Max( 180, spec.MinWidth );
					column.Width = new GridLength( 1, GridUnitType.Star );
				}
				else
				{
					RowSizing.SetColumnWidth( column, spec.Width );
				}

				long token = column.RegisterPropertyChangedCallback( TableViewColumn.WidthProperty, OnColumnWidthChanged );
				_columnWidthCallbacks.Add( (column, token) );
			}

			if( !_columnTrackingAttached )
			{
				table.ColumnReordered += OnColumnsReordered;
				_columnTrackingAttached = true;
			}
		} );

		SyncGroupedColumnLayout();

		if( migratedLegacyColumns )
			ViewModel.ScheduleSettingsSave();
	}

	private void SaveColumnSettings()
	{
		if( _applyingColumns || OdooEntryList is not { } table )
			return;

		Dictionary<string, OdooEntryColumnID?> map = _configStore.GlobalData.ColumnsSettings.Columns;
		for( int i = 0; i < table.Columns.Count; i++ )
		{
			TableViewColumn col = table.Columns[ i ];
			if( col.SortMemberPath is { Length: > 0 } property )
			{
				ColumnRules.SaveColumnState(
					map, property, col.Header?.ToString(), i, col.Order,
					col.Width.IsStar, col.Width.IsAbsolute, col.Width.Value, col.ActualWidth, col.MinWidth,
					RowSizing.NormalWidth );
			}
		}
	}

	private void DetachColumns()
	{
		if( _groupedColumnsSubscribed )
		{
			RowSizing.GroupedColumnsChanged -= OnGroupedColumnsChanged;
			_groupedColumnsSubscribed = false;
		}
		if( OdooEntryList is { } table && _columnTrackingAttached )
		{
			table.ColumnReordered -= OnColumnsReordered;
			_columnTrackingAttached = false;
		}
		SetGroupByFlyoutHooks( attach: false );
		foreach( (TableViewColumn col, long token) in _columnWidthCallbacks )
			col.UnregisterPropertyChangedCallback( TableViewColumn.WidthProperty, token );
		_columnWidthCallbacks.Clear();
	}

	private void SetGroupByFlyoutHooks( bool attach )
	{
		if( _groupByFlyoutHooksAttached == attach )
			return;
		_groupByFlyoutHooksAttached = attach;
		if( OdooEntryList?.ContextFlyout is MenuFlyout contextFlyout )
		{
			if( attach )
				contextFlyout.Opening += OnGroupByFlyoutOpening;
			else
				contextFlyout.Opening -= OnGroupByFlyoutOpening;
		}
		if( !attach && GroupByToolbarFlyout is { } toolbarFlyout )
			toolbarFlyout.Opening -= OnGroupByFlyoutOpening;
	}

	private void OnGroupByFlyoutOpening( object? sender, object e )
	{
		bool isToolbar = ReferenceEquals( sender, GroupByToolbarFlyout );
		if( !isToolbar )
		{
			ViewModel.RefreshCopyPathCommandState();
			UpdateEntryCopyPathTooltips();
		}
		IList<MenuFlyoutItemBase>? items = isToolbar
			? GroupByToolbarFlyout?.Items
			: EntryGroupBy?.Items;
		if( items is { Count: 0 } )
		{
			foreach( string field in EntryRowKeys.Names )
				items.Add( new MenuFlyoutItem { Text = field, Command = ViewModel.GroupByCommand, CommandParameter = field } );
		}
	}

	private void UpdateEntryCopyPathTooltips()
	{
		if( EntryCopyRelativePath is null || EntryCopyAbsolutePath is null )
			return;
		IReadOnlyList<EntryRow> selected = ViewModel.SelectedEntries;
		if( selected is [ EntryRow single ] )
		{
			IEnumerable<string?> breadcrumbNames = BreadcrumbPath.Select( static item => item.Name );
			ToolTipService.SetToolTip(
				EntryCopyRelativePath,
				PathCopyRules.ResolveEntryRelativePath( single, ViewModel.LastSelectedNodePath, breadcrumbNames ) );
			ToolTipService.SetToolTip(
				EntryCopyAbsolutePath,
				PathCopyRules.ResolveEntryAbsolutePath( single, ViewModel.LastSelectedNodePath, breadcrumbNames ) );
			return;
		}
		int count = selected.Count;
		ToolTipService.SetToolTip(
			EntryCopyRelativePath,
			count > 1 ? $"Copy relative paths for {count} selected entries" : null );
		ToolTipService.SetToolTip(
			EntryCopyAbsolutePath,
			count > 1 ? $"Copy absolute paths for {count} selected entries" : null );
	}

	private void OnColumnWidthChanged( DependencyObject sender, DependencyProperty dp ) => PersistColumnChanges();
	private void OnColumnsReordered( object? sender, TableViewColumnReorderedEventArgs e ) => PersistColumnChanges();

	private void PersistColumnChanges()
	{
		if( _applyingColumns || _left )
			return;
		SaveColumnSettings();
		SyncGroupedColumnLayout();
		ViewModel.ScheduleSettingsSave();
	}

	private void OnGroupedColumnsChanged()
	{
		if( _syncingGroupedColumns || _left )
			return;
		ApplyGroupedColumnVisuals();
	}

	private void SyncGroupedColumnLayout()
	{
		OdooEntryColumns info = _configStore.GlobalData.ColumnsSettings;
		IReadOnlyList<GroupedColumnLayoutItem> layout = ColumnRules.ResolveGroupedColumns( info.Columns );
		_groupedColumnLayout = layout;
		_groupedColIndexByProperty.Clear();
		for( int i = 0; i < layout.Count; i++ )
			_groupedColIndexByProperty[ layout[ i ].Property ] = layout[ i ].GridColumnIndex;

		UiGuards.RunSuppressed( ref _syncingGroupedColumns, () => RowSizing.ApplyGroupedColumns( layout ) );
		ApplyGroupedColumnVisuals();
		RestoreSortArrow();
	}

	private void ApplyGroupedColumnVisuals()
	{
		if( _groupedColumnLayout.Count == 0 )
			return;
		if( GroupedSortHeaderGrid is { } headerGrid )
			ApplyGroupedGridLayout( headerGrid );
		foreach( Control container in _realizedGroupedContainers )
			ApplyGroupedRowColumnLayout( container );
	}

	private bool ApplyGroupedRowColumnLayout( Control container )
	{
		int expectedCols = ColumnRules.DefaultGroupedColumnOrder.Count + 1;
		Grid? rowGrid = null;
		VisualTreeWalker.Walk( container, node =>
		{
			if( rowGrid is not null )
				return false;
			if( node is Grid g && g.ColumnDefinitions.Count == expectedCols )
			{
				rowGrid = g;
				return false;
			}
			return true;
		} );
		if( rowGrid is null )
			return false;

		StampDefaultGroupedCellTags( rowGrid );
		ApplyGroupedGridLayout( rowGrid );
		return true;
	}

	private void StampDefaultGroupedCellTags( Grid rowGrid )
	{
		IReadOnlyList<string> defaultOrder = ColumnRules.DefaultGroupedColumnOrder;
		foreach( UIElement child in rowGrid.Children )
		{
			if( child is not FrameworkElement fe )
				continue;
			if( fe.Tag is string existing && _groupedColIndexByProperty.ContainsKey( existing ) )
				continue;
			int col = Grid.GetColumn( fe );
			if( col >= 1 && col <= defaultOrder.Count )
				fe.Tag = defaultOrder[ col - 1 ];
		}
	}

	private void ApplyGroupedGridLayout( Grid grid )
	{
		if( grid.ColumnDefinitions.Count < _groupedColumnLayout.Count + 1 )
			return;

		double iconWidth = RowSizing.ComputeGroupedIconColumnWidth( RowSizing.Typography );
		grid.ColumnDefinitions[ 0 ].Width = new GridLength( iconWidth );
		for( int i = 0; i < _groupedColumnLayout.Count; i++ )
		{
			GroupedColumnLayoutItem item = _groupedColumnLayout[ i ];
			ColumnDefinition colDef = grid.ColumnDefinitions[ item.GridColumnIndex ];
			if( item.AutoSize )
			{
				colDef.MinWidth = Math.Max( 160, item.MinWidth );
				colDef.Width = new GridLength( 1, GridUnitType.Star );
			}
			else
			{
				colDef.MinWidth = 0;
				colDef.Width = new GridLength( RowSizing.ScaledColumnWidth( item.Width ) );
			}
		}

		foreach( UIElement child in grid.Children )
		{
			if( child is FrameworkElement { Tag: string prop } fe
				&& _groupedColIndexByProperty.TryGetValue( prop, out int targetCol )
				&& Grid.GetColumn( fe ) != targetCol )
			{
				Grid.SetColumn( fe, targetCol );
			}
		}
	}

	private void EntryTable_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container )
			return;
		if( !args.InRecycleQueue && args.Item is EntryRow entry && StatusBrushes.ForTableRow( entry.Status ) is { } brush )
		{
			if( !ReferenceEquals( container.Background, brush ) )
				container.Background = brush;
		}
		else if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue )
		{
			container.ClearValue( Control.BackgroundProperty );
		}
	}

	private void GroupedEntryList_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container )
			return;
		if( args.InRecycleQueue )
		{
			_realizedGroupedContainers.Remove( container );
			if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue )
				container.ClearValue( Control.BackgroundProperty );
			return;
		}
		_realizedGroupedContainers.Add( container );
		EntryRow? entryRow = args.Item as EntryRow;
		ApplyGroupedRowBackground( container, entryRow, EntryTableView.GetAlternateRowBrush( container ) );
		if( entryRow is not null && !ApplyGroupedRowColumnLayout( container ) )
			container.DispatcherQueue?.TryEnqueue( () => ApplyGroupedRowColumnLayout( container ) );
	}

	private void RefreshGroupedAlternateRows()
	{
		if( GroupedEntryList is null || _realizedGroupedContainers.Count == 0 )
			return;
		SolidColorBrush alternateBrush = EntryTableView.GetAlternateRowBrush( GroupedEntryList );
		foreach( Control container in _realizedGroupedContainers )
			ApplyGroupedRowBackground( container, GroupedEntryList.ItemFromContainer( container ) as EntryRow, alternateBrush );
	}

	private void ApplyGroupedRowBackground( Control container, EntryRow? row, SolidColorBrush alternateBrush )
	{
		if( row is not null && _alternateGroupedRows.Contains( row ) )
		{
			if( !ReferenceEquals( container.Background, alternateBrush ) )
				container.Background = alternateBrush;
		}
		else if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue )
		{
			container.ClearValue( Control.BackgroundProperty );
		}
	}

	private void OnLiveBatchApplying( bool applying ) => _suppressEntrySelectionSync = applying;

	private void OnGroupingChanged()
	{
#if WINDOWS
		EntryListGrouping.Apply( OdooEntryList, ViewModel.Entries, ViewModel.ActiveGroupKey );
#else
		bool showGrouped = ViewModel.ActiveGroupKey is not null;
		if( showGrouped && !EnsureGroupedListLoaded() )
			return;
		OdooEntryList.IsHitTestVisible = !showGrouped;
		OdooEntryList.Visibility = ( !showGrouped ).ToVisibility();
		if( GroupedEntryContainer is not null )
			GroupedEntryContainer.Visibility = showGrouped.ToVisibility();
		if( showGrouped )
		{
			ViewModel.ClearFlatEntries();
			RestoreSortArrow();
			_groupingTask = RebuildGroupedListAsync();
		}
		else
		{
			CtsHelper.CancelAndDispose( ref _groupingCts );
			_groups.Clear();
			_alternateGroupedRows.Clear();
			_realizedGroupedContainers.Clear();
			_groupedItems.ClearIfNonEmpty();
			RestoreSortArrow();
			if( ViewModel.FlatEntries.Count != ViewModel.Entries.Count )
				_flatSyncTask = SyncFlatViewAndSelectionAsync();
			else if( ViewModel.SelectedEntries.Count > 0 || OdooEntryList.SelectedItems.Count > 0 )
				OdooEntryList.SetSelectionBatch( ViewModel.SelectedEntries );
		}
#endif
	}

#if !WINDOWS
	private async Task SyncFlatViewAndSelectionAsync()
	{
		IReadOnlyList<EntryRow> selectedSnapshot = ViewModel.SelectedEntries;
		_suppressEntrySelectionSync = true;
		try
		{
			await ViewModel.SyncFlatEntriesSlicedAsync();
			if( !_left && ViewModel.ActiveGroupKey is null
				&& ( selectedSnapshot.Count > 0 || OdooEntryList.SelectedItems.Count > 0 ) )
			{
				OdooEntryList.SetSelectionBatch( selectedSnapshot );
			}
		}
		finally
		{
			_suppressEntrySelectionSync = false;
		}
	}
#endif

	private async Task RebuildGroupedListAsync()
	{
		if( _left )
			return;
		if( ViewModel.ActiveGroupKey is not { } groupKey )
		{
			CtsHelper.CancelAndDispose( ref _groupingCts );
			_groups.Clear();
			_alternateGroupedRows.Clear();
			_realizedGroupedContainers.Clear();
			_groupedItems.ClearIfNonEmpty();
			return;
		}

		var (_, linked, token) = CtsHelper.BeginLinked( ref _groupingCts, _leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested )
			return;

		List<EntryRow> entriesSnapshot = [ .. ViewModel.Entries ];
		HashSet<string> collapsedSnapshot = [ .. _collapsedGroupKeys ];
		HashSet<string> expandedSnapshot = [ .. _expandedGroupKeys ];
		bool defaultCollapsed = _groupDefaultCollapsed ?? _configStore.GlobalData.ColumnsSettings.GroupCollapsed;

		try
		{
			var builtResult = await Task.Run( () =>
			{
				if( token.IsCancellationRequested )
					return ((List<EntryGroupHeader> Groups, List<object> Flat, HashSet<EntryRow> AlternateRows)?)null;
				List<EntryGroupHeader> built = EntryListGrouping.BuildGroups(
					entriesSnapshot, groupKey, collapsedSnapshot, defaultCollapsed, expandedSnapshot );
				if( token.IsCancellationRequested )
					return null;
				return (built, EntryListGrouping.FlattenVisible( built ), EntryListGrouping.CollectAlternateRows( built ));
			} );

			if( builtResult is not var (groups, flat, alternateRows)
				|| _left
				|| token.IsCancellationRequested
				|| !ReferenceEquals( ViewModel.ActiveGroupKey, groupKey ) )
				return;

			_groups = groups;
			_alternateGroupedRows = alternateRows;
			int selectionVersionAtStart = _groupedUserSelectionVersion;
			HashSet<EntryRow> previousSelection = [ .. ViewModel.SelectedEntries ];

			bool completed = await _groupedItems.ReplaceSlicedAsync(
				flat, GroupedInitialSeedCount, GroupedSliceSize, GroupedSliceBudgetMs,
				shouldContinue: () => !_left && ViewModel.ActiveGroupKey is not null,
				setUpdateGuard: guard => _syncingGroupedSelection = guard,
				token: token );

			if( !completed || _left || token.IsCancellationRequested )
				return;
			if( _groupedUserSelectionVersion != selectionVersionAtStart )
				previousSelection = [ .. ViewModel.SelectedEntries ];
			RestoreGroupedSelectionAndDetails( previousSelection );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Grouping entries failed: {ex.Message}", ex );
		}
	}

	private void RefreshGroupedFlatList( IReadOnlyCollection<EntryRow>? selectionToKeep = null )
	{
		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? ViewModel.SelectedEntries ) ];
		WithSyncingGroupedSelection( () => _groupedItems.ReplaceAll( EntryListGrouping.FlattenVisible( _groups ) ) );
		RestoreGroupedSelectionAndDetails( previousSelection );
	}

	private void RestoreGroupedSelectionAndDetails( HashSet<EntryRow> previousSelection )
	{
		List<EntryRow> restored = [];
		WithSyncingGroupedSelection( () =>
		{
			ApplyGroupedSelectionIndices( previousSelection, restored );
			ViewModel.SelectedEntries = restored;
		} );

		if( previousSelection.Count != restored.Count || !previousSelection.SetEquals( restored ) )
			ScheduleSelectionDetails( SingleOrNull( restored ) );
	}

	private void CommitGroupedSelection( IReadOnlyList<EntryRow> rows, bool showDetails = true )
	{
		_groupedUserSelectionVersion++;
		ViewModel.SelectedEntries = rows;
		if( showDetails )
			ScheduleSelectionDetails( SingleOrNull( rows ) );
	}

	private void WithSyncingGroupedSelection( Action action )
		=> UiGuards.RunSuppressed( ref _syncingGroupedSelection, action );

	private void ApplyGroupedSelectionIndices( HashSet<EntryRow> targetSet, List<EntryRow> selectedOut )
	{
		if( GroupedEntryList is null )
			return;
		GroupedEntryList.SelectedItems.Clear();
		if( targetSet.Count == 0 )
			return;

#if WINDOWS
		List<int> matchedIndices = new( Math.Min( targetSet.Count, _groupedItems.Count ) );
#endif
		for( int i = 0; i < _groupedItems.Count; i++ )
		{
			if( _groupedItems[ i ] is EntryRow row && targetSet.Contains( row ) )
			{
#if WINDOWS
				matchedIndices.Add( i );
#endif
				selectedOut.Add( row );
			}
		}
		if( selectedOut.Count == 0 )
			return;

#if WINDOWS
		foreach( IndexRange range in SelectionRules.ComputeContiguousRanges( matchedIndices ) )
		{
			if( range.Length > 1 )
				GroupedEntryList.SelectRange( new ItemIndexRange( range.Start, (uint)range.Length ) );
			else
				GroupedEntryList.SelectedItems.Add( _groupedItems[ range.Start ] );
		}
#else
		for( int i = 0; i < selectedOut.Count; i++ )
			GroupedEntryList.SelectedItems.Add( selectedOut[ i ] );
#endif
	}

	private void SetGroupKeyState( EntryGroupHeader header, bool expanded )
	{
		header.IsExpanded = expanded;
		( expanded ? _collapsedGroupKeys : _expandedGroupKeys ).Remove( header.DisplayKey );
		( expanded ? _expandedGroupKeys : _collapsedGroupKeys ).Add( header.DisplayKey );
	}

	internal async Task SelectEntriesAsync( IReadOnlyList<EntryRow> rows )
	{
		CancelPendingSelectionDetails();
		if( OdooEntryList is null || ( IsUsingGroupedList && GroupedEntryList is null ) )
		{
			ViewModel.SelectedEntries = rows;
			await ViewModel.ShowEntryDetailsAsync( SingleOrNull( rows ) );
			return;
		}

		if( IsUsingGroupedList )
		{
#if !WINDOWS
			if( _groupingTask is { IsCompleted: false } pending )
				await pending;
#endif
			HashSet<EntryRow> targetSet = [ .. rows ];
			List<EntryRow> selected = new( rows.Count );
			WithSyncingGroupedSelection( () =>
			{
				ApplyGroupedSelectionIndices( targetSet, selected );
				CommitGroupedSelection( selected.Count > 0 ? selected : rows, showDetails: false );
			} );
		}
		else
		{
#if !WINDOWS
			if( _flatSyncTask is { IsCompleted: false } pendingFlat )
				await pendingFlat;
#endif
			OdooEntryList.SetSelectionBatch( rows );
			if( ViewModel.SelectedEntries.Count != rows.Count )
				ViewModel.SelectedEntries = rows;
		}
		await ViewModel.ShowEntryDetailsAsync( SingleOrNull( ViewModel.SelectedEntries ) );
	}

	private void SelectEntryRows( IReadOnlyList<EntryRow> rows, bool focus = false, bool scroll = true )
	{
		if( rows.Count == 0 )
			return;
		if( IsUsingGroupedList )
		{
			if( CurrentGroupingTask is { IsCompleted: false } )
			{
				CommitGroupedSelection( rows );
				return;
			}

			HashSet<EntryRow> targetSet = [ .. rows ];
			List<(bool IsExpanded, IReadOnlyList<EntryRow> Items)> descriptors = [ .. _groups.Select( static g => (g.IsExpanded, g.Items) ) ];
			List<int> toExpand = SelectionRules.FindGroupIndicesToExpand( descriptors, targetSet );
			for( int i = 0; i < toExpand.Count; i++ )
				SetGroupKeyState( _groups[ toExpand[ i ] ], expanded: true );

			if( toExpand.Count > 0 )
			{
				RefreshGroupedFlatList( rows );
			}
			else
			{
				List<EntryRow> selected = new( rows.Count );
				WithSyncingGroupedSelection( () => ApplyGroupedSelectionIndices( targetSet, selected ) );
				CommitGroupedSelection( selected, showDetails: false );
			}

			if( ViewModel.SelectedEntries is [ EntryRow single ] )
				ScheduleSelectionDetails( single );
			else if( toExpand.Count == 0 )
				ScheduleSelectionDetails( null );
			FocusAndScroll( GroupedEntryList, rows[ 0 ], focus, scroll );
			return;
		}

		OdooEntryList.SetSelectionBatch( rows );
		FocusAndScroll( OdooEntryList, rows[ 0 ], focus, scroll );
	}

	private static void FocusAndScroll( ListViewBase list, object item, bool focus, bool scroll )
	{
		if( focus )
			list.Focus( FocusState.Programmatic );
		if( scroll )
			list.ScrollIntoView( item );
	}

	private void HandleFlatSelectionChanged()
	{
		if( !OdooEntryList.IsUpdatingSelection && !_suppressEntrySelectionSync )
			SyncEntryListSelection();
	}

	private void SyncEntryListSelection()
	{
		if( _suppressEntrySelectionSync )
			return;
		List<EntryRow> selected = OdooEntryList.SelectedItems.ExtractSelected<EntryRow>();
		IReadOnlyList<EntryRow> previous = ViewModel.SelectedEntries;
		bool sameSingle = selected.Count == 1 && previous is [ { } prev ] && ReferenceEquals( selected[ 0 ], prev );
		bool bothEmpty = selected.Count == 0 && previous.Count == 0;
		ViewModel.SelectedEntries = selected;
		if( !sameSingle && !bothEmpty )
			ScheduleSelectionDetails( SingleOrNull( selected ) );
	}

	private void HandleEntrySorting( TableViewSortingEventArgs e )
	{
		e.Handled = true;
		if( !e.Column.CanSort )
			return;
		string? field = e.Column.SortMemberPath
			?? ( e.Column as TableViewBoundColumn )?.Binding?.Path?.Path
			?? e.Column.Header?.ToString();
		if( !EntryRowKeys.TryGetSortKey( field, out _ ) )
			return;

		foreach( TableViewColumn column in OdooEntryList.Columns )
		{
			if( column != e.Column )
				column.SortDirection = null;
		}
		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
		_ = ViewModel.SortEntriesAsync( field, descending );
	}

	private void GroupedSortColumn_Click( object sender, RoutedEventArgs e )
	{
		if( sender is not FrameworkElement { Tag: string field } )
			return;
		bool descending = ViewModel.EntrySort is var (currentField, currentDesc)
			&& string.Equals( currentField, field, StringComparison.Ordinal )
			&& !currentDesc;
		_ = ViewModel.SortEntriesAsync( field, descending );
		RestoreSortArrow();
	}

	private void RestoreSortArrow()
	{
		(string Field, bool Descending)? sort = ViewModel.EntrySort;
		if( sort is var (field, descending) )
		{
			foreach( TableViewColumn column in OdooEntryList.Columns )
				column.SortDirection = column.SortMemberPath == field
					? ( descending ? SortDirection.Descending : SortDirection.Ascending )
					: null;
		}
		if( GroupedSortHeaderGrid is null )
			return;
		Dictionary<string, OdooEntryColumnID?> savedColumns = _configStore.GlobalData.ColumnsSettings.Columns;
		foreach( UIElement child in GroupedSortHeaderGrid.Children )
		{
			if( child is not Button { Tag: string colField } btn )
				continue;
			string label = ColumnRules.ResolveColumnHeader( colField, savedColumns );
			bool active = sort is (string activeField, _) && string.Equals( activeField, colField, StringComparison.Ordinal );
			btn.Content = active ? $"{label} {( sort!.Value.Descending ? "▼" : "▲" )}" : label;
			btn.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
		}
	}

	private void HandleGroupedItemClick( ItemClickEventArgs e )
	{
		if( e.ClickedItem is not EntryGroupHeader header )
			return;

		List<EntryRow> keptSelection = [ .. ViewModel.SelectedEntries ];
		_pendingHeaderToggle = true;
		void ApplyToggle()
		{
			_pendingHeaderToggle = false;
			if( _left )
				return;
			SetGroupKeyState( header, !header.IsExpanded );
			RefreshGroupedFlatList( keptSelection );
		}

		if( DispatcherQueue is { } queue )
			queue.TryEnqueue( ApplyToggle );
		else
			ApplyToggle();
	}

	private void HandleGroupedSelectionChanged( SelectionChangedEventArgs e )
	{
		if( _syncingGroupedSelection || _pendingHeaderToggle )
			return;

		bool hasAddedHeader = e.AddedItems.Any( static i => i is EntryGroupHeader );
		List<EntryGroupHeader> selectedHeaders = GroupedEntryList.SelectedItems.ExtractSelected<EntryGroupHeader>();
		if( hasAddedHeader || selectedHeaders.Count > 0 )
		{
			WithSyncingGroupedSelection( () =>
			{
				foreach( EntryGroupHeader header in selectedHeaders )
					GroupedEntryList.SelectedItems.Remove( header );
				if( hasAddedHeader )
				{
					foreach( object removed in e.RemovedItems )
					{
						if( removed is EntryRow removedRow && !GroupedEntryList.SelectedItems.Contains( removedRow ) )
							GroupedEntryList.SelectedItems.Add( removedRow );
					}
				}
			} );
			if( hasAddedHeader )
				return;
		}

		CommitGroupedSelection( GroupedEntryList.SelectedItems.ExtractSelected<EntryRow>() );
	}

	private void HandleGroupedRightTapped( RightTappedRoutedEventArgs e )
	{
		if( FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is { } row
			&& !GroupedEntryList.SelectedItems.Contains( row ) )
		{
			WithSyncingGroupedSelection( () =>
			{
				GroupedEntryList.SelectedItems.Clear();
				GroupedEntryList.SelectedItems.Add( row );
			} );
			CommitGroupedSelection( [ row ] );
		}
		OdooEntryList.ContextFlyout?.ShowAt( GroupedEntryList, new FlyoutShowOptions { Position = e.GetPosition( GroupedEntryList ) } );
	}

	private void HandleGroupedDoubleTapped( DoubleTappedRoutedEventArgs e )
	{
		if( FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is not null )
			OpenSelectedEntries();
	}

	private void ExpandAllGroups_Click( object sender, RoutedEventArgs e ) => SetAllGroupsExpanded( true );
	private void CollapseAllGroups_Click( object sender, RoutedEventArgs e ) => SetAllGroupsExpanded( false );

	private void SetAllGroupsExpanded( bool expanded )
	{
		_groupDefaultCollapsed = !expanded;
		_collapsedGroupKeys.Clear();
		_expandedGroupKeys.Clear();
		foreach( EntryGroupHeader group in _groups )
			group.IsExpanded = expanded;
		RefreshGroupedFlatList();
	}

	private void OnRowsReplaced( IReadOnlyDictionary<EntryRow, EntryRow?> replacements )
	{
		IReadOnlyList<EntryRow> selected = ViewModel.SelectedEntries;
		if( selected is not { Count: > 0 } )
			return;

		HashSet<EntryRow> currentEntries = [ .. ViewModel.Entries ];
		List<EntryRow> target = SelectionRules.ReconcileSelection( selected, currentEntries, replacements );
		bool changed = target.Count != selected.Count
			|| ( target.Count == 1 && !ReferenceEquals( target[ 0 ], selected[ 0 ] ) );

		if( IsUsingGroupedList )
		{
			CommitGroupedSelection( target, showDetails: target.Count == 0 || changed );
			return;
		}

		ViewModel.SelectedEntries = target;
		if( target.Count == 0 )
		{
			OdooEntryList.SetSelectionBatch( [] );
			ScheduleSelectionDetails( null );
			return;
		}
		SelectEntryRows( target, scroll: false );
		if( changed )
			ScheduleSelectionDetails( SingleOrNull( target ) );
	}

	private EntryRow? FindGroupedEntryRow( DependencyObject? source )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, GroupedEntryList );
			current = VisualTreeHelper.GetParent( current ) )
		{
			if( current is ListViewItem container )
				return GroupedEntryList.ItemFromContainer( container ) as EntryRow;
			if( current is FrameworkElement { DataContext: EntryRow row } )
				return row;
		}
		return null;
	}
}
