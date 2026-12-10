using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Shell;

/// <summary>
/// Reactive host rendering <see cref="BannerContribution"/> snapshots from a named UI slot into a <see cref="Panel"/>
/// with severity styling, custom component support, dismiss state, and clean <see cref="IDisposable"/> teardown.
/// </summary>
internal sealed class ShellBannerHost : IDisposable
{
	private sealed record BoundBanner(
		BannerContribution Spec,
		UIElement Root,
		TextBlock? TitleBlock,
		TextBlock? MessageBlock,
		Button? PrimaryButton,
		Button? SecondaryButton );

	private readonly Panel _container;
	private readonly string _slotKey;
	private readonly IEditionServiceProvider _services;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher? _commands;
	private readonly IUiComponentRegistry? _components;
	private readonly UiSubscriptionScope _hostScope = new();
	private readonly UiSubscriptionScope _itemScope = new();
	private readonly List<BoundBanner> _banners = [];
	private readonly HashSet<string> _dismissedKeys = new( StringComparer.OrdinalIgnoreCase );
	private bool _disposed;

	private ShellBannerHost( Panel container, string slotKey, IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( container );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( services );

		this._container = container;
		this._slotKey = slotKey;
		this._services = services;
		this._slots = services.Slots;
		this._commands = services.Commands;
		this._components = services.GetOptional<IUiComponentRegistry>();

		this._slots.SlotChanged += this.OnSlotChanged;
		this._hostScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._components is not null ) {
			this._components.ComponentChanged += this.OnComponentChanged;
			this._hostScope.Add( () => this._components.ComponentChanged -= this.OnComponentChanged );
		}

