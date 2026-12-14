using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Status;
using HackPDM.Settings;
using HackPDM.Shell;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

using WinUI.TableView;

namespace HackPDM.Status;

/// <summary>Status window: full 3-pane log or compact category bar with hover error/warning popups and reactive slot hosts.</summary>
public sealed partial class StatusDialogView : Page, IDockablePanel
{
	internal const string HoverOverlayKey = "kernel.status.hoverCard";

	private readonly record struct CategoryMeta(
		string Glyph,
		string Title,
		string EmptyMessage,
		string AccentRole,
		string ContainerRole,
		string OnContainerRole,
		string CountProperty );

	private const int HoverMaxMessages = 8;
	private const double HoverWidth = 440;
	private const double HoverMinHeight = 110;
	private const double HoverMaxHeight = 340;
	private const int HoverCloseDelayMs = 240;

	public static readonly DependencyProperty IsFullModeProperty =
		PageHelpers.RegisterBoolDp<StatusDialogView>( nameof( IsFullMode ), true );

	private static readonly SolidColorBrush s_noBrush = new();

	private static readonly TableColumnSpec[] s_logTableCols =
	[
		new( "Time", "StatusTimestampCellTemplate", 86, SortMemberPath: "Timestamp" ),
		new( "Action", "StatusActionCellTemplate", 128, SortMemberPath: "Status" ),
		new( "Description", "StatusMessageCellTemplate", SortMemberPath: "Message" ),
	];

	private readonly IEditionServiceProvider _services;
	private readonly IUiConfigStore _configStore;
	private readonly IDockablePanelService _panels;
	private readonly IClipboardService _clipboard;
	private readonly IPageActivator _pageActivator;
	private readonly IWindowFactory? _windowFactory;
	private readonly IOverlayService? _overlays;
	private readonly IThemeController? _theme;
	private readonly ThemeBrushCache? _brushCache;
	private readonly IUiSlotReader _slots;
	private readonly IUiComponentRegistry? _components;

	private readonly UiSubscriptionScope _lifecycleScope = new();
	private readonly UiSubscriptionScope _pillsScope = new();
	private readonly LazySlotConnector _lazySlots;
	private readonly RangeObservableCollection<BasicStatusMessage> _hoverMessages = [];
	private readonly List<BasicStatusMessage> _hoverScratch = new( HoverMaxMessages );

	private ShellBannerHost? _statusBannerHost;
	private SlotToolbarHost<StatusDialogView>? _footerToolbarHost;
	private ProgressRing? _processingPillRing;
	private TextBlock? _processingPillSummary;
	private TextBlock? _processingPillLatest;
	private Border? _processingPillBorder;
	private Border? _infoPill;
	private TextBlock? _infoPillText;
	private Border? _warningsPill;
	private FontIcon? _warningsPillIcon;
	private TextBlock? _warningsPillText;
	private Border? _errorsPill;
	private FontIcon? _errorsPillIcon;
	private TextBlock? _errorsPillText;

	private DispatcherQueueTimer? _hoverCloseTimer;
	private StatusMessage? _activeHoverKind;
	private Border? _hoverCard;
	private bool _allowClose;
	private bool _isClosing;
	private bool _isDocked;
	private bool _isMinimal;
	private bool? _lastCompactDensity;
	private bool? _lastNarrowFooter;
	private bool? _lastWarningsActive;
	private bool? _lastErrorsActive;
	private Window? _settingsWindow;

	public StatusDialogViewModel ViewModel { get; }

	public StatusDialogView( StatusDialogViewModel viewModel, IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		ArgumentNullException.ThrowIfNull( services );

		this.ViewModel = viewModel;
		this._services = services;
		this._configStore = services.GetRequired<IUiConfigStore>();
		this._panels = services.GetRequired<IDockablePanelService>();
		this._clipboard = services.GetRequired<IClipboardService>();
		this._pageActivator = services.GetRequired<IPageActivator>();
		this._windowFactory = services.GetOptional<IWindowFactory>();
		this._overlays = services.GetOptional<IOverlayService>();
		this._theme = services.GetOptional<IThemeController>();
		this._brushCache = services.GetOptional<ThemeBrushCache>();
		this._slots = services.Slots;
		this._components = services.GetOptional<IUiComponentRegistry>();

		this._isMinimal = this._configStore.GlobalData.WorkspaceLayout.StatusMinimalMode;
		this.IsFullMode = !this._isMinimal;
		this.InitializeComponent();
		this._hoverCard = this.HoverCard;
		this.HoverItems.ItemsSource = this._hoverMessages;
		this.MinimalStatusRoot.Visibility = this._isMinimal.ToVisibility();

		this._lazySlots = new LazySlotConnector( this );
		this.RegisterLazySlotBindings();

		this.RebuildCategoryPills();
		this.WireFullStatusIfLoaded();
		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
		this.SizeChanged += this.OnSizeChanged;
	}

