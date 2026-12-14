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
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Kernel.Hosting;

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
	private const int GroupedInitialSeedCount = 64;
	private const int GroupedSliceSize = 128;
	private const int GroupedSliceBudgetMs = 8;
	private const int IncrementalGroupToggleLimit = 64;
	private const int SelectionDetailsDebounceMs = 50;

	private readonly RangeObservableCollection<object> _groupedItems = [];
	private readonly HashSet<string> _collapsedGroupKeys = new( StringComparer.Ordinal );
	private readonly HashSet<string> _expandedGroupKeys = new( StringComparer.Ordinal );
	private readonly List<(TableViewColumn Column, long Token)> _columnWidthCallbacks = [];
	private readonly HashSet<Control> _realizedGroupedContainers = [];
	private readonly Dictionary<string, EntryColumnContribution> _columnsByKey = new( StringComparer.OrdinalIgnoreCase );
	private IReadOnlyList<GroupedColumnLayoutItem> _groupedColumnLayout = [];
	private HashSet<EntryRow> _alternateGroupedRows = new( ReferenceEqualityComparer.Instance );
	private List<EntryGroupHeader> _groups = [];
	private IDisposable? _groupedSortHeaderScope;
	private long _groupedLayoutVersion;
	private bool _showIconColumn = true;
	private bool? _groupDefaultCollapsed;
	private bool _syncingGroupedSelection;
	private bool _suppressEntrySelectionSync;
	private bool _pendingHeaderToggle;
	private bool _applyingColumns;
	private bool _syncingGroupedColumns;
	private bool _columnTrackingAttached;
	private bool _groupedColumnsSubscribed;
	private int _groupedUserSelectionVersion;
	private CancellationTokenSource? _groupingCts;
	private CancellationTokenSource? _selectionDetailsCts;
	private DispatcherQueueTimer? _selectionDetailsTimer;
	private EntryRow? _pendingDetailEntry;
	private bool _hasPendingDetailEntry;
#if !WINDOWS
	private Task? _groupingTask;
	private Task? _flatSyncTask;
#endif

	private bool IsUsingGroupedList => this.GroupedEntryContainer?.Visibility == Visibility.Visible;

	private Task? CurrentGroupingTask {
		get {
#if !WINDOWS
			return this._groupingTask;
#else
			return null;
#endif
		}
	}

	private static EntryRow? SingleOrNull( IReadOnlyList<EntryRow> rows )
	{
		return rows.Count == 1 ? rows[ 0 ] : null;
	}

	internal void SetAllGroupsExpanded( bool expanded )
	{
		this._groupDefaultCollapsed = !expanded;
		this._collapsedGroupKeys.Clear();
		this._expandedGroupKeys.Clear();
		foreach( EntryGroupHeader group in this._groups ) {
			group.IsExpanded = expanded;
		}
		this.RefreshGroupedFlatList();
	}

	private void WireGroupedListInScope( Grid container, UiSubscriptionScope scope )
	{
		ArgumentNullException.ThrowIfNull( container );
		if( this.GroupedBarPanel is { } groupBarPanel ) {
			SlotToolbarOptions groupBarOpts = new(
				IconOnlyButtonStyle: StyleResolver.TryGet( "PaneIconButtonStyle" ) );
			this._groupedBarHost = SlotToolbarHost.Attach(
				groupBarPanel,
				UiSlotKeys.FileManagerEntriesGroupBar,
				this.CreateToolbarContext,
				this._services,
				groupBarOpts,
				this._leaveCts.Token );
			_ = scope.Add( this._groupedBarHost );
			scope.Add( () => this._groupedBarHost = null );
		}

		if( this.GroupedEntryList is { } groupedList ) {
			groupedList.ItemsSource = this._groupedItems;

			SelectionChangedEventHandler onSel = ( _, e ) => this.HandleGroupedSelectionChanged( e );
			groupedList.SelectionChanged += onSel;
			scope.Add( () => groupedList.SelectionChanged -= onSel );

			ItemClickEventHandler onClick = ( _, e ) => this.HandleGroupedItemClick( e );
			groupedList.ItemClick += onClick;
			scope.Add( () => groupedList.ItemClick -= onClick );

			DoubleTappedEventHandler onDoubleTap = ( _, e ) => this.HandleGroupedDoubleTapped( e );
			groupedList.DoubleTapped += onDoubleTap;
			scope.Add( () => groupedList.DoubleTapped -= onDoubleTap );

			RightTappedEventHandler onRightTap = ( _, e ) => this.HandleGroupedRightTapped( e );
			groupedList.RightTapped += onRightTap;
			scope.Add( () => groupedList.RightTapped -= onRightTap );

			groupedList.ContainerContentChanging += this.GroupedEntryList_ContainerContentChanging;
			scope.Add( () => groupedList.ContainerContentChanging -= this.GroupedEntryList_ContainerContentChanging );
		}

		scope.Add( () => {
			this._groupedSortHeaderScope?.Dispose();
			this._groupedSortHeaderScope = null;
		} );

		this.SyncGroupedColumnLayout();
	}

#if !WINDOWS
	private bool EnsureGroupedListLoaded()
	{
		this.ViewModel.IsGroupedListLoaded = true;
		this.EnsureFound( this.GroupedEntryContainer, nameof( this.GroupedEntryContainer ) );
		if( this.GroupedEntryContainer is null || this.GroupedEntryList is null ) {
			return false;
		}
		_ = this._lazySlots.EnsureAttached( nameof( this.GroupedEntryContainer ) );
		return true;
	}