		this.Rebuild();
	}

	public static ShellBannerHost Attach( Panel container, string slotKey, IEditionServiceProvider services )
	{
		return new ShellBannerHost( container, slotKey, services );
	}

	public void Rebuild()
	{
		if( this._disposed ) {
			return;
		}

		this._itemScope.Clear();
		this._banners.Clear();
		this._container.Children.Clear();

		IReadOnlyList<BannerContribution> specs = this._slots.Get<BannerContribution>( this._slotKey );
		for( int i = 0; i < specs.Count; i++ ) {
			BoundBanner? bound = this.CreateBanner( specs[ i ] );
			if( bound is null ) {
				continue;
			}
			this._container.Children.Add( bound.Root );
			this._banners.Add( bound );
		}

		this.RefreshState();
	}

	public void RefreshState()
	{
		if( this._disposed ) {
			return;
		}

		bool anyVisible = false;
		for( int i = 0; i < this._banners.Count; i++ ) {
			BoundBanner item = this._banners[ i ];
			BannerContribution spec = item.Spec;
			bool dismissed = spec.IsDismissible && this._dismissedKeys.Contains( spec.BannerKey );
			bool visible = !dismissed && ( spec.IsVisible is null || spec.IsVisible() );
			item.Root.Visibility = visible.ToVisibility();
			if( !visible ) {
				continue;
			}
			anyVisible = true;

			if( item.TitleBlock is not null ) {
				item.TitleBlock.Text = spec.GetTitle() ?? string.Empty;
			}
			if( item.MessageBlock is not null ) {
				string? message = spec.GetMessage?.Invoke();
				item.MessageBlock.Text = message ?? string.Empty;
				item.MessageBlock.Visibility = ( !string.IsNullOrWhiteSpace( message ) ).ToVisibility();
			}
			if( item.PrimaryButton is not null && !string.IsNullOrWhiteSpace( spec.PrimaryActionCommandId ) && this._commands is not null ) {
				item.PrimaryButton.IsEnabled = this._commands.CanExecute( spec.PrimaryActionCommandId, this._services );
			}
			if( item.SecondaryButton is not null && !string.IsNullOrWhiteSpace( spec.SecondaryActionCommandId ) && this._commands is not null ) {
				item.SecondaryButton.IsEnabled = this._commands.CanExecute( spec.SecondaryActionCommandId, this._services );
			}
		}

		this._container.Visibility = anyVisible.ToVisibility();
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._hostScope.Dispose();
		this._itemScope.Dispose();
		this._banners.Clear();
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
		for( int i = 0; i < this._banners.Count; i++ ) {
			BannerContribution spec = this._banners[ i ].Spec;
			if( string.Equals( spec.ContributionId, key, StringComparison.Ordinal )
				|| string.Equals( spec.CustomComponentFactoryKey, key, StringComparison.Ordinal ) ) {
				UiDispatcher.RunOrPost( this.Rebuild );
				return;
			}
		}
	}

	private BoundBanner? CreateBanner( BannerContribution spec )
	{
		if( !string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.CustomComponentFactoryKey, this._services, out UIElement? custom )
			&& custom is not null ) {
			UIElement decorated = this._components.ApplyDecorators( spec.ContributionId, custom, this._services );
			return new BoundBanner( spec, decorated, TitleBlock: null, MessageBlock: null, PrimaryButton: null, SecondaryButton: null );
		}

		(string styleKey, string fgKey, string glyph) = spec.Severity switch {
			BannerSeverity.Error => ("HackBannerErrorStyle", "OnErrorContainerBrush", "\uEA39"),
			BannerSeverity.Warning => ("HackBannerWarningStyle", "OnTertiaryContainerBrush", "\uE7BA"),
			BannerSeverity.Success => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", "\uE73E"),
			_ => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", "\uE946"),
		};

		Brush? fg = KernelThemeBrushes.TryGetSolid( fgKey ) ?? ThemeResources.TryGetBrush<Brush>( fgKey );
		Border border = new();
		if( TryResolveStyle( styleKey ) is { } borderStyle ) {
			border.Style = borderStyle;
		}

		Grid grid = new() { ColumnSpacing = 12 };
		grid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		grid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		grid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );

		FontIcon icon = new() { Glyph = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
		if( fg is not null ) {
			icon.Foreground = fg;
		}
		Grid.SetColumn( icon, 0 );
		grid.Children.Add( icon );

		TextBlock titleBlock = new() { TextWrapping = TextWrapping.Wrap };
		if( TryResolveStyle( "TitleSmall" ) is { } titleStyle ) {
			titleBlock.Style = titleStyle;
		}
		TextBlock messageBlock = new() { TextWrapping = TextWrapping.Wrap };
		if( TryResolveStyle( "BodySmall" ) is { } bodyStyle ) {
			messageBlock.Style = bodyStyle;
		}
		if( fg is not null ) {
			titleBlock.Foreground = fg;
			messageBlock.Foreground = fg;
		}

		StackPanel textPanel = new() { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
		textPanel.Children.Add( titleBlock );
		textPanel.Children.Add( messageBlock );
		Grid.SetColumn( textPanel, 1 );
		grid.Children.Add( textPanel );

		StackPanel actionsPanel = new()
		{
			Orientation = Orientation.Horizontal,
			VerticalAlignment = VerticalAlignment.Center,
			Spacing = 6,
		};

		Button? primaryButton = this.CreateActionButton( spec.PrimaryActionLabel, spec.PrimaryActionCommandId, "FilledTonalButtonStyle" );
		if( primaryButton is not null ) {
			actionsPanel.Children.Add( primaryButton );
		}

		Button? secondaryButton = this.CreateActionButton( spec.SecondaryActionLabel, spec.SecondaryActionCommandId, "TextButtonStyle" );
		if( secondaryButton is not null ) {
			actionsPanel.Children.Add( secondaryButton );
		}

		if( spec.IsDismissible ) {
			FontIcon dismissIcon = new() { Glyph = "\uE711", FontSize = 12 };
			if( fg is not null ) {
				dismissIcon.Foreground = fg;
			}
			Button dismissBtn = new() { Content = dismissIcon };
			if( TryResolveStyle( "PaneIconButtonStyle" ) is { } iconBtnStyle ) {
				dismissBtn.Style = iconBtnStyle;
			}
			ToolTipService.SetToolTip( dismissBtn, "Dismiss" );
			RoutedEventHandler onDismiss = ( _, _ ) => {
				this._dismissedKeys.Add( spec.BannerKey );
				this.RefreshState();
			};
			dismissBtn.Click += onDismiss;
			this._itemScope.Add( () => dismissBtn.Click -= onDismiss );
			actionsPanel.Children.Add( dismissBtn );
		}

		Grid.SetColumn( actionsPanel, 2 );
		grid.Children.Add( actionsPanel );
		border.Child = grid;

		UIElement root = this._components is not null
			? this._components.ApplyDecorators( spec.ContributionId, border, this._services )
			: border;

		return new BoundBanner( spec, root, titleBlock, messageBlock, primaryButton, secondaryButton );
	}

	private Button? CreateActionButton( string? label, string? commandId, string styleKey )
	{
		if( string.IsNullOrWhiteSpace( label ) || string.IsNullOrWhiteSpace( commandId ) ) {
			return null;
		}
		Button button = new() { Content = label };
		if( TryResolveStyle( styleKey ) is { } style ) {
			button.Style = style;
		}
		RoutedEventHandler handler = ( _, _ ) => this.ExecuteCommandSafe( commandId );
		button.Click += handler;
		this._itemScope.Add( () => button.Click -= handler );
		return button;
	}

	private async void ExecuteCommandSafe( string commandId )
	{
		if( this._commands is null ) {
			return;
		}
		try {
			if( this._commands.CanExecute( commandId, this._services ) ) {
				await this._commands.ExecuteAsync( commandId, this._services, CancellationToken.None );
				this.RefreshState();
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( ShellBannerHost ), $"Banner action '{commandId}' failed: {ex.Message}", ex );
		}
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