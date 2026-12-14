using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.Windowing;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Status;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

namespace HackPDM.Shell;

/// <summary>Navigation through the home page's menu. Does nothing until the home page exists.</summary>
public sealed class NavigationService : INavigationService
{
	private WeakReference<HomeView>? _home;

	internal void Attach( HomeView home )
	{
		this._home = new WeakReference<HomeView>( home );
	}

	public void NavigateTo( NavPageId page )
	{
		if( this._home is not null && this._home.TryGetTarget( out HomeView? home ) ) {
			home.Select( page );
		}
	}
}

/// <summary>Main shell hosting reactive slot-driven navigation rail, activated content host, open dock drawers, banners, and keyed overlays.</summary>
public sealed partial class HomeView : Page, IUiShellHost, IOverlayService
{
	private readonly record struct NavIconTint(
		SolidColorBrush DarkUnselected,
		SolidColorBrush DarkSelected,
		SolidColorBrush LightUnselected,
		SolidColorBrush LightSelected );

	private sealed record OverlayEntry(
		string Key,
		UIElement Element,
		int ZIndex,
		FrameworkElement? Anchor,
		double Width,
		double FallbackHeight,
		SizeChangedEventHandler? SizeHandler );

	private const int MinimalSearchMinWidth = 960;
	private const int FullSearchMinWidth = 1120;
	private const int FullStatusMinHeight = 720;
	private const double MinSearchDrawerWidth = 340;
	private const double MaxSearchDrawerWidth = 760;
	private const double MinStatusDrawerHeight = 160;
	private const double MaxStatusDrawerHeight = 560;
	private static readonly TimeSpan ResizeWaitTimeout = TimeSpan.FromMilliseconds( 250 );

	private readonly IEditionServiceProvider _services;
	private readonly ShellNavigationCoordinator _coordinator;
	private readonly IUiConfigStore _configStore;
	private readonly IDockablePanelService _panels;
	private readonly IPdmSessionContext _session;
	private readonly IPdmOperationLock _operationLock;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher _commands;
	private readonly IShortcutReader _shortcuts;
	private readonly IUiEventBus _events;
	private readonly IPageActivator _pageActivator;
	private readonly IUiComponentRegistry? _components;
	private readonly IThemeController? _theme;
	private readonly ITypographyController? _typography;
	private readonly OperationLockGate _uiLockGate;

	private readonly UiSubscriptionScope _lifecycleScope = new();
	private readonly UiSubscriptionScope _railScope = new();
	private readonly UiSubscriptionScope _sideDrawerActionsScope = new();
	private readonly UiSubscriptionScope _bottomDrawerActionsScope = new();
	private readonly List<NavRailItem> _pageRailItems = [];
	private readonly List<(NavRailItem Item, NavIconTint Tint)> _tintedRailItems = [];
	private readonly Dictionary<DockPanelId, NavRailItem> _drawerRailItems = [];
	private readonly Dictionary<string, OverlayEntry> _overlays = new( StringComparer.OrdinalIgnoreCase );

	private Button? _backRailButton;
	private NavRailItem? _statusRailItem;
	private SlotToolbarHost<IEditionServiceProvider>? _sideHeaderToolbarHost;
	private SlotToolbarHost<IEditionServiceProvider>? _bottomHeaderToolbarHost;
	private ShellBannerHost? _shellBannerHost;
	private DockPanelId? _activeSidePanelId;
	private DockPanelId? _activeBottomPanelId;
	private DockPanelContribution? _activeSideSpec;
	private DockPanelContribution? _activeBottomSpec;
	private NavPageId _currentMenu = NavPageId.ProfileManager;
	private NavPageId? _currentPageId;
	private Type? _currentPageType;
	private string _currentPresetKey = WindowPresetKeys.ProfileManager;
	private ColumnDefinition? _searchColumn;
	private int _navigationRequest;
	private bool _isUiLocked;
	private bool _initialNavScheduled;
	private bool _lifecycleAttached;
	private bool _railAttached;
	private bool _drawerActionsAttached;

	public HomeView( IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( services );
		this.InitializeComponent();
		Current = this;

		this._services = services;
		this._slots = services.Slots;
		this._commands = services.Commands;
		this._shortcuts = services.Shortcuts;
		this._events = services.Events;
		this._coordinator = new ShellNavigationCoordinator( this._slots );
		this._configStore = services.GetRequired<IUiConfigStore>();
		this._panels = services.GetRequired<IDockablePanelService>();
		this._pageActivator = services.GetRequired<IPageActivator>();
		this._components = services.GetOptional<IUiComponentRegistry>();
		this._session = services.Pdm.Session;
		this._operationLock = services.Pdm.OperationLock;
		this._theme = services.GetOptional<IThemeController>();
		this._typography = services.GetOptional<ITypographyController>();
		this._uiLockGate = new OperationLockGate( this._operationLock, this.ApplyUiLockState );

		if( services.GetRequired<INavigationService>() is NavigationService navService ) {
			navService.Attach( this );
		}
		if( services.GetOptional<ShellHostBridge>() is { } bridge ) {
			bridge.Attach( this );
		} else if( services.GetOptional<IUiShellHost>() is ShellHostBridge hostBridge ) {
			hostBridge.Attach( this );
		}

		this.Loaded += this.HomeView_Loaded;
		this.Unloaded += this.HomeView_Unloaded;

		this.AttachLifecycleSubscriptions();
		this.RebuildNavRail();
		this.ArrangeSideDrawer();
		this.ApplyUiLockState();
	}

	internal static HomeView? Current { get; private set; }

	public event Action<NavPageId?, Type?>? Navigated;

	public Window MainWindow => WindowHelper.MainWindow
		?? throw new InvalidOperationException( "Main window is not initialized." );
	public NavPageId? CurrentPage => this._currentPageId;
	public Type? CurrentPageType => this._currentPageType ?? this.NavFrame.Content?.GetType();
	public bool CanGoBack => this._coordinator.CanGoBack;

	internal NavPageId CurrentMenu => this._currentMenu;
	internal Type? PageTypeOf( NavPageId page ) => this._coordinator.ResolvePageType( page );
	internal Frame ContentFrame => this.NavFrame;
	internal StatusDialogView? StatusPage => this.DockedStatusHost.Content as StatusDialogView;
	internal SearchOdooView? SearchPage => this.DockedSearchHost.Content as SearchOdooView;
	internal bool IsStatusDrawerOpen => this.DockedStatusDrawer.Visibility == Visibility.Visible;
	internal bool IsSearchDrawerOpen => this.DockedSearchDrawer.Visibility == Visibility.Visible;
	internal bool IsMainUiLocked => this._isUiLocked;

	private bool IsSessionActive => this._session.Current.IsAuthenticated && this._session.Current.VersionMismatchMessage is null;

	public void NavigateTo( NavPageId page )
	{
		this.Select( page );
	}

