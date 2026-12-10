using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.Windowing;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Status;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

using Windows.Foundation;
using Windows.System;

namespace HackPDM.Shell;

/// <summary>Navigation through the home page's menu. Does nothing until the home page exists.</summary>
public sealed class NavigationService : INavigationService
{
	private WeakReference<HomeView>? _home;

	internal void Attach( HomeView home ) => _home = new( home );

	public void NavigateTo( NavPageId page )
	{
		if( _home is not null && _home.TryGetTarget( out HomeView? home ) )
			home.Select( page );
	}
}

/// <summary>Main shell hosting slot-driven navigation rail, content frame, docked Search/Status drawers, and overlays.</summary>
public sealed partial class HomeView : Page
{
	private readonly record struct NavIconTint(
		SolidColorBrush DarkUnselected, SolidColorBrush DarkSelected,
		SolidColorBrush LightUnselected, SolidColorBrush LightSelected );

	private static NavIconTint CreateTint( NavIconColors colors )
		=> new(
			new( colors.DarkUnselected.ToUiColor() ),
			new( colors.DarkSelected.ToUiColor() ),
			new( colors.LightUnselected.ToUiColor() ),
			new( colors.LightSelected.ToUiColor() ) );

	private const int MinimalSearchMinWidth = 960;
	private const int FullSearchMinWidth = 1120;
	private const int FullStatusMinHeight = 720;
	private const double MinSearchDrawerWidth = 340;
	private const double MaxSearchDrawerWidth = 760;
	private const double MinStatusDrawerHeight = 160;
	private const double MaxStatusDrawerHeight = 560;
	private static readonly TimeSpan ResizeWaitTimeout = TimeSpan.FromMilliseconds( 250 );

	private readonly ShellNavigationCoordinator _coordinator;
	private readonly IUiConfigStore _configStore;
	private readonly IDockablePanelService _panels;
	private readonly IPdmSessionContext _session;
	private readonly IPdmOperationLock _operationLock;
	private readonly IThemeController? _theme;
	private readonly ITypographyController? _typography;
	private readonly IDisposable _layoutCaptureRegistration;
	private readonly OperationLockGate _uiLockGate;
	private readonly List<NavRailItem> _pageRailItems = [];
	private readonly List<(NavRailItem Item, NavIconTint Tint)> _tintedRailItems = [];

	private NavRailItem? _searchRailItem;
	private NavRailItem? _statusRailItem;
	private NavPageId _currentMenu = NavPageId.ProfileManager;
	private ColumnDefinition? _searchColumn;
	private int _navigationRequest;
	private bool _isUiLocked;
	private bool _initialNavScheduled;
	private FrameworkElement? _overlayElement;
	private FrameworkElement? _overlayAnchor;
	private double _overlayWidth;
	private double _overlayFallbackHeight;

	public HomeView()
	{
		InitializeComponent();
		Current = this;

		IEditionServiceProvider sp = HackAppHost.Services;
		_coordinator = new ShellNavigationCoordinator( sp.Slots );
		_configStore = sp.GetRequired<IUiConfigStore>();
		_panels = sp.GetRequired<IDockablePanelService>();
		_session = sp.Pdm.Session;
		_operationLock = sp.Pdm.OperationLock;
		_theme = sp.GetOptional<IThemeController>();
		_typography = sp.GetOptional<ITypographyController>();

		BuildNavRail();
		BuildDrawerActionBars();
		if( sp.GetRequired<INavigationService>() is NavigationService navService )
			navService.Attach( this );
		if( _theme is not null )
			_theme.ThemeChanged += ApplyNavIconTints;
		ActualThemeChanged += HomeView_ActualThemeChanged;

		_layoutCaptureRegistration = WindowStateTracker.RegisterLayoutCapture( CaptureLayoutState );
		_uiLockGate = new OperationLockGate( _operationLock, ApplyUiLockState );
		_uiLockGate.Attach();
		NavFrame.Navigated += ( _, _ ) =>
		{
			UpdateRailBackButtonEnabled();
			_typography?.ApplyToElement( NavFrame.Content as FrameworkElement );
		};
		Loaded += HomeView_Loaded;
		Unloaded += HomeView_Unloaded;
		ArrangeSearchDrawer();
		ApplyUiLockState();
	}

