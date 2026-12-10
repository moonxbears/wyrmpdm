using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Shell;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Login;

/// <summary>Profile switcher, sign-in manager, and diagnostics view with reactive banner, action, and tools-menu slots.</summary>
public sealed partial class ProfileManagerView : Page
{
	private sealed record BoundProfileAction(
		ToolbarItemContribution<ProfileManagerView> Spec,
		UIElement RootElement,
		Control? InteractiveControl,
		Button? ActionButton );

	public static readonly DependencyProperty IsStatusTableLoadedProperty =
		PageHelpers.RegisterBoolDp<ProfileManagerView>( nameof( IsStatusTableLoaded ) );

	private static readonly SolidColorBrush s_noBrush = new();

	private static readonly TableColumnSpec[] s_statusCols =
	[
		new( "Time", "StatusTimestampCellTemplate", 86, SortMemberPath: "TimestampText" ),
		new( "Level", "StatusActionCellTemplate", 92, SortMemberPath: "Status" ),
		new( "Area", "StatusAreaCellTemplate", 118, SortMemberPath: "Category" ),
		new( "Message", "StatusMessageCellTemplate", SortMemberPath: "Message" ),
	];

	private readonly IEditionServiceProvider _services;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher _commands;
	private readonly IUiComponentRegistry? _components;
	private readonly ThemeBrushCache? _brushes;
	private readonly LazySlotConnector _lazySlots;
	private readonly UiSubscriptionScope _lifecycleScope = new();
	private readonly UiSubscriptionScope _actionsScope = new();
	private readonly List<BoundProfileAction> _actions = [];

	private CancellationTokenSource? _loadCts;
	private ShellBannerHost? _bannerHost;

	public ProfileManagerViewModel ViewModel { get; }

	public bool IsStatusTableLoaded {
		get => ( bool )this.GetValue( IsStatusTableLoadedProperty );
		private set => this.SetValue( IsStatusTableLoadedProperty, value );
	}

	public ProfileManagerView( ProfileManagerViewModel viewModel, IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		ArgumentNullException.ThrowIfNull( services );

		this.ViewModel = viewModel;
		this._services = services;
		this._slots = services.Slots;
		this._commands = services.Commands;
		this._components = services.GetOptional<IUiComponentRegistry>();
		this._brushes = services.GetOptional<ThemeBrushCache>();

		this.InitializeComponent();
		this._lazySlots = new LazySlotConnector( this );
		this._lazySlots.Register<EntryTableView>( "ProfileManStatusList", this.AttachStatusTable );

		OperationLockedViewModelBase.BindLifecycle(
			this,
			this.ViewModel,
			onLoaded: this.OnLoadedCore,
			onUnloaded: this.OnUnloadedCore,
			disposeOnUnload: true );
	}

	private void OnLoadedCore()
	{
		this._lifecycleScope.Clear();

		this.ViewModel.PropertyChanged += this.ViewModel_PropertyChanged;
		this._lifecycleScope.Add( () => this.ViewModel.PropertyChanged -= this.ViewModel_PropertyChanged );

		if( this._brushes is not null ) {
			this._lifecycleScope.Add( this._brushes.Subscribe( () => UiDispatcher.RunOrPost( this.UpdateBannerLook ) ) );
		} else if( this._services.GetOptional<IThemeController>() is { } theme ) {
			theme.ThemeChanged += this.UpdateBannerLook;
			this._lifecycleScope.Add( () => theme.ThemeChanged -= this.UpdateBannerLook );
		}

		this._bannerHost = ShellBannerHost.Attach(
			this.ProfileExtraBannersPanel,
			UiSlotKeys.ProfileManagerBanners,
			this._services );
		this._lifecycleScope.Add( this._bannerHost );

		this._slots.SlotChanged += this.OnSlotChanged;
		this._lifecycleScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._components is not null ) {
			this._components.ComponentChanged += this.OnComponentChanged;
			this._lifecycleScope.Add( () => this._components.ComponentChanged -= this.OnComponentChanged );
		}

		this.RebuildActions();