	public bool IsDockPanelOpen( DockPanelId panelId )
	{
		return this.IsDrawerOpen( panelId );
	}

	public IDisposable ShowOverlay( string overlayKey, UIElement element, int zIndex = 0 )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( overlayKey );
		ArgumentNullException.ThrowIfNull( element );

		string normalizedKey = overlayKey.Trim();
		this.HideOverlay( normalizedKey );

		Canvas.SetZIndex( element, zIndex );
		if( !this.ShellOverlayCanvas.Children.Contains( element ) ) {
			this.ShellOverlayCanvas.Children.Add( element );
		}

		OverlayEntry entry = new( normalizedKey, element, zIndex, Anchor: null, Width: 0, FallbackHeight: 0, SizeHandler: null );
		this._overlays[ normalizedKey ] = entry;
		return DisposeAction.Create( () => this.HideOverlay( normalizedKey ) );
	}

	public IDisposable ShowAnchoredOverlay(
		string overlayKey,
		UIElement element,
		FrameworkElement anchor,
		double width,
		double fallbackHeight,
		int zIndex = 0 )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( overlayKey );
		ArgumentNullException.ThrowIfNull( element );
		ArgumentNullException.ThrowIfNull( anchor );

		string normalizedKey = overlayKey.Trim();
		this.HideOverlay( normalizedKey );

		Canvas.SetZIndex( element, zIndex );
		if( !this.ShellOverlayCanvas.Children.Contains( element ) ) {
			this.ShellOverlayCanvas.Children.Add( element );
		}

		SizeChangedEventHandler? sizeHandler = null;
		if( element is FrameworkElement fe ) {
			sizeHandler = ( _, _ ) => this.RepositionAnchoredOverlay( normalizedKey );
			fe.SizeChanged += sizeHandler;
		}

		OverlayEntry entry = new( normalizedKey, element, zIndex, anchor, width, fallbackHeight, sizeHandler );
		this._overlays[ normalizedKey ] = entry;

		element.Measure( new Size( width, 420 ) );
		this.RepositionAnchoredOverlay( normalizedKey );
		return DisposeAction.Create( () => this.HideOverlay( normalizedKey ) );
	}

	public bool HideOverlay( string overlayKey )
	{
		if( string.IsNullOrWhiteSpace( overlayKey ) ) {
			return false;
		}
		string normalizedKey = overlayKey.Trim();
		if( !this._overlays.Remove( normalizedKey, out OverlayEntry? entry ) ) {
			return false;
		}
		if( entry.Element is FrameworkElement fe && entry.SizeHandler is not null ) {
			fe.SizeChanged -= entry.SizeHandler;
		}
		this.ShellOverlayCanvas.Children.Remove( entry.Element );
		return true;
	}

	public bool IsOverlayVisible( string overlayKey )
	{
		return !string.IsNullOrWhiteSpace( overlayKey ) && this._overlays.ContainsKey( overlayKey.Trim() );
	}

	internal void Select( NavPageId page )
	{
		NavPageId resolved = this._coordinator.FindById( page ) is not null ? page : NavPageId.ProfileManager;
		this.SetRailSelection( resolved );
		this.Show( resolved );
	}

	internal bool SelectShortcutIndex( int oneBasedIndex )
	{
		if( this._coordinator.ResolveShortcut( oneBasedIndex ) is not { } targetPage ) {
			return false;
		}
		this.Select( targetPage );
		return true;
	}

	internal void CaptureLayoutState()
	{
		( this.NavFrame.Content as HackFileManagerView )?.CaptureLayoutState();
	}

	internal void GoBack()
	{
		_ = this.GoBackAsync();
	}

	public async Task<bool> GoBackAsync( CancellationToken ct = default )
	{
		try {
			this._coordinator.PruneStaleBackStack( this.IsSessionActive );
			if( !this._coordinator.TryPopHistory( out NavHistoryEntry? target ) || target is null ) {
				this.UpdateRailBackButtonEnabled();
				return false;
			}

			NavPageId? fromPage = this._currentPageId;
			NavPageId toPage = target.PageId ?? this._currentMenu;
			UiEventEnvelope<NavigatingEventPayload> navigating = await this._events.PublishAsync(
				new NavigatingEventPayload( fromPage, toPage ), ct );
			if( navigating.IsCancelled ) {
				this._coordinator.PushHistory( target );
				this.UpdateRailBackButtonEnabled();
				return false;
			}

			int request = ++this._navigationRequest;
			if( !await this.ApplyPresetAndWaitResizeAsync( target.WindowPresetKey, request ) ) {
				return false;
			}

			Page page = this.ActivatePage( target.PageType, target.PageId, target.Parameter );
			this.NavFrame.Content = page;
			this._currentPageId = target.PageId;
			this._currentPageType = target.PageType;
			this._currentPresetKey = target.WindowPresetKey;
			this._typography?.ApplyToElement( page );

			string? syncedPreset = this.SyncSelectionForPage( target.PageType );
			if( syncedPreset is not null ) {
				this._currentPresetKey = syncedPreset;
			}

			this.UpdateRailBackButtonEnabled();
			await UiDispatcher.YieldSliceAsync();
			if( request != this._navigationRequest ) {
				return false;
			}
			if( target.PageType != typeof( NotLoggedInView ) ) {
				NavigationTransitions.Play( this.NavFrame.Content, NavigationSlideAxis.Right );
			}

			_ = await this._events.PublishAsync( new NavigatedEventPayload( fromPage, this._currentMenu ), ct );
			this.Navigated?.Invoke( this._currentPageId, this._currentPageType );
			return true;
		} catch( Exception ex ) {
			HackLogger.Error( "Shell", $"Navigating back failed: {ex.Message}", ex );
			return false;
		}
	}

	internal bool IsDrawerOpen( DockPanelId panelId )
	{
		if( this._activeBottomPanelId == panelId && this.DockedStatusDrawer.Visibility == Visibility.Visible ) {
			return true;
		}
		if( this._activeSidePanelId == panelId && this.DockedSearchDrawer.Visibility == Visibility.Visible ) {
			return true;
		}
		return false;
	}

	internal void ShowDrawer( DockPanelContribution spec, UIElement content )
	{
		ArgumentNullException.ThrowIfNull( spec );
		ArgumentNullException.ThrowIfNull( content );

		if( spec.PanelId == DockPanelId.Search && this._session.Current.VersionMismatchMessage is not null ) {
			return;
		}

		bool isBottom = spec.DefaultZone == DockZone.Bottom;
		bool minimal = this.GetMinimalMode( spec.PanelId );

		if( content is IDockablePanel dockable ) {
			dockable.HostWindow = null;
			dockable.SetHostMode( isDocked: true );
			dockable.SetMinimalMode( minimal );
		}

		if( isBottom ) {
			if( this._activeBottomPanelId is { } prevBottom && prevBottom != spec.PanelId ) {
				this.SetDrawerRailSelected( prevBottom, false );
			}
			this._activeBottomPanelId = spec.PanelId;
			this._activeBottomSpec = spec;
			this.StatusDrawerTitle.Text = spec.Title;
			this.StatusDrawerIcon.Glyph = SlotIconFactory.IsGlyph( spec.IconKey ) ? spec.IconKey : "\uE9D9";
			this.BindBottomDrawerActionBar( spec );
			if( !ReferenceEquals( this.DockedStatusHost.Content, content ) ) {
				this.DockedStatusHost.Content = content;
			}
			this.DockedStatusDrawer.Visibility = Visibility.Visible;
		} else {
			if( this._activeSidePanelId is { } prevSide && prevSide != spec.PanelId ) {
				this.SetDrawerRailSelected( prevSide, false );
			}
			this._activeSidePanelId = spec.PanelId;
			this._activeSideSpec = spec;
			this.SearchDrawerTitle.Text = spec.Title;
			this.SearchDrawerIcon.Glyph = SlotIconFactory.IsGlyph( spec.IconKey ) ? spec.IconKey : "\uE721";
			this.BindSideDrawerActionBar( spec );
			if( !ReferenceEquals( this.DockedSearchHost.Content, content ) ) {
				this.DockedSearchHost.Content = content;
			}
			this.DockedSearchDrawer.Visibility = Visibility.Visible;
		}

		this.SetDrawerRailSelected( spec.PanelId, true );
		this.RefreshDrawer( spec.PanelId );
	}

	internal void HideDrawerImmediate( DockPanelId panelId )
	{
		this.SetDrawerRailSelected( panelId, false );

		if( this._activeSidePanelId == panelId || ( this._activeSidePanelId is null && panelId == DockPanelId.Search ) ) {
			this._activeSidePanelId = null;
			this._activeSideSpec = null;
			this.DockedSearchDrawer.Visibility = Visibility.Collapsed;
			this.SearchSplitter.Visibility = Visibility.Collapsed;
			this.ArrangeSideDrawer();
			return;
		}

		if( this._activeBottomPanelId == panelId || ( this._activeBottomPanelId is null && panelId == DockPanelId.Status ) ) {
			if( panelId == DockPanelId.Status ) {
				this.HideOverlay( StatusDialogView.HoverOverlayKey );
			}
			this._activeBottomPanelId = null;
			this._activeBottomSpec = null;
			this.DockedStatusDrawer.Visibility = Visibility.Collapsed;
			this.StatusSplitter.Visibility = Visibility.Collapsed;
			this.StatusDrawerRow.Height = new GridLength( 0 );
		}
	}

	internal UIElement? TakeDrawerContentForDetach( DockPanelId panelId )
	{
		bool isBottom = this._activeBottomPanelId == panelId
			|| ( this._activeSidePanelId != panelId && panelId == DockPanelId.Status );
		ContentControl host = isBottom ? this.DockedStatusHost : this.DockedSearchHost;
		UIElement? content = host.Content as UIElement;
		host.Content = null;
		this.HideDrawerImmediate( panelId );
		return content;
	}

	internal void RefreshDrawer( DockPanelId panelId )
	{
		if( this._activeBottomPanelId == panelId || ( this._activeSidePanelId != panelId && panelId == DockPanelId.Status ) ) {
			this.ApplyBottomDrawerMode();
		} else {
			this.ArrangeSideDrawer();
		}
	}

	internal void SwapSearchSide()
	{
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		layout.SearchDock = layout.SearchDock == FolderDockSide.Right
			? FolderDockSide.Left
			: FolderDockSide.Right;
		this.ArrangeSideDrawer();
		this._configStore.SaveSafe();
	}

	internal async Task CloseStatusDrawerAsync()
	{
		try {
			if( this.StatusPage is { } page ) {
				await page.RequestCloseAsync();
			} else {
				this._panels.Close( DockPanelId.Status );
			}
		} catch( Exception ex ) {
			HackLogger.Warn( "Shell", $"Closing status drawer failed: {ex.Message}", ex );
		}
	}

	// ------------------------------------------------------------------ lifecycle & subscriptions

	private void AttachLifecycleSubscriptions()
	{
		if( this._lifecycleAttached ) {
			return;
		}
		this._lifecycleAttached = true;

		this._slots.SlotChanged += this.OnSlotChanged;
		this._lifecycleScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._theme is not null ) {
			this._theme.ThemeChanged += this.ApplyNavIconTints;
			this._lifecycleScope.Add( () => this._theme.ThemeChanged -= this.ApplyNavIconTints );
		}

		this.ActualThemeChanged += this.HomeView_ActualThemeChanged;
		this._lifecycleScope.Add( () => this.ActualThemeChanged -= this.HomeView_ActualThemeChanged );

		this._session.Changed += this.OnSessionChanged;
		this._lifecycleScope.Add( () => this._session.Changed -= this.OnSessionChanged );

		this._lifecycleScope.Add( WindowStateTracker.RegisterLayoutCapture( this.CaptureLayoutState ) );
		this._uiLockGate.Attach();
		this._lifecycleScope.Add( this._uiLockGate.Detach );

		this._lifecycleScope.Add( ShortcutRouter.Attach(
			this.ShellRootGrid,
			this._shortcuts,
			this._commands,
			this.CreateShortcutContext ) );

		this._shellBannerHost = ShellBannerHost.Attach( this.ShellBannersPanel, UiSlotKeys.ShellBanners, this._services );
		this._lifecycleScope.Add( this._shellBannerHost );
	}

	private void HomeView_Loaded( object sender, RoutedEventArgs e )
	{
		this.AttachLifecycleSubscriptions();
		if( !this._railAttached ) {
			this.RebuildNavRail();
		}
		if( !this._drawerActionsAttached ) {
			if( this._activeSideSpec is { } sideSpec ) {
				this.BindSideDrawerActionBar( sideSpec );
			}
			if( this._activeBottomSpec is { } bottomSpec ) {
				this.BindBottomDrawerActionBar( bottomSpec );
			}
			this._drawerActionsAttached = true;
		}
		this.ApplyNavIconTints();
		this.ApplyUiLockState();
		if( this._initialNavScheduled || this.NavFrame.Content is not null ) {
			return;
		}
		this._initialNavScheduled = true;
		if( this.DispatcherQueue is { } dq ) {
			dq.TryEnqueue( Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
				if( this.IsLoaded && this.NavFrame.Content is null ) {
					this.Select( NavPageId.ProfileManager );
				}
			} );
		} else {
			this.Select( NavPageId.ProfileManager );
		}
	}

	private void HomeView_Unloaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleAttached = false;
		this._railAttached = false;
		this._drawerActionsAttached = false;
		this._lifecycleScope.Clear();
		this._railScope.Clear();
		this._sideDrawerActionsScope.Clear();
		this._bottomDrawerActionsScope.Clear();
		this._sideHeaderToolbarHost = null;
		this._bottomHeaderToolbarHost = null;
		this._shellBannerHost = null;

		string[] overlayKeys = [ .. this._overlays.Keys ];
		for( int i = 0; i < overlayKeys.Length; i++ ) {
			this.HideOverlay( overlayKeys[ i ] );
		}
	}

	private ShortcutContext CreateShortcutContext()
	{
		return new ShortcutContext(
			ActivePage: this._currentPageId ?? this._currentMenu,
			FocusedContainerId: null,
			ActiveDialogId: null,
			IsUiLocked: this._isUiLocked,
			CommandParameter: this._services );
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( change.SlotKey is UiSlotKeys.NavRailTopActions
			or UiSlotKeys.NavRailPages
			or UiSlotKeys.NavRailDrawers
			or UiSlotKeys.NavRailBottom ) {
			UiDispatcher.RunOrPost( this.OnNavRailSlotsChanged );
		} else if( string.Equals( change.SlotKey, UiSlotKeys.ShellDockPanels, StringComparison.Ordinal ) ) {
			UiDispatcher.RunOrPost( this.OnDockPanelsSlotChanged );
		}
	}

	private void OnNavRailSlotsChanged()
	{
		this._coordinator.Reload();
		this.RebuildNavRail();

		if( this._currentPageId is { } activePageId
			&& this._currentPageType != typeof( NotLoggedInView )
			&& this._coordinator.FindById( activePageId ) is null ) {
			this._coordinator.PruneStaleBackStack( this.IsSessionActive );
			if( this._coordinator.CanGoBack ) {
				_ = this.GoBackAsync();
			} else {
				this.Select( NavPageId.ProfileManager );
			}
		} else {
			this.SetRailSelection( this._currentPageId );
		}
	}

	private void OnDockPanelsSlotChanged()
	{
		IReadOnlyList<DockPanelContribution> specs = this._slots.Get<DockPanelContribution>( UiSlotKeys.ShellDockPanels );
		if( this._activeSidePanelId is { } sideId && !ContainsPanel( specs, sideId ) ) {
			this.HideDrawerImmediate( sideId );
		}
		if( this._activeBottomPanelId is { } bottomId && !ContainsPanel( specs, bottomId ) ) {
			this.HideDrawerImmediate( bottomId );
		}

		static bool ContainsPanel( IReadOnlyList<DockPanelContribution> list, DockPanelId id )
		{
			for( int i = 0; i < list.Count; i++ ) {
				if( list[ i ].PanelId == id ) {
					return true;
				}
			}
			return false;
		}
	}

	private void OnSessionChanged( PdmSessionSnapshot snapshot )
	{
		UiDispatcher.RunOrPost( () => {
			if( snapshot.VersionMismatchMessage is not null ) {
				this._panels.Close( DockPanelId.Search );
			}
			this._coordinator.PruneStaleBackStack( this.IsSessionActive );
			this.UpdateRailBackButtonEnabled();
			this._shellBannerHost?.RefreshState();
		} );
	}

	// ------------------------------------------------------------------ reactive navigation rail

	private void RebuildNavRail()
	{
		this._railAttached = true;
		this._railScope.Clear();
		this._pageRailItems.Clear();
		this._tintedRailItems.Clear();
		this._drawerRailItems.Clear();
		this._backRailButton = null;
		this._statusRailItem = null;

		this.NavRailTopPanel.Children.Clear();
		this.NavRailItemsPanel.Children.Clear();
		this.NavRailBottomPanel.Children.Clear();

		Style? iconButtonStyle = TryResolveStyle( "PaneIconButtonStyle" );

		// 1. Top actions (shell.navRail.topActions — built-in kernel.nav.back)
		IReadOnlyList<NavRailItemContribution> topActions = ShellNavigationRules.GetRailItems( this._slots, UiSlotKeys.NavRailTopActions );
		for( int i = 0; i < topActions.Count; i++ ) {
			this.AddTopActionButton( topActions[ i ], iconButtonStyle );
		}

		// 2. Primary top pages (shell.navRail.pages where !PinToBottom)
		IReadOnlyList<NavPageContribution> pages = this._coordinator.Pages;
		for( int i = 0; i < pages.Count; i++ ) {
			NavPageContribution spec = pages[ i ];
			if( !spec.PinToBottom ) {
				this.AddPageRailItem( spec, isBottom: false );
			}
		}

		// 3. Drawer toggles (shell.navRail.drawers — built-in Search & Status + plugin drawers)
		IReadOnlyList<NavRailItemContribution> drawers = ShellNavigationRules.GetRailItems( this._slots, UiSlotKeys.NavRailDrawers );
		for( int i = 0; i < drawers.Count; i++ ) {
			this.AddRailItemContribution( drawers[ i ], this.NavRailItemsPanel );
		}

		// 4. Bottom pinned pages & custom bottom rail contributions (shell.navRail.pages PinToBottom + shell.navRail.bottom)
		for( int i = 0; i < pages.Count; i++ ) {
			NavPageContribution spec = pages[ i ];
			if( spec.PinToBottom ) {
				this.AddPageRailItem( spec, isBottom: true );
			}
		}
		IReadOnlyList<NavRailItemContribution> bottomItems = ShellNavigationRules.GetRailItems( this._slots, UiSlotKeys.NavRailBottom );
		for( int i = 0; i < bottomItems.Count; i++ ) {
			this.AddRailItemContribution( bottomItems[ i ], this.NavRailBottomPanel );
		}

		this.ApplyNavIconTints();
		this.SetRailSelection( this._currentPageId ?? this._currentMenu );
		if( this._activeSidePanelId is { } openSide ) {
			this.SetDrawerRailSelected( openSide, true );
		}
		if( this._activeBottomPanelId is { } openBottom ) {
			this.SetDrawerRailSelected( openBottom, true );
		}
		this.ApplyUiLockState();
	}

	private void AddTopActionButton( NavRailItemContribution spec, Style? buttonStyle )
	{
		if( spec.Kind == NavRailItemKind.CustomElement
			&& !string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.CustomComponentFactoryKey, this._services, out UIElement? custom )
			&& custom is not null ) {
			this.NavRailTopPanel.Children.Add( custom );
			return;
		}

		Button btn = new()
		{
			Name = spec.RailAutomationName,
			HorizontalAlignment = HorizontalAlignment.Center,
			Content = SlotIconFactory.CreateInlineElement( spec.Glyph, size: 16 ) ?? new FontIcon { FontSize = 16, Glyph = spec.Glyph },
		};
		if( buttonStyle is not null ) {
			btn.Style = buttonStyle;
		}
		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( btn, spec.Tooltip );
		}

		RoutedEventHandler handler = ( _, _ ) => this.ExecuteRailItem( spec );
		btn.Click += handler;
		this._railScope.Add( () => btn.Click -= handler );

		if( string.Equals( spec.ContributionId, ShellKernelDefaults.NavBackId, StringComparison.Ordinal ) ) {
			this._backRailButton = btn;
		}
		this.NavRailTopPanel.Children.Add( btn );
	}

	private void AddPageRailItem( NavPageContribution spec, bool isBottom )
	{
		NavRailItem item = new()
		{
			Name = spec.RailAutomationName,
			Glyph = spec.Glyph,
			Label = spec.Label,
			Tag = spec.PageId.Value,
		};
		ToolTipService.SetToolTip( item, spec.Tooltip );
		RoutedEventHandler handler = ( _, _ ) => {
			if( !this._isUiLocked ) {
				this.Select( spec.PageId );
			}
		};
		item.Click += handler;
		this._railScope.Add( () => item.Click -= handler );

		this._tintedRailItems.Add( (item, CreateTint( spec.Colors )) );
		this._pageRailItems.Add( item );
		if( isBottom ) {
			this.NavRailBottomPanel.Children.Add( item );
		} else {
			this.NavRailItemsPanel.Children.Add( item );
		}
	}

	private void AddRailItemContribution( NavRailItemContribution spec, StackPanel hostPanel )
	{
		if( spec.Kind == NavRailItemKind.CustomElement
			&& !string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.CustomComponentFactoryKey, this._services, out UIElement? custom )
			&& custom is not null ) {
			hostPanel.Children.Add( custom );
			return;
		}

		NavRailItem item = new()
		{
			Name = spec.RailAutomationName,
			Glyph = spec.Glyph,
			Label = spec.Label,
			Tag = spec.PageId?.Value ?? spec.DockPanelId?.Value ?? spec.ContributionId,
		};
		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( item, spec.Tooltip );
		}

		RoutedEventHandler handler = ( _, _ ) => this.ExecuteRailItem( spec );
		item.Click += handler;
		this._railScope.Add( () => item.Click -= handler );

		if( spec.Colors is { } colors ) {
			this._tintedRailItems.Add( (item, CreateTint( colors )) );
		}
		if( spec.Kind == NavRailItemKind.Page && spec.PageId is not null ) {
			this._pageRailItems.Add( item );
		}
		if( spec.Kind == NavRailItemKind.DockPanelToggle && spec.DockPanelId is { } panelId ) {
			this._drawerRailItems[ panelId ] = item;
			if( panelId == DockPanelId.Status ) {
				this._statusRailItem = item;
			}
		}

		hostPanel.Children.Add( item );
	}

	private async void ExecuteRailItem( NavRailItemContribution spec )
	{
		bool isStatusDrawer = spec.Kind == NavRailItemKind.DockPanelToggle && spec.DockPanelId == DockPanelId.Status;
		if( this._isUiLocked && !isStatusDrawer ) {
			return;
		}

		try {
			switch( spec.Kind ) {
				case NavRailItemKind.Page when spec.PageId is { } pageId:
				this.Select( pageId );
				break;
				case NavRailItemKind.DockPanelToggle when spec.DockPanelId is { } panelId:
				this._panels.Toggle( panelId );
				break;
				case NavRailItemKind.Command when !string.IsNullOrWhiteSpace( spec.CommandId ):
				if( this._commands.CanExecute( spec.CommandId, this._services ) ) {
					await this._commands.ExecuteAsync( spec.CommandId, this._services );
				}
				break;
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "Shell", $"Nav rail action '{spec.ContributionId}' failed: {ex.Message}", ex );
		}
	}

	private static NavIconTint CreateTint( NavIconColors colors )
	{
		return new NavIconTint(
			new SolidColorBrush( colors.DarkUnselected.ToUiColor() ),
			new SolidColorBrush( colors.DarkSelected.ToUiColor() ),
			new SolidColorBrush( colors.LightUnselected.ToUiColor() ),
			new SolidColorBrush( colors.LightSelected.ToUiColor() ) );
	}

	private void HomeView_ActualThemeChanged( FrameworkElement sender, object args )
	{
		this.ApplyNavIconTints();
	}

	private void ApplyNavIconTints()
	{
		bool isDark = KernelThemeBrushes.IsDarkActive( this );
		bool highContrast = this._theme?.HighContrastText == true;
		for( int i = 0; i < this._tintedRailItems.Count; i++ ) {
			(NavRailItem item, NavIconTint tint) = this._tintedRailItems[ i ];
			SolidColorBrush selected = isDark ? tint.DarkSelected : tint.LightSelected;
			item.IconForeground = highContrast ? selected : ( isDark ? tint.DarkUnselected : tint.LightUnselected );
			item.SelectedIconForeground = selected;
		}

		this._drawerRailItems.TryGetValue( DockPanelId.Search, out NavRailItem? searchRail );
		this.ApplyDrawerTint(
			searchRail,
			this.SearchDrawerIcon,
			isDark,
			highContrast,
			normalKey: "HackStatusRoTextBrush",
			highContrastKey: "HackStatusRoTextHighContrastBrush",
			fallbackKey: "PrimaryBrush" );

		this.ApplyDrawerTint(
			this._statusRailItem,
			this.StatusDrawerIcon,
			isDark,
			highContrast,
			normalKey: "HackStatusCmTextBrush",
			highContrastKey: "HackStatusCmTextHighContrastBrush",
			fallbackKey: "SecondaryBrush" );
	}

	private void ApplyDrawerTint(
		NavRailItem? railItem,
		FontIcon drawerIcon,
		bool isDark,
		bool highContrast,
		string normalKey,
		string highContrastKey,
		string fallbackKey )
	{
		SolidColorBrush? selected = KernelThemeBrushes.TryGetSolid( highContrastKey, isDark, this )
			?? KernelThemeBrushes.TryGetSolid( fallbackKey, isDark, this )
			?? KernelThemeBrushes.TryGetSolid( "OnSurfaceBrush", isDark, this );
		SolidColorBrush? unselected = highContrast
			? selected
			: KernelThemeBrushes.TryGetSolid( normalKey, isDark, this )
				?? KernelThemeBrushes.TryGetSolid( fallbackKey, isDark, this )
				?? KernelThemeBrushes.TryGetSolid( "OnSurfaceVariantBrush", isDark, this );

		if( railItem is not null ) {
			railItem.IconForeground = unselected;
			railItem.SelectedIconForeground = selected ?? unselected;
		}
		if( selected is not null ) {
			drawerIcon.Foreground = selected;
		}
	}

	private void SetDrawerRailSelected( DockPanelId panelId, bool selected )
	{
		if( this._drawerRailItems.TryGetValue( panelId, out NavRailItem? item ) ) {
			item.IsSelected = selected;
		}
	}

	// ------------------------------------------------------------------ drawer header & mini action bars

	private void BindSideDrawerActionBar( DockPanelContribution spec )
	{
		this._sideDrawerActionsScope.Clear();
		this._sideHeaderToolbarHost = null;
		this.SearchHeaderActions.Children.Clear();
		this.MiniSearchHostActions.Children.Clear();

		Style? iconStyle = TryResolveStyle( "PaneIconButtonStyle" );
		SlotToolbarOptions iconOptions = new( IconOnlyButtonStyle: iconStyle, CompactIconButtons: true );

		if( spec.PanelId == DockPanelId.Search ) {
			this._sideHeaderToolbarHost = SlotToolbarHost.Attach(
				this.SearchHeaderActions,
				UiSlotKeys.SearchDrawerHeaderActions,
				() => this._services,
				this._services,
				iconOptions );
			this._sideDrawerActionsScope.Add( this._sideHeaderToolbarHost );
		} else {
			this.PopulateDefaultDrawerHeaderButtons( this.SearchHeaderActions, spec, iconStyle, this._sideDrawerActionsScope );
		}

		this.PopulateMiniHostButtons( this.MiniSearchHostActions, spec, iconStyle, this._sideDrawerActionsScope );
	}

	private void BindBottomDrawerActionBar( DockPanelContribution spec )
	{
		this._bottomDrawerActionsScope.Clear();
		this._bottomHeaderToolbarHost = null;
		this.StatusHeaderActions.Children.Clear();
		this.MiniStatusHostActions.Children.Clear();

		Style? iconStyle = TryResolveStyle( "PaneIconButtonStyle" );
		SlotToolbarOptions iconOptions = new( IconOnlyButtonStyle: iconStyle, CompactIconButtons: true );

		if( spec.PanelId == DockPanelId.Status ) {
			this._bottomHeaderToolbarHost = SlotToolbarHost.Attach(
				this.StatusHeaderActions,
				UiSlotKeys.StatusHeaderActions,
				() => this._services,
				this._services,
				iconOptions );
			this._bottomDrawerActionsScope.Add( this._bottomHeaderToolbarHost );
		} else {
			this.PopulateDefaultDrawerHeaderButtons( this.StatusHeaderActions, spec, iconStyle, this._bottomDrawerActionsScope );
		}

		this.PopulateMiniHostButtons( this.MiniStatusHostActions, spec, iconStyle, this._bottomDrawerActionsScope );
	}

	private void PopulateDefaultDrawerHeaderButtons(
		StackPanel panel,
		DockPanelContribution spec,
		Style? style,
		UiSubscriptionScope scope )
	{
		if( spec.SupportsMinimalMode ) {
			this.AddHeaderIconButton( panel, style, "\uE73F", 13, $"Switch {spec.Title} to minimal bar",
				() => this._panels.SetMinimalMode( spec.PanelId, true ), scope );
		}
		if( spec.SupportsDetach ) {
			this.AddHeaderIconButton( panel, style, "\uE8A7", 13, $"Detach {spec.Title} into separate window",
				() => this._panels.Detach( spec.PanelId ), scope );
		}
		this.AddHeaderIconButton( panel, style, "\uE711", 14, $"Close {spec.Title}",
			() => this._panels.Close( spec.PanelId ), scope );
	}

	private void PopulateMiniHostButtons(
		StackPanel miniPanel,
		DockPanelContribution spec,
		Style? style,
		UiSubscriptionScope scope )
	{
		if( spec.SupportsDetach ) {
			this.AddHeaderIconButton( miniPanel, style, "\uE8A7", 13, $"Detach {spec.Title} into separate window",
				() => this._panels.Detach( spec.PanelId ), scope );
		}
		Action closeAction = spec.PanelId == DockPanelId.Status
			? () => _ = this.CloseStatusDrawerAsync()
			: () => this._panels.Close( spec.PanelId );
		this.AddHeaderIconButton( miniPanel, style, "\uE711", 14, $"Close {spec.Title} bar", closeAction, scope );
	}

	private void AddHeaderIconButton(
		StackPanel panel,
		Style? style,
		string glyph,
		double fontSize,
		string tooltip,
		Action click,
		UiSubscriptionScope scope )
	{
		Button btn = new() { Content = new FontIcon { FontSize = fontSize, Glyph = glyph } };
		if( style is not null ) {
			btn.Style = style;
		}
		ToolTipService.SetToolTip( btn, tooltip );
		RoutedEventHandler handler = ( _, _ ) => click();
		btn.Click += handler;
		scope.Add( () => btn.Click -= handler );
		panel.Children.Add( btn );
	}

	// ------------------------------------------------------------------ UI lock state

	private void ApplyUiLockState()
	{
		bool locked = this._operationLock.IsLocked;
		string? activeOp = this._operationLock.ActiveOperation;
		bool newlyLocked = locked && !this._isUiLocked;
		this._isUiLocked = locked;

		this.MainUiLockHost.IsEnabled = !locked;
		this.MainUiLockHost.IsHitTestVisible = !locked;
		this.MainUiLockOverlay.Visibility = locked.ToVisibility();
		ToolTipService.SetToolTip( this.MainUiLockOverlay, locked ? UiLockRules.FormatLockTooltip( activeOp ) : null );

		this.UpdateRailBackButtonEnabled();
		if( this._backRailButton is not null ) {
			this._backRailButton.IsHitTestVisible = !locked;
		}

		bool nonStatusRailEnabled = UiLockRules.IsNavRailItemEnabled( locked, isStatusItem: false );
		for( int i = 0; i < this._pageRailItems.Count; i++ ) {
			this._pageRailItems[ i ].IsEnabled = nonStatusRailEnabled;
			this._pageRailItems[ i ].IsHitTestVisible = nonStatusRailEnabled;
		}
		foreach( KeyValuePair<DockPanelId, NavRailItem> kvp in this._drawerRailItems ) {
			bool isStatus = kvp.Key == DockPanelId.Status;
			bool enabled = UiLockRules.IsNavRailItemEnabled( locked, isStatusItem: isStatus );
			kvp.Value.IsEnabled = enabled;
			kvp.Value.IsHitTestVisible = enabled;
		}

		if( newlyLocked ) {
			UiLockCoordinator.CloseOpenPopups( this.XamlRoot );
			this.EvictFocusFromLockedUi();
		}
	}

	private void UpdateRailBackButtonEnabled()
	{
		if( this._backRailButton is not null ) {
			this._backRailButton.IsEnabled = UiLockRules.IsNavRailItemEnabled(
				this._isUiLocked, isStatusItem: false, baseEnabled: this._coordinator.CanGoBack );
		}
	}

	private void EvictFocusFromLockedUi()
	{
		if( this.XamlRoot is not { } root ) {
			return;
		}
		try {
			if( FocusManager.GetFocusedElement( root ) is DependencyObject focused
				&& !ReferenceEquals( focused, this._statusRailItem )
				&& !UiLockCoordinator.IsDescendantOf( focused, this.DockedStatusDrawer )
				&& !UiLockCoordinator.IsDescendantOf( focused, this.ShellOverlayCanvas ) ) {
				this._statusRailItem?.Focus( FocusState.Programmatic );
			}
		} catch {
		}
	}

	private void MainUiLockHost_PreviewKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( this._isUiLocked ) {
			e.Handled = true;
		}
	}

	private void MainUiLockOverlay_SwallowPointer( object sender, PointerRoutedEventArgs e )
	{
		e.Handled = true;
	}

	private void MainUiLockOverlay_SwallowRightTapped( object sender, RightTappedRoutedEventArgs e )
	{
		e.Handled = true;
	}

	// ------------------------------------------------------------------ navigation

	private void SetRailSelection( NavPageId? page )
	{
		string? targetTag = page?.Value;
		for( int i = 0; i < this._pageRailItems.Count; i++ ) {
			this._pageRailItems[ i ].IsSelected = targetTag is not null
				&& string.Equals( this._pageRailItems[ i ].Tag as string, targetTag, StringComparison.Ordinal );
		}
	}

	private string? SyncSelectionForPage( Type? pageType )
	{
		if( pageType == typeof( NotLoggedInView ) ) {
			( this.NavFrame.Content as NotLoggedInView )?.RefreshMessage();
			this.SetRailSelection( null );
			return WindowPresetKeys.NotLoggedIn;
		}
		if( this._coordinator.FindByPageType( pageType ) is not { } spec ) {
			return null;
		}
		this._currentMenu = spec.PageId;
		this._currentPageId = spec.PageId;
		this.SetRailSelection( spec.PageId );
		return spec.WindowPresetKey;
	}

	private void Show( NavPageId page )
	{
		if( this._session.Current.VersionMismatchMessage is not null ) {
			this._panels.Close( DockPanelId.Search );
		}

		if( this._coordinator.FindById( page ) is not { } spec ) {
			return;
		}

		if( this._coordinator.IsBlocked( spec, this._session ) ) {
			this.Navigate( typeof( NotLoggedInView ), WindowPresetKeys.NotLoggedIn, page, pageFactoryKey: null, NavigationSlideAxis.Up );
			return;
		}
		this.Navigate( spec.PageType, spec.WindowPresetKey, page, spec.PageFactoryKey, this._coordinator.ChooseSlideDirection( this._currentMenu, page ) );
	}

	private async void Navigate( Type pageType, string config, NavPageId menu, string? pageFactoryKey, NavigationSlideAxis slide )
	{
		try {
			int request = ++this._navigationRequest;
			if( this._currentPageType == pageType ) {
				if( WindowHelper.MainWindow is { } win ) {
					this.ApplyWindowPreset( win, config );
				}
				this.ApplySamePageNavigation( pageType );
				return;
			}

			NavPageId? fromPage = this._currentPageId;
			UiEventEnvelope<NavigatingEventPayload> navigating = await this._events.PublishAsync(
				new NavigatingEventPayload( fromPage, menu ) );
			if( navigating.IsCancelled || request != this._navigationRequest ) {
				this.SetRailSelection( this._currentPageId );
				return;
			}

			if( !await this.ApplyPresetAndWaitResizeAsync( config, request ) || this._currentPageType == pageType ) {
				if( request == this._navigationRequest && this._currentPageType == pageType ) {
					this.ApplySamePageNavigation( pageType );
				}
				return;
			}

			bool firstPage = this.NavFrame.Content is null;
			if( !firstPage ) {
				await UiDispatcher.YieldSliceAsync();
				if( request != this._navigationRequest || this._currentPageType == pageType ) {
					if( request == this._navigationRequest && this._currentPageType == pageType ) {
						this.ApplySamePageNavigation( pageType );
					}
					return;
				}
			}

			if( !firstPage && this._currentPageType is { } previousType ) {
				this._coordinator.PushHistory( new NavHistoryEntry( this._currentPageId, previousType, this._currentPresetKey ) );
			}

			NavPageId? targetPageId = pageType == typeof( NotLoggedInView ) ? null : menu;
			Page page = this.ActivatePage( pageType, targetPageId, parameter: null, pageFactoryKey );

			this._currentMenu = menu;
			this._currentPageId = targetPageId;
			this._currentPageType = pageType;
			this._currentPresetKey = config;

			this.NavFrame.Content = page;
			this._typography?.ApplyToElement( page );
			if( !firstPage ) {
				NavigationTransitions.Play( page, slide );
			}

			this._coordinator.PruneStaleBackStack( this.IsSessionActive );
			this.UpdateRailBackButtonEnabled();

			_ = await this._events.PublishAsync( new NavigatedEventPayload( fromPage, menu ) );
			this.Navigated?.Invoke( this._currentPageId, this._currentPageType );
		} catch( Exception ex ) {
			HackLogger.Error( "Shell", $"Navigation to '{pageType.Name}' failed: {ex.Message}", ex );
		}
	}

	private Page ActivatePage( Type pageType, NavPageId? pageId, object? parameter, string? pageFactoryKey = null )
	{
		PageActivationContext ctx = new( pageId, pageType, parameter, this._services );
		if( !string.IsNullOrWhiteSpace( pageFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( pageFactoryKey, ctx, out UIElement? custom )
			&& custom is Page customPage ) {
			return customPage;
		}
		return this._pageActivator.Activate( pageType, ctx );
	}

	private void ApplySamePageNavigation( Type page )
	{
		bool isNotLoggedIn = page == typeof( NotLoggedInView );
		ApplicationSettingsView? settingsView = this.NavFrame.Content as ApplicationSettingsView;
		bool isSettings = page == typeof( ApplicationSettingsView ) && settingsView is not null;
		SamePageNavigationAction action = ShellNavigationRules.ResolveSamePageAction(
			isNotLoggedInPage: isNotLoggedIn,
			isSettingsPage: isSettings,
			hasPendingSettingsSection: settingsView?.HasPendingSection == true );
		switch( action ) {
			case SamePageNavigationAction.RefreshNotLoggedIn:
			( this.NavFrame.Content as NotLoggedInView )?.RefreshMessage();
			break;
			case SamePageNavigationAction.ApplyPendingSettingsSection:
			settingsView?.ApplyPendingSectionIfAny();
			break;
		}
	}

	private async Task<bool> ApplyPresetAndWaitResizeAsync( string config, int request )
	{
		if( WindowHelper.MainWindow is not { } window || !this.ApplyWindowPreset( window, config ) ) {
			return true;
		}
		TaskCompletionSource changed = new( TaskCreationOptions.RunContinuationsAsynchronously );
		void OnSizeChanged( object s, WindowSizeChangedEventArgs e )
		{
			changed.TrySetResult();
		}
		window.SizeChanged += OnSizeChanged;
		try {
			await Task.WhenAny( changed.Task, Task.Delay( ResizeWaitTimeout ) );
		} finally {
			window.SizeChanged -= OnSizeChanged;
		}
		return request == this._navigationRequest;
	}

	private bool ApplyWindowPreset( Window window, string config )
	{
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		int minW = !this.IsSearchDrawerOpen ? 0
			: layout.SearchMinimalMode ? MinimalSearchMinWidth : FullSearchMinWidth;
		int minH = this.IsStatusDrawerOpen && !layout.StatusMinimalMode ? FullStatusMinHeight : 0;
		return WindowHelper.SwitchMainWindowPage( window, config, minW, minH );
	}

	// ------------------------------------------------------------------ drawer layout & splitters

	private bool GetMinimalMode( DockPanelId panelId )
	{
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		if( panelId == DockPanelId.Status ) {
			return layout.StatusMinimalMode;
		}
		if( panelId == DockPanelId.Search ) {
			return layout.SearchMinimalMode;
		}
		return false;
	}

	private void ApplyBottomDrawerMode()
	{
		if( !this.IsStatusDrawerOpen ) {
			return;
		}
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		bool minimal = this._activeBottomPanelId is { } id && this.GetMinimalMode( id );
		if( this.DockedStatusHost.Content is IDockablePanel panel ) {
			panel.SetMinimalMode( minimal );
		}
		SetDrawerChrome( this.StatusDrawerHeader, this.StatusSplitter, this.MiniStatusHostActions, minimal );
		if( minimal ) {
			this.StatusDrawerRow.Height = GridLength.Auto;
			return;
		}
		double h = Math.Clamp( layout.StatusDrawerHeight, MinStatusDrawerHeight, MaxStatusDrawerHeight );
		this.StatusDrawerRow.Height = new GridLength( h );
		if( WindowHelper.MainWindow is { } win ) {
			WindowHelper.EnsureMinimumSize( win, 0, FullStatusMinHeight );
		}
	}

	private void ArrangeSideDrawer()
	{
		GridLength star = new( 1, GridUnitType.Star );
		this._searchColumn = null;
		if( !this.IsSearchDrawerOpen ) {
			this.MainAndSearchGrid.SetGridTracks( [ star ], [ star ] );
			this.NavFrame.SetGrid( 0, 0 );
			this.SearchSplitter.Visibility = Visibility.Collapsed;
			return;
		}

		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		bool minimal = this._activeSidePanelId is { } id && this.GetMinimalMode( id );
		if( this.DockedSearchHost.Content is IDockablePanel panel ) {
			panel.SetMinimalMode( minimal );
		}
		SetDrawerChrome( this.SearchDrawerHeader, this.SearchSplitter, this.MiniSearchHostActions, minimal );
		if( minimal ) {
			this.DockedSearchDrawer.BorderThickness = new Thickness( 0, 0, 0, 1 );
			this.MainAndSearchGrid.SetGridTracks( [ GridLength.Auto, star ], [ star ] );
			this.DockedSearchDrawer.SetGrid( 0, 0 );
			this.NavFrame.SetGrid( 1, 0 );
			if( WindowHelper.MainWindow is { } minWin ) {
				WindowHelper.EnsureMinimumSize( minWin, MinimalSearchMinWidth, 0 );
			}
			return;
		}

		bool onLeft = this._activeSidePanelId == DockPanelId.Search
			? layout.SearchDock == FolderDockSide.Left
			: this._activeSideSpec?.DefaultZone == DockZone.Left;
		double w = Math.Clamp( layout.SearchDrawerWidth, MinSearchDrawerWidth, MaxSearchDrawerWidth );
		this.DockedSearchDrawer.BorderThickness = onLeft ? new Thickness( 0, 0, 1, 0 ) : new Thickness( 1, 0, 0, 0 );
		this.MainAndSearchGrid.SetGridTracks(
			[ star ],
			onLeft ? [ new GridLength( w ), GridLength.Auto, star ] : [ star, GridLength.Auto, new GridLength( w ) ] );
		this._searchColumn = this.MainAndSearchGrid.ColumnDefinitions[ onLeft ? 0 : 2 ];
		this.DockedSearchDrawer.SetGrid( 0, onLeft ? 0 : 2 );
		this.SearchSplitter.SetGrid( 0, 1 );
		this.NavFrame.SetGrid( 0, onLeft ? 2 : 0 );
		if( WindowHelper.MainWindow is { } fullWin ) {
			WindowHelper.EnsureMinimumSize( fullWin, FullSearchMinWidth, 0 );
		}
	}

	private static void SetDrawerChrome( UIElement header, UIElement splitter, UIElement miniActions, bool minimal )
	{
		Visibility fullVis = ( !minimal ).ToVisibility();
		header.Visibility = fullVis;
		splitter.Visibility = fullVis;
		miniActions.Visibility = minimal.ToVisibility();
	}

	private void SearchSplitter_DragDelta( double delta )
	{
		if( this._searchColumn is null ) {
			return;
		}
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		bool onLeft = this._activeSidePanelId == DockPanelId.Search
			? layout.SearchDock == FolderDockSide.Left
			: this._activeSideSpec?.DefaultZone == DockZone.Left;
		double sign = onLeft ? 1 : -1;
		double next = Math.Clamp( this._searchColumn.Width.Value + delta * sign, MinSearchDrawerWidth, MaxSearchDrawerWidth );
		this._searchColumn.Width = new GridLength( next );
		layout.SearchDrawerWidth = next;
	}

	private void StatusSplitter_DragDelta( double delta )
	{
		double next = Math.Clamp(
			this.StatusDrawerRow.Height.Value - delta, MinStatusDrawerHeight, MaxStatusDrawerHeight );
		this.StatusDrawerRow.Height = new GridLength( next );
		this._configStore.GlobalData.WorkspaceLayout.StatusDrawerHeight = next;
	}

	private void ShellSplitter_DragCompleted()
	{
		this._configStore.SaveSafe();
	}

	private void RepositionAnchoredOverlay( string overlayKey )
	{
		if( !this._overlays.TryGetValue( overlayKey, out OverlayEntry? entry )
			|| entry.Anchor is not { } anchor
			|| !this.ShellOverlayCanvas.Children.Contains( entry.Element ) ) {
			return;
		}

		double actualH = entry.Element is FrameworkElement fe
			? Math.Max( fe.ActualHeight, fe.DesiredSize.Height )
			: entry.Element.DesiredSize.Height;
		if( actualH <= 0 ) {
			actualH = Math.Clamp( entry.FallbackHeight, 110, 380 );
		}

		Point anchorPos;
		try {
			anchorPos = anchor.TransformToVisual( this.ShellOverlayCanvas ).TransformPoint( default );
		} catch {
			return;
		}

		double maxW = this.ShellOverlayCanvas.ActualWidth > 0 ? this.ShellOverlayCanvas.ActualWidth : this.ActualWidth;
		(double left, double top) = PopupPositioner.ComputeAnchoredOffset(
			anchorPos, anchorPos.Y, anchor.ActualHeight, entry.Width, actualH, maxW, rightMargin: 16, gapY: 8 );
		Canvas.SetLeft( entry.Element, left );
		Canvas.SetTop( entry.Element, top );
	}

	private static Style? TryResolveStyle( string key )
	{
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( key, out object? value )
			&& value is Style style ) {
			return style;
		}
		return null;
	}
}