	internal static HomeView? Current { get; private set; }

	internal NavPageId CurrentMenu => _currentMenu;
	internal Type? PageTypeOf( NavPageId page ) => _coordinator.ResolvePageType( page );
	internal Frame ContentFrame => NavFrame;
	internal StatusDialogView? StatusPage => DockedStatusHost.Content as StatusDialogView;
	internal SearchOdooView? SearchPage => DockedSearchHost.Content as SearchOdooView;
	internal bool IsStatusDrawerOpen => DockedStatusDrawer.Visibility == Visibility.Visible;
	internal bool IsSearchDrawerOpen => DockedSearchDrawer.Visibility == Visibility.Visible;
	internal bool IsMainUiLocked => _isUiLocked;

	private bool IsSessionActive => _session.Current.IsAuthenticated && _session.Current.VersionMismatchMessage is null;

	internal void Select( NavPageId page )
	{
		NavPageId resolved = _coordinator.FindById( page ) is not null ? page : NavPageId.ProfileManager;
		SetRailSelection( resolved );
		Show( resolved );
	}

	internal void CaptureLayoutState() => ( NavFrame.Content as HackFileManagerView )?.CaptureLayoutState();
	internal void GoBack() => _ = GoBackAsync();

	internal async Task GoBackAsync()
	{
		try
		{
			_coordinator.PruneStaleBackStack( NavFrame, IsSessionActive );
			if( !NavFrame.CanGoBack )
			{
				UpdateRailBackButtonEnabled();
				return;
			}
			int request = ++_navigationRequest;
			NavFrame.GoBack();
			UpdateRailBackButtonEnabled();

			Type? current = NavFrame.CurrentSourcePageType;
			string? targetConfig = SyncSelectionForPage( current );
			await UiDispatcher.YieldSliceAsync();
			if( request != _navigationRequest )
				return;
			if( targetConfig is not null && !await ApplyPresetAndWaitResizeAsync( targetConfig, request ) )
				return;
			if( current != typeof( NotLoggedInView ) )
				NavigationTransitions.Play( NavFrame.Content, NavigationSlideAxis.Right );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Shell", $"Navigating back failed: {ex.Message}", ex );
		}
	}

	internal bool IsDrawerOpen( DockPanelKind kind )
		=> kind == DockPanelKind.Status ? IsStatusDrawerOpen : IsSearchDrawerOpen;

	internal void ShowDrawer( DockPanelKind kind, IDockablePanel page )
	{
		if( kind == DockPanelKind.Search && _session.Current.VersionMismatchMessage is not null )
			return;
		if( page is SearchOdooView search )
			search.StoreWindowInstance( null );
		else if( page is StatusDialogView status )
			status.ParentWindow = null;

		var (host, drawer, minimal) = DrawerTarget( kind );
		page.SetHostMode( isDocked: true );
		page.SetMinimalMode( minimal );
		if( !ReferenceEquals( host.Content, page ) )
			host.Content = page;
		drawer.Visibility = Visibility.Visible;
		SetDrawerRailSelected( kind, true );
		RefreshDrawer( kind );
	}

	internal void HideDrawerImmediate( DockPanelKind kind )
	{
		SetDrawerRailSelected( kind, false );
		if( kind == DockPanelKind.Search )
		{
			DockedSearchDrawer.Visibility = Visibility.Collapsed;
			SearchSplitter.Visibility = Visibility.Collapsed;
			ArrangeSearchDrawer();
			return;
		}
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
		DockedStatusDrawer.Visibility = Visibility.Collapsed;
		StatusSplitter.Visibility = Visibility.Collapsed;
		StatusDrawerRow.Height = new GridLength( 0 );
	}