#endif

	private void DisposeEntryList()
	{
		this._pendingHeaderToggle = false;
		this.DetachColumns();
		this._groupedSortHeaderScope?.Dispose();
		this._groupedSortHeaderScope = null;
		this._realizedGroupedContainers.Clear();
		this._alternateGroupedRows.Clear();
		CtsHelper.CancelAndDispose( ref this._groupingCts );
		this.CancelPendingSelectionDetails();
	}

	private void ScheduleSelectionDetails( EntryRow? entry )
	{
		if( this._left ) {
			return;
		}
		this._pendingDetailEntry = entry;
		this._hasPendingDetailEntry = true;
		if( this.DispatcherQueue is not { } queue ) {
			this._hasPendingDetailEntry = false;
			this.StartSelectionDetailsRefresh( entry );
			return;
		}
		if( this._selectionDetailsTimer is null ) {
			this._selectionDetailsTimer = queue.CreateTimer();
			this._selectionDetailsTimer.Interval = TimeSpan.FromMilliseconds( SelectionDetailsDebounceMs );
			this._selectionDetailsTimer.IsRepeating = false;
			this._selectionDetailsTimer.Tick += this.OnSelectionDetailsTimerTick;
		}
		this._selectionDetailsTimer.Start();
	}

	private void OnSelectionDetailsTimerTick( DispatcherQueueTimer sender, object args )
	{
		if( this._left || !this._hasPendingDetailEntry ) {
			return;
		}
		this._hasPendingDetailEntry = false;
		EntryRow? entry = this._pendingDetailEntry;
		this._pendingDetailEntry = null;
		this.StartSelectionDetailsRefresh( entry );
	}

	private void StartSelectionDetailsRefresh( EntryRow? entry )
	{
		CancellationTokenSource selectionCts = CtsHelper.Replace( ref this._selectionDetailsCts );
		Task refreshTask = this.ShowEntryDetailsAndCustomTabsAsync( entry, selectionCts );
		if( refreshTask.IsCompleted ) {
			if( refreshTask.IsFaulted && refreshTask.Exception is { } ex ) {
				HackLogger.Warn( "FileManager", $"Entry details refresh failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
			}
			return;
		}
		_ = refreshTask.ContinueWith(
			static t => {
				if( t.Exception is { } ex ) {
					HackLogger.Warn( "FileManager", $"Entry details refresh failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			},
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default );
	}

	private Task ShowEntryDetailsAndCustomTabsAsync( EntryRow? entry )
	{
		CancellationTokenSource selectionCts = CtsHelper.Replace( ref this._selectionDetailsCts );
		return this.ShowEntryDetailsAndCustomTabsAsync( entry, selectionCts );
	}

	private async Task ShowEntryDetailsAndCustomTabsAsync( EntryRow? entry, CancellationTokenSource selectionCts )
	{
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
			selectionCts.Token,
			this._leaveCts.Token );
		try {
			await this.ViewModel.ShowEntryDetailsAsync( entry );
			if( this._left
				|| linkedCts.IsCancellationRequested
				|| this._hasPendingDetailEntry
				|| !ReferenceEquals( this.ViewModel.CurrentDetailEntry, entry )
				|| this.VersionTabs is not { } tabs ) {
				return;
			}
			if( entry is null ) {
				tabs.ClearCustomViews();
			} else {
				await tabs.RefreshActiveTabAsync( entry, linkedCts.Token );
			}
		} catch( OperationCanceledException ) when( linkedCts.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Updating entry details/custom tabs failed: {ex.Message}", ex );
		}
	}

	private void CancelPendingSelectionDetails()
	{
		this._hasPendingDetailEntry = false;
		this._pendingDetailEntry = null;
		CtsHelper.CancelAndDispose( ref this._selectionDetailsCts );
		if( this._selectionDetailsTimer is { } timer ) {
			timer.Stop();
			timer.Tick -= this.OnSelectionDetailsTimerTick;
			this._selectionDetailsTimer = null;
		}
	}

	// ------------------------------------------------------------------ unified dual-renderer columns

	private void AttachColumns()
	{
		if( !this._groupedColumnsSubscribed ) {
			RowSizing.GroupedColumnsChanged += this.OnGroupedColumnsChanged;
			this._groupedColumnsSubscribed = true;
		}
		this.RebuildEntryColumns();
	}

	private void OnEntryColumnsChanged()
	{
		if( this._left ) {
			return;
		}
		this.SaveColumnSettings();
		this.RebuildEntryColumns();
	}

	private void RebuildEntryColumns()
	{
		if( this.OdooEntryList is not { } table ) {
			return;
		}

		OdooEntryColumns info = this._configStore.GlobalData.ColumnsSettings;
		RowSizing.SetBaseFontSize( table, Math.Clamp( info.FontSize, DisplaySettings.MinListFont, DisplaySettings.MaxListFont ) );
		RowSizing.SetBaseHeight( table, Math.Clamp( info.RowHeight, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight ) );
		table.RowDetailsVisibilityMode = info.GroupCollapsed
			? TableViewRowDetailsVisibilityMode.VisibleWhenSelected
			: TableViewRowDetailsVisibilityMode.Collapsed;
#if WINDOWS
		table.DefaultGroupState = info.GroupCollapsed ? TableViewGroupState.Collapsed : TableViewGroupState.Expanded;
#endif

		bool migratedLegacyColumns = ColumnRules.MigrateLegacyColumns( info.Columns );

		IReadOnlyList<EntryColumnContribution> allColumns = this.ViewModel.EntryColumns.GetAllColumns();
		this._showIconColumn = this.ViewModel.EntryColumns.GetColumn( "Icon" ) is not null || allColumns.Count == 0;
		this._columnsByKey.Clear();
		for( int i = 0; i < allColumns.Count; i++ ) {
			this._columnsByKey[ allColumns[ i ].ColumnKey ] = allColumns[ i ];
		}
		this._groupedLayoutVersion++;

		UiGuards.RunSuppressed( ref this._applyingColumns, () => {
			this.UnregisterColumnWidthCallbacks();
			GroupedColumnPresenter.BuildEntryTableColumns(
				table,
				allColumns,
				this.Resources,
				this._components,
				this._showIconColumn );

			bool anyAuto = info.Columns.Values.Any( static c => c?.Column.AutoSize == true )
				|| allColumns.Any( static c => c.VisibleByDefault && c.AutoSize );

			for( int i = 0; i < table.Columns.Count; i++ ) {
				TableViewColumn column = table.Columns[ i ];
				if( column.SortMemberPath is not { Length: > 0 } property ) {
					continue;
				}

				ResolvedColumnSpec spec = this._columnsByKey.TryGetValue( property, out EntryColumnContribution? contribution )
					? ColumnRules.ResolveColumn( contribution, info.Columns.GetValueOrDefault( property ) )
					: ColumnRules.ResolveColumn(
						property,
						info.Columns.GetValueOrDefault( property ),
						defaultEntry: null );
				bool autoSize = spec.AutoSize || ( !anyAuto && string.Equals( property, nameof( EntryRow.Name ), StringComparison.Ordinal ) );

				column.Header = spec.Header;
				if( spec.DisplayIndex >= 0 ) {
					column.Order = spec.DisplayIndex;
				}
				if( autoSize ) {
					column.MinWidth = Math.Max( 180, spec.MinWidth );
					column.Width = new GridLength( 1, GridUnitType.Star );
				} else {
					RowSizing.SetColumnWidth( column, spec.Width );
				}

				long token = column.RegisterPropertyChangedCallback( TableViewColumn.WidthProperty, this.OnColumnWidthChanged );
				this._columnWidthCallbacks.Add( (column, token) );
			}

			if( !this._columnTrackingAttached ) {
				table.ColumnReordered += this.OnColumnsReordered;
				this._columnTrackingAttached = true;
			}
		} );

		this.SyncGroupedColumnLayout();

		if( migratedLegacyColumns ) {
			this.ViewModel.ScheduleSettingsSave();
		}
	}

	private void SaveColumnSettings()
	{
		if( this._applyingColumns || this.OdooEntryList is not { } table ) {
			return;
		}

		Dictionary<string, OdooEntryColumnID?> map = this._configStore.GlobalData.ColumnsSettings.Columns;
		for( int i = 0; i < table.Columns.Count; i++ ) {
			TableViewColumn col = table.Columns[ i ];
			if( col.SortMemberPath is { Length: > 0 } property ) {
				ColumnRules.SaveColumnState(
					map, property, col.Header?.ToString(), i, col.Order,
					col.Width.IsStar, col.Width.IsAbsolute, col.Width.Value, col.ActualWidth, col.MinWidth,
					RowSizing.NormalWidth );
			}
		}
	}

	private void DetachColumns()
	{
		if( this._groupedColumnsSubscribed ) {
			RowSizing.GroupedColumnsChanged -= this.OnGroupedColumnsChanged;
			this._groupedColumnsSubscribed = false;
		}
		if( this.OdooEntryList is { } table && this._columnTrackingAttached ) {
			table.ColumnReordered -= this.OnColumnsReordered;
			this._columnTrackingAttached = false;
		}
		this.UnregisterColumnWidthCallbacks();
	}

	private void UnregisterColumnWidthCallbacks()
	{
		for( int i = 0; i < this._columnWidthCallbacks.Count; i++ ) {
			(TableViewColumn col, long token) = this._columnWidthCallbacks[ i ];
			col.UnregisterPropertyChangedCallback( TableViewColumn.WidthProperty, token );
		}
		this._columnWidthCallbacks.Clear();
	}

	private void OnColumnWidthChanged( DependencyObject sender, DependencyProperty dp )
	{
		this.PersistColumnChanges();
	}

	private void OnColumnsReordered( object? sender, TableViewColumnReorderedEventArgs e )
	{
		this.PersistColumnChanges();
	}

	private void PersistColumnChanges()
	{
		if( this._applyingColumns || this._left ) {
			return;
		}
		this.SaveColumnSettings();
		this.SyncGroupedColumnLayout();
		this.ViewModel.ScheduleSettingsSave();
	}

	private void OnGroupedColumnsChanged()
	{
		if( this._syncingGroupedColumns || this._left ) {
			return;
		}
		this.ApplyGroupedColumnVisuals();
	}

	private void SyncGroupedColumnLayout()
	{
		OdooEntryColumns info = this._configStore.GlobalData.ColumnsSettings;
		IReadOnlyList<EntryColumnContribution> allColumns = this.ViewModel.EntryColumns.GetAllColumns();
		IReadOnlyList<GroupedColumnLayoutItem> layout = allColumns.Count > 0
			? ColumnRules.ResolveGroupedColumns( allColumns, info.Columns )
			: ColumnRules.ResolveGroupedColumns( info.Columns );

		this._groupedColumnLayout = layout;
		this._groupedLayoutVersion++;

		UiGuards.RunSuppressed( ref this._syncingGroupedColumns, () => RowSizing.ApplyGroupedColumns( layout ) );

		if( this.GroupedSortHeaderGrid is { } headerGrid ) {
			this._groupedSortHeaderScope?.Dispose();
			Style? sortStyle = this.Resources.TryGetValue( "GroupedSortColumnButtonStyle", out object? styleObj ) && styleObj is Style s
				? s
				: null;
			this._groupedSortHeaderScope = GroupedColumnPresenter.BuildSortHeader(
				headerGrid,
				layout,
				this._columnsByKey,
				this._showIconColumn,
				this.ViewModel.EntrySort,
				sortStyle,
				this.SortByGroupedField );
		}

		this.ApplyGroupedColumnVisuals();
		this.RestoreSortArrow();
	}

	private void ApplyGroupedColumnVisuals()
	{
		if( this._groupedColumnLayout.Count == 0 ) {
			return;
		}
		if( this.GroupedSortHeaderGrid is { } headerGrid ) {
			GroupedColumnPresenter.ApplyHeaderWidths( headerGrid, this._groupedColumnLayout, this._showIconColumn );
		}
		DataTemplate? iconTemplate = this.ResolveIconCellTemplate();
		foreach( Control container in this._realizedGroupedContainers ) {
			if( this.GroupedEntryList?.ItemFromContainer( container ) is EntryRow row ) {
				_ = GroupedColumnPresenter.ApplyRow(
					container,
					row,
					this._groupedColumnLayout,
					this._columnsByKey,
					this._showIconColumn,
					this._groupedLayoutVersion,
					iconTemplate,
					this._components );
			}
		}
	}

	private DataTemplate? ResolveIconCellTemplate()
	{
		if( this.Resources.TryGetValue( "IconCellTemplate", out object? local ) && local is DataTemplate localTpl ) {
			return localTpl;
		}
		if( Application.Current?.Resources is { } appRes && appRes.TryGetValue( "IconCellTemplate", out object? app ) && app is DataTemplate appTpl ) {
			return appTpl;
		}
		return null;
	}

	private void EntryTable_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container ) {
			return;
		}
		if( !args.InRecycleQueue && args.Item is EntryRow entry && StatusBrushes.ForTableRow( entry.Status ) is { } brush ) {
			if( !ReferenceEquals( container.Background, brush ) ) {
				container.Background = brush;
			}
		} else if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue ) {
			container.ClearValue( Control.BackgroundProperty );
		}
	}

	private void GroupedEntryList_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container ) {
			return;
		}
		if( args.InRecycleQueue ) {
			_ = this._realizedGroupedContainers.Remove( container );
			if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue ) {
				container.ClearValue( Control.BackgroundProperty );
			}
			return;
		}

		_ = this._realizedGroupedContainers.Add( container );
		EntryRow? entryRow = args.Item as EntryRow;
		this.ApplyGroupedRowBackground( container, entryRow, EntryTableView.GetAlternateRowBrush( container ) );
		if( entryRow is null || this._groupedColumnLayout.Count == 0 ) {
			return;
		}

		DataTemplate? iconTemplate = this.ResolveIconCellTemplate();
		if( !GroupedColumnPresenter.ApplyRow(
			container,
			entryRow,
			this._groupedColumnLayout,
			this._columnsByKey,
			this._showIconColumn,
			this._groupedLayoutVersion,
			iconTemplate,
			this._components ) ) {
			_ = container.DispatcherQueue?.TryEnqueue( DispatcherQueuePriority.Low, () => {
				if( !this._left
					&& this.GroupedEntryList?.ItemFromContainer( container ) is EntryRow currentRow
					&& this._groupedColumnLayout.Count > 0 ) {
					_ = GroupedColumnPresenter.ApplyRow(
						container,
						currentRow,
						this._groupedColumnLayout,
						this._columnsByKey,
						this._showIconColumn,
						this._groupedLayoutVersion,
						this.ResolveIconCellTemplate(),
						this._components );
				}
			} );
		}
	}

	private void GroupedEntryRow_Loaded( object sender, RoutedEventArgs e )
	{
		if( this._left || sender is not Grid rowGrid || this.GroupedEntryList is null || this._groupedColumnLayout.Count == 0 ) {
			return;
		}

		ListViewItem? container = null;
		for( DependencyObject? current = VisualTreeHelper.GetParent( rowGrid );
			current is not null && !ReferenceEquals( current, this.GroupedEntryList );
			current = VisualTreeHelper.GetParent( current ) ) {
			if( current is ListViewItem item ) {
				container = item;
				break;
			}
		}
		if( container is null ) {
			return;
		}

		EntryRow? entryRow = ( this.GroupedEntryList.ItemFromContainer( container ) ?? container.Content ?? rowGrid.DataContext ) as EntryRow;
		if( entryRow is null ) {
			return;
		}

		_ = this._realizedGroupedContainers.Add( container );
		this.ApplyGroupedRowBackground( container, entryRow, EntryTableView.GetAlternateRowBrush( container ) );
		GroupedColumnPresenter.ApplyRowGrid(
			rowGrid,
			entryRow,
			this._groupedColumnLayout,
			this._columnsByKey,
			this._showIconColumn,
			this._groupedLayoutVersion,
			this.ResolveIconCellTemplate(),
			this._components );
	}

	private void RefreshGroupedAlternateRows()
	{
		if( this.GroupedEntryList is null || this._realizedGroupedContainers.Count == 0 ) {
			return;
		}
		SolidColorBrush alternateBrush = EntryTableView.GetAlternateRowBrush( this.GroupedEntryList );
		foreach( Control container in this._realizedGroupedContainers ) {
			this.ApplyGroupedRowBackground( container, this.GroupedEntryList.ItemFromContainer( container ) as EntryRow, alternateBrush );
		}
	}

	private void ApplyGroupedRowBackground( Control container, EntryRow? row, SolidColorBrush alternateBrush )
	{
		if( row is not null && this._alternateGroupedRows.Contains( row ) ) {
			if( !ReferenceEquals( container.Background, alternateBrush ) ) {
				container.Background = alternateBrush;
			}
		} else if( container.ReadLocalValue( Control.BackgroundProperty ) != DependencyProperty.UnsetValue ) {
			container.ClearValue( Control.BackgroundProperty );
		}
	}

	// ------------------------------------------------------------------ grouping, sorting & selection

	private void OnLiveBatchApplying( bool applying )
	{
		this._suppressEntrySelectionSync = applying;
	}

	private void OnGroupingChanged()
	{
#if WINDOWS
		EntryListGrouping.Apply( this.OdooEntryList, this.ViewModel.Entries, this.ViewModel.ActiveGroupKey );
#else
		bool showGrouped = this.ViewModel.ActiveGroupKey is not null;
		if( showGrouped && !this.EnsureGroupedListLoaded() ) {
			return;
		}
		this.OdooEntryList.IsHitTestVisible = !showGrouped;
		this.OdooEntryList.Visibility = ( !showGrouped ).ToVisibility();
		if( this.GroupedEntryContainer is not null ) {
			this.GroupedEntryContainer.Visibility = showGrouped.ToVisibility();
		}
		if( showGrouped ) {
			this.ViewModel.ClearFlatEntries();
			this.RestoreSortArrow();
			this._groupingTask = this.RebuildGroupedListAsync();
		} else {
			CtsHelper.CancelAndDispose( ref this._groupingCts );
			this._groups.Clear();
			this._alternateGroupedRows.Clear();
			this._realizedGroupedContainers.Clear();
			this._groupedItems.ClearIfNonEmpty();
			this.RestoreSortArrow();
			if( this.ViewModel.FlatEntries.Count != this.ViewModel.Entries.Count ) {
				this._flatSyncTask = this.SyncFlatViewAndSelectionAsync();
			} else if( this.ViewModel.SelectedEntries.Count > 0 || this.OdooEntryList.SelectedItems.Count > 0 ) {
				this.OdooEntryList.SetSelectionBatch( this.ViewModel.SelectedEntries );
			}
		}
#endif
	}

