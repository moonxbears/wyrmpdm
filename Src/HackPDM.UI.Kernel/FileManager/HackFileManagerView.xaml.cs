using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.State;
using HackPDM.Shell;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

using TableView = WinUI.TableView.TableView;
using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

/// <summary>
/// View for <see cref="HackFileManagerViewModel"/>. Splits layout, tree/badges, and entry-list/columns
/// across focused partial files while coordinating lifecycle, reactive slot hosts, lazy subtrees, detail tabs,
/// preview renderers, and shortcuts here.
/// </summary>
public sealed partial class HackFileManagerView : Page
{
	private static readonly TableColumnSpec[] s_localChangesCols =
	[
		new( "File Name", "ChangesNameCellTemplate", 130 ),
		new( "Status", "ChangesStatusCellTemplate" ),
		new( "Size", "ChangesSizeCellTemplate", 78 ),
		new( "Local Date", "EntryLocalDateCellTemplate", 152 ),
	];

	private static readonly TableColumnSpec[] s_remoteChangesCols =
	[
		new( "File Name", "ChangesNameCellTemplate", 130 ),
		new( "Status", "ChangesStatusCellTemplate" ),
		new( "Size", "ChangesSizeCellTemplate", 78 ),
		new( "Remote Date", "EntryRemoteDateCellTemplate", 152 ),
	];

	private readonly IEditionServiceProvider _services;
	private readonly IUiConfigStore _configStore;
	private readonly IClipboardService _clipboard;
	private readonly INavigationService _navigation;
	private readonly IUiComponentRegistry? _components;
	private readonly FileManagerViewController _controller;
	private readonly ThemeBrushCache? _themeBrushCache;
	private readonly IPreviewImageLoader _previewLoader;
	private readonly PreviewHostController _previewHost;
	private readonly CancellationTokenSource _leaveCts = new();
	private readonly UiSubscriptionScope _pageScope = new();
	private readonly UiSubscriptionScope _changesPanelScope = new();
	private readonly LazySlotConnector _lazySlots;
	private readonly Dictionary<string, (EntryTableView Table, UiSubscriptionScope Scope)> _wiredDetailTables = new( StringComparer.Ordinal );
	private readonly Dictionary<string, SlotMenuHost<HistorySelectionContext>> _inspectorContextMenus = new( StringComparer.OrdinalIgnoreCase );

	private SlotToolbarHost<FileManagerToolbarContext>? _headerLeftHost;
	private SlotToolbarHost<FileManagerToolbarContext>? _headerRightHost;
	private SlotToolbarHost<FileManagerToolbarContext>? _entriesToolbarHost;
	private SlotToolbarHost<FileManagerToolbarContext>? _inspectorHeaderHost;
	private SlotToolbarHost<FileManagerSelectionContext>? _previewHeaderHost;
	private SlotToolbarHost<FileManagerToolbarContext>? _groupedBarHost;
	private SlotStatusBarHost? _statusBarLeftHost;
	private SlotStatusBarHost? _statusBarRightHost;
	private SlotWorkspaceTabHost? _workspaceTabHost;
	private ShellBannerHost? _bannerHost;
	private MenuFlyout? _entryContextFlyout;
	private TextBlock? _localChangesHeaderBlock;
	private TextBlock? _remoteChangesHeaderBlock;
	private CancellationTokenSource? _previewDecodeCts;
	private int _previewRequest;
	private bool _loaded;
	private bool _left;
	private bool _restorePending = true;
	private bool _statusBarLeftRefreshQueued;

	public HackFileManagerView( HackFileManagerViewModel viewModel, IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		ArgumentNullException.ThrowIfNull( services );

		FileManagerKernelDefaults.BindControls( services );

		this.ViewModel = viewModel;
		this._services = services;
		this._configStore = services.GetRequired<IUiConfigStore>();
		this._clipboard = services.GetRequired<IClipboardService>();
		this._navigation = services.GetRequired<INavigationService>();
		this._components = services.GetOptional<IUiComponentRegistry>();
		this._controller = services.GetRequired<FileManagerViewController>();
		this._themeBrushCache = services.GetOptional<ThemeBrushCache>() ?? ThemeBrushCache.ActiveInstance;
		this._previewLoader = services.GetOptional<IPreviewImageLoader>() ?? new PreviewImageLoader();
		this._previewHost = new PreviewHostController(
			services.GetOptional<IPreviewHost>(),
			services.GetOptional<IPreviewRendererRegistry>(),
			services.GetAll<IPreviewActionProvider>(),
			this.BuildPreviewSnapshot,
			this.SyncInspectorVisibility );

		this.InitializeComponent();
		this._lazySlots = new LazySlotConnector( this );
		this.RegisterLazySlots();

		this.FoldersPaneCard.Tree.Name = "OdooDirectoryTree";
		this.FoldersPaneCard.BreadcrumbTarget = this.BreadcrumbPath;
		this._controller.Attach( this );

		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
	}

	public HackFileManagerViewModel ViewModel { get; }

	/// <summary>Folders from the root to the selected one, shown in the breadcrumb bar.</summary>
	public RangeObservableCollection<TreeData> BreadcrumbPath { get; } = [];

	internal bool IsLeft => this._left;

	internal bool IsWindowPinned =>
		WindowHelper.MainWindow?.AppWindow.Presenter is OverlappedPresenter { IsAlwaysOnTop: true };