	public bool IsFullMode {
		get => ( bool )this.GetValue( IsFullModeProperty );
		private set => this.SetValue( IsFullModeProperty, value );
	}

	public bool CanDock => !this._isDocked && HomeView.Current is not null;

	public Window? HostWindow {
		get => this.ParentWindow;
		set => this.ParentWindow = value;
	}

	private bool IsHoverOpen => this._isDocked
		? this._overlays?.IsOverlayVisible( HoverOverlayKey ) == true
			|| ( this._hoverCard is { } hoverCard && hoverCard.Parent is not null )
		: this.StatusHoverPopup?.IsOpen == true;

	public Window? ParentWindow {
		get;
		set {
			if( ReferenceEquals( field, value ) ) {
				return;
			}
			if( field is not null ) {
				try {
					field.AppWindow.Closing -= this.AppWindow_Closing;
				} catch {
				}
				field.Closed -= this.OnParentWindowClosed;
			}
			field = value;
			if( field is not null ) {
				this._allowClose = false;
				field.AppWindow.Closing += this.AppWindow_Closing;
				field.Closed += this.OnParentWindowClosed;
			}
		}
	}

#if SMOKE_TESTS
	internal bool IsMinimalMode => this._isMinimal;

	internal void OpenHoverPopupForTest( StatusMessage kind )
	{
		if( this.PillFor( kind ) is { } pill ) {
			this.ShowHoverPopup( kind, pill );
		}
	}

	internal void ClickHoverPopupForTest()
	{
		this.HideHoverPopup();
		this._panels.ShowFull( DockPanelId.Status );
	}
#endif

	public void SetHostMode( bool isDocked )
	{
		this._isDocked = isDocked;
		this.HideHoverPopup();
		if( isDocked ) {
			this.ParentWindow = null;
		}
		this.UpdateHostButtons();
		this.UpdateDensity();
	}

	public void SetMinimalMode( bool minimal )
	{
		this._isMinimal = minimal;
		this.IsFullMode = !minimal;
		if( !minimal ) {
			this.HideHoverPopup();
		}
		if( this.FullStatusRoot is not null ) {
			this.FullStatusRoot.Visibility = ( !minimal ).ToVisibility();
			if( !minimal ) {
				this.WireFullStatusIfLoaded();
			}
		}
		this.MinimalStatusRoot.Visibility = minimal.ToVisibility();
		this.UpdateHostButtons();
		this.UpdateCategoryPillAccents();
		this.UpdateDensity();
	}

	public Task RequestCloseAsync()
	{
		return this.CloseWindowAsync();
	}

	public void CopyDiagnostics()
	{
		string summary = this.ViewModel.BuildDiagnosticSummary();
		if( this._clipboard.TrySetText( summary, "StatusDialog" ) ) {
			this.ViewModel.AddLog( new BasicStatusMessage {
				Status = StatusMessage.INFO,
				Message = "Copied diagnostic summary to clipboard.",
			} );
		}
	}

	public void OpenStatusSettingsWindow()
	{
		if( this.ViewModel.IsOperationLocked ) {
			return;
		}
		if( this._settingsWindow is { } open ) {
			open.Activate();
			return;
		}

		ApplicationSettingsView page = (ApplicationSettingsView)this._pageActivator.Activate(
			typeof( ApplicationSettingsView ),
			new PageActivationContext( null, typeof( ApplicationSettingsView ), null, this._services ) );
		page.SelectSection( ApplicationSettingsView.StatusSectionKey );

		WindowCreationOptions options = new(
			PresetKey: WindowPresetKeys.ApplicationSettingsView,
			Activate: true,
			WithFrame: true,
			PersistBounds: true,
			TitleOverride: "Status Settings" );
		Window window = this._windowFactory is not null
			? this._windowFactory.CreateWindowForPage( page, options )
			: WindowHelper.CreateWindowForExistingPage( page, activated: true, presetName: WindowPresetKeys.ApplicationSettingsView );
		window.Title = "Status Settings";
		this._settingsWindow = window;
		window.Closed += this.OnSettingsWindowClosed;
	}

	// ------------------------------------------------------------------ lazy slot bindings & lifecycle

	private void RegisterLazySlotBindings()
	{
		this._lazySlots.Register<Grid>( "FullStatusRoot", ( _, scope ) => {
			if( this.StatusBannersPanel is not null ) {
				this._statusBannerHost = ShellBannerHost.Attach( this.StatusBannersPanel, UiSlotKeys.StatusBanners, this._services );
				scope.Add( this._statusBannerHost );
				scope.Add( () => this._statusBannerHost = null );
			}
			if( this.StatusActionsPanel is not null ) {
				Style? textStyle = TryResolveStyle( "TextButtonStyle" );
				this._footerToolbarHost = SlotToolbarHost.Attach(
					this.StatusActionsPanel,
					UiSlotKeys.StatusFooterActions,
					() => this,
					this._services,
					new SlotToolbarOptions( ButtonStyle: textStyle ) );
				scope.Add( this._footerToolbarHost );
				scope.Add( () => this._footerToolbarHost = null );
				this.SyncFooterDynamicControls();
			}
		} );
	}

