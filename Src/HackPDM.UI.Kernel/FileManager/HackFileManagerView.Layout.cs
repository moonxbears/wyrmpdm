using System;
using System.Collections.Generic;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.Foundation;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const double DropZoneActiveOpacity = 0.95;
	private const double DropZoneInactiveOpacity = 0.25;
	private const double PaneDragThresholdPx = 6.0;

	private static readonly Dictionary<string, Action<WorkspaceLayoutSettings>> s_layoutActions = new( StringComparer.Ordinal )
	{
		["DockFoldersLeft"] = static l =>
		{
			l.FoldersDock = FolderDockSide.Left;
			l.ShowFoldersPane = true;
		},
		["DockFoldersRight"] = static l =>
		{
			l.FoldersDock = FolderDockSide.Right;
			l.ShowFoldersPane = true;
		},
		["HideFolders"] = static l => l.ShowFoldersPane = false,
		["ToggleInspectorDock"] = static l => l.DetailsDock = l.DetailsDock == DetailsDockPosition.Bottom
			? DetailsDockPosition.Right
			: DetailsDockPosition.Bottom,
		["DockInspectorBottom"] = static l =>
		{
			l.DetailsDock = DetailsDockPosition.Bottom;
			l.ShowDetailsPane = true;
		},
		["DockInspectorRight"] = static l =>
		{
			l.DetailsDock = DetailsDockPosition.Right;
			l.ShowDetailsPane = true;
		},
		["SwapPreview"] = static l => l.PreviewPlacement = l.PreviewPlacement == PreviewDockPlacement.AfterDetails
			? PreviewDockPlacement.BeforeDetails
			: PreviewDockPlacement.AfterDetails,
		["HideDetails"] = static l => l.ShowDetailsPane = false,
		["HidePreview"] = static l => l.ShowPreviewPane = false,
	};

	private ColumnDefinition? _foldersCol;
	private ColumnDefinition? _inspectorRightCol;
	private RowDefinition? _inspectorBottomRow;
	private ColumnDefinition? _previewBottomCol;
	private RowDefinition? _previewRightRow;

	private string? _draggingPaneTag;
	private bool _isDraggingGrip;
	private bool _dragThresholdMet;
	private Point _dragStartPoint;
	private string? _activeDropZone;
	private (Border Element, string Name, Func<string, bool> Accepts)[]? _dropZones;

	internal WorkspaceLayoutSettings CurrentLayoutSettings => this.LayoutSettings;

	private WorkspaceLayoutSettings LayoutSettings => this._configStore.GlobalData.WorkspaceLayout;

	private (Border Element, string Name, Func<string, bool> Accepts)[] DropZones => this._dropZones ??=
	[
		( this.ZoneLeft, nameof( FolderDockSide.Left ), static tag => tag == "Folders" ),
		( this.ZoneRight, nameof( FolderDockSide.Right ), static tag => tag is "Folders" or "Details" ),
		( this.ZoneBottom, nameof( DetailsDockPosition.Bottom ), static tag => tag == "Details" ),
		( this.ZoneSwapPreview, "SwapPreview", static tag => tag == "Preview" ),
	];

	internal void ExecuteLayoutAction( string action )
	{
		if( string.IsNullOrWhiteSpace( action ) ) {
			return;
		}

		// Check declarative plugin/built-in layout presets first.
		IReadOnlyList<LayoutPresetContribution> presets =
			this._services.Slots.Get<LayoutPresetContribution>( UiSlotKeys.FileManagerLayoutPresets );
		for( int i = 0; i < presets.Count; i++ ) {
			if( string.Equals( presets[ i ].PresetKey, action, StringComparison.OrdinalIgnoreCase )
				&& presets[ i ].ApplyLayout is { } applyPreset ) {
				this.UpdateLayout( applyPreset );
				return;
			}
		}

		if( Enum.TryParse( action, out WorkspaceLayoutPreset preset ) ) {
			this.UpdateLayout( l => l.ApplyPreset( preset ) );
		} else if( s_layoutActions.TryGetValue( action, out Action<WorkspaceLayoutSettings>? mutate ) ) {
			this.UpdateLayout( mutate );
		}
	}

	internal void TogglePaneVisibility( string paneKey )
	{
		if( string.Equals( paneKey, "Folders", StringComparison.OrdinalIgnoreCase ) ) {
			this.UpdateLayout( static l => l.ShowFoldersPane = !l.ShowFoldersPane );
		} else if( string.Equals( paneKey, "Details", StringComparison.OrdinalIgnoreCase ) ) {
			this.UpdateLayout( static l => l.ShowDetailsPane = !l.ShowDetailsPane );
		} else if( string.Equals( paneKey, "Preview", StringComparison.OrdinalIgnoreCase ) ) {
			this.UpdateLayout( static l => l.ShowPreviewPane = !l.ShowPreviewPane );
		}
	}

	private void WireLayoutControls( UiSubscriptionScope scope )
	{
		Action<double> onFoldersDelta = delta =>
		{
			if( this._foldersCol is not null ) {
				double next = LayoutRules.ApplyFoldersSplitterDelta( this.LayoutSettings, this._foldersCol.Width.Value, delta );
				this._foldersCol.Width = new GridLength( next );
			}
		};
		this.FoldersSplitter.DragDelta += onFoldersDelta;
		scope.Add( () => this.FoldersSplitter.DragDelta -= onFoldersDelta );

		Action<double> onInspectorDelta = delta =>
		{
			if( this.LayoutSettings.DetailsDock == DetailsDockPosition.Bottom && this._inspectorBottomRow is not null ) {
				double next = LayoutRules.ApplyInspectorSplitterDelta( this.LayoutSettings, this._inspectorBottomRow.Height.Value, delta );
				this._inspectorBottomRow.Height = new GridLength( next );
			} else if( this.LayoutSettings.DetailsDock == DetailsDockPosition.Right && this._inspectorRightCol is not null ) {
				double next = LayoutRules.ApplyInspectorSplitterDelta( this.LayoutSettings, this._inspectorRightCol.Width.Value, delta );
				this._inspectorRightCol.Width = new GridLength( next );
			}
		};
		this.InspectorSplitter.DragDelta += onInspectorDelta;
		scope.Add( () => this.InspectorSplitter.DragDelta -= onInspectorDelta );

		Action<double> onDetailsPreviewDelta = delta =>
		{
			if( this.LayoutSettings.DetailsDock == DetailsDockPosition.Bottom && this._previewBottomCol is not null ) {
				double next = LayoutRules.ApplyDetailsPreviewSplitterDelta( this.LayoutSettings, this._previewBottomCol.Width.Value, delta );
				this._previewBottomCol.Width = new GridLength( next );
			} else if( this.LayoutSettings.DetailsDock == DetailsDockPosition.Right && this._previewRightRow is not null ) {
				double next = LayoutRules.ApplyDetailsPreviewSplitterDelta( this.LayoutSettings, this._previewRightRow.Height.Value, delta );
				this._previewRightRow.Height = new GridLength( next );
			}
		};
		this.DetailsPreviewSplitter.DragDelta += onDetailsPreviewDelta;
		scope.Add( () => this.DetailsPreviewSplitter.DragDelta -= onDetailsPreviewDelta );

		this.FoldersSplitter.DragCompleted += this.OnSplitterDragCompleted;
		scope.Add( () => this.FoldersSplitter.DragCompleted -= this.OnSplitterDragCompleted );
		this.InspectorSplitter.DragCompleted += this.OnSplitterDragCompleted;
		scope.Add( () => this.InspectorSplitter.DragCompleted -= this.OnSplitterDragCompleted );
		this.DetailsPreviewSplitter.DragCompleted += this.OnSplitterDragCompleted;
		scope.Add( () => this.DetailsPreviewSplitter.DragCompleted -= this.OnSplitterDragCompleted );

		this.WirePaneGrip( this.FoldersDragGrip, scope );
		this.WirePaneGrip( this.PreviewDragGrip, scope );

		Action<SlotChangeEvent> onPanesSlotChanged = change =>
		{
			if( !this._left && string.Equals( change.SlotKey, UiSlotKeys.FileManagerWorkspacePanes, StringComparison.Ordinal ) ) {
				UiDispatcher.RunOrPost( this.ApplyWorkspaceLayout );
			}
		};
		this._services.Slots.SlotChanged += onPanesSlotChanged;
		scope.Add( () => this._services.Slots.SlotChanged -= onPanesSlotChanged );
	}

	private void WirePaneGrip( UIElement grip, UiSubscriptionScope scope )
	{
		grip.PointerPressed += this.PaneGrip_PointerPressed;
		grip.PointerMoved += this.PaneGrip_PointerMoved;
		grip.PointerReleased += this.PaneGrip_PointerReleased;
		grip.PointerCaptureLost += this.PaneGrip_PointerCaptureLost;
		grip.PointerCanceled += this.PaneGrip_PointerCaptureLost;
		scope.Add( () => {
			grip.PointerPressed -= this.PaneGrip_PointerPressed;
			grip.PointerMoved -= this.PaneGrip_PointerMoved;
			grip.PointerReleased -= this.PaneGrip_PointerReleased;
			grip.PointerCaptureLost -= this.PaneGrip_PointerCaptureLost;
			grip.PointerCanceled -= this.PaneGrip_PointerCaptureLost;
		} );
	}

	private static ColumnDefinition AddCol( Grid grid, GridLength width )
	{
		ColumnDefinition def = new() { Width = width };
		grid.ColumnDefinitions.Add( def );
		return def;
	}

	private static RowDefinition AddRow( Grid grid, GridLength height )
	{
		RowDefinition def = new() { Height = height };
		grid.RowDefinitions.Add( def );
		return def;
	}

	private bool IsWorkspacePaneRegistered( string paneId )
	{
		IReadOnlyList<WorkspacePaneContribution> panes =
			this._services.Slots.Get<WorkspacePaneContribution>( UiSlotKeys.FileManagerWorkspacePanes );
		if( panes.Count == 0 ) {
			return true;
		}
		for( int i = 0; i < panes.Count; i++ ) {
			if( string.Equals( panes[ i ].PaneId, paneId, StringComparison.OrdinalIgnoreCase ) ) {
				return true;
			}
		}
		return false;
	}

	private void ApplyWorkspaceLayout()
	{
		WorkspaceLayoutSettings layout = this.LayoutSettings;
		bool showFolders = layout.ShowFoldersPane && this.IsWorkspacePaneRegistered( "Folders" );
		bool showDetails = layout.ShowDetailsPane && this.IsWorkspacePaneRegistered( "Details" );
		bool showPreview = layout.ShowPreviewPane && this.IsWorkspacePaneRegistered( "Preview" );
		bool hasInspector = showDetails || showPreview;

		this.FoldersPaneCard.Visibility = this.FoldersSplitter.Visibility = showFolders.ToVisibility();
		this.DetailsAndPreviewHost.Visibility = this.InspectorSplitter.Visibility = hasInspector.ToVisibility();
		this.DetailsPaneCard.Visibility = showDetails.ToVisibility();
		this.PreviewPaneCard.Visibility = showPreview.ToVisibility();
		this.DetailsPreviewSplitter.Visibility = ( showDetails && showPreview ).ToVisibility();
		this.SyncInspectorVisibility();

		this.WorkspaceGrid.RowDefinitions.Clear();
		this.WorkspaceGrid.ColumnDefinitions.Clear();
		this._foldersCol = null;
		this._inspectorRightCol = null;
		this._inspectorBottomRow = null;

		bool bottomDock = layout.DetailsDock == DetailsDockPosition.Bottom;
		int rowSpan = bottomDock && hasInspector ? 3 : 1;
		int col = 0;

		_ = AddRow( this.WorkspaceGrid, new GridLength( 1, GridUnitType.Star ) );
		if( bottomDock && hasInspector ) {
			_ = AddRow( this.WorkspaceGrid, GridLength.Auto );
			this._inspectorBottomRow = AddRow(
				this.WorkspaceGrid,
				new GridLength( LayoutRules.ClampDetailsHeight( layout.DetailsPaneHeight ) ) );
		}

		void PlaceFolders( bool left )
		{
			GridLength foldersLen = new( LayoutRules.ClampFoldersWidth( layout.FoldersPaneWidth ) );
			if( !left ) {
				_ = AddCol( this.WorkspaceGrid, GridLength.Auto );
				this.FoldersSplitter.SetGrid( 0, col++, rowSpan );
			}
			this._foldersCol = AddCol( this.WorkspaceGrid, foldersLen );
			this.FoldersPaneCard.SetGrid( 0, col++, rowSpan );
			if( left ) {
				_ = AddCol( this.WorkspaceGrid, GridLength.Auto );
				this.FoldersSplitter.SetGrid( 0, col++, rowSpan );
			}
		}

		if( showFolders && layout.FoldersDock == FolderDockSide.Left ) {
			PlaceFolders( left: true );
		}

		int mainCol = col++;
		_ = AddCol( this.WorkspaceGrid, new GridLength( 1, GridUnitType.Star ) );
		this.EntriesPaneCard.SetGrid( 0, mainCol );

		if( hasInspector ) {
			if( bottomDock ) {
				this.InspectorSplitter.Orientation = Orientation.Horizontal;
				this.InspectorSplitter.SetGrid( 1, mainCol );
				this.DetailsAndPreviewHost.SetGrid( 2, mainCol );
			} else {
				_ = AddCol( this.WorkspaceGrid, GridLength.Auto );
				this.InspectorSplitter.Orientation = Orientation.Vertical;
				this.InspectorSplitter.SetGrid( 0, col++ );
				this._inspectorRightCol = AddCol(
					this.WorkspaceGrid,
					new GridLength( LayoutRules.ClampDetailsRightWidth( layout.DetailsRightWidth ) ) );
				this.DetailsAndPreviewHost.SetGrid( 0, col++ );
			}
		}

		if( showFolders && layout.FoldersDock == FolderDockSide.Right ) {
			PlaceFolders( left: false );
		}

		this.ArrangeInspectorHost( layout, showDetails, showPreview );
		this._controller.NotifyChromeStateChanged();
	}

	private void ArrangeInspectorHost( WorkspaceLayoutSettings layout, bool showDetails, bool showPreview )
	{
		this.DetailsAndPreviewHost.RowDefinitions.Clear();
		this.DetailsAndPreviewHost.ColumnDefinitions.Clear();
		this._previewBottomCol = null;
		this._previewRightRow = null;
		if( !showDetails && !showPreview ) {
			return;
		}

		bool bottomDock = layout.DetailsDock == DetailsDockPosition.Bottom;
		bool previewFirst = layout.PreviewPlacement == PreviewDockPlacement.BeforeDetails;
		this.DetailsPreviewSplitter.Orientation = bottomDock ? Orientation.Vertical : Orientation.Horizontal;

		GridLength star = new( 1, GridUnitType.Star );
		if( !showDetails || !showPreview ) {
			_ = AddRow( this.DetailsAndPreviewHost, star );
			_ = AddCol( this.DetailsAndPreviewHost, star );
			( showDetails ? this.DetailsPaneCard : this.PreviewPaneCard ).SetGrid( 0, 0 );
			return;
		}

		FrameworkElement first = previewFirst ? this.PreviewPaneCard : this.DetailsPaneCard;
		FrameworkElement second = previewFirst ? this.DetailsPaneCard : this.PreviewPaneCard;
		GridLength previewLen = new( bottomDock
			? LayoutRules.ClampPreviewBottomWidth( layout.PreviewPaneSize )
			: LayoutRules.ClampPreviewRightHeight( layout.PreviewPaneSize ) );
		GridLength firstLen = previewFirst ? previewLen : star;
		GridLength secondLen = previewFirst ? star : previewLen;

		if( bottomDock ) {
			_ = AddRow( this.DetailsAndPreviewHost, star );
			ColumnDefinition c0 = AddCol( this.DetailsAndPreviewHost, firstLen );
			_ = AddCol( this.DetailsAndPreviewHost, GridLength.Auto );
			ColumnDefinition c2 = AddCol( this.DetailsAndPreviewHost, secondLen );
			this._previewBottomCol = previewFirst ? c0 : c2;
			first.SetGrid( 0, 0 );
			this.DetailsPreviewSplitter.SetGrid( 0, 1 );
			second.SetGrid( 0, 2 );
		} else {
			_ = AddCol( this.DetailsAndPreviewHost, star );
			RowDefinition r0 = AddRow( this.DetailsAndPreviewHost, firstLen );
			_ = AddRow( this.DetailsAndPreviewHost, GridLength.Auto );
			RowDefinition r2 = AddRow( this.DetailsAndPreviewHost, secondLen );
			this._previewRightRow = previewFirst ? r0 : r2;
			first.SetGrid( 0, 0 );
			this.DetailsPreviewSplitter.SetGrid( 1, 0 );
			second.SetGrid( 2, 0 );
		}
	}

	private void SyncInspectorVisibility()
	{
		if( !this._left ) {
			this.ViewModel.SetInspectorVisibility(
				this.LayoutSettings.ShowDetailsPane,
				this.LayoutSettings.ShowPreviewPane || this._previewHost.IsPoppedOut );
		}
	}

	private void ApplyAndSaveLayout()
	{
		this.ApplyWorkspaceLayout();
		this.ViewModel.ScheduleSettingsSave();
	}

	private void UpdateLayout( Action<WorkspaceLayoutSettings> mutate )
	{
		mutate( this.LayoutSettings );
		this.ApplyAndSaveLayout();
	}

	private void OnSplitterDragCompleted()
	{
		this.ViewModel.ScheduleSettingsSave();
	}

	private void PaneGrip_PointerPressed( object sender, PointerRoutedEventArgs e )
	{
		if( sender is not FrameworkElement { Tag: string paneTag } grip
			|| !e.GetCurrentPoint( grip ).Properties.IsLeftButtonPressed ) {
			return;
		}

		this._draggingPaneTag = paneTag;
		this._isDraggingGrip = true;
		this._dragThresholdMet = false;
		this._activeDropZone = null;
		this._dragStartPoint = e.GetCurrentPoint( this.WorkspaceGrid ).Position;
		_ = grip.CapturePointer( e.Pointer );
		e.Handled = true;
	}

	private void ShowDropZonesForPane( string paneTag )
	{
		foreach( (Border element, string _, Func<string, bool> accepts) in this.DropZones ) {
			element.Visibility = accepts( paneTag ).ToVisibility();
		}

		if( paneTag == "Preview" ) {
			if( this.LayoutSettings.DetailsDock == DetailsDockPosition.Right ) {
				this.ZoneSwapPreview.SetGrid( 0, 2, 2, 1 );
			} else {
				this.ZoneSwapPreview.SetGrid( 1, 0, 1, 3 );
			}
		}

		this.UpdateDropZoneHighlights( null );
		this.DockDropOverlay.Visibility = Visibility.Visible;
	}

	private void PaneGrip_PointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( !this._isDraggingGrip || this._draggingPaneTag is null ) {
			return;
		}
		if( !this._dragThresholdMet ) {
			Point cur = e.GetCurrentPoint( this.WorkspaceGrid ).Position;
			double dx = cur.X - this._dragStartPoint.X;
			double dy = cur.Y - this._dragStartPoint.Y;
			if( dx * dx + dy * dy < PaneDragThresholdPx * PaneDragThresholdPx ) {
				return;
			}
			this._dragThresholdMet = true;
			this.ShowDropZonesForPane( this._draggingPaneTag );
		}
		Point pos = e.GetCurrentPoint( this.DockDropOverlay ).Position;
		string? zone = null;
		foreach( (Border element, string name, Func<string, bool> _) in this.DropZones ) {
			if( this.IsPointInsideDropZone( element, pos ) ) {
				zone = name;
				break;
			}
		}
		if( zone == this._activeDropZone ) {
			return;
		}
		this._activeDropZone = zone;
		this.UpdateDropZoneHighlights( zone );
	}

	private void PaneGrip_PointerCaptureLost( object sender, PointerRoutedEventArgs e )
	{
		if( this._isDraggingGrip ) {
			this.EndPaneDrag();
		}
	}

	private void PaneGrip_PointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( !this._isDraggingGrip ) {
			return;
		}
		string? pane = this._draggingPaneTag;
		string? zone = this._activeDropZone;
		this.EndPaneDrag();
		if( sender is UIElement grip ) {
			grip.ReleasePointerCaptures();
		}

		if( LayoutRules.ApplyPaneDrop( this.LayoutSettings, pane, zone ) ) {
			this.ApplyAndSaveLayout();
		}
	}

	private bool IsPointInsideDropZone( FrameworkElement zone, Point pos )
	{
		if( zone.Visibility != Visibility.Visible || zone.ActualWidth <= 0 || zone.ActualHeight <= 0 ) {
			return false;
		}
		try {
			Point origin = zone.TransformToVisual( this.DockDropOverlay ).TransformPoint( default );
			return pos.X >= origin.X && pos.X <= origin.X + zone.ActualWidth
				&& pos.Y >= origin.Y && pos.Y <= origin.Y + zone.ActualHeight;
		} catch( Exception ex ) {
			HackLogger.Debug( "FileManager", $"Drop-zone hit test failed: {ex.Message}", ex );
			return false;
		}
	}

	private void EndPaneDrag()
	{
		this._draggingPaneTag = null;
		this._isDraggingGrip = false;
		this._dragThresholdMet = false;
		this._activeDropZone = null;
		this.DockDropOverlay.Visibility = Visibility.Collapsed;
	}

	private void UpdateDropZoneHighlights( string? activeZone )
	{
		foreach( (Border element, string name, Func<string, bool> _) in this.DropZones ) {
			element.Opacity = activeZone == name ? DropZoneActiveOpacity : DropZoneInactiveOpacity;
		}
	}
}