	internal TPage? TakeDrawerPageForDetach<TPage>( DockPanelKind kind ) where TPage : class
	{
		ContentControl host = DrawerTarget( kind ).Host;
		TPage? page = host.Content as TPage;
		host.Content = null;
		HideDrawerImmediate( kind );
		return page;
	}

	internal void RefreshDrawer( DockPanelKind kind )
	{
		if( kind == DockPanelKind.Status )
			ApplyStatusDrawerMode();
		else
			ArrangeSearchDrawer();
	}

	internal void ShowOverlay( FrameworkElement element, FrameworkElement anchor, double width, double height )
	{
		if( !ReferenceEquals( _overlayElement, element ) )
		{
			if( _overlayElement is not null )
				_overlayElement.SizeChanged -= OverlayElement_SizeChanged;
			_overlayElement = element;
			element.SizeChanged += OverlayElement_SizeChanged;
		}
		_overlayAnchor = anchor;
		_overlayWidth = width;
		_overlayFallbackHeight = height;

		if( !ShellOverlayCanvas.Children.Contains( element ) )
			ShellOverlayCanvas.Children.Add( element );
		element.Measure( new Size( width, 420 ) );
		RepositionOverlay();
	}

	internal void HideOverlay( FrameworkElement? element )
	{
		if( element is null )
			return;
		if( ReferenceEquals( _overlayElement, element ) )
		{
			element.SizeChanged -= OverlayElement_SizeChanged;
			_overlayElement = null;
			_overlayAnchor = null;
		}
		ShellOverlayCanvas.Children.Remove( element );
	}

	private (ContentControl Host, Border Drawer, bool Minimal) DrawerTarget( DockPanelKind kind )
		=> kind == DockPanelKind.Status
			? ( DockedStatusHost, DockedStatusDrawer, _configStore.GlobalData.WorkspaceLayout.StatusMinimalMode )
			: ( DockedSearchHost, DockedSearchDrawer, _configStore.GlobalData.WorkspaceLayout.SearchMinimalMode );

	private void BuildNavRail()
	{
		foreach( NavPageContribution s in _coordinator.Pages )
		{
			if( !s.PinToBottom )
				AddRail( s.RailAutomationName, s.Glyph, s.Label, s.PageId.Value, s.Tooltip, CreateTint( s.Colors ), () => { if( !_isUiLocked ) Select( s.PageId ); }, false );
		}
		_searchRailItem = AddRail(
			"SearchRailItem", "\uE721", "Search", null, "Toggle Search Vault Panel (Ctrl+F)", null,
			() => { if( !_isUiLocked ) _panels.Toggle( DockPanelKind.Search ); }, false );
		_statusRailItem = AddRail(
			"StatusRailItem", "\uE9D9", "Status", null, "Toggle Status Log Panel (Alt+S)", null,
			() => _panels.Toggle( DockPanelKind.Status ), false );
		foreach( NavPageContribution bottom in _coordinator.Pages )
		{
			if( bottom.PinToBottom )
				AddRail( bottom.RailAutomationName, bottom.Glyph, bottom.Label, bottom.PageId.Value, bottom.Tooltip, CreateTint( bottom.Colors ), () => { if( !_isUiLocked ) Select( bottom.PageId ); }, true );
		}
		ApplyNavIconTints();

		NavRailItem AddRail(
			string name, string glyph, string label, string? tag, string tip, NavIconTint? tint, Action click, bool isBottom )
		{
			NavRailItem item = new() { Name = name, Glyph = glyph, Label = label, Tag = tag };
			ToolTipService.SetToolTip( item, tip );
			item.Click += ( _, _ ) => click();
			if( tint is { } iconTint )
				_tintedRailItems.Add( (item, iconTint) );
			if( tag is not null )
				_pageRailItems.Add( item );
			if( isBottom )
				NavRailBottomPanel.Children.Add( item );
			else
				NavRailItemsPanel.Children.Add( item );
			return item;
		}
	}