	private void FullStatusRoot_Loaded( object sender, RoutedEventArgs e )
	{
		this.WireFullStatusIfLoaded();
		this._lastCompactDensity = null;
		this._lastNarrowFooter = null;
		this.UpdateHostButtons();
		this.UpdateDensity();
	}

	private void WireFullStatusIfLoaded()
	{
		if( this.FullStatusRoot is null || this.OperationsTable is null || this.InfoTable is null || this.ErrorTable is null ) {
			return;
		}
		this._lazySlots.AttachElement( "FullStatusRoot", this.FullStatusRoot );
		if( this.OperationsTable.Columns.Count == 0 ) {
			ConfigureLogTables( this.OperationsTable, this.InfoTable, this.ErrorTable );
		}
		this.ApplySplitRatios();
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this.ParentWindow = this._isDocked ? null : this.ParentWindow ?? WindowHelper.WindowOf( this );
		this._lifecycleScope.Clear();

		this.ViewModel.OperationCompleted += this.OnOperationCompleted;
		this._lifecycleScope.Add( () => this.ViewModel.OperationCompleted -= this.OnOperationCompleted );

		this.ViewModel.PropertyChanged += this.ViewModel_PropertyChanged;
		this._lifecycleScope.Add( () => this.ViewModel.PropertyChanged -= this.ViewModel_PropertyChanged );

		this._slots.SlotChanged += this.OnSlotChanged;
		this._lifecycleScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._brushCache is not null ) {
			this._lifecycleScope.Add( this._brushCache.Subscribe( this.OnThemeChanged ) );
		} else if( this._theme is not null ) {
			this._theme.ThemeChanged += this.OnThemeChanged;
			this._lifecycleScope.Add( () => this._theme.ThemeChanged -= this.OnThemeChanged );
		}

