using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation.Collections;
using Windows.System;
using Windows.UI;

using WinUI.TableView;

using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace HackPDM.Controls;

/// <summary>
/// <see cref="TableView"/> subclass with deterministic, visual-tree-based row selection and custom row highlights
/// on Uno Skia and WinUI 3 (bypassing WinUI.TableView's stale-coordinate drag selection).
/// </summary>
public sealed partial class EntryTableView : TableView
{
	private sealed class RowHighlightHost
	{
		public readonly Border AlternateStripe = new()
		{
			IsHitTestVisible = false,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			Visibility = Visibility.Collapsed,
		};

		public readonly Rectangle Indicator = new()
		{
			IsHitTestVisible = false,
			Width = 3,
			Height = 14,
			RadiusX = 1.5,
			RadiusY = 1.5,
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new( 2, 0, 0, 0 ),
			Visibility = Visibility.Collapsed,
		};

		public readonly Border Overlay;
		public bool IsAttached;
		public TableViewRowPresenter? AttachedPresenter;
		public Grid? AttachedGrid;
		public RoutedEventHandler? PresenterUnloadedHandler;
		public bool DeferredHooked;
		public int DeferredGeneration;
		public int DeferredRetries;
		public RoutedEventHandler? LoadedHandler;
		public SizeChangedEventHandler? SizeChangedHandler;
		public EventHandler<object>? LayoutHandler;
		public object? PendingItem;
		public int PendingItemIndex = -1;
		public bool? AppliedSelected;
		public bool? AppliedHovered;
		public bool? AppliedAlternate;
		public HighlightPalette? AppliedPalette;

		public RowHighlightHost() => Overlay = new() {
			IsHitTestVisible = false,
			CornerRadius = new( 3 ),
			Margin = new( 2, 1, 2, 1 ),
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			Visibility = Visibility.Collapsed,
			Child = Indicator,
		};
	}

	private sealed record HighlightPalette(
		SolidColorBrush Alternate,
		SolidColorBrush Hover,
		SolidColorBrush Selected,
		SolidColorBrush SelectedHover,
		SolidColorBrush Indicator );

	public static readonly DependencyProperty UseAlternatingRowColorsProperty = DependencyProperty.Register(
		nameof( UseAlternatingRowColors ),
		typeof( bool ),
		typeof( EntryTableView ),
		new PropertyMetadata( false, static ( d, _ ) => ( (EntryTableView)d ).RefreshAllRowHighlights() ) );

	private static bool s_highlightCacheDirty = true;
	private static long s_cachedBrushGeneration = -1;
	private static bool s_cachedDark;
	private static Color s_cachedAccent;
	private static Color s_cachedAlternate;
	private static Color s_cachedHover;
	private static Color s_cachedSelected;
	private static Color s_cachedSelectedHover;
	private static HighlightPalette? s_cachedPalette;
#if WINDOWS
	private static SolidColorBrush? s_transparentBrush;
#endif

	private const int MaxDeferredAttachRetries = 16;

	private readonly ConditionalWeakTable<TableViewRow, RowHighlightHost> _rowHosts = new();
	private readonly HashSet<TableViewRow> _realizedRows = [];
	private readonly HashSet<object> _justAddedByTableView = [];
	private readonly UiSubscriptionScope _loadedScope = new();
	private HashSet<object>? _selectedLookup;
	private bool _selectedLookupDirty = true;
	private TableViewRow? _hoveredRow;
	private object? _lastHoverSource;
	private bool _isTableLoaded;
	private int _anchorIndex = -1;
	private bool _isUpdatingSelection;
	private bool _clearJustAddedScheduled;
	private bool _alternateRefreshScheduled;
	private List<object>? _expectedSelectionAfterRelease;
#if !WINDOWS
	private const long CellRepairFrameBudgetMs = 6;
	private const int ImmediateRepairRowThreshold = 25;
	private const int MaxCellRepairRetries = 12;
	private readonly Queue<TableViewRow> _pendingCellRepairs = new();
	private readonly HashSet<TableViewRow> _pendingCellRepairSet = [];
	private readonly HashSet<TableViewRow> _repairLoadedHooked = [];
	private readonly Dictionary<TableViewRow, int> _repairRetryCounts = [];
	private bool _cellRepairScheduled;
	private long _visibilityCallbackToken;
	private EventHandler<object>? _headerShadowLayoutHandler;
	private bool _headerShadowsDropped;
#endif

	/// <summary>When true, odd rows receive a subtle theme-derived background tint.</summary>
	public bool UseAlternatingRowColors {
		get => ( bool )GetValue( UseAlternatingRowColorsProperty );
		set => SetValue( UseAlternatingRowColorsProperty, value );
	}

	/// <summary>True while a batched programmatic or pointer selection change is mutating <see cref="ListViewBase.SelectedItems"/>.</summary>
	public bool IsUpdatingSelection => _isUpdatingSelection;

	/// <summary>Raised once after a batched selection update completes so listeners can sync once instead of once per row.</summary>
	public event EventHandler? SelectionBatchCompleted;

	public EntryTableView()
	{
		AddHandler( PointerPressedEvent, new PointerEventHandler( OnRowPointerPressed ), handledEventsToo: true );
		AddHandler( PointerReleasedEvent, new PointerEventHandler( OnRowPointerReleased ), handledEventsToo: true );
		AddHandler( PointerMovedEvent, new PointerEventHandler( OnRowPointerMoved ), handledEventsToo: true );
		AddHandler( PointerExitedEvent, new PointerEventHandler( OnTablePointerExited ), handledEventsToo: true );
		SelectionChanged += OnTableSelectionChanged;
		ContainerContentChanging += OnRowContainerContentChanging;
		Items.VectorChanged += OnItemsVectorChanged;
		Loaded += OnEntryTableLoaded;
		Unloaded += OnEntryTableUnloaded;
		ApplyLeanTemplates();
#if !WINDOWS
		Columns.CollectionChanged += ( _, _ ) => RepairAllRowCellsSoon();
#endif
	}

	/// <summary>Clears cached row highlight brushes so they rebuild against the active theme palette on next render.</summary>
	public static void InvalidateHighlightBrushes() => s_highlightCacheDirty = true;

	/// <summary>Returns the cached subtle alternate-row tint brush matching the active theme.</summary>
	internal static SolidColorBrush GetAlternateRowBrush( FrameworkElement? fallback = null )
		=> EnsureHighlightPalette( fallback ).Alternate;

	/// <summary>Wires selection sync across both single-item and batched selection events.</summary>
	public void WireSelection( Action sync )
	{
		_ = this.AttachSelection( sync );
	}