		_ = PageHelpers.RunPhasedLoadAsync(
			this,
			CtsHelper.Replace( ref this._loadCts ).Token,
			nameof( ProfileManagerView ),
			"Deferred profile manager init",
			async token => {
				this.ViewModel.RefreshConnectionSummary();
				this.UpdateBannerLook();
				this.RefreshActionsState();
				this._bannerHost?.RefreshState();

				if( !await PageHelpers.WaitPhaseAsync( this, 0, token, DispatcherQueuePriority.Normal ) ) {
					return;
				}
				this.IsStatusTableLoaded = true;
				this._lazySlots.EnsureAttached( "ProfileManStatusList" );
			},
			DispatcherQueuePriority.Normal );
	}

	private void OnUnloadedCore()
	{
		CtsHelper.CancelAndDispose( ref this._loadCts );
		this._lazySlots.DetachAll();
		this._actionsScope.Clear();
		this._actions.Clear();
		this.ProfileActionsHost.Children.Clear();
		this.ProfileActionsHost.ColumnDefinitions.Clear();
		this._bannerHost = null;
		this._lifecycleScope.Clear();
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( string.Equals( change.SlotKey, UiSlotKeys.ProfileManagerActions, StringComparison.Ordinal ) ) {
			UiDispatcher.RunOrPost( this.RebuildActions );
		}
	}

	private void OnComponentChanged( string key )
	{
		for( int i = 0; i < this._actions.Count; i++ ) {
			ToolbarItemContribution<ProfileManagerView> spec = this._actions[ i ].Spec;
			if( string.Equals( spec.ContributionId, key, StringComparison.Ordinal )
				|| string.Equals( spec.CustomComponentFactoryKey, key, StringComparison.Ordinal ) ) {
				UiDispatcher.RunOrPost( this.RebuildActions );
				return;
			}
		}
	}

	private void ViewModel_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName == nameof( ProfileManagerViewModel.BannerStatus ) ) {
			this.UpdateBannerLook();
		}

		if( e.PropertyName is nameof( ProfileManagerViewModel.IsIdle )
			or nameof( ProfileManagerViewModel.CanMutateSession )
			or nameof( ProfileManagerViewModel.IsBusy )
			or nameof( ProfileManagerViewModel.IsLoggingIn )
			or nameof( ProfileManagerViewModel.IsTestingConnection )
			or nameof( ProfileManagerViewModel.LoginButtonText )
			or nameof( ProfileManagerViewModel.TestConnectionButtonText ) ) {
			this.RefreshActionsState();
			this._bannerHost?.RefreshState();
		}
	}

	private void UpdateBannerLook()
	{
		(string style, string onContainer, string glyph) = this.ViewModel.BannerStatus switch {
			StatusMessage.ERROR => ("HackBannerErrorStyle", "OnErrorContainerBrush", "\uEA39"),
			StatusMessage.WARNING => ("HackBannerWarningStyle", "OnTertiaryContainerBrush", "\uE7BA"),
			StatusMessage.SUCCESS => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", "\uE73E"),
			_ => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", "\uE946"),
		};

		if( TryResolveStyle( style ) is { } bannerStyle ) {
			this.ResultBanner.Style = bannerStyle;
		}

		Brush foreground = this._brushes?.TryGetSolid( onContainer, fallback: this )
			?? KernelThemeBrushes.TryGetSolid( onContainer, fallback: this )
			?? ThemeResources.TryGetBrush<Brush>( onContainer )
			?? s_noBrush;

		this.BannerIcon.Glyph = glyph;
		this.BannerIcon.Foreground = foreground;
		this.BannerTitleText.Foreground = foreground;
		this.BannerMessageText.Foreground = foreground;
		this.BannerDismissIcon.Foreground = foreground;
	}

	private void DismissBanner_Click( object sender, RoutedEventArgs e )
	{
		this.ViewModel.HasBanner = false;
	}

	private void AttachStatusTable( EntryTableView table, UiSubscriptionScope scope )
	{
		TableColumns.Populate( table, null, s_statusCols );
		SelectionChangedEventHandler onSelection = ( _, _ ) =>
		{
			this.ViewModel.SelectedStatusMessage = table.SelectedItem as BasicStatusMessage;
		};
		table.SelectionChanged += onSelection;
		scope.Add( () => table.SelectionChanged -= onSelection );
	}

	private void ProfileManStatusList_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is EntryTableView table ) {
			this._lazySlots.AttachElement( "ProfileManStatusList", table );
		} else {
			this._lazySlots.EnsureAttached( "ProfileManStatusList" );
		}
	}

	private void RebuildActions()
	{
		this._actionsScope.Clear();
		this._actions.Clear();
		this.ProfileActionsHost.Children.Clear();
		this.ProfileActionsHost.ColumnDefinitions.Clear();

		IReadOnlyList<ToolbarItemContribution<ProfileManagerView>> specs =
			this._slots.Get<ToolbarItemContribution<ProfileManagerView>>( UiSlotKeys.ProfileManagerActions );
		if( specs.Count == 0 ) {
			return;
		}

		int colIndex = 0;
		for( int i = 0; i < specs.Count; i++ ) {
			ToolbarItemContribution<ProfileManagerView> spec = specs[ i ];
			BoundProfileAction? bound = this.CreateActionElement( spec );
			if( bound is null ) {
				continue;
			}

			bool stretch = string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionLoginId, StringComparison.Ordinal );
			this.ProfileActionsHost.ColumnDefinitions.Add( new ColumnDefinition {
				Width = stretch ? new GridLength( 1, GridUnitType.Star ) : GridLength.Auto,
			} );

			if( bound.RootElement is FrameworkElement fe ) {
				Grid.SetColumn( fe, colIndex );
			}
			this.ProfileActionsHost.Children.Add( bound.RootElement );
			this._actions.Add( bound );
			colIndex++;
		}

		this.RefreshActionsState();
	}

	private BoundProfileAction? CreateActionElement( ToolbarItemContribution<ProfileManagerView> spec )
	{
		UIElement? element;
		Control? interactive = null;
		Button? actionButton = null;

		switch( spec.Kind ) {
			case ToolbarItemKind.Button: {
				Button button = this.CreateStyledButton( spec );
				RoutedEventHandler onClick = ( _, _ ) => this.ExecuteActionSafe( spec );
				button.Click += onClick;
				this._actionsScope.Add( () => button.Click -= onClick );
				element = button;
				interactive = button;
				actionButton = button;
				break;
			}

			case ToolbarItemKind.DropdownButton: {
				Button dropdown = this.CreateStyledButton( spec );
				if( !string.IsNullOrWhiteSpace( spec.DropdownMenuSlotKey ) ) {
					MenuFlyout flyout = new() { Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
					SlotMenuHost<ProfileManagerView> menuHost = SlotMenuHost.Attach(
						flyout,
						spec.DropdownMenuSlotKey,
						() => this,
						this._services );
					this._actionsScope.Add( menuHost );
					dropdown.Flyout = flyout;
				}
				element = dropdown;
				interactive = dropdown;
				actionButton = dropdown;
				break;
			}

			case ToolbarItemKind.CustomElement: {
				if( string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
					|| this._components is null
					|| !this._components.TryCreateElement( spec.CustomComponentFactoryKey, this, out UIElement? custom )
					|| custom is null ) {
					return null;
				}
				element = custom;
				interactive = custom as Control;
				break;
			}

			default:
			return null;
		}

		if( this._components is not null ) {
			element = this._components.ApplyDecorators( spec.ContributionId, element, this );
		}

		return new BoundProfileAction( spec, element, interactive, actionButton );
	}

	private Button CreateStyledButton( ToolbarItemContribution<ProfileManagerView> spec )
	{
		Button button = new() { VerticalAlignment = VerticalAlignment.Center };

		string styleKey = ResolveActionStyleKey( spec );
		if( TryResolveStyle( styleKey ) is { } style ) {
			button.Style = style;
		}

		if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionLoginId, StringComparison.Ordinal ) ) {
			button.MinWidth = 140;
			button.HorizontalAlignment = HorizontalAlignment.Stretch;
		}

		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( button, spec.Tooltip );
		}

		bool iconOnly = string.IsNullOrWhiteSpace( spec.Label ) && !string.IsNullOrWhiteSpace( spec.IconKey );
		if( iconOnly && SlotIconFactory.CreateInlineElement( spec.IconKey, size: 14 ) is { } icon ) {
			button.Content = icon;
		} else {
			button.Content = spec.Label;
		}

		return button;
	}

	private void RefreshActionsState()
	{
		for( int i = 0; i < this._actions.Count; i++ ) {
			BoundProfileAction item = this._actions[ i ];
			ToolbarItemContribution<ProfileManagerView> spec = item.Spec;

			bool visible = spec.IsVisible is null || spec.IsVisible( this );
			item.RootElement.Visibility = visible.ToVisibility();
			if( !visible ) {
				continue;
			}

			if( item.InteractiveControl is not null ) {
				item.InteractiveControl.IsEnabled = this.EvaluateActionCanExecute( spec );
			}

			if( item.ActionButton is not null ) {
				if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionLoginId, StringComparison.Ordinal ) ) {
					item.ActionButton.Content = this.ViewModel.LoginButtonText;
				} else if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionTestConnectionId, StringComparison.Ordinal ) ) {
					item.ActionButton.Content = this.ViewModel.TestConnectionButtonText;
				}
			}
		}
	}

	private bool EvaluateActionCanExecute( ToolbarItemContribution<ProfileManagerView> spec )
	{
		if( spec.CanExecute is not null && !spec.CanExecute( this ) ) {
			return false;
		}
		if( !string.IsNullOrWhiteSpace( spec.CommandId ) && spec.ExecuteAsync is null ) {
			return this._commands.CanExecute( spec.CommandId, this );
		}
		return true;
	}

	private async void ExecuteActionSafe( ToolbarItemContribution<ProfileManagerView> spec )
	{
		try {
			if( !this.EvaluateActionCanExecute( spec ) ) {
				return;
			}
			if( spec.ExecuteAsync is not null ) {
				await spec.ExecuteAsync( this, CancellationToken.None );
			} else if( !string.IsNullOrWhiteSpace( spec.CommandId ) ) {
				await this._commands.ExecuteAsync( spec.CommandId, this, CancellationToken.None );
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( ProfileManagerView ), $"Profile action '{spec.ContributionId}' failed: {ex.Message}", ex );
		}
	}

	private static string ResolveActionStyleKey( ToolbarItemContribution<ProfileManagerView> spec )
	{
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionConfigurationsId, StringComparison.Ordinal ) ) {
			return "TextButtonStyle";
		}
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionTestConnectionId, StringComparison.Ordinal ) ) {
			return "OutlinedButtonStyle";
		}
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionLoginId, StringComparison.Ordinal ) ) {
			return "FilledButtonStyle";
		}
		if( string.Equals( spec.ContributionId, ShellKernelDefaults.ProfileActionToolsId, StringComparison.Ordinal )
			|| string.IsNullOrWhiteSpace( spec.Label ) ) {
			return "PaneIconButtonStyle";
		}
		return "OutlinedButtonStyle";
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