	private void HomeView_ActualThemeChanged( FrameworkElement sender, object args ) => ApplyNavIconTints();

	private void ApplyNavIconTints()
	{
		bool isDark = KernelThemeBrushes.IsDarkActive( this );
		bool highContrast = _theme?.HighContrastText == true;
		foreach( (NavRailItem item, NavIconTint tint) in _tintedRailItems )
		{
			SolidColorBrush selected = isDark ? tint.DarkSelected : tint.LightSelected;
			item.IconForeground = highContrast ? selected : ( isDark ? tint.DarkUnselected : tint.LightUnselected );
			item.SelectedIconForeground = selected;
		}
		ApplyDrawerTint(
			_searchRailItem,
			SearchDrawerIcon,
			isDark,
			highContrast,
			normalKey: "HackStatusRoTextBrush",
			highContrastKey: "HackStatusRoTextHighContrastBrush",
			fallbackKey: "PrimaryBrush" );
		ApplyDrawerTint(
			_statusRailItem,
			StatusDrawerIcon,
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

		if( railItem is not null )
		{
			railItem.IconForeground = unselected;
			railItem.SelectedIconForeground = selected ?? unselected;
		}
		if( selected is not null )
			drawerIcon.Foreground = selected;
	}

	private void SetDrawerRailSelected( DockPanelKind kind, bool selected )
	{
		if( ( kind == DockPanelKind.Status ? _statusRailItem : _searchRailItem ) is { } item )
			item.IsSelected = selected;
	}

	private void BuildDrawerActionBars()
	{
		Style? style = Application.Current.Resources.TryGetValue( "PaneIconButtonStyle", out object? s )
			? s as Style
			: null;

		AddBar( SearchHeaderActions, MiniSearchHostActions,
			"Switch to minimal search bar", () => _panels.SetMinimalMode( DockPanelKind.Search, true ),
			"Detach Search into separate window", () => _panels.Detach( DockPanelKind.Search ),
			"Close Search", () => _panels.Close( DockPanelKind.Search ),
			( "\uE8AB", "Move Search Left or Right", SwapSearchSide ) );
		AddBar( StatusHeaderActions, MiniStatusHostActions,
			"Switch to minimal status category bar", () => _panels.SetMinimalMode( DockPanelKind.Status, true ),
			"Detach Status Log into separate window", () => _panels.Detach( DockPanelKind.Status ),
			"Hide Status Log", CloseStatusDrawer );

		void AddBar(
			StackPanel full, StackPanel mini, string minTip, Action onMin,
			string detachTip, Action onDetach, string closeLabel, Action onClose,
			(string Glyph, string Tip, Action Click)? extra = null )
		{
			AddBtn( full, "\uE73F", 13, minTip, onMin );
			if( extra is var (g, tip, click) )
				AddBtn( full, g, 13, tip, click );
			AddBtn( full, "\uE8A7", 13, detachTip, onDetach );
			AddBtn( full, "\uE711", 14, $"{closeLabel} panel", onClose );
			AddBtn( mini, "\uE8A7", 13, detachTip, onDetach );
			AddBtn( mini, "\uE711", 14, $"{closeLabel} bar", onClose );
		}

		void AddBtn( StackPanel panel, string glyph, double size, string tip, Action click )
		{
			Button btn = new() { Style = style, Content = new FontIcon { FontSize = size, Glyph = glyph } };
			ToolTipService.SetToolTip( btn, tip );
			btn.Click += ( _, _ ) => click();
			panel.Children.Add( btn );
		}
	}

	private void HomeView_Loaded( object sender, RoutedEventArgs e )
	{
		_uiLockGate.Attach();
		ApplyUiLockState();
		if( _initialNavScheduled || NavFrame.Content is not null )
			return;
		_initialNavScheduled = true;
		if( DispatcherQueue is { } dq )
		{
			dq.TryEnqueue( Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
			{
				if( IsLoaded && NavFrame.Content is null )
					Select( NavPageId.ProfileManager );
			} );
		}
		else
		{
			Select( NavPageId.ProfileManager );
		}
	}

	private void HomeView_Unloaded( object sender, RoutedEventArgs e )
	{
		_uiLockGate.Detach();
		if( _theme is not null )
			_theme.ThemeChanged -= ApplyNavIconTints;
		ActualThemeChanged -= HomeView_ActualThemeChanged;
		_layoutCaptureRegistration.Dispose();
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
	}

	private void ApplyUiLockState()
	{
		bool locked = _operationLock.IsLocked;
		string? activeOp = _operationLock.ActiveOperation;
		bool newlyLocked = locked && !_isUiLocked;
		_isUiLocked = locked;

		MainUiLockHost.IsEnabled = !locked;
		MainUiLockHost.IsHitTestVisible = !locked;
		MainUiLockOverlay.Visibility = locked.ToVisibility();
		ToolTipService.SetToolTip( MainUiLockOverlay, locked ? UiLockRules.FormatLockTooltip( activeOp ) : null );

		UpdateRailBackButtonEnabled();
		RailBackButton.IsHitTestVisible = !locked;

		bool nonStatusRailEnabled = UiLockRules.IsNavRailItemEnabled( locked, isStatusItem: false );
		foreach( NavRailItem item in _pageRailItems )
		{
			item.IsEnabled = nonStatusRailEnabled;
			item.IsHitTestVisible = nonStatusRailEnabled;
		}
		if( _searchRailItem is not null )
		{
			_searchRailItem.IsEnabled = nonStatusRailEnabled;
			_searchRailItem.IsHitTestVisible = nonStatusRailEnabled;
		}
		if( _statusRailItem is not null )
		{
			bool statusRailEnabled = UiLockRules.IsNavRailItemEnabled( locked, isStatusItem: true );
			_statusRailItem.IsEnabled = statusRailEnabled;
			_statusRailItem.IsHitTestVisible = statusRailEnabled;
		}

		if( newlyLocked )
		{
			UiLockCoordinator.CloseOpenPopups( XamlRoot );
			EvictFocusFromLockedUi();
		}
	}

	private void UpdateRailBackButtonEnabled()
		=> RailBackButton.IsEnabled = UiLockRules.IsNavRailItemEnabled(
			_isUiLocked, isStatusItem: false, baseEnabled: NavFrame.CanGoBack );

	private void EvictFocusFromLockedUi()
	{
		if( XamlRoot is not { } root )
			return;
		try
		{
			if( FocusManager.GetFocusedElement( root ) is DependencyObject focused
				&& !ReferenceEquals( focused, _statusRailItem )
				&& !UiLockCoordinator.IsDescendantOf( focused, DockedStatusDrawer )
				&& !UiLockCoordinator.IsDescendantOf( focused, ShellOverlayCanvas ) )
			{
				_statusRailItem?.Focus( FocusState.Programmatic );
			}
		}
		catch { }
	}

	private void MainUiLockHost_PreviewKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( _isUiLocked )
			e.Handled = true;
	}