	/// <summary>Attaches selection sync across both single-item and batched selection events, returning a clean teardown handle.</summary>
	public IDisposable AttachSelection( Action sync )
	{
		ArgumentNullException.ThrowIfNull( sync );
		SelectionChangedEventHandler onSelectionChanged = ( _, _ ) =>
		{
			if( !this.IsUpdatingSelection ) {
				sync();
			}
		};
		EventHandler onBatchCompleted = ( _, _ ) => sync();
		this.SelectionChanged += onSelectionChanged;
		this.SelectionBatchCompleted += onBatchCompleted;
		return DisposeAction.Create( () => {
			this.SelectionChanged -= onSelectionChanged;
			this.SelectionBatchCompleted -= onBatchCompleted;
		} );
	}

	/// <summary>Wires typed selection extraction once per realized <see cref="EntryTableView"/> instance.</summary>
	public static bool WireSelection<TRow>(
		EntryTableView? table,
		ref EntryTableView? wiredSlot,
		Action<IReadOnlyList<TRow>> applySelection )
		where TRow : class
	{
		if( table is null || ReferenceEquals( wiredSlot, table ) ) {
			return false;
		}
		wiredSlot = table;
		table.WireSelection( () => applySelection( table.SelectedItems.ExtractSelected<TRow>() ) );
		return true;
	}

	/// <summary>Invokes <paramref name="action"/> when a data row (not a header/scrollbar) is double-tapped.</summary>
	public static void OnRowDoubleTapped( TableView table, Action action )
	{
		_ = AttachRowDoubleTapped( table, action );
	}

	/// <summary>Attaches a double-tap handler on data rows only (excluding headers/scrollbars), returning a clean teardown handle.</summary>
	public static IDisposable AttachRowDoubleTapped( TableView table, Action action )
	{
		ArgumentNullException.ThrowIfNull( table );
		ArgumentNullException.ThrowIfNull( action );
		DoubleTappedEventHandler handler = ( _, e ) =>
		{
			if( ( e.OriginalSource as DependencyObject ).FindAncestor<TableViewRow>( table ) is not null ) {
				action();
			}
		};
		table.DoubleTapped += handler;
		return DisposeAction.Create( () => table.DoubleTapped -= handler );
	}

	/// <summary>
	/// Replaces <see cref="ListViewBase.SelectedItems"/> in a single guarded batch, firing <see cref="SelectionBatchCompleted"/> once.
	/// </summary>
	public void SetSelectionBatch( IReadOnlyList<object> items )
		=> ApplySelection(
			items is List<object> list ? list : [ .. items ],
			_anchorIndex,
			reconcileOnRelease: false,
			refreshIfUnchanged: false );

	private void ApplyLeanTemplates()
	{
		if( Application.Current?.Resources is not { } resources )
			return;
		if( resources.TryGetValue( "LeanTableViewRowStyle", out object? row ) && row is Style rowStyle )
			ItemContainerStyle = rowStyle;
		if( resources.TryGetValue( "LeanTableViewCellStyle", out object? cell ) && cell is Style cellStyle )
			Resources[ typeof( TableViewCell ) ] = CellStyle = cellStyle;
	}

