using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Uno.Toolkit.UI;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Visual styling and separator behavior options for <see cref="SlotToolbarHost{TContext}"/>.</summary>
public sealed record SlotToolbarOptions(
	Style? ButtonStyle = null,
	Style? IconOnlyButtonStyle = null,
	Style? ChipStyle = null,
	Style? DropdownButtonStyle = null,
	bool InsertGroupSeparators = false,
	bool CompactIconButtons = false );

/// <summary>Static convenience entry points for attaching reactive <see cref="SlotToolbarHost{TContext}"/> instances.</summary>
public static class SlotToolbarHost
{
	public static SlotToolbarHost<TContext> Attach<TContext>(
		Panel container,
		string slotKey,
		Func<TContext> createContext,
		IEditionServiceProvider services,
		SlotToolbarOptions? options = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		return new SlotToolbarHost<TContext>(
			container,
			slotKey,
			createContext,
			services.Slots,
			services.Commands,
			services.Shortcuts,
			services.GetOptional<IUiComponentRegistry>(),
			options,
			ct );
	}

	public static SlotToolbarHost<TContext> Attach<TContext>(
		Panel container,
		string slotKey,
		Func<TContext> createContext,
		IUiSlotReader slots,
		ICommandDispatcher? commands = null,
		IShortcutReader? shortcuts = null,
		IUiComponentRegistry? components = null,
		SlotToolbarOptions? options = null,
		CancellationToken ct = default )
	{
		return new SlotToolbarHost<TContext>(
			container,
			slotKey,
			createContext,
			slots,
			commands,
			shortcuts,
			components,
			options,
			ct );
	}
}

/// <summary>
/// Reactive toolbar and header-strip host rendering <see cref="ToolbarItemContribution{TContext}"/> items
/// (buttons, filter chips, dropdown menus, pills, separators, and custom factory components) with full
/// <see cref="IUiComponentRegistry"/> decorator support and clean <see cref="IDisposable"/> teardown.
/// </summary>
public sealed class SlotToolbarHost<TContext> : IDisposable
{
	private sealed record BoundToolbarItem(
		ToolbarItemContribution<TContext> Spec,
		UIElement RootElement,
		Control? InteractiveControl,
		Chip? ToggleChip );

	private readonly Panel _container;
	private readonly string _slotKey;
	private readonly Func<TContext> _createContext;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher? _commands;
	private readonly IShortcutReader? _shortcuts;
	private readonly IUiComponentRegistry? _components;
	private readonly SlotToolbarOptions _options;
	private readonly CancellationToken _ct;
	private readonly UiSubscriptionScope _hostScope = new();
	private readonly UiSubscriptionScope _itemScope = new();
	private readonly List<BoundToolbarItem> _items = [];
	private readonly Dictionary<string, UIElement> _elementsById = new( StringComparer.Ordinal );
	private bool _isRefreshing;
	private bool _disposed;

	public SlotToolbarHost(
		Panel container,
		string slotKey,
		Func<TContext> createContext,
		IUiSlotReader slots,
		ICommandDispatcher? commands = null,
		IShortcutReader? shortcuts = null,
		IUiComponentRegistry? components = null,
		SlotToolbarOptions? options = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( container );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( createContext );
		ArgumentNullException.ThrowIfNull( slots );

		this._container = container;
		this._slotKey = slotKey;
		this._createContext = createContext;
		this._slots = slots;
		this._commands = commands;
		this._shortcuts = shortcuts;
		this._components = components;
		this._options = options ?? new SlotToolbarOptions();
		this._ct = ct;

		this._slots.SlotChanged += this.OnSlotChanged;
		this._hostScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._components is not null ) {
			this._components.ComponentChanged += this.OnComponentChanged;
			this._hostScope.Add( () => this._components.ComponentChanged -= this.OnComponentChanged );
		}

