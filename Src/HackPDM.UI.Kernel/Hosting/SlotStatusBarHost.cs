using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Reactive footer status-bar host rendering <see cref="StatusBarItemContribution"/> segments into a <see cref="Panel"/>
/// with live <see cref="RefreshState"/> updates and deterministic <see cref="IDisposable"/> teardown.
/// </summary>
public sealed class SlotStatusBarHost : IDisposable
{
	private sealed record BoundSegment(
		StatusBarItemContribution Spec,
		UIElement RootElement,
		TextBlock? LabelBlock,
		Button? ActionButton );

	private readonly Panel _container;
	private readonly string _slotKey;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher? _commands;
	private readonly IUiComponentRegistry? _components;
	private readonly CancellationToken _ct;
	private readonly UiSubscriptionScope _hostScope = new();
	private readonly UiSubscriptionScope _itemScope = new();
	private readonly List<BoundSegment> _segments = [];
	private readonly Dictionary<string, UIElement> _elementsById = new( StringComparer.Ordinal );
	private bool _disposed;

	public SlotStatusBarHost(
		Panel container,
		string slotKey,
		IUiSlotReader slots,
		ICommandDispatcher? commands = null,
		IUiComponentRegistry? components = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( container );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( slots );

		this._container = container;
		this._slotKey = slotKey;
		this._slots = slots;
		this._commands = commands;
		this._components = components;
		this._ct = ct;

		this._slots.SlotChanged += this.OnSlotChanged;
		this._hostScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		this.Rebuild();
	}

	public static SlotStatusBarHost Attach(
		Panel container,
		string slotKey,
		IEditionServiceProvider services,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		return new SlotStatusBarHost(
			container,
			slotKey,
			services.Slots,
			services.Commands,
			services.GetOptional<IUiComponentRegistry>(),
			ct );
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
		this._segments.Clear();
		this._elementsById.Clear();
		this._container.Children.Clear();

		IReadOnlyList<StatusBarItemContribution> specs = this._slots.Get<StatusBarItemContribution>( this._slotKey );
		for( int i = 0; i < specs.Count; i++ ) {
			StatusBarItemContribution spec = specs[ i ];
			BoundSegment bound = this.CreateSegment( spec );
			this._container.Children.Add( bound.RootElement );
			this._segments.Add( bound );
			this._elementsById[ spec.ContributionId ] = bound.RootElement;
		}

		this.RefreshState();
	}

	public void RefreshState()
	{
		if( this._disposed ) {
			return;
		}

		for( int i = 0; i < this._segments.Count; i++ ) {
			BoundSegment segment = this._segments[ i ];
			StatusBarItemContribution spec = segment.Spec;
			bool visible = spec.IsVisible is null || spec.IsVisible();
			segment.RootElement.Visibility = visible.ToVisibility();
			if( !visible ) {
				continue;
			}

			if( segment.LabelBlock is not null ) {
				segment.LabelBlock.Text = spec.GetText();
			}
			if( spec.GetTooltip is not null ) {
				string? tooltip = spec.GetTooltip();
				ToolTipService.SetToolTip( segment.RootElement, string.IsNullOrWhiteSpace( tooltip ) ? null : tooltip );
			}
			if( segment.ActionButton is not null && !string.IsNullOrWhiteSpace( spec.CommandId ) && this._commands is not null ) {
				segment.ActionButton.IsEnabled = this._commands.CanExecute( spec.CommandId );
			}
		}
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._hostScope.Dispose();
		this._itemScope.Dispose();
		this._segments.Clear();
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

	private BoundSegment CreateSegment( StatusBarItemContribution spec )
	{
		if( !string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.CustomComponentFactoryKey, spec, out UIElement? custom )
			&& custom is not null ) {
			UIElement decoratedCustom = this._components.ApplyDecorators( spec.ContributionId, custom, spec );
			return new BoundSegment( spec, decoratedCustom, LabelBlock: null, ActionButton: custom as Button );
		}

		TextBlock label = new()
		{
			Text = spec.GetText(),
			FontSize = 12,
			VerticalAlignment = VerticalAlignment.Center,
			Foreground = ThemeResources.TryGetBrush<Brush>( "OnSurfaceVariantBrush" ),
		};

		UIElement inner;
		if( SlotIconFactory.CreateInlineElement( spec.IconKey, size: 12 ) is { } icon ) {
			StackPanel row = new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 4,
				VerticalAlignment = VerticalAlignment.Center,
			};
			row.Children.Add( icon );
			row.Children.Add( label );
			inner = row;
		} else {
			inner = label;
		}

		Button? actionButton = null;
		UIElement root = inner;
		if( !string.IsNullOrWhiteSpace( spec.CommandId ) ) {
			Button button = new()
			{
				Content = inner,
				Padding = new Thickness( 4, 0, 4, 0 ),
				MinHeight = 0,
				MinWidth = 0,
				Background = null,
				BorderThickness = new Thickness( 0 ),
			};
			RoutedEventHandler handler = ( _, _ ) => this.ExecuteCommand( spec.CommandId );
			button.Click += handler;
			this._itemScope.Add( () => button.Click -= handler );
			actionButton = button;
			root = button;
		}

		if( this._components is not null ) {
			root = this._components.ApplyDecorators( spec.ContributionId, root, spec );
		}

		return new BoundSegment( spec, root, label, actionButton );
	}

	private async void ExecuteCommand( string commandId )
	{
		if( this._commands is null ) {
			return;
		}
		try {
			if( this._commands.CanExecute( commandId ) ) {
				await this._commands.ExecuteAsync( commandId, parameter: null, this._ct );
			}
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( SlotStatusBarHost ), $"Status bar command '{commandId}' failed: {ex.Message}", ex );
		}
	}
}