	private void SetThemeSubscription( bool subscribe )
	{
		this._loadedScope.Clear();
		if( !subscribe || Application.Current is null ) {
			return;
		}
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			_ = this._loadedScope.Add( cache.Subscribe( this.OnAppThemeChanged ) );
		}
	}

	private void OnEntryTableLoaded( object sender, RoutedEventArgs e )
	{
		_isTableLoaded = true;
		SetThemeSubscription( true );
#if !WINDOWS
		if( _visibilityCallbackToken == 0 )
			_visibilityCallbackToken = RegisterPropertyChangedCallback( VisibilityProperty, OnVisibilityPropertyChanged );
		RepairAllRowCellsSoon();
#endif
		RefreshAllRowHighlights();
		DropHeaderShadows();
	}

	private void OnEntryTableUnloaded( object sender, RoutedEventArgs e )
	{
		_isTableLoaded = false;
		_lastHoverSource = null;
		SetThemeSubscription( false );
		SetHoveredRow( null );
		foreach( TableViewRow row in _realizedRows ) {
			if( _rowHosts.TryGetValue( row, out RowHighlightHost? host ) ) {
				host.DeferredGeneration++;
				ClearDeferredHooks( row, host );
			}
		}
#if !WINDOWS
		if( _visibilityCallbackToken != 0 )
		{
			UnregisterPropertyChangedCallback( VisibilityProperty, _visibilityCallbackToken );
			_visibilityCallbackToken = 0;
		}
		if( _headerShadowLayoutHandler is { } handler )
		{
			LayoutUpdated -= handler;
			_headerShadowLayoutHandler = null;
		}
		_pendingCellRepairs.Clear();
		_pendingCellRepairSet.Clear();
		_repairLoadedHooked.Clear();
		_repairRetryCounts.Clear();
		_cellRepairScheduled = false;
#endif
	}

	private void OnAppThemeChanged()
	{
		InvalidateHighlightBrushes();
		RefreshAllRowHighlights();
	}

	private void OnItemsVectorChanged( IObservableVector<object> sender, IVectorChangedEventArgs e )
	{
		if( !UseAlternatingRowColors || _realizedRows.Count == 0 || e.CollectionChange == CollectionChange.ItemChanged
			|| ( e.CollectionChange == CollectionChange.ItemInserted && e.Index >= ( uint )Math.Max( 0, Items.Count - 1 ) ) )
			return;
		ScheduleAlternateRowRefresh();
	}

	private void ScheduleAlternateRowRefresh()
	{
		if( _alternateRefreshScheduled )
			return;
		_alternateRefreshScheduled = true;
		void Refresh()
		{
			_alternateRefreshScheduled = false;
			if( UseAlternatingRowColors && _realizedRows.Count > 0 )
				RefreshAllRowHighlights();
		}
		if( DispatcherQueue is not { } queue || !queue.TryEnqueue( DispatcherQueuePriority.Low, Refresh ) )
			Refresh();
	}

	private void OnTableSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		this._selectedLookupDirty = true;
		if( this._isUpdatingSelection )
			return;
		if( e.AddedItems is { Count: > 0 } ) {
			foreach( object added in e.AddedItems )
				this._justAddedByTableView.Add( added );
			this.ScheduleClearJustAdded();
			int idx = this.Items.IndexOf( e.AddedItems[ e.AddedItems.Count - 1 ] );
			if( idx >= 0 )
				this._anchorIndex = idx;
		}
		int deltaCount = ( e.AddedItems?.Count ?? 0 ) + ( e.RemovedItems?.Count ?? 0 );
		if( deltaCount is > 0 and <= 4 && this._realizedRows.Count > 8 ) {
			HashSet<object>? selectedSet = this.GetSelectedSet();
			HighlightPalette palette = EnsureHighlightPalette( this );
			bool allRealized = true;
			if( e.RemovedItems is { Count: > 0 } ) {
				for( int i = 0; i < e.RemovedItems.Count; i++ ) {
					if( this.ContainerFromItem( e.RemovedItems[ i ] ) is TableViewRow row && this._realizedRows.Contains( row ) )
						this.UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet, palette );
					else
						allRealized = false;
				}
			}
			if( e.AddedItems is { Count: > 0 } ) {
				for( int i = 0; i < e.AddedItems.Count; i++ ) {
					if( this.ContainerFromItem( e.AddedItems[ i ] ) is TableViewRow row && this._realizedRows.Contains( row ) )
						this.UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet, palette );
					else
						allRealized = false;
				}
			}
			if( allRealized )
				return;
		}
		this.RefreshAllRowHighlights();
	}

	private void ScheduleClearJustAdded()
	{
		if( _clearJustAddedScheduled )
			return;
		_clearJustAddedScheduled = true;
		void Clear()
		{
			_clearJustAddedScheduled = false;
			_justAddedByTableView.Clear();
		}
		if( DispatcherQueue is not { } queue || !queue.TryEnqueue( Clear ) )
			Clear();
	}

	private void OnRowPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		if( SelectionMode == ListViewSelectionMode.None || FindAncestorRow( e.OriginalSource as DependencyObject ) is not { } row )
			return;
		int index = IndexFromContainer( row );
		object? item = ItemFromContainer( row );
		if( index < 0 || item is null )
			return;

		PointerPointProperties props = e.GetCurrentPoint( this ).Properties;
		if( props.IsRightButtonPressed ) {
			if( !SelectedItems.Contains( item ) ) {
				_hoveredRow = row;
				_realizedRows.Add( row );
				ApplySelection( [ item ], index, reconcileOnRelease: false, refreshIfUnchanged: true );
			} else {
				SetHoveredRow( row );
			}
			return;
		}
		if( !props.IsLeftButtonPressed )
			return;

		// Cancel drag-selection & pointer capture that TableViewCell.OnPointerPressed may have started.
		base.OnPointerReleased( e );

		bool ctrl = IsKeyDown( e, VirtualKeyModifiers.Control, VirtualKey.Control );
		bool shift = IsKeyDown( e, VirtualKeyModifiers.Shift, VirtualKey.Shift );
		TableViewRow? previousHover = _hoveredRow;
		_hoveredRow = row;
		_realizedRows.Add( row );

		bool refreshedAll = SelectionMode switch
		{
			ListViewSelectionMode.Single => ApplySelection( [ item ], index, reconcileOnRelease: true, refreshIfUnchanged: false ),
			ListViewSelectionMode.Multiple => ToggleItemSelection( item, index ),
			ListViewSelectionMode.Extended => ApplyExtendedSelection( item, index, ctrl, shift ),
			_ => false,
		};
		if( !refreshedAll ) {
			if( previousHover is not null && !ReferenceEquals( previousHover, row ) && _realizedRows.Contains( previousHover ) )
				UpdateRowHighlight( previousHover, previousHover.Content );
			UpdateRowHighlight( row, item );
		}

		_justAddedByTableView.Clear();
		row.Focus( FocusState.Pointer );
		e.Handled = true;
	}

	private void OnRowPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( SelectionMode == ListViewSelectionMode.None ) {
			_lastHoverSource = null;
			SetHoveredRow( null );
			return;
		}
		if( ReferenceEquals( e.OriginalSource, _lastHoverSource ) )
			return;
		_lastHoverSource = e.OriginalSource;
		SetHoveredRow( FindAncestorRow( e.OriginalSource as DependencyObject ) );
	}

	private void OnTablePointerExited( object sender, PointerRoutedEventArgs e )
	{
		_lastHoverSource = null;
		SetHoveredRow( null );
	}

	private void OnRowPointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( _expectedSelectionAfterRelease is not { } expected )
			return;
		_expectedSelectionAfterRelease = null;
		if( !EntrySelectionRules.SelectionMatches( SelectedItems, expected ) )
			ApplySelection( expected, _anchorIndex, reconcileOnRelease: false );
	}

	protected override void OnPointerMoved( PointerRoutedEventArgs e )
	{
		if( ShowDragRectangle )
			base.OnPointerMoved( e );
	}

	protected override void OnPointerCaptureLost( PointerRoutedEventArgs e )
	{
		ResetPointerInteraction( e );
		base.OnPointerCaptureLost( e );
	}

	protected override void OnPointerCanceled( PointerRoutedEventArgs e )
	{
		ResetPointerInteraction( e );
		base.OnPointerCanceled( e );
	}

	private void ResetPointerInteraction( PointerRoutedEventArgs e )
	{
		_expectedSelectionAfterRelease = null;
		SetHoveredRow( null );
		base.OnPointerReleased( e );
	}

	protected override void PrepareContainerForItemOverride( DependencyObject element, object item )
	{
		base.PrepareContainerForItemOverride( element, item );
		if( element is TableViewRow row )
			AttachRealizedRow( row, item, applyStyle: true, itemIndex: -1 );
	}

	protected override void ClearContainerForItemOverride( DependencyObject element, object item )
	{
		if( element is TableViewRow row )
			DetachRealizedRow( row );
		base.ClearContainerForItemOverride( element, item );
	}

	private void OnRowContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not TableViewRow row )
			return;
		if( args.InRecycleQueue )
			DetachRealizedRow( row );
		else
			AttachRealizedRow( row, args.Item, applyStyle: false, itemIndex: args.ItemIndex );
	}

	private void AttachRealizedRow( TableViewRow row, object? item, bool applyStyle, int itemIndex )
	{
		_realizedRows.Add( row );
#if !WINDOWS
		if( row.TableView is null )
		{
			try
			{
				SetRowTableView( row, this );
			}
			catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) { }
		}
		if( applyStyle && ItemContainerStyle is { } style && !ReferenceEquals( row.Style, style ) )
			row.Style = style;
		_repairRetryCounts.Remove( row );
		if( !( applyStyle && row.IsLoaded ) )
			EnsureRowCellsSoon( row );