#if !WINDOWS
	private async Task SyncFlatViewAndSelectionAsync()
	{
		IReadOnlyList<EntryRow> selectedSnapshot = this.ViewModel.SelectedEntries;
		this._suppressEntrySelectionSync = true;
		try {
			await this.ViewModel.SyncFlatEntriesSlicedAsync();
			if( !this._left && this.ViewModel.ActiveGroupKey is null
				&& ( selectedSnapshot.Count > 0 || this.OdooEntryList.SelectedItems.Count > 0 ) ) {
				this.OdooEntryList.SetSelectionBatch( selectedSnapshot );
			}
		} finally {
			this._suppressEntrySelectionSync = false;
		}
	}
#endif

	private async Task RebuildGroupedListAsync()
	{
		if( this._left ) {
			return;
		}
		if( this.ViewModel.ActiveGroupKey is not { } groupKey ) {
			CtsHelper.CancelAndDispose( ref this._groupingCts );
			this._groups.Clear();
			this._alternateGroupedRows.Clear();
			this._realizedGroupedContainers.Clear();
			this._groupedItems.ClearIfNonEmpty();
			return;
		}

		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) =
			CtsHelper.BeginLinked( ref this._groupingCts, this._leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested ) {
			return;
		}

		List<EntryRow> entriesSnapshot = [ .. this.ViewModel.Entries ];
		HashSet<string> collapsedSnapshot = [ .. this._collapsedGroupKeys ];
		HashSet<string> expandedSnapshot = [ .. this._expandedGroupKeys ];
		bool defaultCollapsed = this._groupDefaultCollapsed ?? this._configStore.GlobalData.ColumnsSettings.GroupCollapsed;

		try {
			(List<EntryGroupHeader> Groups, List<object> Flat, HashSet<EntryRow> AlternateRows)? builtResult = await Task.Run( () =>
			{
				if( token.IsCancellationRequested ) {
					return ((List<EntryGroupHeader> Groups, List<object> Flat, HashSet<EntryRow> AlternateRows)?)null;
				}
				List<EntryGroupHeader> built = EntryListGrouping.BuildGroups(
					entriesSnapshot, groupKey, collapsedSnapshot, defaultCollapsed, expandedSnapshot );
				if( token.IsCancellationRequested ) {
					return null;
				}
				return (built, EntryListGrouping.FlattenVisible( built ), EntryListGrouping.CollectAlternateRows( built ));
			} );

			if( builtResult is not (List<EntryGroupHeader> groups, List<object> flat, HashSet<EntryRow> alternateRows )
				|| this._left
				|| token.IsCancellationRequested
				|| !ReferenceEquals( this.ViewModel.ActiveGroupKey, groupKey ) ) {
				return;
			}

			this._groups = groups;
			this._alternateGroupedRows = alternateRows;
			int selectionVersionAtStart = this._groupedUserSelectionVersion;
			HashSet<EntryRow> previousSelection = [ .. this.ViewModel.SelectedEntries ];

			bool completed = await this._groupedItems.ReplaceSlicedAsync(
				flat, GroupedInitialSeedCount, GroupedSliceSize, GroupedSliceBudgetMs,
				shouldContinue: () => !this._left && this.ViewModel.ActiveGroupKey is not null,
				setUpdateGuard: guard => this._syncingGroupedSelection = guard,
				token: token );

			if( !completed || this._left || token.IsCancellationRequested ) {
				return;
			}
			if( this._groupedUserSelectionVersion != selectionVersionAtStart ) {
				previousSelection = [ .. this.ViewModel.SelectedEntries ];
			}
			this.RestoreGroupedSelectionAndDetails( previousSelection );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Grouping entries failed: {ex.Message}", ex );
		}
	}

	private void ToggleGroupItems( EntryGroupHeader header, IReadOnlyCollection<EntryRow>? selectionToKeep = null )
	{
		if( header.Items.Count == 0 || header.Items.Count > IncrementalGroupToggleLimit ) {
			this.RefreshGroupedFlatList( selectionToKeep );
			return;
		}

		int headerIdx = this._groupedItems.IndexOf( header );
		if( headerIdx < 0 ) {
			this.RefreshGroupedFlatList( selectionToKeep );
			return;
		}

		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? this.ViewModel.SelectedEntries ) ];
		if( header.IsExpanded ) {
			if( headerIdx + 1 < this._groupedItems.Count && ReferenceEquals( this._groupedItems[ headerIdx + 1 ], header.Items[ 0 ] ) ) {
				this.RefreshGroupedFlatList( selectionToKeep );
				return;
			}
			this.WithSyncingGroupedSelection( () => {
				for( int i = 0; i < header.Items.Count; i++ ) {
					this._groupedItems.Insert( headerIdx + 1 + i, header.Items[ i ] );
				}
			} );
			this.RestoreGroupedSelectionAndDetails( previousSelection );
			return;
		}

		int lastIdx = headerIdx + header.Items.Count;
		if( lastIdx >= this._groupedItems.Count
			|| !ReferenceEquals( this._groupedItems[ headerIdx + 1 ], header.Items[ 0 ] )
			|| !ReferenceEquals( this._groupedItems[ lastIdx ], header.Items[ ^1 ] ) ) {
			this.RefreshGroupedFlatList( selectionToKeep );
			return;
		}

		this.WithSyncingGroupedSelection( () => {
			for( int i = header.Items.Count; i >= 1; i-- ) {
				this._groupedItems.RemoveAt( headerIdx + i );
			}
		} );
		this.RestoreGroupedSelectionAndDetails( previousSelection );
	}

	private void RefreshGroupedFlatList( IReadOnlyCollection<EntryRow>? selectionToKeep = null )
	{
		HashSet<EntryRow> previousSelection = [ .. ( selectionToKeep ?? this.ViewModel.SelectedEntries ) ];
		this.WithSyncingGroupedSelection( () => this._groupedItems.ReplaceAll( EntryListGrouping.FlattenVisible( this._groups ) ) );
		this.RestoreGroupedSelectionAndDetails( previousSelection );
	}

	private void RestoreGroupedSelectionAndDetails( HashSet<EntryRow> previousSelection )
	{
		List<EntryRow> restored = [];
		this.WithSyncingGroupedSelection( () => {
			this.ApplyGroupedSelectionIndices( previousSelection, restored );
			this.ViewModel.SelectedEntries = restored;
		} );

		if( previousSelection.Count != restored.Count || !previousSelection.SetEquals( restored ) ) {
			this.ScheduleSelectionDetails( SingleOrNull( restored ) );
		}
	}

	private void CommitGroupedSelection( IReadOnlyList<EntryRow> rows, bool showDetails = true )
	{
		this._groupedUserSelectionVersion++;
		this.ViewModel.SelectedEntries = rows;
		if( showDetails ) {
			this.ScheduleSelectionDetails( SingleOrNull( rows ) );
		}
	}

	private void WithSyncingGroupedSelection( Action action )
	{
		UiGuards.RunSuppressed( ref this._syncingGroupedSelection, action );
	}

	private void ApplyGroupedSelectionIndices( HashSet<EntryRow> targetSet, List<EntryRow> selectedOut )
	{
		if( this.GroupedEntryList is null ) {
			return;
		}
		this.GroupedEntryList.SelectedItems.Clear();
		if( targetSet.Count == 0 ) {
			return;
		}

#if WINDOWS
		List<int> matchedIndices = new( Math.Min( targetSet.Count, this._groupedItems.Count ) );
#endif
		for( int i = 0; i < this._groupedItems.Count; i++ ) {
			if( this._groupedItems[ i ] is EntryRow row && targetSet.Contains( row ) ) {
#if WINDOWS
				matchedIndices.Add( i );
#endif
				selectedOut.Add( row );
			}
		}
		if( selectedOut.Count == 0 ) {
			return;
		}

#if WINDOWS
		foreach( IndexRange range in SelectionRules.ComputeContiguousRanges( matchedIndices ) ) {
			if( range.Length > 1 ) {
				this.GroupedEntryList.SelectRange( new ItemIndexRange( range.Start, ( uint )range.Length ) );
			} else {
				this.GroupedEntryList.SelectedItems.Add( this._groupedItems[ range.Start ] );
			}
		}
#else
		if( selectedOut.Count == 1 ) {
			this.GroupedEntryList.SelectedItem = selectedOut[ 0 ];
		} else {
			for( int i = 0; i < selectedOut.Count; i++ ) {
				this.GroupedEntryList.SelectedItems.Add( selectedOut[ i ] );
			}
		}
#endif
	}

	private void SetGroupKeyState( EntryGroupHeader header, bool expanded )
	{
		header.IsExpanded = expanded;
		_ = ( expanded ? this._collapsedGroupKeys : this._expandedGroupKeys ).Remove( header.DisplayKey );
		_ = ( expanded ? this._expandedGroupKeys : this._collapsedGroupKeys ).Add( header.DisplayKey );
	}

	internal async Task SelectEntriesAsync( IReadOnlyList<EntryRow> rows )
	{
		this.CancelPendingSelectionDetails();
		if( this.OdooEntryList is null || ( this.IsUsingGroupedList && this.GroupedEntryList is null ) ) {
			this.ViewModel.SelectedEntries = rows;
			await this.ShowEntryDetailsAndCustomTabsAsync( SingleOrNull( rows ) );
			return;
		}

		if( this.IsUsingGroupedList ) {
#if !WINDOWS
			if( this._groupingTask is { IsCompleted: false } pending ) {
				await pending;
			}
#endif
			HashSet<EntryRow> targetSet = [ .. rows ];
			List<EntryRow> selected = new( rows.Count );
			this.WithSyncingGroupedSelection( () => {
				this.ApplyGroupedSelectionIndices( targetSet, selected );
				this.CommitGroupedSelection( selected.Count > 0 ? selected : rows, showDetails: false );
			} );
		} else {
#if !WINDOWS
			if( this._flatSyncTask is { IsCompleted: false } pendingFlat ) {
				await pendingFlat;
			}
#endif
			this.OdooEntryList.SetSelectionBatch( rows );
			if( this.ViewModel.SelectedEntries.Count != rows.Count ) {
				this.ViewModel.SelectedEntries = rows;
			}
		}
		await this.ShowEntryDetailsAndCustomTabsAsync( SingleOrNull( this.ViewModel.SelectedEntries ) );
	}

	private void SelectEntryRows( IReadOnlyList<EntryRow> rows, bool focus = false, bool scroll = true )
	{
		if( rows.Count == 0 ) {
			return;
		}
		if( this.IsUsingGroupedList ) {
			if( this.CurrentGroupingTask is { IsCompleted: false } ) {
				this.CommitGroupedSelection( rows );
				return;
			}

			HashSet<EntryRow> targetSet = [ .. rows ];
			List<(bool IsExpanded, IReadOnlyList<EntryRow> Items)> descriptors = [ .. this._groups.Select( static g => (g.IsExpanded, g.Items) ) ];
			List<int> toExpand = SelectionRules.FindGroupIndicesToExpand( descriptors, targetSet );
			for( int i = 0; i < toExpand.Count; i++ ) {
				this.SetGroupKeyState( this._groups[ toExpand[ i ] ], expanded: true );
			}

			if( toExpand.Count > 0 ) {
				this.RefreshGroupedFlatList( rows );
			} else {
				List<EntryRow> selected = new( rows.Count );
				this.WithSyncingGroupedSelection( () => this.ApplyGroupedSelectionIndices( targetSet, selected ) );
				this.CommitGroupedSelection( selected, showDetails: false );
			}

			if( this.ViewModel.SelectedEntries is [ EntryRow single ] ) {
				this.ScheduleSelectionDetails( single );
			} else if( toExpand.Count == 0 ) {
				this.ScheduleSelectionDetails( null );
			}
			FocusAndScroll( this.GroupedEntryList, rows[ 0 ], focus, scroll );
			return;
		}

		this.OdooEntryList.SetSelectionBatch( rows );
		FocusAndScroll( this.OdooEntryList, rows[ 0 ], focus, scroll );
	}

	private static void FocusAndScroll( ListViewBase list, object item, bool focus, bool scroll )
	{
		if( focus ) {
			_ = list.Focus( FocusState.Programmatic );
		}
		if( scroll ) {
			list.ScrollIntoView( item );
		}
	}

	private void HandleFlatSelectionChanged()
	{
		if( !this.OdooEntryList.IsUpdatingSelection && !this._suppressEntrySelectionSync ) {
			this.SyncEntryListSelection();
		}
	}

	private void SyncEntryListSelection()
	{
		if( this._suppressEntrySelectionSync ) {
			return;
		}
		List<EntryRow> selected = this.OdooEntryList.SelectedItems.ExtractSelected<EntryRow>();
		IReadOnlyList<EntryRow> previous = this.ViewModel.SelectedEntries;
		bool sameSingle = selected.Count == 1 && previous is [ { } prev ] && ReferenceEquals( selected[ 0 ], prev );
		bool bothEmpty = selected.Count == 0 && previous.Count == 0;
		this.ViewModel.SelectedEntries = selected;
		if( !sameSingle && !bothEmpty ) {
			this.ScheduleSelectionDetails( SingleOrNull( selected ) );
		}
	}

	private async void HandleEntrySorting( TableViewSortingEventArgs e )
	{
		e.Handled = true;
		if( !e.Column.CanSort ) {
			return;
		}
		string? field = e.Column.SortMemberPath
			?? ( e.Column as TableViewBoundColumn )?.Binding?.Path?.Path
			?? e.Column.Header?.ToString();
		if( !this.ViewModel.EntryColumns.TryGetSortKey( field, out _ ) ) {
			return;
		}

		foreach( TableViewColumn column in this.OdooEntryList.Columns ) {
			if( column != e.Column ) {
				column.SortDirection = null;
			}
		}
		bool descending = e.Column.SortDirection is SortDirection.Ascending;
		e.Column.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
		try {
			await this.ViewModel.SortEntriesAsync( field, descending );
			if( !this._left ) {
				this.RestoreSortArrow();
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Sorting entries by '{field}' failed: {ex.Message}", ex );
		}
	}

	private async void SortByGroupedField( string field )
	{
		bool descending = this.ViewModel.EntrySort is (string currentField, bool currentDesc)
			&& string.Equals( currentField, field, StringComparison.OrdinalIgnoreCase )
			&& !currentDesc;
		try {
			await this.ViewModel.SortEntriesAsync( field, descending );
			if( !this._left ) {
				this.RestoreSortArrow();
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Grouped sorting by '{field}' failed: {ex.Message}", ex );
		}
	}

	private void RestoreSortArrow()
	{
		(string Field, bool Descending)? sort = this.ViewModel.EntrySort;
		if( sort is (string field, bool descending ) && this.OdooEntryList is not null ) {
			foreach( TableViewColumn column in this.OdooEntryList.Columns ) {
				column.SortDirection = string.Equals( column.SortMemberPath, field, StringComparison.OrdinalIgnoreCase )
					? ( descending ? SortDirection.Descending : SortDirection.Ascending )
					: null;
			}
		}
		if( this.GroupedSortHeaderGrid is { } headerGrid ) {
			GroupedColumnPresenter.UpdateSortHeaderArrows( headerGrid, this._groupedColumnLayout, sort );
		}
	}

	private void HandleGroupedItemClick( ItemClickEventArgs e )
	{
		if( e.ClickedItem is not EntryGroupHeader header ) {
			return;
		}

		List<EntryRow> keptSelection = [ .. this.ViewModel.SelectedEntries ];
		void ApplyToggle()
		{
			this._pendingHeaderToggle = false;
			if( this._left ) {
				return;
			}
			this.SetGroupKeyState( header, !header.IsExpanded );
			this.ToggleGroupItems( header, keptSelection );
		}

		if( this.DispatcherQueue is { } queue ) {
			this._pendingHeaderToggle = true;
			if( !queue.TryEnqueue( ApplyToggle ) ) {
				this._pendingHeaderToggle = false;
			}
		} else {
			ApplyToggle();
		}
	}

	private void HandleGroupedSelectionChanged( SelectionChangedEventArgs e )
	{
		if( this._syncingGroupedSelection || this._pendingHeaderToggle ) {
			return;
		}

		bool hasAddedHeader = e.AddedItems.Any( static i => i is EntryGroupHeader );
		List<EntryGroupHeader> selectedHeaders = this.GroupedEntryList.SelectedItems.ExtractSelected<EntryGroupHeader>();
		if( hasAddedHeader || selectedHeaders.Count > 0 ) {
			this.WithSyncingGroupedSelection( () => {
				foreach( EntryGroupHeader header in selectedHeaders ) {
					_ = this.GroupedEntryList.SelectedItems.Remove( header );
				}
				if( hasAddedHeader ) {
					foreach( object removed in e.RemovedItems ) {
						if( removed is EntryRow removedRow && !this.GroupedEntryList.SelectedItems.Contains( removedRow ) ) {
							this.GroupedEntryList.SelectedItems.Add( removedRow );
						}
					}
				}
			} );
			if( hasAddedHeader ) {
				return;
			}
		}

		this.CommitGroupedSelection( this.GroupedEntryList.SelectedItems.ExtractSelected<EntryRow>() );
	}

	private void HandleGroupedRightTapped( RightTappedRoutedEventArgs e )
	{
		if( this.FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is { } row
			&& !this.GroupedEntryList.SelectedItems.Contains( row ) ) {
			this.WithSyncingGroupedSelection( () => {
				this.GroupedEntryList.SelectedItems.Clear();
				this.GroupedEntryList.SelectedItems.Add( row );
			} );
			this.CommitGroupedSelection( [ row ] );
		}
		this._entryContextFlyout?.ShowAt(
			this.GroupedEntryList,
			new FlyoutShowOptions { Position = e.GetPosition( this.GroupedEntryList ) } );
	}

	private void HandleGroupedDoubleTapped( DoubleTappedRoutedEventArgs e )
	{
		if( this.FindGroupedEntryRow( e.OriginalSource as DependencyObject ) is not null ) {
			this.OpenSelectedEntries();
		}
	}

	private void OnRowsReplaced( IReadOnlyDictionary<EntryRow, EntryRow?> replacements )
	{
		IReadOnlyList<EntryRow> selected = this.ViewModel.SelectedEntries;
		if( selected is not { Count: > 0 } ) {
			return;
		}

		HashSet<EntryRow> currentEntries = [ .. this.ViewModel.Entries ];
		List<EntryRow> target = SelectionRules.ReconcileSelection( selected, currentEntries, replacements );
		bool changed = target.Count != selected.Count
			|| ( target.Count == 1 && !ReferenceEquals( target[ 0 ], selected[ 0 ] ) );

		if( this.IsUsingGroupedList ) {
			this.CommitGroupedSelection( target, showDetails: target.Count == 0 || changed );
			return;
		}

		this.ViewModel.SelectedEntries = target;
		if( target.Count == 0 ) {
			this.OdooEntryList.SetSelectionBatch( [] );
			this.ScheduleSelectionDetails( null );
			return;
		}
		this.SelectEntryRows( target, scroll: false );
		if( changed ) {
			this.ScheduleSelectionDetails( SingleOrNull( target ) );
		}
	}

	private EntryRow? FindGroupedEntryRow( DependencyObject? source )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, this.GroupedEntryList );
			current = VisualTreeHelper.GetParent( current ) ) {
			if( current is ListViewItem container ) {
				return this.GroupedEntryList.ItemFromContainer( container ) as EntryRow;
			}
			if( current is FrameworkElement { DataContext: EntryRow row } ) {
				return row;
			}
		}
		return null;
	}
}