	private void MainUiLockOverlay_SwallowPointer( object sender, PointerRoutedEventArgs e ) => e.Handled = true;
	private void MainUiLockOverlay_SwallowRightTapped( object sender, RightTappedRoutedEventArgs e ) => e.Handled = true;

	private void SetRailSelection( NavPageId? page )
	{
		string? targetTag = page?.Value;
		foreach( NavRailItem item in _pageRailItems )
		{
			item.IsSelected = targetTag is not null
				&& string.Equals( item.Tag as string, targetTag, StringComparison.Ordinal );
		}
	}

	private string? SyncSelectionForPage( Type? pageType )
	{
		if( pageType == typeof( NotLoggedInView ) )
		{
			( NavFrame.Content as NotLoggedInView )?.RefreshMessage();
			SetRailSelection( null );
			return WindowPresetKeys.NotLoggedIn;
		}
		if( _coordinator.FindByPageType( pageType ) is not { } spec )
			return null;
		_currentMenu = spec.PageId;
		SetRailSelection( spec.PageId );
		return spec.WindowPresetKey;
	}

	private void RailBack_Click( object sender, RoutedEventArgs e )
	{
		if( !_isUiLocked )
			_ = GoBackAsync();
	}

	private void Show( NavPageId page )
	{
		if( _session.Current.VersionMismatchMessage is not null )
			_panels.Close( DockPanelKind.Search );

		if( _coordinator.FindById( page ) is not { } spec )
			return;

		if( _coordinator.IsBlocked( spec, _session ) )
		{
			Navigate( typeof( NotLoggedInView ), WindowPresetKeys.NotLoggedIn, page, NavigationSlideAxis.Up );
			return;
		}
		Navigate( spec.PageType, spec.WindowPresetKey, page, _coordinator.ChooseSlideDirection( _currentMenu, page ) );
	}