#endif
		if( _rowHosts.TryGetValue( row, out RowHighlightHost? existing ) )
			existing.DeferredRetries = 0;
		UpdateRowHighlight( row, item, itemIndex );
		if( UseAlternatingRowColors && itemIndex < 0 && !( applyStyle && ItemsPanelRoot is ItemsStackPanel ) && IndexFromContainer( row ) < 0 )
			ScheduleAlternateRowRefresh();
	}

	private void DetachRealizedRow( TableViewRow row )
	{
		_realizedRows.Remove( row );
#if !WINDOWS
		_repairRetryCounts.Remove( row );
#endif
		if( ReferenceEquals( _hoveredRow, row ) ) {
			_hoveredRow = null;
			_lastHoverSource = null;
		}
		ResetRowHighlight( row );
	}

	private bool ApplyExtendedSelection( object item, int index, bool ctrl, bool shift )
	{
		if( !shift && ctrl )
			return ToggleItemSelection( item, index );
		var (target, nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			Items, SelectedItems, _anchorIndex, index, item, ctrl, shift, _justAddedByTableView );
		return ApplySelection( target, nextAnchor, reconcileOnRelease: true, refreshIfUnchanged: false );
	}

	private bool ToggleItemSelection( object item, int index )
	{
		var (_, _, wasSelectedBeforePress) = EntrySelectionRules.ComputeToggleSelection(
			SelectedItems, item, _justAddedByTableView.Contains( item ) );
		_anchorIndex = index;

		if( SelectionMode == ListViewSelectionMode.Single )
			return ApplySelection( wasSelectedBeforePress ? [] : [ item ], index, reconcileOnRelease: true, refreshIfUnchanged: false );

		bool changed = false;
		MutateSelectionBatch( () => {
			if( wasSelectedBeforePress )
				changed = SelectedItems.Remove( item );
			else if( !SelectedItems.Contains( item ) ) {
				SelectedItems.Add( item );
				changed = true;
			}
			_expectedSelectionAfterRelease = [ .. SelectedItems ];
		}, notify: () => changed );
		return changed;
	}

	private bool ApplySelection( List<object> target, int anchorIndex, bool reconcileOnRelease, bool refreshIfUnchanged = true )
	{
		_anchorIndex = anchorIndex;
		_expectedSelectionAfterRelease = reconcileOnRelease ? target : null;

		if( EntrySelectionRules.SelectionMatches( SelectedItems, target ) ) {
			if( refreshIfUnchanged )
				RefreshAllRowHighlights();
			return refreshIfUnchanged;
		}

		MutateSelectionBatch( () => {
			if( SelectionMode == ListViewSelectionMode.Single ) {
				SelectedItem = target.Count > 0 ? target[ 0 ] : null;
				return;
			}
			SelectedItems.Clear();
			if( target.Count == 1 )
				SelectedItem = target[ 0 ];
			else {
				for( int i = 0; i < target.Count; i++ )
					SelectedItems.Add( target[ i ] );
			}
		} );
		return true;
	}

	private void MutateSelectionBatch( Action mutate, Func<bool>? notify = null )
	{
		UiGuards.RunSuppressed( ref this._isUpdatingSelection, () => {
			mutate();
			this._selectedLookupDirty = true;
		} );

		if( notify is null || notify() ) {
			this.RefreshAllRowHighlights();
			this.SelectionBatchCompleted?.Invoke( this, EventArgs.Empty );
		}
	}

	private void SetHoveredRow( TableViewRow? next )
	{
		if( ReferenceEquals( _hoveredRow, next ) )
			return;
		TableViewRow? previous = _hoveredRow;
		_hoveredRow = next;

		if( previous is not null && _realizedRows.Contains( previous ) )
			UpdateHoveredRowHighlight( previous, hovered: false );
		if( next is not null ) {
			_realizedRows.Add( next );
			UpdateHoveredRowHighlight( next, hovered: true );
		}
	}

	private void UpdateHoveredRowHighlight( TableViewRow row, bool hovered )
	{
		HighlightPalette palette = EnsureHighlightPalette( row );
		if( _rowHosts.TryGetValue( row, out RowHighlightHost? host )
			&& IsHostAttachedToRow( row, host )
			&& host.AppliedSelected is bool selected
			&& host.AppliedAlternate is bool alternate
			&& ReferenceEquals( host.AppliedPalette, palette ) ) {
			ApplyOverlayVisuals( host, selected, hovered && SelectionMode != ListViewSelectionMode.None, alternate, palette );
			return;
		}
		UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet: null, palette );
	}

	private HashSet<object>? GetSelectedSet()
	{
		if( this.SelectionMode == ListViewSelectionMode.None || this.SelectedItems.Count <= 1 )
			return null;
		if( this._selectedLookupDirty || this._selectedLookup is null ) {
			this._selectedLookup ??= new HashSet<object>( this.SelectedItems.Count );
			this._selectedLookup.Clear();
			for( int i = 0; i < this.SelectedItems.Count; i++ ) {
				if( this.SelectedItems[ i ] is { } item )
					this._selectedLookup.Add( item );
			}
			this._selectedLookupDirty = false;
		}
		return this._selectedLookup;
	}

	private void RefreshAllRowHighlights()
	{
		if( this._realizedRows.Count == 0 )
			return;
		HashSet<object>? selectedSet = this.GetSelectedSet();
		HighlightPalette palette = EnsureHighlightPalette( this );
		foreach( TableViewRow row in this._realizedRows )
			this.UpdateRowHighlightCore( row, NormalizeItem( row.Content ), selectedSet, palette );
	}

	private void UpdateRowHighlight( TableViewRow row, object? item, int itemIndex = -1 )
		=> this.UpdateRowHighlightCore(
			row,
			NormalizeItem( item ) ?? NormalizeItem( row.Content ),
			this.GetSelectedSet(),
			EnsureHighlightPalette( row ),
			itemIndex );

	private void UpdateRowHighlightCore(
		TableViewRow row,
		object? item,
		HashSet<object>? selectedSet,
		HighlightPalette palette,
		int itemIndex = -1 )
	{
		RowHighlightHost host = _rowHosts.GetOrCreateValue( row );
		host.PendingItem = item;
		if( itemIndex >= 0 )
			host.PendingItemIndex = itemIndex;

		if( !TryEnsureHostAttached( row, host ) ) {
			ScheduleDeferredHighlightAttach( row, host );
			return;
		}
		if( host.DeferredHooked ) {
			host.DeferredGeneration++;
			ClearDeferredHooks( row, host );
		}
		ApplyRowVisuals( row, host, item, selectedSet, palette, itemIndex );
	}

	private void ApplyRowVisuals(
		TableViewRow row,
		RowHighlightHost host,
		object? item,
		HashSet<object>? selectedSet,
		HighlightPalette palette,
		int itemIndex = -1 )
	{
		int resolvedIndex = UseAlternatingRowColors
			? ( itemIndex >= 0 ? itemIndex : ( host.PendingItemIndex >= 0 ? host.PendingItemIndex : IndexFromContainer( row ) ) )
			: -1;
		ApplyOverlayVisuals(
			host,
			IsRowSelected( row, item, selectedSet ),
			ReferenceEquals( _hoveredRow, row ) && SelectionMode != ListViewSelectionMode.None,
			resolvedIndex >= 0 && ( resolvedIndex & 1 ) == 1,
			palette );
	}

	private void ResetRowHighlight( TableViewRow row )
	{
		if( !_rowHosts.TryGetValue( row, out RowHighlightHost? host ) )
			return;
		host.PendingItem = null;
		host.PendingItemIndex = -1;
		host.DeferredGeneration++;
		host.DeferredRetries = 0;
		ClearDeferredHooks( row, host );
		// Keep AlternateStripe and Overlay attached to the recycled container's Grid to avoid visual-tree
		// Children.Remove/Insert layout churn on every scrolled row; only hide them until reuse.
		ApplyOverlayVisuals( host, selected: false, hovered: false, alternate: false, palette: null );
	}

	private static void ClearDeferredHooks( TableViewRow row, RowHighlightHost host )
	{
		host.DeferredHooked = false;
		if( host.LoadedHandler is { } loadedHandler ) {
			row.Loaded -= loadedHandler;
			host.LoadedHandler = null;
		}
		if( host.SizeChangedHandler is { } sizeChangedHandler ) {
			row.SizeChanged -= sizeChangedHandler;
			host.SizeChangedHandler = null;
		}
		if( host.LayoutHandler is { } layoutHandler ) {
			row.LayoutUpdated -= layoutHandler;
			host.LayoutHandler = null;
		}
	}

	private static void DetachHostElements( RowHighlightHost host )
	{
		if( host.PresenterUnloadedHandler is { } unloadedHandler && host.AttachedPresenter is { } prevPresenter )
			prevPresenter.Unloaded -= unloadedHandler;
		host.PresenterUnloadedHandler = null;
		if( host.AlternateStripe.Parent is Panel stripeParent )
			stripeParent.Children.Remove( host.AlternateStripe );
		if( host.Overlay.Parent is Panel overlayParent )
			overlayParent.Children.Remove( host.Overlay );
		host.IsAttached = false;
		host.AttachedPresenter = null;
		host.AttachedGrid = null;
		host.AppliedSelected = host.AppliedHovered = host.AppliedAlternate = null;
		host.AppliedPalette = null;
	}

	private static void ApplyOverlayVisuals(
		RowHighlightHost host,
		bool selected,
		bool hovered,
		bool alternate,
		HighlightPalette? palette )
	{
		if( host.AppliedSelected == selected
			&& host.AppliedHovered == hovered
			&& host.AppliedAlternate == alternate
			&& ReferenceEquals( host.AppliedPalette, palette ) ) {
			return;
		}
		host.AppliedSelected = selected;
		host.AppliedHovered = hovered;
		host.AppliedAlternate = alternate;
		host.AppliedPalette = palette;

		if( alternate && palette is not null ) {
			host.AlternateStripe.Background = palette.Alternate;
			host.AlternateStripe.Visibility = Visibility.Visible;
		} else {
			host.AlternateStripe.Background = null;
			host.AlternateStripe.Visibility = Visibility.Collapsed;
		}

		if( ( selected || hovered ) && palette is not null ) {
			host.Overlay.Background = selected ? ( hovered ? palette.SelectedHover : palette.Selected ) : palette.Hover;
			host.Overlay.Visibility = Visibility.Visible;
			if( selected )
				host.Indicator.Fill = palette.Indicator;
			host.Indicator.Visibility = selected.ToVisibility();
			return;
		}

		host.Indicator.Visibility = Visibility.Collapsed;
		host.Overlay.Background = null;
		host.Overlay.Visibility = Visibility.Collapsed;
	}

	private void ScheduleDeferredHighlightAttach( TableViewRow row, RowHighlightHost host )
	{
		if( host.DeferredHooked ) {
			if( !row.IsLoaded || host.LayoutHandler is not null )
				return;
			ClearDeferredHooks( row, host );
		}
		host.DeferredHooked = true;
		int generation = ++host.DeferredGeneration;

		bool TryReapply()
		{
			if( generation != host.DeferredGeneration )
				return true;
			if( !_realizedRows.Contains( row ) ) {
				ClearDeferredHooks( row, host );
				return true;
			}
			if( !TryEnsureHostAttached( row, host ) )
				return false;
			int resolvedIndex = IndexFromContainer( row );
			if( resolvedIndex < 0 )
				resolvedIndex = host.PendingItemIndex;
			ClearDeferredHooks( row, host );
			object? targetItem = NormalizeItem( host.PendingItem ) ?? NormalizeItem( row.Content );
			ApplyRowVisuals( row, host, targetItem, selectedSet: null, EnsureHighlightPalette( row ), resolvedIndex );
			if( UseAlternatingRowColors && resolvedIndex < 0 )
				ScheduleAlternateRowRefresh();
			return true;
		}

		void ScheduleLowRetry()
		{
			if( DispatcherQueue is not { } queue )
				return;
			queue.TryEnqueue( DispatcherQueuePriority.Low, () => {
				if( generation != host.DeferredGeneration || !_realizedRows.Contains( row ) )
					return;
				if( TryReapply() )
					return;
				if( ++host.DeferredRetries >= MaxDeferredAttachRetries )
					ClearDeferredHooks( row, host );
				else if( row.TableView is null )
					ScheduleLowRetry();
			} );
		}

		void HookLayoutAndRetry()
		{
			if( generation != host.DeferredGeneration || !_realizedRows.Contains( row ) )
				return;
			if( host.SizeChangedHandler is null ) {
				SizeChangedEventHandler? onSizeChanged = null;
				onSizeChanged = ( _, _ ) => {
					if( TryReapply() )
						ClearDeferredHooks( row, host );
				};
				host.SizeChangedHandler = onSizeChanged;
				row.SizeChanged += onSizeChanged;
			}
			if( host.LayoutHandler is null ) {
				EventHandler<object>? onLayout = null;
				onLayout = ( _, _ ) => {
					if( row.TableView is null || row.ActualHeight <= 0 )
						return;
					if( TryReapply() || ++host.DeferredRetries >= MaxDeferredAttachRetries )
						ClearDeferredHooks( row, host );
				};
				host.LayoutHandler = onLayout;
				row.LayoutUpdated += onLayout;
			}
			ScheduleLowRetry();
		}

		if( !row.IsLoaded ) {
			RoutedEventHandler? handler = null;
			handler = ( _, _ ) => {
				row.Loaded -= handler;
				if( ReferenceEquals( host.LoadedHandler, handler ) )
					host.LoadedHandler = null;
				if( !TryReapply() )
					HookLayoutAndRetry();
			};
			host.LoadedHandler = handler;
			row.Loaded += handler;
		} else {
			HookLayoutAndRetry();
		}
	}

	private static bool IsHostAttachedToRow( TableViewRow row, RowHighlightHost host )
		=> host.IsAttached
			&& host.AttachedPresenter is { } attachedPresenter
			&& host.AttachedGrid is { } attachedGrid
			&& ReferenceEquals( host.Overlay.Parent, attachedGrid )
			&& ReferenceEquals( host.AlternateStripe.Parent, attachedGrid )
			&& ( row.RowPresenter is { } currentPresenter
				? ReferenceEquals( currentPresenter, attachedPresenter )
				: IsDescendantOf( attachedGrid, row ) );

	private bool TryEnsureHostAttached( TableViewRow row, RowHighlightHost host )
	{
		if( row.TableView is null || VisualTreeHelper.GetChildrenCount( row ) == 0 )
			return false;

		if( host.IsAttached ) {
			if( IsHostAttachedToRow( row, host ) )
				return true;
			DetachHostElements( host );
		}

		TableViewRowPresenter? rowPresenter = TryGetLeanRowPresenter( row ) ?? FindRowPresenterAndHideChrome( row );
		if( rowPresenter is null )
			return false;

		if( VisualTreeHelper.GetChildrenCount( rowPresenter ) == 0
			|| VisualTreeHelper.GetChild( rowPresenter, 0 ) is not Grid rootGrid ) {
			return false;
		}

		RepairStaleRowPresenter( row, rowPresenter );

		if( host.AlternateStripe.Parent is Panel oldStripeParent && !ReferenceEquals( oldStripeParent, rootGrid ) )
			oldStripeParent.Children.Remove( host.AlternateStripe );
		if( host.Overlay.Parent is Panel oldParent && !ReferenceEquals( oldParent, rootGrid ) )
			oldParent.Children.Remove( host.Overlay );
		if( !rootGrid.Children.Contains( host.AlternateStripe ) ) {
			Grid.SetRow( host.AlternateStripe, 0 );
			rootGrid.Children.Insert( 0, host.AlternateStripe );
		}
		if( !rootGrid.Children.Contains( host.Overlay ) ) {
			Grid.SetRow( host.Overlay, 0 );
			rootGrid.Children.Insert( rootGrid.Children.IndexOf( host.AlternateStripe ) + 1, host.Overlay );
		}
		host.AttachedPresenter = rowPresenter;
		host.AttachedGrid = rootGrid;
		host.IsAttached = true;

		RoutedEventHandler? onPresenterUnloaded = null;
		onPresenterUnloaded = ( _, _ ) => {
			rowPresenter.Unloaded -= onPresenterUnloaded;
			if( ReferenceEquals( host.PresenterUnloadedHandler, onPresenterUnloaded ) )
				host.PresenterUnloadedHandler = null;
			if( !ReferenceEquals( host.AttachedPresenter, rowPresenter ) )
				return;
			DetachHostElements( host );
			if( _isTableLoaded && _realizedRows.Contains( row ) )
				ScheduleDeferredHighlightAttach( row, host );
		};
		host.PresenterUnloadedHandler = onPresenterUnloaded;
		rowPresenter.Unloaded += onPresenterUnloaded;
		return true;
	}

	private static void RepairStaleRowPresenter( TableViewRow row, TableViewRowPresenter presenter )
	{
		if( row.TableView is not { } owner || ReferenceEquals( presenter.TableView, owner ) )
			return;
		try {
			if( !ReferenceEquals( presenter.TableViewRow, row ) )
				SetPresenterTableViewRow( presenter, row );
			SetPresenterTableView( presenter, owner );
			CallSetRowHeaderVisibility( presenter );
			CallSetRowDetailsVisibility( presenter );
			CallSetGroupIndent( presenter );
		} catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException ) { }
	}

	private static bool IsDescendantOf( DependencyObject child, DependencyObject ancestor )
	{
		for( DependencyObject? current = VisualTreeHelper.GetParent( child );
			current is not null;
			current = VisualTreeHelper.GetParent( current ) ) {
			if( ReferenceEquals( current, ancestor ) )
				return true;
		}
		return false;
	}

	private static TableViewRowPresenter? TryGetLeanRowPresenter( TableViewRow row )
		=> VisualTreeHelper.GetChildrenCount( row ) == 1
			&& VisualTreeHelper.GetChild( row, 0 ) is Grid leanGrid
			&& VisualTreeHelper.GetChildrenCount( leanGrid ) == 1
			&& VisualTreeHelper.GetChild( leanGrid, 0 ) is TableViewRowPresenter leanPresenter
			? leanPresenter
			: null;

	private static TableViewRowPresenter? FindRowPresenterAndHideChrome( TableViewRow row )
	{
		TableViewRowPresenter? rowPresenter = null;
		WalkVisualTree( row, current => {
			if( current is TableViewRowPresenter presenter ) {
				rowPresenter ??= presenter;
				return false;
			}
#if WINDOWS
			if( current is ListViewItemPresenter chrome ) {
				Brush transparent = s_transparentBrush ??= new SolidColorBrush( Color.FromArgb( 0, 0, 0, 0 ) );
				chrome.PointerOverBackground = chrome.SelectedBackground = chrome.SelectedPointerOverBackground
					= chrome.PressedBackground = chrome.SelectedPressedBackground = transparent;
				chrome.SelectionIndicatorVisualEnabled = false;
			}
#else
			if( current is Border { Name: "SelectionBackground" or "SelectionIndicator" } border )
				border.Visibility = Visibility.Collapsed;
#endif
			return true;
		} );
		return rowPresenter;
	}

	private bool IsRowSelected( TableViewRow row, object? item, HashSet<object>? selectedSet )
	{
		if( SelectionMode == ListViewSelectionMode.None )
			return false;
		item = NormalizeItem( item );
		if( selectedSet is not null )
			return item is not null ? selectedSet.Contains( item ) : row.IsSelected;
		if( item is null )
			return row.IsSelected;
		if( SelectionMode == ListViewSelectionMode.Single )
			return SelectedItem is { } single && ( ReferenceEquals( single, item ) || Equals( single, item ) );
		return SelectedItems.Count switch {
			0 => false,
			1 => ReferenceEquals( SelectedItems[ 0 ], item ) || Equals( SelectedItems[ 0 ], item ),
			_ => SelectedItems.Contains( item ),
		};
	}

	private static object? NormalizeItem( object? item )
		=> ReferenceEquals( item, DependencyProperty.UnsetValue ) ? null : item;

	private static HighlightPalette EnsureHighlightPalette( FrameworkElement? fallback )
	{
		ThemeBrushCache? cache = Application.Current is not null ? ThemeBrushCache.ActiveInstance : null;
		long cacheGeneration = cache?.Generation ?? 0;
		if( cache is not null && !s_highlightCacheDirty && s_cachedBrushGeneration == cacheGeneration && s_cachedPalette is not null ) {
			return s_cachedPalette;
		}

		bool isDark = cache is not null
			? cache.IsDarkActive
			: fallback?.ActualTheme == ElementTheme.Dark;
		SolidColorBrush? accentBrush = ResolveSolid( cache, "AccentFillColorDefaultBrush", isDark, fallback )
			?? ResolveSolid( cache, "PrimaryBrush", isDark, fallback );
		Color accent = accentBrush?.Color
			?? ( isDark ? Color.FromArgb( 0xFF, 0x60, 0xCD, 0xFF ) : Color.FromArgb( 0xFF, 0x00, 0x5F, 0xB8 ) );
		Color alternate = ResolveSolid( cache, "TableViewRowBackgroundAlternate", isDark, fallback )?.Color
			?? ( isDark
				? Color.FromArgb( 0x0B, 0xE2, 0xE2, 0xE9 )
				: Color.FromArgb( 0x09, 0x1A, 0x1B, 0x21 ) );
		Color hoverColor = ResolveSolid( cache, "TableViewRowBackgroundPointerOver", isDark, fallback )?.Color
			?? ( isDark ? Color.FromArgb( 0x24, 0xFF, 0xFF, 0xFF ) : Color.FromArgb( 0x16, 0x00, 0x00, 0x00 ) );
		Color selectedColor = ResolveSolid( cache, "TableViewRowBackgroundSelected", isDark, fallback )?.Color
			?? Color.FromArgb( isDark ? (byte)0x3D : (byte)0x2E, accent.R, accent.G, accent.B );
		Color selectedHoverColor = ResolveSolid( cache, "TableViewRowBackgroundSelectedPointerOver", isDark, fallback )?.Color
			?? Color.FromArgb( isDark ? (byte)0x54 : (byte)0x40, accent.R, accent.G, accent.B );

		if( s_highlightCacheDirty
			|| s_cachedBrushGeneration != cacheGeneration
			|| s_cachedDark != isDark
			|| s_cachedAccent != accent
			|| s_cachedAlternate != alternate
			|| s_cachedHover != hoverColor
			|| s_cachedSelected != selectedColor
			|| s_cachedSelectedHover != selectedHoverColor
			|| s_cachedPalette is null ) {
			s_cachedBrushGeneration = cacheGeneration;
			s_cachedDark = isDark;
			s_cachedAccent = accent;
			s_cachedAlternate = alternate;
			s_cachedHover = hoverColor;
			s_cachedSelected = selectedColor;
			s_cachedSelectedHover = selectedHoverColor;
			s_highlightCacheDirty = false;
			s_cachedPalette = new HighlightPalette(
				Alternate: new SolidColorBrush( alternate ),
				Hover: new SolidColorBrush( hoverColor ),
				Selected: new SolidColorBrush( selectedColor ),
				SelectedHover: new SolidColorBrush( selectedHoverColor ),
				Indicator: new SolidColorBrush( Color.FromArgb( 0xFF, accent.R, accent.G, accent.B ) ) );
		}
		return s_cachedPalette;
	}

	private static SolidColorBrush? ResolveSolid( ThemeBrushCache? cache, string key, bool isDark, FrameworkElement? fallback )
	{
		return cache is not null
			? cache.TryGetSolid( key, isDark, fallback )
			: KernelThemeBrushes.TryGetSolid( key, isDark, fallback );
	}

	private static bool IsKeyDown( PointerRoutedEventArgs e, VirtualKeyModifiers modifierFlag, VirtualKey key )
		=> ( e.KeyModifiers & modifierFlag ) != 0 || KeyboardHelper.IsDown( key );

	private TableViewRow? FindAncestorRow( DependencyObject? source )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, this );
			current = VisualTreeHelper.GetParent( current ) ) {
			if( current is TableViewRow row )
				return row;
			if( current is TableViewHeaderRow or TableViewColumnHeader or ScrollBar or ButtonBase )
				return null;
		}
		return null;
	}

	private static void WalkVisualTree( DependencyObject root, Func<DependencyObject, bool> visitAndDescend )
	{
		Queue<DependencyObject> queue = new();
		queue.Enqueue( root );
		while( queue.Count > 0 ) {
			DependencyObject current = queue.Dequeue();
			if( !visitAndDescend( current ) )
				continue;
			int count = VisualTreeHelper.GetChildrenCount( current );
			for( int i = 0; i < count; i++ )
				queue.Enqueue( VisualTreeHelper.GetChild( current, i ) );
		}
	}

	private void DropHeaderShadows()
	{
#if !WINDOWS
		if( _headerShadowsDropped || _headerShadowLayoutHandler is not null )
			return;
		void TryDropOrWatch()
		{
			if( _headerShadowsDropped || _headerShadowLayoutHandler is not null )
				return;
			if( Visibility == Visibility.Visible && TryDropHeaderShadows() )
			{
				_headerShadowsDropped = true;
				return;
			}
			int attempts = 0;
			void OnLayoutUpdated( object? sender, object e )
			{
				if( Visibility != Visibility.Visible || ( !TryDropHeaderShadows() && ++attempts < 10 ) )
					return;
				_headerShadowsDropped = true;
				LayoutUpdated -= OnLayoutUpdated;
				_headerShadowLayoutHandler = null;
			}
			_headerShadowLayoutHandler = OnLayoutUpdated;
			LayoutUpdated += OnLayoutUpdated;
		}
		if( DispatcherQueue is not { } dq || !dq.TryEnqueue( DispatcherQueuePriority.Low, TryDropOrWatch ) )
			TryDropOrWatch();
#endif
	}