		this.WireFullStatusIfLoaded();
		this.RebuildCategoryPills();
		this.SyncCategoryPillContent();
		this.UpdateCategoryPillAccents();
		this.SyncFooterDynamicControls();
		this.UpdateDensity();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleScope.Clear();
		this._pillsScope.Clear();
		this._lazySlots.DetachAll();
		this.HideHoverPopup();
	}

	private void OnSizeChanged( object sender, SizeChangedEventArgs e )
	{
		this.UpdateDensity();
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( string.Equals( change.SlotKey, UiSlotKeys.StatusCategoryPills, StringComparison.Ordinal ) ) {
			UiDispatcher.RunOrPost( this.RebuildCategoryPills );
		} else if( string.Equals( change.SlotKey, UiSlotKeys.StatusFooterActions, StringComparison.Ordinal ) ) {
			UiDispatcher.RunOrPost( this.SyncFooterDynamicControls );
		}
	}

	// ------------------------------------------------------------------ reactive category pills (status.categoryPills)

	private void RebuildCategoryPills()
	{
		this._pillsScope.Clear();
		this.StatusCategoryPillsPanel.Children.Clear();
		this._processingPillRing = null;
		this._processingPillSummary = null;
		this._processingPillLatest = null;
		this._processingPillBorder = null;
		this._infoPill = null;
		this._infoPillText = null;
		this._warningsPill = null;
		this._warningsPillIcon = null;
		this._warningsPillText = null;
		this._errorsPill = null;
		this._errorsPillIcon = null;
		this._errorsPillText = null;
		this._lastWarningsActive = null;
		this._lastErrorsActive = null;

		IReadOnlyList<ToolbarItemContribution<StatusDialogView>> pills =
			this._slots.Get<ToolbarItemContribution<StatusDialogView>>( UiSlotKeys.StatusCategoryPills );

		Style? pillStyle = this.Resources.TryGetValue( "StatusCategoryPillStyle", out object? ps ) ? ps as Style : null;

		for( int i = 0; i < pills.Count; i++ ) {
			ToolbarItemContribution<StatusDialogView> spec = pills[ i ];
			UIElement? element = this.BuildCategoryPillElement( spec, pillStyle );
			if( element is null ) {
				continue;
			}
			if( this._components is not null ) {
				element = this._components.ApplyDecorators( spec.ContributionId, element, this );
			}
			this.StatusCategoryPillsPanel.Children.Add( element );
		}

		this.SyncCategoryPillContent();
		this.UpdateCategoryPillAccents();
	}

	private UIElement? BuildCategoryPillElement( ToolbarItemContribution<StatusDialogView> spec, Style? pillStyle )
	{
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.StatusPillProcessingId, StringComparison.Ordinal ) ) {
			ProgressRing ring = new() { Width = 13, Height = 13 };
			FontIcon icon = new() { Glyph = "\uE9D9" };
			TextBlock summary = new() { Style = TryResolveStyle( "LabelLarge" ) };
			TextBlock latest = new()
			{
				MaxWidth = 200,
				Style = TryResolveStyle( "HackCaptionCenteredStyle" ),
				TextTrimming = TextTrimming.CharacterEllipsis,
			};
			StackPanel row = new() { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal, Spacing = 6 };
			row.Children.Add( ring );
			row.Children.Add( icon );
			row.Children.Add( summary );
			row.Children.Add( latest );
			Border border = new() { Style = pillStyle, Child = row };
			PointerEventHandler pressed = this.CategoryPill_PointerPressed;
			border.PointerPressed += pressed;
			this._pillsScope.Add( () => border.PointerPressed -= pressed );
			this._processingPillRing = ring;
			this._processingPillSummary = summary;
			this._processingPillLatest = latest;
			this._processingPillBorder = border;
			return border;
		}

		if( string.Equals( spec.ContributionId, ShellKernelDefaults.StatusPillInfoId, StringComparison.Ordinal ) ) {
			return this.CreateHoverCategoryPill( StatusMessage.INFO, "\uE946", pillStyle, out this._infoPill, out _, out this._infoPillText );
		}
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.StatusPillWarningsId, StringComparison.Ordinal ) ) {
			return this.CreateHoverCategoryPill( StatusMessage.WARNING, "\uE7BA", pillStyle, out this._warningsPill, out this._warningsPillIcon, out this._warningsPillText );
		}
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.StatusPillErrorsId, StringComparison.Ordinal ) ) {
			return this.CreateHoverCategoryPill( StatusMessage.ERROR, "\uEA39", pillStyle, out this._errorsPill, out this._errorsPillIcon, out this._errorsPillText );
		}

		if( spec.Kind == ToolbarItemKind.CustomElement
			&& !string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.CustomComponentFactoryKey, this, out UIElement? custom )
			&& custom is not null ) {
			return custom;
		}

		// Generic plugin pill contribution
		StackPanel content = new() { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal, Spacing = 5 };
		if( SlotIconFactory.CreateInlineElement( spec.IconKey, size: 14 ) is { } inlineIcon ) {
			content.Children.Add( inlineIcon );
		}
		content.Children.Add( new TextBlock { Text = spec.Label, Style = TryResolveStyle( "LabelLarge" ) } );
		Border genericPill = new() { Style = pillStyle, Child = content };
		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( genericPill, spec.Tooltip );
		}
		if( spec.ExecuteAsync is not null || !string.IsNullOrWhiteSpace( spec.CommandId ) ) {
			PointerEventHandler handler = ( _, e ) => {
				e.Handled = true;
				_ = this.ExecutePillActionAsync( spec );
			};
			genericPill.PointerPressed += handler;
			this._pillsScope.Add( () => genericPill.PointerPressed -= handler );
		}
		return genericPill;
	}

	private Border CreateHoverCategoryPill(
		StatusMessage kind,
		string glyph,
		Style? pillStyle,
		out Border pill,
		out FontIcon icon,
		out TextBlock label )
	{
		icon = new FontIcon { Glyph = glyph };
		label = new TextBlock { Style = TryResolveStyle( "LabelLarge" ) };
		StackPanel stack = new() { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal, Spacing = 5 };
		stack.Children.Add( icon );
		stack.Children.Add( label );
		pill = new Border { Style = pillStyle, Tag = kind.ToString(), Child = stack };

		PointerEventHandler entered = this.CategoryPill_PointerEntered;
		PointerEventHandler exited = this.CategoryPill_PointerExited;
		PointerEventHandler pressed = this.CategoryPill_PointerPressed;
		pill.PointerEntered += entered;
		pill.PointerExited += exited;
		pill.PointerPressed += pressed;

		Border capturedPill = pill;
		this._pillsScope.Add( () => {
			capturedPill.PointerEntered -= entered;
			capturedPill.PointerExited -= exited;
			capturedPill.PointerPressed -= pressed;
		} );
		return pill;
	}

	private async Task ExecutePillActionAsync( ToolbarItemContribution<StatusDialogView> spec )
	{
		try {
			if( spec.ExecuteAsync is not null ) {
				await spec.ExecuteAsync( this, default );
			} else if( !string.IsNullOrWhiteSpace( spec.CommandId ) && this._services.Commands.CanExecute( spec.CommandId, this ) ) {
				await this._services.Commands.ExecuteAsync( spec.CommandId, this );
			}
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Category pill '{spec.ContributionId}' failed: {ex.Message}", ex );
		}
	}

	private void SyncCategoryPillContent()
	{
		if( this._processingPillRing is not null ) {
			this._processingPillRing.IsActive = this.ViewModel.IsActivelyRunning;
			this._processingPillRing.Visibility = this.ViewModel.IsInProcess.ToVisibility();
		}
		if( this._processingPillSummary is not null ) {
			this._processingPillSummary.Text = this.ViewModel.ProcessingSummaryText;
		}
		if( this._processingPillLatest is not null ) {
			this._processingPillLatest.Text = this.ViewModel.LatestProcessingMessage;
		}
		if( this._processingPillBorder is not null ) {
			ToolTipService.SetToolTip( this._processingPillBorder, this.ViewModel.LatestProcessingMessage );
		}
		if( this._infoPillText is not null ) {
			this._infoPillText.Text = this.ViewModel.InfoSummaryText;
		}
		if( this._warningsPillText is not null ) {
			this._warningsPillText.Text = this.ViewModel.WarningSummaryText;
		}
		if( this._errorsPillText is not null ) {
			this._errorsPillText.Text = this.ViewModel.ErrorSummaryText;
		}
	}

	private void SyncFooterDynamicControls()
	{
		if( this._footerToolbarHost is null ) {
			return;
		}
		this._footerToolbarHost.RefreshState();
		if( this._footerToolbarHost.FindElement( ShellKernelDefaults.StatusFooterPauseId ) is Button pauseBtn ) {
			pauseBtn.Content = this.ViewModel.PauseButtonText;
			if( TryResolveStyle( "OutlinedButtonStyle" ) is { } outlined ) {
				pauseBtn.Style = outlined;
			}
		}
		if( this._footerToolbarHost.FindElement( ShellKernelDefaults.StatusFooterCancelId ) is Button cancelBtn
			&& TryResolveStyle( "OutlinedButtonStyle" ) is { } cancelStyle ) {
			cancelBtn.Style = cancelStyle;
		}
		if( this._footerToolbarHost.FindElement( ShellKernelDefaults.StatusFooterCloseId ) is Button closeBtn
			&& TryResolveStyle( "FilledTonalButtonStyle" ) is { } closeStyle ) {
			closeBtn.Style = closeStyle;
		}
	}

	// ------------------------------------------------------------------ theme & density

	private static CategoryMeta MetaFor( StatusMessage kind )
	{
		return kind switch {
			StatusMessage.ERROR => new(
				"\uEA39", "Errors", "No errors recorded.",
				"ErrorBrush", "ErrorContainerBrush", "OnErrorContainerBrush",
				nameof( StatusDialogViewModel.ErrorCount ) ),
			StatusMessage.INFO => new(
				"\uE946", "Info", "No info messages recorded.",
				"PrimaryBrush", "SecondaryContainerBrush", "OnSecondaryContainerBrush",
				nameof( StatusDialogViewModel.InfoCount ) ),
			_ => new(
				"\uE7BA", "Warnings", "No warnings recorded.",
				"TertiaryBrush", "TertiaryContainerBrush", "OnTertiaryContainerBrush",
				nameof( StatusDialogViewModel.WarningCount ) ),
		};
	}

	private Brush ResolveThemeBrush( string key )
	{
		return this._brushCache?.TryGetSolid( key, fallback: this )
			?? ThemeResources.TryGetBrush<Brush>( key )
			?? s_noBrush;
	}

	private Border? PillFor( StatusMessage kind )
	{
		return kind switch {
			StatusMessage.ERROR => this._errorsPill,
			StatusMessage.INFO => this._infoPill,
			_ => this._warningsPill,
		};
	}

	private static void ConfigureLogTables( params ReadOnlySpan<TableView> tables )
	{
		foreach( TableView table in tables ) {
			TableColumns.Populate( table, null, s_logTableCols );
		}
	}

	private void ApplySplitRatios()
	{
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		double top = Math.Clamp( layout.StatusTopSplitRatio, 0.2, 0.8 );
		this.OperationsRow.Height = new GridLength( top, GridUnitType.Star );
		this.LowerLogsRow.Height = new GridLength( 1.0 - top, GridUnitType.Star );

		double left = Math.Clamp( layout.StatusLeftSplitRatio, 0.2, 0.8 );
		this.InfoLogCol.Width = new GridLength( left, GridUnitType.Star );
		this.ErrorLogCol.Width = new GridLength( 1.0 - left, GridUnitType.Star );
	}

	private void UpdateHostButtons()
	{
		bool canDock = this.CanDock;
		Visibility dockVis = canDock.ToVisibility();
		this.MiniDockStatusBtn.Visibility = dockVis;
		this.MiniCloseStatusBtn.Visibility = ( !this._isDocked ).ToVisibility();
		this.SyncFooterDynamicControls();
	}

	private void UpdateDensity()
	{
		if( this._isMinimal || this.FullStatusRoot is null ) {
			return;
		}
		bool compact = this.ActualHeight > 0 && this.ActualHeight < 340;
		if( this._lastCompactDensity != compact ) {
			this._lastCompactDensity = compact;
			this.FullStatusRoot.Margin = compact ? new Thickness( 10, 6, 10, 8 ) : new Thickness( 12 );
			this.FullStatusRoot.RowSpacing = compact ? 4 : 8;
		}

		bool narrow = this.ActualWidth > 0 && this.ActualWidth < 1250;
		if( this._lastNarrowFooter == narrow ) {
			return;
		}
		this._lastNarrowFooter = narrow;
		this.StatusMetricsPanel.SetGrid( 0, 0, columnspan: narrow ? 2 : 1 );
		this.StatusActionsPanel.SetGrid( narrow ? 1 : 0, narrow ? 0 : 1, columnspan: narrow ? 2 : 1 );
	}

	private void OnThemeChanged()
	{
		this._lastWarningsActive = null;
		this._lastErrorsActive = null;
		this.UpdateCategoryPillAccents();
		if( this._activeHoverKind is { } kind ) {
			Brush accent = this.ResolveThemeBrush( MetaFor( kind ).AccentRole );
			this.HoverIcon.Foreground = accent;
			if( this._hoverCard is { } hoverCard ) {
				hoverCard.BorderBrush = accent;
			}
		}
	}

	private void ViewModel_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		switch( e.PropertyName ) {
			case nameof( StatusDialogViewModel.WarningCount )
				or nameof( StatusDialogViewModel.ErrorCount )
				or nameof( StatusDialogViewModel.InfoCount ):
			this.SyncCategoryPillContent();
			this.UpdateCategoryPillAccents();
			if( this._isMinimal
				&& this.IsHoverOpen
				&& this._activeHoverKind is { } kind
				&& string.Equals( MetaFor( kind ).CountProperty, e.PropertyName, StringComparison.Ordinal )
				&& this.PillFor( kind ) is { } pill ) {
				this.ShowHoverPopup( kind, pill );
			}
			break;

			case nameof( StatusDialogViewModel.ProcessingSummaryText )
				or nameof( StatusDialogViewModel.LatestProcessingMessage )
				or nameof( StatusDialogViewModel.IsActivelyRunning )
				or nameof( StatusDialogViewModel.InfoSummaryText )
				or nameof( StatusDialogViewModel.WarningSummaryText )
				or nameof( StatusDialogViewModel.ErrorSummaryText ):
			this.SyncCategoryPillContent();
			break;

			case nameof( StatusDialogViewModel.IsInProcess )
				or nameof( StatusDialogViewModel.IsOperationLocked )
				or nameof( StatusDialogViewModel.IsNotOperationLocked )
				or nameof( StatusDialogViewModel.ShowPauseButton )
				or nameof( StatusDialogViewModel.CanTogglePause )
				or nameof( StatusDialogViewModel.PauseButtonText ):
			this.SyncCategoryPillContent();
			this.SyncFooterDynamicControls();
			this._statusBannerHost?.RefreshState();
			break;

			case nameof( StatusDialogViewModel.ShowResumableDownloadBanner )
				or nameof( StatusDialogViewModel.ResumableDownloadSummary )
				or nameof( StatusDialogViewModel.HasResumableDownload ):
			this._statusBannerHost?.RefreshState();
			break;
		}
	}

	private void UpdateCategoryPillAccents()
	{
		if( this._warningsPill is not null && this._warningsPillIcon is not null && this._warningsPillText is not null ) {
			this.UpdatePillAccent(
				this._warningsPill, this._warningsPillIcon, this._warningsPillText,
				this.ViewModel.WarningCount > 0, ref this._lastWarningsActive, StatusMessage.WARNING );
		}
		if( this._errorsPill is not null && this._errorsPillIcon is not null && this._errorsPillText is not null ) {
			this.UpdatePillAccent(
				this._errorsPill, this._errorsPillIcon, this._errorsPillText,
				this.ViewModel.ErrorCount > 0, ref this._lastErrorsActive, StatusMessage.ERROR );
		}
	}

	private void UpdatePillAccent(
		Border pill,
		FontIcon icon,
		TextBlock label,
		bool active,
		ref bool? lastActive,
		StatusMessage kind )
	{
		if( lastActive == active ) {
			return;
		}
		lastActive = active;
		CategoryMeta meta = MetaFor( kind );
		pill.BorderBrush = this.ResolveThemeBrush( active ? meta.ContainerRole : "OutlineVariantBrush" );
		pill.Background = active ? this.ResolveThemeBrush( meta.ContainerRole ) : null;
		icon.Foreground = this.ResolveThemeBrush( active ? meta.OnContainerRole : "OnSurfaceVariantBrush" );
		label.Foreground = this.ResolveThemeBrush( active ? meta.OnContainerRole : "OnSurfaceBrush" );
	}

	// ------------------------------------------------------------------ hover popup & overlay

	private void ShowHoverPopup( StatusMessage kind, Border anchorPill )
	{
		if( !this._isMinimal || this.XamlRoot is not { } xamlRoot ) {
			return;
		}
		this._hoverCloseTimer?.Stop();
		bool sameOpen = this._activeHoverKind == kind && this.IsHoverOpen;
		this._activeHoverKind = kind;

		this.ViewModel.FlushPendingLogs();
		CategoryMeta meta = MetaFor( kind );
		ObservableRingBuffer<BasicStatusMessage> source = kind switch
		{
			StatusMessage.ERROR => this.ViewModel.OErrorsOnly,
			StatusMessage.INFO => this.ViewModel.OInfo,
			_ => this.ViewModel.OWarnings,
		};
		int totalCount = this.ViewModel.GetTotalCount( kind );

		int take = Math.Min( source.Count, HoverMaxMessages );
		if( this.HasHoverMessagesChanged( source, take ) ) {
			this._hoverScratch.Clear();
			for( int i = 0; i < take; i++ ) {
				this._hoverScratch.Add( source[ i ] );
			}
			this._hoverMessages.ReplaceAll( this._hoverScratch );
		}

		if( !sameOpen ) {
			this.HoverIcon.Glyph = meta.Glyph;
			Brush accent = this.ResolveThemeBrush( meta.AccentRole );
			this.HoverIcon.Foreground = accent;
			if( this._hoverCard is { } hoverCard ) {
				hoverCard.BorderBrush = accent;
			}
			this.HoverEmptyText.Text = meta.EmptyMessage;
		}
		this.HoverTitle.Text = TransferProgressModel.FormatHoverPopupTitle( meta.Title, source.Count, totalCount );
		string overflowText = TransferProgressModel.FormatHoverOverflowText( take, source.Count, totalCount );
		this.HoverOverflowText.Text = overflowText;
		this.HoverItems.Visibility = ( take > 0 ).ToVisibility();
		this.HoverEmptyText.Visibility = ( take == 0 ).ToVisibility();
		this.HoverOverflowText.Visibility = ( overflowText.Length > 0 ).ToVisibility();

		if( !sameOpen ) {
			this.PresentHoverCard( anchorPill, xamlRoot );
		}
	}

	private void PresentHoverCard( Border anchorPill, XamlRoot xamlRoot )
	{
		if( this.StatusHoverPopup is not { } popup || this._hoverCard is not { } hoverCard ) {
			return;
		}
		popup.IsOpen = false;
		hoverCard.Measure( new Size( HoverWidth, HoverMaxHeight ) );
		double popupH = Math.Clamp( hoverCard.DesiredSize.Height, HoverMinHeight, HoverMaxHeight );

		if( this._isDocked && this._overlays is not null ) {
			popup.Child = null;
			_ = this._overlays.ShowAnchoredOverlay( HoverOverlayKey, hoverCard, anchorPill, HoverWidth, popupH, zIndex: 100 );
			return;
		}

		this._overlays?.HideOverlay( HoverOverlayKey );
		if( !ReferenceEquals( popup.Child, hoverCard ) ) {
			popup.Child = hoverCard;
		}
		this.StatusHoverPopup.XamlRoot = xamlRoot;
#if WINDOWS
		this.StatusHoverPopup.ShouldConstrainToRootBounds = false;
#endif
		Point pillInGrid = anchorPill.TransformToVisual( this.StatusRootGrid ).TransformPoint( default );
		Point pillInWindow = xamlRoot.Content is UIElement rootContent
			? anchorPill.TransformToVisual( rootContent ).TransformPoint( default )
			: pillInGrid;
		double rootW = xamlRoot.Size.Width > 0 ? xamlRoot.Size.Width : this.ActualWidth;
		(double xOffset, double yOffset) = PopupPositioner.ComputeAnchoredOffset(
			pillInGrid, pillInWindow.Y, anchorPill.ActualHeight,
			HoverWidth, popupH, rootW, rightMargin: 24, gapY: 6 );

		popup.HorizontalOffset = xOffset;
		popup.VerticalOffset = yOffset;
		popup.IsOpen = true;
	}

	private void ScheduleHoverClose()
	{
		if( !UiDispatcher.RestartOneShotTimer(
			ref this._hoverCloseTimer, this.DispatcherQueue, HoverCloseDelayMs, this.HideHoverPopup ) ) {
			this.HideHoverPopup();
		}
	}

	private void HideHoverPopup()
	{
		this._hoverCloseTimer?.Stop();
		this._activeHoverKind = null;
		if( this.StatusHoverPopup is { } popup ) {
			popup.IsOpen = false;
			popup.Child = null;
		}
		this._overlays?.HideOverlay( HoverOverlayKey );
	}

	private bool HasHoverMessagesChanged( ObservableRingBuffer<BasicStatusMessage> source, int take )
	{
		if( this._hoverMessages.Count != take ) {
			return true;
		}
		for( int i = 0; i < take; i++ ) {
			if( !ReferenceEquals( this._hoverMessages[ i ], source[ i ] ) ) {
				return true;
			}
		}
		return false;
	}

	// ------------------------------------------------------------------ events & splitters

	private void DockStatusBtn_Click( object sender, RoutedEventArgs e )
	{
		this._panels.Dock( DockPanelId.Status );
	}

	private void OpenFullStatus_Click( object sender, RoutedEventArgs e )
	{
		this.HideHoverPopup();
		this._panels.ShowFull( DockPanelId.Status );
	}

	private void HoverCard_PointerEntered( object sender, PointerRoutedEventArgs e )
	{
		this._hoverCloseTimer?.Stop();
	}

	private void CategoryPill_PointerEntered( object sender, PointerRoutedEventArgs e )
	{
		if( sender is Border { Tag: string tag } pill && Enum.TryParse( tag, out StatusMessage kind ) ) {
			this.ShowHoverPopup( kind, pill );
		}
	}

	private void CategoryPill_PointerExited( object sender, PointerRoutedEventArgs e )
	{
		this.ScheduleHoverClose();
	}

	private void CategoryPill_PointerPressed( object sender, PointerRoutedEventArgs e )
	{
		e.Handled = true;
		this.HideHoverPopup();
		this._panels.ShowFull( DockPanelId.Status );
	}

	private void OnOperationCompleted()
	{
		if( this.ViewModel.CanAutoClose ) {
			this.CloseImmediately();
		}
	}

	internal void CloseOwnedWindows()
	{
		if( this._settingsWindow is { } win ) {
			win.Closed -= this.OnSettingsWindowClosed;
			this._settingsWindow = null;
			try {
				win.Close();
			} catch( Exception ex ) {
				HackLogger.Debug( "StatusDialog", $"Closing status settings window: {ex.Message}", ex );
			}
		}
	}

	private void OnParentWindowClosed( object sender, WindowEventArgs args )
	{
		this.CloseOwnedWindows();
	}

	private void CloseImmediately()
	{
		this._allowClose = true;
		this.HideHoverPopup();
		this.CloseOwnedWindows();
		if( !this._isDocked && ( this.ParentWindow ?? WindowHelper.WindowOf( this ) ) is { } win ) {
			win.Close();
		} else {
			this._panels.Close( DockPanelId.Status );
		}
	}

	private async Task CloseWindowAsync()
	{
		if( this._isClosing ) {
			return;
		}
		this._isClosing = true;
		try {
			if( await this.ViewModel.ConfirmCloseAsync() ) {
				this.CloseImmediately();
			}
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Closing status window failed: {ex.Message}", ex );
		} finally {
			this._isClosing = false;
		}
	}

	private async void CmdCloseClick( object sender, RoutedEventArgs arg )
	{
		await this.CloseWindowAsync();
	}

	private void OnSettingsWindowClosed( object sender, WindowEventArgs args )
	{
		if( sender is Window win ) {
			win.Closed -= this.OnSettingsWindowClosed;
		}
		this._settingsWindow = null;
	}

	private async void AppWindow_Closing( AppWindow sender, AppWindowClosingEventArgs args )
	{
		try {
			if( this._allowClose || this._isDocked || this.ParentWindow is not { } parent || !ReferenceEquals( parent.AppWindow, sender ) ) {
				return;
			}
			object? hosted = ( parent.Content as Frame )?.Content ?? parent.Content;
			if( !ReferenceEquals( hosted, this ) || !this.ViewModel.IsInProcess ) {
				return;
			}
			args.Cancel = true;
			await this.CloseWindowAsync();
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"AppWindow closing handler failed: {ex.Message}", ex );
		}
	}

	private void StatusHorizontalSplitter_DragDelta( double delta )
	{
		ApplySplit( this.OperationsRow.ActualHeight, this.LowerLogsRow.ActualHeight, delta, 180, 100, ( a, b, ratio ) => {
			this.OperationsRow.Height = a;
			this.LowerLogsRow.Height = b;
			this._configStore.GlobalData.WorkspaceLayout.StatusTopSplitRatio = ratio;
		} );
	}

	private void StatusVerticalSplitter_DragDelta( double delta )
	{
		ApplySplit( this.InfoLogCol.ActualWidth, this.ErrorLogCol.ActualWidth, delta, 260, 160, ( a, b, ratio ) => {
			this.InfoLogCol.Width = a;
			this.ErrorLogCol.Width = b;
			this._configStore.GlobalData.WorkspaceLayout.StatusLeftSplitRatio = ratio;
		} );
	}

	private static void ApplySplit(
		double firstActual,
		double secondActual,
		double delta,
		double minTotal,
		double minPane,
		Action<GridLength, GridLength, double> apply )
	{
		double total = firstActual + secondActual;
		if( total <= minTotal ) {
			return;
		}
		double first = Math.Clamp( firstActual + delta, minPane, total - minPane );
		apply(
			new GridLength( first, GridUnitType.Star ),
			new GridLength( Math.Max( minPane, total - first ), GridUnitType.Star ),
			first / total );
	}

	private void StatusSplitter_DragCompleted()
	{
		this._configStore.SaveSafe();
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