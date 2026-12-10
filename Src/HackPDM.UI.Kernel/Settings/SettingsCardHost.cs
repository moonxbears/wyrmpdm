using System;
using System.Collections.Generic;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>
/// Reactive host rendering <see cref="SettingsCardContribution"/> snapshots from a named UI slot
/// into a <see cref="Panel"/> with optional header/description/icon chrome, custom factory bodies,
/// decorator support, and automatic container visibility management.
/// </summary>
internal sealed class SettingsCardHost : IDisposable
{
	private readonly Panel _container;
	private readonly FrameworkElement _visibilityTarget;
	private readonly string _slotKey;
	private readonly IEditionServiceProvider _services;
	private readonly IUiSlotReader _slots;
	private readonly IUiComponentRegistry? _components;
	private readonly UiSubscriptionScope _hostScope = new();
	private readonly List<SettingsCardContribution> _activeSpecs = [];
	private bool _disposed;

	private SettingsCardHost(
		Panel container,
		FrameworkElement visibilityTarget,
		string slotKey,
		IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( container );
		ArgumentNullException.ThrowIfNull( visibilityTarget );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( services );

		this._container = container;
		this._visibilityTarget = visibilityTarget;
		this._slotKey = slotKey;
		this._services = services;
		this._slots = services.Slots;
		this._components = services.GetOptional<IUiComponentRegistry>();

		this._slots.SlotChanged += this.OnSlotChanged;
		this._hostScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._components is not null ) {
			this._components.ComponentChanged += this.OnComponentChanged;
			this._hostScope.Add( () => this._components.ComponentChanged -= this.OnComponentChanged );
		}

		this.Rebuild();
	}

	public static SettingsCardHost Attach(
		Panel container,
		string slotKey,
		IEditionServiceProvider services,
		FrameworkElement? visibilityTarget = null )
	{
		return new SettingsCardHost( container, visibilityTarget ?? container, slotKey, services );
	}

	public void Rebuild()
	{
		if( this._disposed ) {
			return;
		}

		this._activeSpecs.Clear();
		this._container.Children.Clear();

		IReadOnlyList<SettingsCardContribution> specs = this._slots.Get<SettingsCardContribution>( this._slotKey );
		for( int i = 0; i < specs.Count; i++ ) {
			SettingsCardContribution spec = specs[ i ];
			if( spec.IsVisible is not null && !spec.IsVisible() ) {
				continue;
			}

			UIElement card = this.BuildCardElement( spec );
			this._container.Children.Add( card );
			this._activeSpecs.Add( spec );
		}

		this._visibilityTarget.Visibility = ( this._container.Children.Count > 0 ).ToVisibility();
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._hostScope.Dispose();
		this._activeSpecs.Clear();
		this._container.Children.Clear();
		this._visibilityTarget.Visibility = Visibility.Collapsed;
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
		for( int i = 0; i < this._activeSpecs.Count; i++ ) {
			SettingsCardContribution spec = this._activeSpecs[ i ];
			if( string.Equals( spec.ContributionId, key, StringComparison.Ordinal )
				|| string.Equals( spec.ComponentFactoryKey, key, StringComparison.Ordinal ) ) {
				UiDispatcher.RunOrPost( this.Rebuild );
				return;
			}
		}
	}

	private UIElement BuildCardElement( SettingsCardContribution spec )
	{
		Border card = new();
		if( TryResolveStyle( "HackSettingsCardStyle" ) is { } cardStyle ) {
			card.Style = cardStyle;
		}

		StackPanel root = new() { Spacing = 16 };

		bool hasHeader = !string.IsNullOrWhiteSpace( spec.Title )
			|| !string.IsNullOrWhiteSpace( spec.Description )
			|| !string.IsNullOrWhiteSpace( spec.IconKey );
		if( hasHeader ) {
			root.Children.Add( BuildHeader( spec ) );
		}

		if( !string.IsNullOrWhiteSpace( spec.ComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.ComponentFactoryKey, this._services, out UIElement? body )
			&& body is not null ) {
			root.Children.Add( body );
		}

		card.Child = root;

		return this._components is not null
			? this._components.ApplyDecorators( spec.ContributionId, card, this._services )
			: card;
	}

	private static UIElement BuildHeader( SettingsCardContribution spec )
	{
		StackPanel textStack = new() { Spacing = 2 };
		if( !string.IsNullOrWhiteSpace( spec.Title ) ) {
			TextBlock title = new() { Text = spec.Title, TextWrapping = TextWrapping.Wrap };
			if( TryResolveStyle( "HackPaneTitleStyle" ) is { } titleStyle ) {
				title.Style = titleStyle;
			}
			textStack.Children.Add( title );
		}

		if( !string.IsNullOrWhiteSpace( spec.Description ) ) {
			TextBlock desc = new() { Text = spec.Description, TextWrapping = TextWrapping.Wrap };
			if( TryResolveStyle( "HackCaptionStyle" ) is { } captionStyle ) {
				desc.Style = captionStyle;
			}
			textStack.Children.Add( desc );
		}

		UIElement? icon = SlotIconFactory.CreateInlineElement( spec.IconKey, size: 18 );
		if( icon is null ) {
			return textStack;
		}

		Grid headerGrid = new() { ColumnSpacing = 10 };
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		if( icon is FrameworkElement fe ) {
			fe.VerticalAlignment = VerticalAlignment.Center;
			Grid.SetColumn( fe, 0 );
		}
		Grid.SetColumn( textStack, 1 );
		headerGrid.Children.Add( icon );
		headerGrid.Children.Add( textStack );
		return headerGrid;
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