	private async void Navigate( Type page, string config, NavPageId menu, NavigationSlideAxis slide )
	{
		try
		{
			int request = ++_navigationRequest;
			if( NavFrame.CurrentSourcePageType == page )
			{
				if( WindowHelper.MainWindow is { } win )
					ApplyWindowPreset( win, config );
				ApplySamePageNavigation( page );
				return;
			}
			if( !await ApplyPresetAndWaitResizeAsync( config, request ) || NavFrame.CurrentSourcePageType == page )
			{
				if( request == _navigationRequest && NavFrame.CurrentSourcePageType == page )
					ApplySamePageNavigation( page );
				return;
			}

			bool firstPage = NavFrame.Content is null;
			if( !firstPage )
			{
				await UiDispatcher.YieldSliceAsync();
				if( request != _navigationRequest || NavFrame.CurrentSourcePageType == page )
				{
					if( request == _navigationRequest && NavFrame.CurrentSourcePageType == page )
						ApplySamePageNavigation( page );
					return;
				}
			}
			_currentMenu = menu;
			NavFrame.Navigate( page, null, new SuppressNavigationTransitionInfo() );
			if( !firstPage )
				NavigationTransitions.Play( NavFrame.Content, slide );
			_coordinator.PruneStaleBackStack( NavFrame, IsSessionActive );
			UpdateRailBackButtonEnabled();
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Shell", $"Navigation to '{page.Name}' failed: {ex.Message}", ex );
		}
	}

	private void ApplySamePageNavigation( Type page )
	{
		bool isNotLoggedIn = page == typeof( NotLoggedInView );
		ApplicationSettingsView? settingsView = NavFrame.Content as ApplicationSettingsView;
		bool isSettings = page == typeof( ApplicationSettingsView ) && settingsView is not null;
		SamePageNavigationAction action = ShellNavigationRules.ResolveSamePageAction(
			isNotLoggedInPage: isNotLoggedIn,
			isSettingsPage: isSettings,
			hasPendingSettingsSection: settingsView?.HasPendingSection == true );
		switch( action )
		{
			case SamePageNavigationAction.RefreshNotLoggedIn:
				( NavFrame.Content as NotLoggedInView )?.RefreshMessage();
				break;
			case SamePageNavigationAction.ApplyPendingSettingsSection:
				settingsView?.ApplyPendingSectionIfAny();
				break;
		}
	}

	private async Task<bool> ApplyPresetAndWaitResizeAsync( string config, int request )
	{
		if( WindowHelper.MainWindow is not { } window || !ApplyWindowPreset( window, config ) )
			return true;
		TaskCompletionSource changed = new( TaskCreationOptions.RunContinuationsAsynchronously );
		void OnSizeChanged( object s, WindowSizeChangedEventArgs e ) => changed.TrySetResult();
		window.SizeChanged += OnSizeChanged;
		try
		{
			await Task.WhenAny( changed.Task, Task.Delay( ResizeWaitTimeout ) );
		}
		finally
		{
			window.SizeChanged -= OnSizeChanged;
		}
		return request == _navigationRequest;
	}