		this.Rebuild();
	}

	public string SlotKey => this._slotKey;

	public UIElement? FindElement( string contributionId )
	{
		if( string.IsNullOrWhiteSpace( contributionId ) ) {
			return null;
		}
		return this._elementsById.TryGetValue( contributionId, out UIElement? element ) ? element : null;
	}

	public void Rebuild()
	{
		if( this._disposed ) {
			return;
		}

		this._itemScope.Clear();
		this._items.Clear();
		this._elementsById.Clear();
		this._container.Children.Clear();

		IReadOnlyList<ToolbarItemContribution<TContext>> specs = this._slots.Get<ToolbarItemContribution<TContext>>( this._slotKey );
		if( specs.Count == 0 ) {
			return;
		}

		TContext ctx = this._createContext();
		string? previousGroup = null;
		bool hasNonSeparator = false;

		for( int i = 0; i < specs.Count; i++ ) {
			ToolbarItemContribution<TContext> spec = specs[ i ];
			if( spec.Kind != ToolbarItemKind.Separator && this._options.InsertGroupSeparators ) {
				string? currentGroup = string.IsNullOrWhiteSpace( spec.Anchor.Group ) ? null : spec.Anchor.Group;
				if( hasNonSeparator && !string.Equals( previousGroup, currentGroup, StringComparison.Ordinal ) ) {
					this._container.Children.Add( this.CreateSeparatorElement() );
				}
				previousGroup = currentGroup;
				hasNonSeparator = true;
			}

			BoundToolbarItem? bound = this.CreateItem( spec, ctx );
			if( bound is null ) {
				continue;
			}

			this._container.Children.Add( bound.RootElement );
			this._items.Add( bound );
			this._elementsById[ spec.ContributionId ] = bound.RootElement;
		}

		this.RefreshStateCore( ctx );
	}

	public void RefreshState()
	{
		if( this._disposed ) {
			return;
		}
		this.RefreshStateCore( this._createContext() );
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._hostScope.Dispose();
		this._itemScope.Dispose();
		this._items.Clear();
		this._elementsById.Clear();
		this._container.Children.Clear();
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( this._disposed || !string.Equals( change.SlotKey, this._slotKey, StringComparison.Ordinal ) ) {
			return;
		}
		UiDispatcher.RunOrPost( this.Rebuild );
	}

	private void OnComponentChanged( string key )
	{
		if( this._disposed ) {
			return;
		}
		for( int i = 0; i < this._items.Count; i++ ) {
			ToolbarItemContribution<TContext> spec = this._items[ i ].Spec;
			if( string.Equals( spec.ContributionId, key, StringComparison.Ordinal )
				|| string.Equals( spec.CustomComponentFactoryKey, key, StringComparison.Ordinal ) ) {
				UiDispatcher.RunOrPost( this.Rebuild );
				return;
			}
		}
	}

	private BoundToolbarItem? CreateItem( ToolbarItemContribution<TContext> spec, TContext ctx )
	{
		UIElement? element;
		Control? interactive = null;
		Chip? toggleChip = null;

		switch( spec.Kind ) {
			case ToolbarItemKind.Button: {
				Button button = this.CreateButton( spec, isDropdown: false );
				interactive = button;
				element = button;
				break;
			}

			case ToolbarItemKind.ChipToggle: {
				Chip chip = this.CreateChipToggle( spec );
				interactive = chip;
				toggleChip = chip;
				element = chip;
				break;
			}

			case ToolbarItemKind.DropdownButton: {
				Button dropdown = this.CreateButton( spec, isDropdown: true );
				if( !string.IsNullOrWhiteSpace( spec.DropdownMenuSlotKey ) ) {
					MenuFlyout flyout = new();
					SlotMenuHost<TContext> menuHost = new(
						flyout,
						spec.DropdownMenuSlotKey,
						this._createContext,
						this._slots,
						this._commands,
						this._shortcuts,
						this._components,
						this._ct );
					this._itemScope.Add( menuHost );
					dropdown.Flyout = flyout;
				}
				interactive = dropdown;
				element = dropdown;
				break;
			}

			case ToolbarItemKind.Pill: {
				element = this.CreatePill( spec, out interactive );
				break;
			}

			case ToolbarItemKind.Separator: {
				element = this.CreateSeparatorElement();
				break;
			}

			case ToolbarItemKind.CustomElement: {
				if( string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
					|| this._components is null
					|| !this._components.TryCreateElement( spec.CustomComponentFactoryKey, ctx, out UIElement? custom )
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
			element = this._components.ApplyDecorators( spec.ContributionId, element, ctx );
		}

		return new BoundToolbarItem( spec, element, interactive, toggleChip );
	}

	private Button CreateButton( ToolbarItemContribution<TContext> spec, bool isDropdown )
	{
		bool iconOnly = this._options.CompactIconButtons || string.IsNullOrWhiteSpace( spec.Label );
		Button button = new();

		Style? targetStyle = isDropdown
			? this._options.DropdownButtonStyle ?? ResolveStyle( iconOnly ? "PaneIconButtonStyle" : "OutlinedButtonStyle" )
			: iconOnly
				? this._options.IconOnlyButtonStyle ?? ResolveStyle( "PaneIconButtonStyle" )
				: this._options.ButtonStyle ?? ResolveStyle( "AssistChipButtonStyle" );
		if( targetStyle is not null ) {
			button.Style = targetStyle;
		}

		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( button, spec.Tooltip );
		}

		button.Content = BuildButtonContent( spec, iconOnly, showChevron: isDropdown && !iconOnly );

		if( !isDropdown || string.IsNullOrWhiteSpace( spec.DropdownMenuSlotKey ) ) {
			RoutedEventHandler handler = ( _, _ ) => this.ExecuteContribution( spec );
			button.Click += handler;
			this._itemScope.Add( () => button.Click -= handler );
		}

		return button;
	}

	private Chip CreateChipToggle( ToolbarItemContribution<TContext> spec )
	{
		Chip chip = new()
		{
			Content = spec.Label,
		};

		Style? chipStyle = this._options.ChipStyle ?? ResolveStyle( "HackFilterChipStyle" );
		if( chipStyle is not null ) {
			chip.Style = chipStyle;
		}

		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( chip, spec.Tooltip );
		}

		RoutedEventHandler onToggle = ( _, _ ) =>
		{
			if( this._isRefreshing ) {
				return;
			}
			this.ExecuteContribution( spec );
		};
		chip.Checked += onToggle;
		chip.Unchecked += onToggle;
		this._itemScope.Add( () => {
			chip.Checked -= onToggle;
			chip.Unchecked -= onToggle;
		} );

		return chip;
	}

	private UIElement CreatePill( ToolbarItemContribution<TContext> spec, out Control? interactive )
	{
		StackPanel content = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			VerticalAlignment = VerticalAlignment.Center,
		};
		if( SlotIconFactory.CreateInlineElement( spec.IconKey, size: 14 ) is { } icon ) {
			content.Children.Add( icon );
		}
		if( !string.IsNullOrWhiteSpace( spec.Label ) ) {
			TextBlock label = new() { Text = spec.Label, VerticalAlignment = VerticalAlignment.Center };
			if( ResolveStyle( "HackToolbarLabelStyle" ) is { } labelStyle ) {
				label.Style = labelStyle;
			}
			content.Children.Add( label );
		}

		if( spec.ExecuteAsync is not null || !string.IsNullOrWhiteSpace( spec.CommandId ) ) {
			Button button = new() { Content = content };
			if( ResolveStyle( "OutlinedButtonStyle" ) is { } btnStyle ) {
				button.Style = btnStyle;
			}
			if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
				ToolTipService.SetToolTip( button, spec.Tooltip );
			}
			RoutedEventHandler handler = ( _, _ ) => this.ExecuteContribution( spec );
			button.Click += handler;
			this._itemScope.Add( () => button.Click -= handler );
			interactive = button;
			return button;
		}

		Border pill = new()
		{
			Height = 32,
			Padding = new Thickness( 12, 0, 12, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			BorderThickness = new Thickness( 1 ),
			CornerRadius = new CornerRadius( 8 ),
			BorderBrush = ThemeResources.TryGetBrush<Brush>( "OutlineVariantBrush" ),
			Child = content,
		};
		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( pill, spec.Tooltip );
		}
		interactive = null;
		return pill;
	}

	private Border CreateSeparatorElement()
	{
		bool verticalPanel = this._container is StackPanel sp && sp.Orientation == Orientation.Vertical;
		return new Border {
			Width = verticalPanel ? 18 : 1,
			Height = verticalPanel ? 1 : 18,
			Margin = verticalPanel ? new Thickness( 0, 4, 0, 4 ) : new Thickness( 4, 0, 4, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center,
			Background = ThemeResources.TryGetBrush<Brush>( "OutlineVariantBrush" ),
			Tag = "SlotToolbarSeparator",
		};
	}

	private void RefreshStateCore( TContext ctx )
	{
		this._isRefreshing = true;
		try {
			for( int i = 0; i < this._items.Count; i++ ) {
				BoundToolbarItem item = this._items[ i ];
				ToolbarItemContribution<TContext> spec = item.Spec;
				bool visible = spec.IsVisible is null || spec.IsVisible( ctx );
				item.RootElement.Visibility = visible.ToVisibility();
				if( !visible ) {
					continue;
				}
				if( item.InteractiveControl is not null ) {
					item.InteractiveControl.IsEnabled = this.EvaluateCanExecute( spec, ctx );
				}
				if( item.ToggleChip is not null && spec.IsChecked is not null ) {
					bool nextChecked = spec.IsChecked( ctx );
					if( item.ToggleChip.IsChecked != nextChecked ) {
						item.ToggleChip.IsChecked = nextChecked;
					}
				}
			}
		} finally {
			this._isRefreshing = false;
		}
	}

	private bool EvaluateCanExecute( ToolbarItemContribution<TContext> spec, TContext ctx )
	{
		if( spec.CanExecute is not null && !spec.CanExecute( ctx ) ) {
			return false;
		}
		if( !string.IsNullOrWhiteSpace( spec.CommandId ) && this._commands is not null && spec.ExecuteAsync is null ) {
			return this._commands.CanExecute( spec.CommandId, ctx );
		}
		return true;
	}

	private async void ExecuteContribution( ToolbarItemContribution<TContext> spec )
	{
		try {
			TContext ctx = this._createContext();
			if( !this.EvaluateCanExecute( spec, ctx ) ) {
				return;
			}
			if( spec.ExecuteAsync is not null ) {
				await spec.ExecuteAsync( ctx, this._ct );
			} else if( !string.IsNullOrWhiteSpace( spec.CommandId ) && this._commands is not null ) {
				await this._commands.ExecuteAsync( spec.CommandId, ctx, this._ct );
			}
			this.RefreshState();
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( SlotToolbarHost ), $"Toolbar action '{spec.ContributionId}' failed: {ex.Message}", ex );
		}
	}

	private static object BuildButtonContent( ToolbarItemContribution<TContext> spec, bool iconOnly, bool showChevron )
	{
		Brush? accent = iconOnly ? null : ThemeResources.TryGetBrush<Brush>( "PrimaryBrush" );
		UIElement? icon = SlotIconFactory.CreateInlineElement( spec.IconKey, size: 14, foreground: accent );
		if( iconOnly && icon is not null ) {
			return icon;
		}
		if( icon is null && !showChevron ) {
			return spec.Label;
		}

		StackPanel panel = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			VerticalAlignment = VerticalAlignment.Center,
		};
		if( icon is not null ) {
			panel.Children.Add( icon );
		}
		if( !string.IsNullOrWhiteSpace( spec.Label ) ) {
			TextBlock text = new() { Text = spec.Label, VerticalAlignment = VerticalAlignment.Center };
			if( ResolveStyle( "HackToolbarLabelStyle" ) is { } labelStyle ) {
				text.Style = labelStyle;
			}
			panel.Children.Add( text );
		}
		if( showChevron ) {
			panel.Children.Add( new FontIcon { Glyph = "\uE70D", FontSize = 9, VerticalAlignment = VerticalAlignment.Center } );
		}
		return panel;
	}

	private static Style? ResolveStyle( string key )
	{
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( key, out object? value )
			&& value is Style style ) {
			return style;
		}
		return null;
	}
}