#if !WINDOWS
	private void OnVisibilityPropertyChanged( DependencyObject sender, DependencyProperty dp )
	{
		if( Visibility == Visibility.Visible )
		{
			RepairAllRowCellsSoon();
			DropHeaderShadows();
		}
	}

	private bool TryDropHeaderShadows()
	{
		bool foundHeader = false;
		WalkVisualTree( this, current =>
		{
			if( current is TableViewRow or ItemsPresenter )
				return false;
			if( current is TableViewHeaderRow )
				foundHeader = true;
			if( current is UIElement { Shadow: not null } shadowed )
			{
				shadowed.Shadow = null;
				shadowed.Translation = default;
			}
			return true;
		} );
		return foundHeader;
	}

	private bool EnqueueCellRepair( TableViewRow row )
	{
		if( !_pendingCellRepairSet.Add( row ) )
			return false;
		_pendingCellRepairs.Enqueue( row );
		return true;
	}

	private (int VisibleColumns, int VisibleScrollable) CountVisibleColumns()
	{
		int visibleColumns = 0, visibleScrollable = 0;
		foreach( TableViewColumn column in Columns )
		{
			if( column.Visibility != Visibility.Visible )
				continue;
			visibleColumns++;
			if( !column.IsFrozen )
				visibleScrollable++;
		}
		return (visibleColumns, visibleScrollable);
	}

	private void EnsureRowCellsSoon( TableViewRow row )
	{
		if( row.IsLoaded && this._pendingCellRepairs.Count <= ImmediateRepairRowThreshold ) {
			(int visibleColumns, int visibleScrollable) = this.CountVisibleColumns();
			if( row.Cells.Count >= visibleColumns && visibleScrollable == 0 )
				return;
			if( this.RepairRowCells( row, visibleColumns, visibleScrollable ) ) {
				this._repairRetryCounts.Remove( row );
				this.UpdateRowHighlight( row, row.Content );
				return;
			}
		}
		if( this.EnqueueCellRepair( row ) )
			this.ScheduleCellRepairDrain();
	}

	private void RepairAllRowCellsSoon()
	{
		bool added = false;
		foreach( TableViewRow row in _realizedRows )
			added |= EnqueueCellRepair( row );
		if( added )
			ScheduleCellRepairDrain();
	}

	private void ScheduleCellRepairDrain( bool forceLowPriority = false )
	{
		if( _cellRepairScheduled || DispatcherQueue is not { } dq )
			return;
		_cellRepairScheduled = true;
		DispatcherQueuePriority priority = !forceLowPriority && _pendingCellRepairs.Count <= ImmediateRepairRowThreshold
			? DispatcherQueuePriority.Normal
			: DispatcherQueuePriority.Low;
		if( !dq.TryEnqueue( priority, DrainCellRepairs ) )
			_cellRepairScheduled = false;
	}

	private void DrainCellRepairs()
	{
		_cellRepairScheduled = false;
		if( _pendingCellRepairs.Count == 0 || Visibility != Visibility.Visible )
			return;

		var (visibleColumns, visibleScrollable) = CountVisibleColumns();
		if( visibleColumns == 0 )
		{
			_pendingCellRepairs.Clear();
			_pendingCellRepairSet.Clear();
			return;
		}

		Stopwatch sw = Stopwatch.StartNew();
		int processed = 0;
		List<TableViewRow>? retryRows = null;

		while( _pendingCellRepairs.Count > 0 )
		{
			if( processed > 0 && sw.ElapsedMilliseconds >= CellRepairFrameBudgetMs )
			{
				RequeueRetries( retryRows, forceLow: retryRows is { Count: > 0 } );
				return;
			}
			TableViewRow row = _pendingCellRepairs.Dequeue();
			_pendingCellRepairSet.Remove( row );
			if( !_realizedRows.Contains( row ) )
				continue;
			if( !row.IsLoaded )
			{
				HookRowLoadedForRepair( row );
				continue;
			}
			if( RepairRowCells( row, visibleColumns, visibleScrollable ) )
			{
				_repairRetryCounts.Remove( row );
				UpdateRowHighlight( row, row.Content );
				processed++;
			}
			else if( ( _repairRetryCounts[ row ] = _repairRetryCounts.GetValueOrDefault( row ) + 1 ) <= MaxCellRepairRetries )
			{
				( retryRows ??= [] ).Add( row );
			}
		}

		if( retryRows is { Count: > 0 } )
			RequeueRetries( retryRows, forceLow: true );
	}

	private void RequeueRetries( List<TableViewRow>? retryRows, bool forceLow )
	{
		if( retryRows is not null )
		{
			foreach( TableViewRow row in retryRows )
				_ = EnqueueCellRepair( row );
		}
		ScheduleCellRepairDrain( forceLowPriority: forceLow );
	}

	private void HookRowLoadedForRepair( TableViewRow row )
	{
		if( !_repairLoadedHooked.Add( row ) )
			return;
		void OnRowLoaded( object sender, RoutedEventArgs e )
		{
			row.Loaded -= OnRowLoaded;
			_repairLoadedHooked.Remove( row );
			if( _realizedRows.Contains( row ) )
				EnsureRowCellsSoon( row );
		}
		row.Loaded += OnRowLoaded;
	}

	private bool RepairRowCells( TableViewRow row, int visibleColumns, int visibleScrollable )
	{
		if( visibleColumns == 0 )
			return true;
		try
		{
			if( row.TableView is null )
				SetRowTableView( row, this );
			if( row.TableView is null )
				return false;

			if( row.RowPresenter is null )
			{
				if( ItemContainerStyle is { } style && !ReferenceEquals( row.Style, style ) )
					row.Style = style;
				row.ApplyTemplate();
			}
			if( row.RowPresenter is not { } presenter )
				return false;

			Panel? scrollablePanel = GetScrollableCellsPanel( presenter );
			if( scrollablePanel is null )
			{
				presenter.ApplyTemplate();
				scrollablePanel = GetScrollableCellsPanel( presenter );
			}
			if( scrollablePanel is null )
				return false;

			if( !ReferenceEquals( presenter.TableViewRow, row ) || !ReferenceEquals( presenter.TableView, this ) )
			{
				SetPresenterTableViewRow( presenter, row );
				SetPresenterTableView( presenter, this );
			}
			if( presenter.TableView is null )
				return false;

			if( row.Cells.Count < visibleColumns || ( visibleScrollable > 0 && scrollablePanel.Children.Count < visibleScrollable ) )
			{
				EnsureCellsFlag( row ) = true;
				CallEnsureCells( row );
				presenter.InvalidateMeasure();
				row.InvalidateMeasure();
			}
			return row.Cells.Count >= visibleColumns && ( visibleScrollable == 0 || scrollablePanel.Children.Count >= visibleScrollable );
		}
		catch( Exception ex ) when( ex is MissingMethodException or MissingFieldException )
		{
			return true;
		}
	}

	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "EnsureCells" )]
	private static extern void CallEnsureCells( TableViewRow row );
	[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "_ensureCells" )]
	private static extern ref bool EnsureCellsFlag( TableViewRow row );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableView" )]
	private static extern void SetRowTableView( TableViewRow row, TableView? tableView );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "get_ScrollableCellsPanel" )]
	private static extern Panel? GetScrollableCellsPanel( TableViewRowPresenter presenter );
#endif

	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableView" )]
	private static extern void SetPresenterTableView( TableViewRowPresenter presenter, TableView? tableView );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "set_TableViewRow" )]
	private static extern void SetPresenterTableViewRow( TableViewRowPresenter presenter, TableViewRow? row );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "SetRowHeaderVisibility" )]
	private static extern void CallSetRowHeaderVisibility( TableViewRowPresenter presenter );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "SetRowDetailsVisibility" )]
	private static extern void CallSetRowDetailsVisibility( TableViewRowPresenter presenter );
	[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "SetGroupIndent" )]
	private static extern void CallSetGroupIndent( TableViewRowPresenter presenter );
}