	private TreeView OdooDirectoryTree => this.FoldersPaneCard.Tree;

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		this._left = false;
		if( !this._loaded ) {
			this.Loaded -= this.OnLoaded;
			this.Loaded += this.OnLoaded;
		}
	}

	protected override void OnNavigatedFrom( NavigationEventArgs e )
	{
		this.Leave();
		base.OnNavigatedFrom( e );
	}

	internal void CaptureLayoutState()
	{
		this.SaveColumnSettings();
	}

	internal void SelectWorkspaceTab( string tabId )
	{
		if( this._left || string.IsNullOrWhiteSpace( tabId ) ) {
			return;
		}
		if( this._workspaceTabHost is not null ) {
			_ = this._workspaceTabHost.SelectTab( tabId );
		} else {
			this.ViewModel.ActiveWorkspaceTabId = tabId;
		}
	}

	internal void ToggleWindowPinned()
	{
		if( WindowHelper.MainWindow?.AppWindow.Presenter is OverlappedPresenter presenter ) {
			presenter.IsAlwaysOnTop = !presenter.IsAlwaysOnTop;
			this._entriesToolbarHost?.RefreshState();
		}
	}

	internal bool CanCopyCurrentFolderPath( bool absolute )
	{
		return !string.IsNullOrWhiteSpace( this.ResolveCurrentFolderPath( absolute ) );
	}

	internal string? ResolveCurrentFolderPath( bool absolute )
	{
		string? treePath = this.ViewModel.LastSelectedNodePath ?? this.LastSelectedNode?.LinkedData.FullPath;
		IEnumerable<string?> breadcrumbNames = this.BreadcrumbPath.Select( static item => item.Name );
		return absolute
			? PathCopyRules.ResolveFolderAbsolutePath( treePath, breadcrumbNames, vaultRoot: this.ViewModel.ResolveVaultRoot() )
			: PathCopyRules.ResolveFolderRelativePath( treePath, breadcrumbNames );
	}

	internal Task CopyBreadcrumbPathAsync( bool absolute )
	{
		string? path = this.ResolveCurrentFolderPath( absolute );
		if( !string.IsNullOrWhiteSpace( path ) && this._clipboard.TrySetText( path, "FileManager" ) ) {
			this._controller.NotifyCopyFeedbackTriggered();
		}
		return Task.CompletedTask;
	}

	internal void RefreshAllSlotHosts()
	{
		if( this._left ) {
			return;
		}
		this._headerLeftHost?.RefreshState();
		this._headerRightHost?.RefreshState();
		this._entriesToolbarHost?.RefreshState();
		this._inspectorHeaderHost?.RefreshState();
		this._previewHeaderHost?.RefreshState();
		this._groupedBarHost?.RefreshState();
		this._statusBarLeftHost?.RefreshState();
		this._statusBarRightHost?.RefreshState();
		this._workspaceTabHost?.RefreshState();
		this._bannerHost?.RefreshState();
		this.FoldersPaneCard.RefreshHeaderActions();
		this.SyncChangesHeaders();
		this._controller.NotifyChromeStateChanged();
	}

	// ------------------------------------------------------------------ lifecycle & startup

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this.Loaded -= this.OnLoaded;
		_ = this.LoadHackManAsync();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this.Leave();
	}

	private void Leave()
	{
		if( this._left ) {
			return;
		}

		this.SaveColumnSettings();
		this.ViewModel.FlushPendingSettingsSave();
		this._configStore.SaveSafe();
		this._left = true;

		this.Loaded -= this.OnLoaded;
		this.Unloaded -= this.OnUnloaded;

		this._controller.Detach( this );
		this.FoldersPaneCard.DetachSlots();
		this.VersionTabs?.Detach();
		this._lazySlots.Dispose();
		this._changesPanelScope.Dispose();
		foreach( (EntryTableView _, UiSubscriptionScope scope) in this._wiredDetailTables.Values ) {
			scope.Dispose();
		}
		this._wiredDetailTables.Clear();
		this._pageScope.Dispose();
		this._inspectorContextMenus.Clear();
		this._statusBarLeftRefreshQueued = false;

		this._headerLeftHost = null;
		this._headerRightHost = null;
		this._entriesToolbarHost = null;
		this._inspectorHeaderHost = null;
		this._previewHeaderHost = null;
		this._groupedBarHost = null;
		this._statusBarLeftHost = null;
		this._statusBarRightHost = null;
		this._workspaceTabHost = null;
		this._bannerHost = null;
		this._entryContextFlyout = null;

		this.DisposeTree();
		this.DisposeEntryList();
		CtsHelper.CancelAndDispose( ref this._previewDecodeCts );
		this._previewHost.Dispose();
		CtsHelper.CancelAndDispose( this._leaveCts );
		this.ViewModel.Dispose();
	}

	private async Task LoadHackManAsync()
	{
		if( this._loaded || this._left ) {
			return;
		}
		this._loaded = true;

		Action[] startupStages =
		[
			this.StageMountWorkspaceAndFlatTable,
			this.EnsureInspectorLoaded,
			this.InitializeHistoryAndDetailTabs,
			this.OnGroupingChanged,
			this.ApplyWorkspaceLayout,
			this.WireEvents,
		];

		if( !await PageHelpers.RunPhasedLoadAsync( this._leaveCts.Token, () => this._left, startupStages ) ) {
			return;
		}

		this.FoldersPaneCard.SyncThemeLayout();
		this.RefreshAllSlotHosts();

		this.ViewModel.IsTreeLoading = true;
		(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? pendingLocate = this.ViewModel.Activate();
		await this.LoadTreeAfterLayoutAsync( pendingLocate );
	}

	private void StageMountWorkspaceAndFlatTable()
	{
		this._workspaceTabHost = SlotTabHost.AttachWorkspaceTabs(
			this.ListTabs,
			UiSlotKeys.FileManagerWorkspaceTabs,
			this._services,
			this.CreateWorkspaceTabContent,
			this.ViewModel.ActiveWorkspaceTabId );
		this._workspaceTabHost.SelectionChanged += this.OnWorkspaceTabSelectionChanged;
		this._pageScope.Add( () => {
			if( this._workspaceTabHost is not null ) {
				this._workspaceTabHost.SelectionChanged -= this.OnWorkspaceTabSelectionChanged;
			}
		} );
		_ = this._pageScope.Add( this._workspaceTabHost );

		this.ViewModel.IsFlatTableLoaded = true;
		this.EnsureFound( this.OdooEntryList, nameof( this.OdooEntryList ) );
#if !WINDOWS
		if( this.OdooEntryList is not null ) {
			this.OdooEntryList.ItemsSource = this.ViewModel.FlatEntries;
		}
#endif
	}

	private void RegisterLazySlots()
	{
		_ = this._lazySlots.Register<EntryDetailTabs>( nameof( this.VersionTabs ), ( tabs, scope ) => {
			_ = scope.Add( tabs.Configure(
				this._services,
				tabId => this.CreateInspectorTabContextMenu( tabId, scope ),
				this.ViewModel.SelectedDetailTab ) );

			tabs.TabSelectionChanged += this.OnDetailTabSelectionChanged;
			scope.Add( () => tabs.TabSelectionChanged -= this.OnDetailTabSelectionChanged );

			tabs.TableRealized += this.OnDetailTableRealized;
			scope.Add( () => tabs.TableRealized -= this.OnDetailTableRealized );

			tabs.WhereUsedAllVersionsChanged += this.OnWhereUsedAllVersionsChanged;
			scope.Add( () => tabs.WhereUsedAllVersionsChanged -= this.OnWhereUsedAllVersionsChanged );

			if( this.DetailsDragGrip is { } grip ) {
				this.WirePaneGrip( grip, scope );
			}

			if( this.InspectorHeaderActionsPanel is { } headerPanel ) {
				SlotToolbarOptions inspectorOpts = new(
					CompactIconButtons: true,
					IconOnlyButtonStyle: StyleResolver.TryGet( "PaneIconButtonStyle" ),
					DropdownButtonStyle: StyleResolver.TryGet( "PaneIconButtonStyle" ) );
				this._inspectorHeaderHost = SlotToolbarHost.Attach(
					headerPanel,
					UiSlotKeys.FileManagerInspectorHeaderActions,
					this.CreateToolbarContext,
					this._services,
					inspectorOpts,
					this._leaveCts.Token );
				_ = scope.Add( this._inspectorHeaderHost );
				scope.Add( () => this._inspectorHeaderHost = null );
			}

			Action<SlotChangeEvent> onSlotChanged = change =>
			{
				if( this._left || !change.SlotKey.StartsWith( "fileManager.inspector.tab.", StringComparison.Ordinal ) ) {
					return;
				}
				UiDispatcher.RunOrPost( () => this.AttachPendingInspectorContextMenus( scope ) );
			};
			this._services.Slots.SlotChanged += onSlotChanged;
			scope.Add( () => this._services.Slots.SlotChanged -= onSlotChanged );
		} );

		_ = this._lazySlots.Register<Border>( nameof( this.PreviewWell ), ( _, _ ) => {
			this._previewHost.AttachHeaderActions( this.PreviewProviderActionsPanel );
		} );

		_ = this._lazySlots.Register<Grid>( nameof( this.ChangesTabContent ), ( _, scope ) => {
			this.RebuildChangesPanels();

			Action<SlotChangeEvent> onChangesSlotChanged = change =>
			{
				if( this._left ) {
					return;
				}
				if( string.Equals( change.SlotKey, UiSlotKeys.FileManagerChangesPanels, StringComparison.Ordinal )
					|| string.Equals( change.SlotKey, UiSlotKeys.FileManagerChangesActions, StringComparison.Ordinal ) ) {
					UiDispatcher.RunOrPost( this.RebuildChangesPanels );
				}
			};
			this._services.Slots.SlotChanged += onChangesSlotChanged;
			scope.Add( () => this._services.Slots.SlotChanged -= onChangesSlotChanged );
			scope.Add( this._changesPanelScope.Clear );
		} );

		_ = this._lazySlots.Register<Grid>( nameof( this.GroupedEntryContainer ), ( container, scope ) => {
			this.WireGroupedListInScope( container, scope );
		} );
	}

	private void InitializeHistoryAndDetailTabs()
	{
		this.AttachColumns();

		if( this.VersionTabs is not { } versionTabs ) {
			return;
		}
		if( !versionTabs.SelectTabByName( this.ViewModel.SelectedDetailTab ) ) {
			string initialTab = versionTabs.SelectedTabName ?? PdmConstants.HistoryTab;
			_ = versionTabs.SelectTabByName( initialTab );
			this.ViewModel.SelectedDetailTab = initialTab;
		}
		this.WireRealizedDetailTables();
	}

	private void EnsureFound( object? element, string xamlName )
	{
		if( element is null ) {
			_ = this.FindName( xamlName );
		}
	}

	private void EnsureInspectorLoaded()
	{
		this.ViewModel.IsInspectorLoaded = true;
		this.EnsureFound( this.VersionTabs, nameof( this.VersionTabs ) );
		this.EnsureFound( this.PreviewWell, nameof( this.PreviewWell ) );
		_ = this._lazySlots.EnsureAttached( nameof( this.VersionTabs ) );
		_ = this._lazySlots.EnsureAttached( nameof( this.PreviewWell ) );
	}

	private void WireEvents()
	{
		// Layout splitters & drag grips (disposed cleanly in _pageScope)
		this.WireLayoutControls( this._pageScope );

		// ViewModel & theme events
		this.ViewModel.RefreshRequested += this.OnRefreshRequested;
		this._pageScope.Add( () => this.ViewModel.RefreshRequested -= this.OnRefreshRequested );
		this.ViewModel.GroupingChanged += this.OnGroupingChanged;
		this._pageScope.Add( () => this.ViewModel.GroupingChanged -= this.OnGroupingChanged );
		this.ViewModel.PropertyChanged += this.OnViewModelPropertyChanged;
		this._pageScope.Add( () => this.ViewModel.PropertyChanged -= this.OnViewModelPropertyChanged );
		this.ViewModel.TreeLoaded += this.OnTreeLoadedAsync;
		this._pageScope.Add( () => this.ViewModel.TreeLoaded -= this.OnTreeLoadedAsync );
		this.ViewModel.LocateRequested += this.OnLocateRequestedAsync;
		this._pageScope.Add( () => this.ViewModel.LocateRequested -= this.OnLocateRequestedAsync );
		this.ViewModel.FolderChanged += this.ShowFolderBadge;
		this._pageScope.Add( () => this.ViewModel.FolderChanged -= this.ShowFolderBadge );
		this.ViewModel.LiveBatchApplying += this.OnLiveBatchApplying;
		this._pageScope.Add( () => this.ViewModel.LiveBatchApplying -= this.OnLiveBatchApplying );
		this.ViewModel.RowsReplaced += this.OnRowsReplaced;
		this._pageScope.Add( () => this.ViewModel.RowsReplaced -= this.OnRowsReplaced );

		if( this._themeBrushCache is not null ) {
			_ = this._pageScope.Add( this._themeBrushCache.Subscribe( this.OnThemeChanged ) );
		} else if( this._services.GetOptional<IThemeController>() is { } theme ) {
			theme.ThemeChanged += this.OnThemeChanged;
			this._pageScope.Add( () => theme.ThemeChanged -= this.OnThemeChanged );
		}

		// Top header strips (Shot 1 #2) & Banners
		SlotToolbarOptions leftHeaderOpts = new(
			CompactIconButtons: true,
			IconOnlyButtonStyle: StyleResolver.TryGet( "IconButtonStyle" ) );
		this._headerLeftHost = SlotToolbarHost.Attach(
			this.HeaderLeftPanel,
			UiSlotKeys.FileManagerHeaderLeft,
			this.CreateToolbarContext,
			this._services,
			leftHeaderOpts,
			this._leaveCts.Token );
		_ = this._pageScope.Add( this._headerLeftHost );

		SlotToolbarOptions rightHeaderOpts = new(
			DropdownButtonStyle: StyleResolver.TryGet( "OutlinedButtonStyle" ) );
		this._headerRightHost = SlotToolbarHost.Attach(
			this.HeaderRightPanel,
			UiSlotKeys.FileManagerHeaderRight,
			this.CreateToolbarContext,
			this._services,
			rightHeaderOpts,
			this._leaveCts.Token );
		_ = this._pageScope.Add( this._headerRightHost );

		this._bannerHost = ShellBannerHost.Attach(
			this.FileManagerBannersPanel,
			UiSlotKeys.FileManagerBanners,
			this._services );
		_ = this._pageScope.Add( this._bannerHost );

		// Folder pane header actions, adorners & tree context menu (Shot 1 #3 + Shot 4)
		_ = this._pageScope.Add( this.FoldersPaneCard.Configure(
			this._services,
			this.CreateFolderContext,
			this._leaveCts.Token ) );

		MenuFlyout treeContextFlyout = new();
		_ = this._pageScope.Add( SlotMenuHost.Attach(
			treeContextFlyout,
			UiSlotKeys.FileManagerFolderTreeContextMenu,
			this.CreateFolderContext,
			this._services,
			this._leaveCts.Token ) );
		this.FoldersPaneCard.TreeContextFlyout = treeContextFlyout;

		// Entries toolbar & overflow menu (Shot 1 #5 + Shot 2)
		SlotToolbarOptions entriesToolbarOpts = new(
			ButtonStyle: StyleResolver.TryGet( "AssistChipButtonStyle" ),
			IconOnlyButtonStyle: StyleResolver.TryGet( "PaneIconButtonStyle" ),
			ChipStyle: StyleResolver.TryGet( "HackFilterChipStyle" ),
			DropdownButtonStyle: StyleResolver.TryGet( "PaneIconButtonStyle" ) );
		this._entriesToolbarHost = SlotToolbarHost.Attach(
			this.EntriesToolbarPanel,
			UiSlotKeys.FileManagerEntriesToolbar,
			this.CreateToolbarContext,
			this._services,
			entriesToolbarOpts,
			this._leaveCts.Token );
		_ = this._pageScope.Add( this._entriesToolbarHost );

		// Entries status bar left & right (Shot 1 #6)
		this._statusBarLeftHost = SlotStatusBarHost.Attach(
			this.EntriesStatusBarLeftPanel,
			UiSlotKeys.FileManagerStatusBarLeft,
			this._services,
			this._leaveCts.Token );
		_ = this._pageScope.Add( this._statusBarLeftHost );

		this._statusBarRightHost = SlotStatusBarHost.Attach(
			this.EntriesStatusBarRightPanel,
			UiSlotKeys.FileManagerStatusBarRight,
			this._services,
			this._leaveCts.Token );
		_ = this._pageScope.Add( this._statusBarRightHost );

		// Preview header actions (Shot 1 #8)
		SlotToolbarOptions previewOpts = new(
			CompactIconButtons: true,
			IconOnlyButtonStyle: StyleResolver.TryGet( "PaneIconButtonStyle" ) );
		this._previewHeaderHost = SlotToolbarHost.Attach(
			this.PreviewHeaderActionsPanel,
			UiSlotKeys.FileManagerPreviewActions,
			this.CreateSelectionContext,
			this._services,
			previewOpts,
			this._leaveCts.Token );
		_ = this._pageScope.Add( this._previewHeaderHost );

		// Shared file-entry context menu (Shot 3 — shared across Windows TableView & Skia GroupedEntryList)
		this._entryContextFlyout = new MenuFlyout();
		_ = this._pageScope.Add( SlotMenuHost.Attach(
			this._entryContextFlyout,
			UiSlotKeys.FileManagerEntryContextMenu,
			this.CreateSelectionContext,
			this._services,
			this._leaveCts.Token ) );
		if( this.OdooEntryList is { } entryTable ) {
			entryTable.ContextFlyout = this._entryContextFlyout;
		}

		// Folder tree & filter events (all disposed via _pageScope)
		this.OdooDirectoryTree.SelectionChanged += this.HandleTreeSelectionChanged;
		this._pageScope.Add( () => this.OdooDirectoryTree.SelectionChanged -= this.HandleTreeSelectionChanged );

		Microsoft.UI.Xaml.Input.RightTappedEventHandler treeRightTap = ( _, e ) => this.HandleTreeRightTapped( e );
		this.OdooDirectoryTree.RightTapped += treeRightTap;
		this._pageScope.Add( () => this.OdooDirectoryTree.RightTapped -= treeRightTap );

		RoutedEventHandler treeLostFocus = ( _, _ ) => this.HandleTreeLostFocus();
		this.OdooDirectoryTree.LostFocus += treeLostFocus;
		this._pageScope.Add( () => this.OdooDirectoryTree.LostFocus -= treeLostFocus );

		this.FoldersPaneCard.NodeExpansionChanged += this.OnTreeNodeExpansionChanged;
		this._pageScope.Add( () => this.FoldersPaneCard.NodeExpansionChanged -= this.OnTreeNodeExpansionChanged );
		this.FoldersPaneCard.AllExpandedChanged += this.RecordExpandedState;
		this._pageScope.Add( () => this.FoldersPaneCard.AllExpandedChanged -= this.RecordExpandedState );
		this.FoldersPaneCard.ItemLoaded += this.OnTreeViewItemLoaded;
		this._pageScope.Add( () => this.FoldersPaneCard.ItemLoaded -= this.OnTreeViewItemLoaded );

		this.OdooDirectoryBreadcrumb.ItemClicked += this.OdooDirectoryBreadcrumb_ItemClicked;
		this._pageScope.Add( () => this.OdooDirectoryBreadcrumb.ItemClicked -= this.OdooDirectoryBreadcrumb_ItemClicked );

		this.FolderFilterBox.TextChanged += this.FolderFilterBox_TextChanged;
		this._pageScope.Add( () => this.FolderFilterBox.TextChanged -= this.FolderFilterBox_TextChanged );
		this.ClearFilterButton.Click += this.ClearFilterButton_Click;
		this._pageScope.Add( () => this.ClearFilterButton.Click -= this.ClearFilterButton_Click );
		this.ShowAllFoldersButton.Click += this.ClearFilterButton_Click;
		this._pageScope.Add( () => this.ShowAllFoldersButton.Click -= this.ClearFilterButton_Click );

		// Container-scoped shortcut dispatch for FolderFilterBox (Escape -> ClearFolderFilter via IShortcutRegistry)
		_ = this._pageScope.Add( ShortcutRouter.Attach(
			this.FolderFilterBox,
			this._services.Shortcuts,
			this._services.Commands,
			static () => new ShortcutContext(
				ActivePage: NavPageId.FileManager,
				FocusedContainerId: FileManagerKernelDefaults.FolderFilterContainerId,
				ActiveDialogId: null,
				IsUiLocked: false ) ) );

		// Flat entry table events (all disposed via _pageScope)
		if( this.OdooEntryList is { } table ) {
			SelectionChangedEventHandler selHandler = ( _, _ ) => this.HandleFlatSelectionChanged();
			table.SelectionChanged += selHandler;
			this._pageScope.Add( () => table.SelectionChanged -= selHandler );

			EventHandler batchHandler = ( _, _ ) => this.SyncEntryListSelection();
			table.SelectionBatchCompleted += batchHandler;
			this._pageScope.Add( () => table.SelectionBatchCompleted -= batchHandler );

			EventHandler<WinUI.TableView.TableViewSortingEventArgs> sortHandler = ( _, e ) => this.HandleEntrySorting( e );
			table.Sorting += sortHandler;
			this._pageScope.Add( () => table.Sorting -= sortHandler );

			_ = this._pageScope.Add( EntryTableView.AttachRowDoubleTapped( table, this.OpenSelectedEntries ) );

			table.ContainerContentChanging += this.EntryTable_ContainerContentChanging;
			this._pageScope.Add( () => table.ContainerContentChanging -= this.EntryTable_ContainerContentChanging );
		}

		// Subscribe to dynamic EntryColumns updates
		Action<SlotChangeEvent> onColumnsChanged = _ => UiDispatcher.RunOrPost( this.OnEntryColumnsChanged );
		this.ViewModel.EntryColumns.ColumnsChanged += onColumnsChanged;
		this._pageScope.Add( () => this.ViewModel.EntryColumns.ColumnsChanged -= onColumnsChanged );

		this.WireRealizedDetailTables();
	}

	private async Task LoadTreeAfterLayoutAsync( (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? pendingLocate )
	{
		try {
			if( this._leaveCts.IsCancellationRequested || this._left ) {
				return;
			}
			await this.ViewModel.LoadDirectoryTreeAsync();
			if( pendingLocate is { } loc && !this._left ) {
				await this.OnLocateRequestedAsync( loc.Segments, loc.FileName, loc.NotifyOnFailure );
			}
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Error( "FileManager", $"Initial tree load failed: {ex.Message}", ex );
		}
	}

	// ------------------------------------------------------------------ context builders

	private FileManagerToolbarContext CreateToolbarContext()
	{
		return new FileManagerToolbarContext(
			this._services.GetRequired<FileManagerState>(),
			this._services.GetRequired<IDialogService>(),
			this._navigation,
			this._services,
			this._leaveCts.Token );
	}

	private FileManagerSelectionContext CreateSelectionContext()
	{
		return new FileManagerSelectionContext(
			this.ViewModel.SelectedEntries,
			this._services.GetRequired<FileManagerState>(),
			this._services.GetRequired<IDialogService>(),
			this._navigation,
			this._services );
	}

	private FolderSelectionContext CreateFolderContext()
	{
		return new FolderSelectionContext(
			this.ViewModel.SelectedDirectory,
			this.ViewModel.LastSelectedNodePath,
			this._services.GetRequired<FileManagerState>(),
			this._services.GetRequired<IDialogService>(),
			this._navigation,
			this._services );
	}

	private HistorySelectionContext CreateHistoryContext()
	{
		return new HistorySelectionContext(
			this.ViewModel.CurrentDetailEntry,
			this.ViewModel.SelectedHistory,
			this._services.GetRequired<FileManagerState>(),
			this._services.GetRequired<IDialogService>(),
			this._services );
	}

	// ------------------------------------------------------------------ workspace tabs & changes panels

	private UIElement? CreateWorkspaceTabContent( WorkspaceTabContribution spec )
	{
		if( string.Equals( spec.TabId, FileManagerState.DefaultEntriesTabId, StringComparison.OrdinalIgnoreCase ) ) {
			DetachFromParent( this.EntriesTabContent );
			return this.EntriesTabContent;
		}
		if( string.Equals( spec.TabId, FileManagerState.DefaultChangesTabId, StringComparison.OrdinalIgnoreCase ) ) {
			DetachFromParent( this.ChangesTabHost );
			return this.ChangesTabHost;
		}
		return null;
	}

	private void OnWorkspaceTabSelectionChanged( string tabId )
	{
		if( this._left ) {
			return;
		}
		this.ViewModel.ActiveWorkspaceTabId = tabId;
		if( this.ViewModel.IsChangesTabSelected ) {
			this.ViewModel.IsChangesTabLoaded = true;
			this.EnsureFound( this.ChangesTabContent, nameof( this.ChangesTabContent ) );
			_ = this._lazySlots.EnsureAttached( nameof( this.ChangesTabContent ) );
			_ = this.ViewModel.EnsureChangesListsPopulatedAsync();
		}
	}

	private void RebuildChangesPanels()
	{
		if( this._left || this.ChangesPanelsGrid is null ) {
			return;
		}

		this._changesPanelScope.Clear();
		this._localChangesHeaderBlock = null;
		this._remoteChangesHeaderBlock = null;
		this.ChangesPanelsGrid.Children.Clear();
		this.ChangesPanelsGrid.ColumnDefinitions.Clear();

		IReadOnlyList<WorkspacePaneContribution> panels = this._services.Slots.Get<WorkspacePaneContribution>( UiSlotKeys.FileManagerChangesPanels );
		IReadOnlyList<ToolbarItemContribution<FileManagerToolbarContext>> actions = this._services.Slots.Get<ToolbarItemContribution<FileManagerToolbarContext>>( UiSlotKeys.FileManagerChangesActions );

		// Render extra plugin actions (not grouped as "local" or "remote") in the top changes strip.
		if( this.ChangesExtraActionsPanel is { } extraPanel ) {
			extraPanel.Children.Clear();
			for( int i = 0; i < actions.Count; i++ ) {
				ToolbarItemContribution<FileManagerToolbarContext> action = actions[ i ];
				if( string.Equals( action.Anchor.Group, "local", StringComparison.OrdinalIgnoreCase )
					|| string.Equals( action.Anchor.Group, "remote", StringComparison.OrdinalIgnoreCase ) ) {
					continue;
				}
				Button btn = this.CreateChangesActionButton( action, "OutlinedButtonStyle", this._changesPanelScope );
				extraPanel.Children.Add( btn );
			}
			extraPanel.Visibility = ( extraPanel.Children.Count > 0 ).ToVisibility();
		}

		int col = 0;
		for( int i = 0; i < panels.Count; i++ ) {
			WorkspacePaneContribution pane = panels[ i ];
			UIElement? card = this.CreateChangesPanelElement( pane, actions, this._changesPanelScope );
			if( card is null ) {
				continue;
			}
			this.ChangesPanelsGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			if( card is FrameworkElement fe ) {
				Grid.SetColumn( fe, col );
			}
			this.ChangesPanelsGrid.Children.Add( card );
			col++;
		}
	}

	private UIElement? CreateChangesPanelElement(
		WorkspacePaneContribution pane,
		IReadOnlyList<ToolbarItemContribution<FileManagerToolbarContext>> actions,
		UiSubscriptionScope scope )
	{
		if( !string.IsNullOrWhiteSpace( pane.ComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( pane.ComponentFactoryKey, this.CreateToolbarContext(), out UIElement? custom )
			&& custom is not null ) {
			return this._components.ApplyDecorators( pane.ContributionId, custom, this.CreateToolbarContext() );
		}

		bool isLocal = string.Equals( pane.PaneId, "local", StringComparison.OrdinalIgnoreCase );
		bool isRemote = string.Equals( pane.PaneId, "remote", StringComparison.OrdinalIgnoreCase );
		if( !isLocal && !isRemote ) {
			return null;
		}

		TextBlock headerBlock = new()
		{
			VerticalAlignment = VerticalAlignment.Center,
			Text = isLocal ? this.ViewModel.LocalChangesHeader : this.ViewModel.RemoteChangesHeader,
		};
		if( StyleResolver.TryGet( "TitleSmall" ) is { } titleStyle ) {
			headerBlock.Style = titleStyle;
		}
		if( isLocal ) {
			this._localChangesHeaderBlock = headerBlock;
		} else {
			this._remoteChangesHeaderBlock = headerBlock;
		}

		StackPanel actionStrip = new()
		{
			Orientation = Orientation.Horizontal,
			VerticalAlignment = VerticalAlignment.Center,
			Spacing = 6,
		};
		string groupKey = isLocal ? "local" : "remote";
		string? defaultBtnStyle = isLocal ? "FilledTonalButtonStyle" : null;
		for( int i = 0; i < actions.Count; i++ ) {
			ToolbarItemContribution<FileManagerToolbarContext> action = actions[ i ];
			if( string.Equals( action.Anchor.Group, groupKey, StringComparison.OrdinalIgnoreCase ) ) {
				Button btn = this.CreateChangesActionButton( action, defaultBtnStyle, scope );
				actionStrip.Children.Add( btn );
			}
		}

		Grid headerGrid = new();
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		Grid.SetColumn( headerBlock, 0 );
		Grid.SetColumn( actionStrip, 1 );
		headerGrid.Children.Add( headerBlock );
		headerGrid.Children.Add( actionStrip );

		EntryTableView table = new()
		{
			Name = isLocal ? "HackChangesList" : "OdooChangesList",
			ItemsSource = isLocal ? this.ViewModel.LocalChanges : this.ViewModel.RemoteChanges,
		};
		if( StyleResolver.TryGet( "HackReadOnlyEntryTableStyle" ) is { } tableStyle ) {
			table.Style = tableStyle;
		}
		TableColumns.Populate( table, this.Resources, isLocal ? s_localChangesCols : s_remoteChangesCols );
		table.ContainerContentChanging += this.EntryTable_ContainerContentChanging;
		scope.Add( () => table.ContainerContentChanging -= this.EntryTable_ContainerContentChanging );
		_ = scope.Add( EntryTableView.AttachRowDoubleTapped( table, () => this.FocusEntryFromChanges( table.SelectedItem as EntryRow ) ) );

		Grid body = new() { RowSpacing = 8 };
		body.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
		body.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
		Grid.SetRow( headerGrid, 0 );
		Grid.SetRow( table, 1 );
		body.Children.Add( headerGrid );
		body.Children.Add( table );

		Border card = new() { Child = body };
		if( this.Resources.TryGetValue( "ChangesCardBorderStyle", out object? cardStyleObj ) && cardStyleObj is Style cardStyle ) {
			card.Style = cardStyle;
		}
		return this._components is not null
			? this._components.ApplyDecorators( pane.ContributionId, card, this.CreateToolbarContext() )
			: card;
	}

	private Button CreateChangesActionButton(
		ToolbarItemContribution<FileManagerToolbarContext> action,
		string? styleKey,
		UiSubscriptionScope scope )
	{
		Button button = new()
		{
			Content = action.Label,
			Padding = new Thickness( 10, 4, 10, 4 ),
		};
		if( !string.IsNullOrWhiteSpace( styleKey ) && StyleResolver.TryGet( styleKey ) is { } style ) {
			button.Style = style;
		}
		if( !string.IsNullOrWhiteSpace( action.Tooltip ) ) {
			ToolTipService.SetToolTip( button, action.Tooltip );
		}

		RoutedEventHandler handler = async ( _, _ ) =>
		{
			try {
				FileManagerToolbarContext ctx = this.CreateToolbarContext();
				if( action.ExecuteAsync is not null ) {
					await action.ExecuteAsync( ctx, this._leaveCts.Token );
				} else if( !string.IsNullOrWhiteSpace( action.CommandId )
					&& this._services.Commands.CanExecute( action.CommandId, ctx ) ) {
					await this._services.Commands.ExecuteAsync( action.CommandId, ctx, this._leaveCts.Token );
				}
			} catch( OperationCanceledException ) {
			} catch( Exception ex ) {
				HackLogger.Warn( "FileManager", $"Changes action '{action.ContributionId}' failed: {ex.Message}", ex );
			}
		};
		button.Click += handler;
		scope.Add( () => button.Click -= handler );
		return button;
	}

	private void SyncChangesHeaders()
	{
		if( this._localChangesHeaderBlock is not null ) {
			this._localChangesHeaderBlock.Text = this.ViewModel.LocalChangesHeader;
		}
		if( this._remoteChangesHeaderBlock is not null ) {
			this._remoteChangesHeaderBlock.Text = this.ViewModel.RemoteChangesHeader;
		}
	}

	private static void DetachFromParent( FrameworkElement element )
	{
		if( element.Parent is Panel panel ) {
			_ = panel.Children.Remove( element );
		} else if( element.Parent is ContentControl cc ) {
			cc.Content = null;
		} else if( element.Parent is ContentPresenter cp ) {
			cp.Content = null;
		}
	}

	// ------------------------------------------------------------------ model & detail tab events

	private void OnRefreshRequested( FileManagerRefresh what )
	{
		if( ( what & FileManagerRefresh.Tree ) != 0 ) {
			_ = this.ViewModel.LoadDirectoryTreeAsync( fromServer: true );
		}
		if( ( what & FileManagerRefresh.Entries ) != 0 ) {
			_ = this.ReloadEntriesAsync();
		}
	}

	private void OnViewModelPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( this._left ) {
			return;
		}

		switch( e.PropertyName ) {
			case nameof( HackFileManagerViewModel.Preview ):
			_ = this.ShowPreviewAsync( this.ViewModel.Preview );
			break;
			case nameof( HackFileManagerViewModel.IsPreviewBusy ):
			this._previewHost.SyncPreview();
			break;
			case nameof( HackFileManagerViewModel.IsPreviewVisible ):
			this.SyncPreviewVisualVisibility();
			break;
			case nameof( HackFileManagerViewModel.EntriesLabel ):
			case nameof( HackFileManagerViewModel.EntriesLabelLocal ):
			case nameof( HackFileManagerViewModel.EntriesLabelRemote ):
			case nameof( HackFileManagerViewModel.EntriesLabelModified ):
			this.ScheduleStatusBarLeftRefresh();
			break;
			case nameof( HackFileManagerViewModel.SelectionLabel ):
			this._statusBarRightHost?.RefreshState();
			break;
			case nameof( HackFileManagerViewModel.SelectedEntries ):
			case nameof( HackFileManagerViewModel.IsOperationBusy ):
			this._previewHeaderHost?.RefreshState();
			this._entriesToolbarHost?.RefreshState();
			this._headerLeftHost?.RefreshState();
			this._headerRightHost?.RefreshState();
			this._bannerHost?.RefreshState();
			break;
			case nameof( HackFileManagerViewModel.IsGroupingEnabled ):
			case nameof( HackFileManagerViewModel.ShowInactive ):
			case nameof( HackFileManagerViewModel.GroupedByLabelText ):
			this._entriesToolbarHost?.RefreshState();
			this._groupedBarHost?.RefreshState();
			this._controller.NotifyChromeStateChanged();
			break;
			case nameof( HackFileManagerViewModel.HasResumableDownload ):
			case nameof( HackFileManagerViewModel.ResumableDownloadSummary ):
			this._bannerHost?.RefreshState();
			break;
			case nameof( HackFileManagerViewModel.ChangesTabHeader ):
			this._workspaceTabHost?.RefreshState();
			break;
			case nameof( HackFileManagerViewModel.LocalChangesHeader ):
			case nameof( HackFileManagerViewModel.RemoteChangesHeader ):
			this.SyncChangesHeaders();
			break;
		}
	}

	private void OpenSelectedEntries()
	{
		if( this.ViewModel.SelectedEntries.Count > 0 && this._services.Commands.CanExecute( FileManagerKernelDefaults.CmdOpen ) ) {
			_ = this._services.Commands.ExecuteAsync( FileManagerKernelDefaults.CmdOpen, parameter: null, this._leaveCts.Token );
		}
	}

	private FlyoutBase? CreateInspectorTabContextMenu( string tabId, UiSubscriptionScope scope )
	{
		string slotKey = this.ViewModel.InspectorTabs.GetTab( tabId )?.ContextMenuSlotKey
			?? UiSlotKeys.InspectorTabContextMenu( tabId );
		IReadOnlyList<MenuContribution<HistorySelectionContext>> items =
			this._services.Slots.Get<MenuContribution<HistorySelectionContext>>( slotKey );
		if( items.Count == 0 ) {
			return null;
		}

		MenuFlyout flyout = new();
		SlotMenuHost<HistorySelectionContext> host = SlotMenuHost.Attach(
			flyout,
			slotKey,
			this.CreateHistoryContext,
			this._services,
			this._leaveCts.Token );
		_ = scope.Add( host );
		this._inspectorContextMenus[ tabId ] = host;
		return flyout;
	}

	private void AttachPendingInspectorContextMenus( UiSubscriptionScope scope )
	{
		if( this._left || this.VersionTabs is not { } tabs ) {
			return;
		}

		(string TabId, EntryTableView? Table)[] knownTables =
		[
			( PdmConstants.HistoryTab, tabs.HistoryTable ),
			( PdmConstants.ParentTab, tabs.ParentsTable ),
			( PdmConstants.ChildTab, tabs.ChildrenTable ),
		];
		for( int i = 0; i < knownTables.Length; i++ ) {
			(string tabId, EntryTableView? table) = knownTables[ i ];
			if( table is null || this._inspectorContextMenus.ContainsKey( tabId ) ) {
				continue;
			}
			if( this.CreateInspectorTabContextMenu( tabId, scope ) is { } flyout ) {
				table.ContextFlyout = flyout;
			}
		}
	}

	private void WireRealizedDetailTables()
	{
		if( this.VersionTabs is not { } tabs ) {
			return;
		}
		if( tabs.HistoryTable is { } history ) {
			this.OnDetailTableRealized( PdmConstants.HistoryTab, history );
		}
		if( tabs.ParentsTable is { } parents ) {
			this.OnDetailTableRealized( PdmConstants.ParentTab, parents );
		}
		if( tabs.ChildrenTable is { } children ) {
			this.OnDetailTableRealized( PdmConstants.ChildTab, children );
		}
	}

	private void ScheduleStatusBarLeftRefresh()
	{
		if( this._left || this._statusBarLeftRefreshQueued || this._statusBarLeftHost is null ) {
			return;
		}
		if( this.DispatcherQueue is not { } queue ) {
			this._statusBarLeftHost.RefreshState();
			return;
		}
		this._statusBarLeftRefreshQueued = true;
		if( !queue.TryEnqueue( () => {
			this._statusBarLeftRefreshQueued = false;
			if( !this._left ) {
				this._statusBarLeftHost?.RefreshState();
			}
		} ) ) {
			this._statusBarLeftRefreshQueued = false;
			this._statusBarLeftHost.RefreshState();
		}
	}

	private void OnDetailTableRealized( string tabName, EntryTableView table )
	{
		if( this._wiredDetailTables.TryGetValue( tabName, out (EntryTableView Table, UiSubscriptionScope Scope) existing ) ) {
			if( ReferenceEquals( existing.Table, table ) ) {
				return;
			}
			existing.Scope.Dispose();
			_ = this._wiredDetailTables.Remove( tabName );
		}

		UiSubscriptionScope tableScope = new();
		switch( tabName ) {
			case PdmConstants.HistoryTab:
			_ = tableScope.Add( table.AttachSelection( this.SyncHistorySelection ) );
			_ = tableScope.Add( EntryTableView.AttachRowDoubleTapped(
				table,
				() => {
					if( this._services.Commands.CanExecute( FileManagerKernelDefaults.CmdHistoryDownloadWithDeps ) ) {
						_ = this._services.Commands.ExecuteAsync(
							FileManagerKernelDefaults.CmdHistoryDownloadWithDeps,
							parameter: null,
							this._leaveCts.Token );
					}
				} ) );
			break;
			case PdmConstants.ParentTab:
			this.WireRelatedDetailTable<ParentRow>( tableScope, table, "parent", static r => (r.Version, r.BasePath, r.Name) );
			break;
			case PdmConstants.ChildTab:
			this.WireRelatedDetailTable<ChildrenRow>( tableScope, table, "child", static r => (r.Version, r.BasePath, r.Name) );
			break;
			default:
			tableScope.Dispose();
			return;
		}
		this._wiredDetailTables[ tabName ] = (table, tableScope);
	}

	private void WireRelatedDetailTable<TRow>(
		UiSubscriptionScope tableScope,
		EntryTableView table,
		string kind,
		Func<TRow, (int Version, string? BasePath, string? Name)> extract ) where TRow : class
	{
		_ = tableScope.Add( table.AttachSelection( () => {
			if( this.ViewModel.IsClearingDetails ) {
				return;
			}
			TRow? row = table.SelectedItem as TRow
				?? ( table.SelectedItems.Count == 1 ? table.SelectedItems[ 0 ] as TRow : null );
			if( row is null ) {
				_ = this.ViewModel.PreviewVersionAsync( null );
				return;
			}
			(int version, string? basePath, string? rowName) = extract( row );
			string vaultRoot = this.ViewModel.ResolveVaultRoot();
			string? localPath = !string.IsNullOrEmpty( rowName ) && !string.IsNullOrWhiteSpace( vaultRoot )
				? Path.Combine( vaultRoot, string.IsNullOrEmpty( basePath ) ? rowName : Path.Combine( basePath, rowName ) )
				: null;
			_ = this.ViewModel.PreviewVersionAsync( version, localPath );
		} ) );

		_ = tableScope.Add( EntryTableView.AttachRowDoubleTapped( table, async () => {
			try {
				if( table.SelectedItems is [ TRow row ] ) {
					(int _, string? basePath, string? rowName) = extract( row );
					await this.OnLocateRequestedAsync( PwaPaths.Segments( basePath ?? string.Empty ), rowName ?? string.Empty );
				}
			} catch( Exception ex ) {
				HackLogger.Warn( "FileManager", $"Locating {kind} entry failed: {ex.Message}", ex );
			}
		} ) );
	}

	private void OnDetailTabSelectionChanged( string? tabName, bool hasAdded )
	{
		if( tabName is null ) {
			return;
		}
		this.ViewModel.SelectedDetailTab = tabName;
		if( !hasAdded ) {
			return;
		}
		if( this.ViewModel.SelectedEntries is not [ { } single ] ) {
			this.ViewModel.NotifyDetailsPresentationChanged();
			return;
		}
		if( this._hasPendingDetailEntry || !ReferenceEquals( this.ViewModel.CurrentDetailEntry, single ) ) {
			this.CancelPendingSelectionDetails();
			this.StartSelectionDetailsRefresh( single );
			return;
		}
		_ = this.LoadDetailTabAndCustomViewAsync( single );
	}

	private async Task LoadDetailTabAndCustomViewAsync( EntryRow entry )
	{
		CancellationTokenSource selectionCts = CtsHelper.Replace( ref this._selectionDetailsCts );
		using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
			selectionCts.Token,
			this._leaveCts.Token );
		CancellationToken selectionToken = linkedCts.Token;

		await this.ViewModel.LoadSelectedDetailTabAsync( entry );
		if( !this._left
			&& !this._hasPendingDetailEntry
			&& !selectionToken.IsCancellationRequested
			&& ReferenceEquals( this.ViewModel.CurrentDetailEntry, entry )
			&& this.VersionTabs is { } tabs ) {
			await tabs.RefreshActiveTabAsync( entry, selectionToken );
		}
	}

	private void OnWhereUsedAllVersionsChanged( bool allVersions )
	{
		_ = this.ViewModel.SetWhereUsedAllVersionsAsync( allVersions );
	}

	private void SyncHistorySelection()
	{
		if( this.ViewModel.IsClearingDetails || this.VersionTabs?.HistoryTable is not { } history ) {
			return;
		}
		HistoryRow? row = history.SelectedItem as HistoryRow;
		if( row is null && this.ViewModel.SelectedHistory is null ) {
			return;
		}
		this.ViewModel.SelectedHistory = row;
		this._previewHeaderHost?.RefreshState();
		_ = this.ViewModel.PreviewVersionAsync( row?.Version );
	}

	// ------------------------------------------------------------------ preview rendering (custom renderers + raster/icon fallback)

	private async Task ShowPreviewAsync( EntryPreview? preview )
	{
		int request = ++this._previewRequest;
		if( preview is null ) {
			CtsHelper.CancelAndDispose( ref this._previewDecodeCts );
			this.ApplyPreviewContent( customView: null, image: null );
			return;
		}
		CancellationTokenSource decodeCts = CtsHelper.Replace( ref this._previewDecodeCts );

		this.ViewModel.HasPreviewImage = false;
		this.ViewModel.IsPreviewDecoding = true;
		this._previewHost.SyncPreview();

		UIElement? customView = null;
		ImageSource? image = null;
		try {
			customView = await this._previewHost.TryCreateCustomPreviewAsync(
				this.ViewModel.CurrentDetailEntry,
				preview.ImageBytes,
				decodeCts.Token );
			if( customView is null ) {
				image = preview switch {
					{ ImageBytes: { Length: > 0 } bytes } => await this._previewLoader.FromBytesAsync( bytes, decodeCts.Token ),
					{ LocalFilePath: { } path } => await this._previewLoader.FromFileIconAsync( path, token: decodeCts.Token ),
					_ => null,
				};
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Preview failed to load: {ex.Message}", ex );
		}

		if( request == this._previewRequest && !decodeCts.IsCancellationRequested && !this._left ) {
			this.ApplyPreviewContent( customView, image );
		}
	}

	private void ApplyPreviewContent( UIElement? customView, ImageSource? image )
	{
		if( this.CustomPreviewHost is { } customHost ) {
			customHost.Content = customView;
		}
		if( this.OdooEntryImage is { } previewImage ) {
			previewImage.Source = customView is null ? image : null;
		}
		this.ViewModel.HasPreviewImage = customView is not null || image is not null;
		this.ViewModel.IsPreviewDecoding = false;
		this.SyncPreviewVisualVisibility();
		this._previewHost.SyncPreview();
	}

	private void SyncPreviewVisualVisibility()
	{
		bool visible = this.ViewModel.IsPreviewVisible;
		bool hasCustom = this.CustomPreviewHost?.Content is not null;
		if( this.CustomPreviewHost is { } customHost ) {
			customHost.Visibility = ( visible && hasCustom ).ToVisibility();
		}
		if( this.OdooEntryImage is { } previewImage ) {
			previewImage.Visibility = ( visible && !hasCustom && previewImage.Source is not null ).ToVisibility();
		}
	}

	private PreviewSnapshot BuildPreviewSnapshot()
	{
		EntryRow? single = this.ViewModel.SelectedEntries is [ EntryRow selected ] ? selected : this.ViewModel.CurrentDetailEntry;
		string title = single is not null && !string.IsNullOrWhiteSpace( single.Name )
			? $"Preview — {single.Name}"
			: "Preview";
		return new PreviewSnapshot(
			this.OdooEntryImage?.Source,
			this.ViewModel.PreviewStatusText,
			title,
			single,
			this.ViewModel.Preview?.ImageBytes );
	}

	private void FocusEntryFromChanges( EntryRow? entry )
	{
		if( entry is null ) {
			return;
		}
		this.SelectWorkspaceTab( FileManagerState.DefaultEntriesTabId );
		this.SelectEntryRows( [ entry ], focus: true, scroll: true );
	}

	#region Accessors used by smoke tests

	public TreeView GetOdooDirectoryTree() => this.OdooDirectoryTree;
	public TableView GetOdooEntryList() => this.OdooEntryList;

	internal void SelectEntriesForTest( params EntryRow[] rows )
	{
		this.SelectEntryRows( rows );
	}

	internal void ShowTopTab( bool changes )
	{
		this.SelectWorkspaceTab( changes ? FileManagerState.DefaultChangesTabId : FileManagerState.DefaultEntriesTabId );
	}

	internal void ApplyLayoutPresetForTest( WorkspaceLayoutPreset preset )
	{
		this.LayoutSettings.ApplyPreset( preset );
		this.ApplyWorkspaceLayout();
	}

	internal TabViewItem HistoryTabItem {
		get {
			this.EnsureInspectorLoaded();
			return this.VersionTabs!.HistoryTabItem;
		}
	}

	internal TabViewItem? LowerTabIndex {
		get => this.VersionTabs?.SelectedTabItem;
		set {
			this.EnsureInspectorLoaded();
			this.VersionTabs?.SelectTab( value );
		}
	}

	#endregion
}