	private bool ApplyWindowPreset( Window window, string config )
	{
		WorkspaceLayoutSettings layout = _configStore.GlobalData.WorkspaceLayout;
		int minW = !IsSearchDrawerOpen ? 0
			: layout.SearchMinimalMode ? MinimalSearchMinWidth : FullSearchMinWidth;
		int minH = IsStatusDrawerOpen && !layout.StatusMinimalMode ? FullStatusMinHeight : 0;
		return WindowHelper.SwitchMainWindowPage( window, config, minW, minH );
	}

	private void HomeView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		bool ctrl = KeyboardHelper.IsDown( VirtualKey.Control );
		bool alt = KeyboardHelper.IsDown( VirtualKey.Menu );

		if( alt && e.Key == VirtualKey.S )
		{
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleStatus, _isUiLocked ) )
				_panels.Toggle( DockPanelKind.Status );
			return;
		}
		if( alt && e.Key == VirtualKey.Left )
		{
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.GoBack, _isUiLocked ) )
				_ = GoBackAsync();
			return;
		}
		if( !ctrl )
			return;
		if( e.Key == VirtualKey.F )
		{
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleSearch, _isUiLocked ) )
				_panels.Toggle( DockPanelKind.Search );
			return;
		}

		int oneBasedIndex = e.Key is >= VirtualKey.Number1 and <= VirtualKey.Number9 ? ( e.Key - VirtualKey.Number1 ) + 1
			: e.Key is >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad9 ? ( e.Key - VirtualKey.NumberPad1 ) + 1
			: 0;
		if( oneBasedIndex > 0 && _coordinator.ResolveShortcut( oneBasedIndex ) is { } targetPage )
		{
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.NavigatePage, _isUiLocked ) )
				Select( targetPage );
		}
	}

	private void ApplyStatusDrawerMode()
	{
		if( !IsStatusDrawerOpen )
			return;
		WorkspaceLayoutSettings layout = _configStore.GlobalData.WorkspaceLayout;
		bool minimal = layout.StatusMinimalMode;
		StatusPage?.SetMinimalMode( minimal );
		SetDrawerChrome( StatusDrawerHeader, StatusSplitter, MiniStatusHostActions, minimal );
		if( minimal )
		{
			StatusDrawerRow.Height = GridLength.Auto;
			return;
		}
		double h = Math.Clamp( layout.StatusDrawerHeight, MinStatusDrawerHeight, MaxStatusDrawerHeight );
		StatusDrawerRow.Height = new GridLength( h );
		if( WindowHelper.MainWindow is { } win )
			WindowHelper.EnsureMinimumSize( win, 0, FullStatusMinHeight );
	}

	private void ArrangeSearchDrawer()
	{
		GridLength star = new( 1, GridUnitType.Star );
		_searchColumn = null;
		if( !IsSearchDrawerOpen )
		{
			MainAndSearchGrid.SetGridTracks( [ star ], [ star ] );
			NavFrame.SetGrid( 0, 0 );
			SearchSplitter.Visibility = Visibility.Collapsed;
			return;
		}

		WorkspaceLayoutSettings layout = _configStore.GlobalData.WorkspaceLayout;
		bool minimal = layout.SearchMinimalMode;
		SearchPage?.SetMinimalMode( minimal );
		SetDrawerChrome( SearchDrawerHeader, SearchSplitter, MiniSearchHostActions, minimal );
		if( minimal )
		{
			DockedSearchDrawer.BorderThickness = new Thickness( 0, 0, 0, 1 );
			MainAndSearchGrid.SetGridTracks( [ GridLength.Auto, star ], [ star ] );
			DockedSearchDrawer.SetGrid( 0, 0 );
			NavFrame.SetGrid( 1, 0 );
			if( WindowHelper.MainWindow is { } minWin )
				WindowHelper.EnsureMinimumSize( minWin, MinimalSearchMinWidth, 0 );
			return;
		}

		bool onLeft = layout.SearchDock == FolderDockSide.Left;
		double w = Math.Clamp( layout.SearchDrawerWidth, MinSearchDrawerWidth, MaxSearchDrawerWidth );
		DockedSearchDrawer.BorderThickness = onLeft ? new Thickness( 0, 0, 1, 0 ) : new Thickness( 1, 0, 0, 0 );
		MainAndSearchGrid.SetGridTracks(
			[ star ],
			onLeft ? [ new GridLength( w ), GridLength.Auto, star ] : [ star, GridLength.Auto, new GridLength( w ) ] );
		_searchColumn = MainAndSearchGrid.ColumnDefinitions[ onLeft ? 0 : 2 ];
		DockedSearchDrawer.SetGrid( 0, onLeft ? 0 : 2 );
		SearchSplitter.SetGrid( 0, 1 );
		NavFrame.SetGrid( 0, onLeft ? 2 : 0 );
		if( WindowHelper.MainWindow is { } fullWin )
			WindowHelper.EnsureMinimumSize( fullWin, FullSearchMinWidth, 0 );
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
		if( _searchColumn is null )
			return;
		WorkspaceLayoutSettings layout = _configStore.GlobalData.WorkspaceLayout;
		double sign = layout.SearchDock == FolderDockSide.Left ? 1 : -1;
		double next = Math.Clamp( _searchColumn.Width.Value + delta * sign, MinSearchDrawerWidth, MaxSearchDrawerWidth );
		_searchColumn.Width = new GridLength( next );
		layout.SearchDrawerWidth = next;
	}

	private void StatusSplitter_DragDelta( double delta )
	{
		double next = Math.Clamp(
			StatusDrawerRow.Height.Value - delta, MinStatusDrawerHeight, MaxStatusDrawerHeight );
		StatusDrawerRow.Height = new GridLength( next );
		_configStore.GlobalData.WorkspaceLayout.StatusDrawerHeight = next;
	}

	private void ShellSplitter_DragCompleted() => _configStore.SaveSafe();

	private void SwapSearchSide()
	{
		WorkspaceLayoutSettings layout = _configStore.GlobalData.WorkspaceLayout;
		layout.SearchDock = layout.SearchDock == FolderDockSide.Right
			? FolderDockSide.Left
			: FolderDockSide.Right;
		ArrangeSearchDrawer();
		_configStore.SaveSafe();
	}

	private async void CloseStatusDrawer()
	{
		try
		{
			if( StatusPage is { } page )
				await page.RequestCloseAsync();
			else
				_panels.Close( DockPanelKind.Status );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Shell", $"Closing status drawer failed: {ex.Message}", ex );
		}
	}

	private void OverlayElement_SizeChanged( object sender, SizeChangedEventArgs e ) => RepositionOverlay();

	private void RepositionOverlay()
	{
		if( _overlayElement is not { } element
			|| _overlayAnchor is not { } anchor
			|| !ShellOverlayCanvas.Children.Contains( element ) )
			return;
		double actualH = Math.Max( element.ActualHeight, element.DesiredSize.Height );
		if( actualH <= 0 )
			actualH = Math.Clamp( _overlayFallbackHeight, 110, 380 );

		Point anchorPos;
		try
		{
			anchorPos = anchor.TransformToVisual( ShellOverlayCanvas ).TransformPoint( default );
		}
		catch
		{
			return;
		}

		double maxW = ShellOverlayCanvas.ActualWidth > 0 ? ShellOverlayCanvas.ActualWidth : ActualWidth;
		var (left, top) = PopupPositioner.ComputeAnchoredOffset(
			anchorPos, anchorPos.Y, anchor.ActualHeight, _overlayWidth, actualH, maxW, rightMargin: 16, gapY: 8 );
		Canvas.SetLeft( element, left );
		Canvas.SetTop( element, top );
	}
}
