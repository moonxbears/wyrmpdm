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

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Static convenience entry points for attaching reactive <see cref="SlotMenuHost{TContext}"/> instances.</summary>
public static class SlotMenuHost
{
	public static SlotMenuHost<TContext> Attach<TContext>(
		MenuFlyout flyout,
		string slotKey,
		Func<TContext> createContext,
		IEditionServiceProvider services,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		return new SlotMenuHost<TContext>(
			flyout,
			slotKey,
			createContext,
			services.Slots,
			services.Commands,
			services.Shortcuts,
			services.GetOptional<IUiComponentRegistry>(),
			ct );
	}

	public static SlotMenuHost<TContext> Attach<TContext>(
		MenuFlyout flyout,
		string slotKey,
		Func<TContext> createContext,
		IUiSlotReader slots,
		ICommandDispatcher? commands = null,
		IShortcutReader? shortcuts = null,
		IUiComponentRegistry? components = null,
		CancellationToken ct = default )
	{
		return new SlotMenuHost<TContext>(
			flyout,
			slotKey,
			createContext,
			slots,
			commands,
			shortcuts,
			components,
			ct );
	}
}

/// <summary>
/// Reactive <see cref="MenuFlyout"/> host projecting hierarchical <see cref="MenuContribution{TContext}"/> snapshots
/// with group separators, toggles, dynamic submenus, shortcut hints, and deterministic <see cref="IDisposable"/> teardown.
/// </summary>
public sealed class SlotMenuHost<TContext> : IDisposable
{
	private sealed record BoundNode(
		MenuContribution<TContext> Spec,
		MenuFlyoutItemBase Element,
		List<BoundNode>? StaticChildren,
		UiSubscriptionScope? DynamicChildScope );

	private readonly MenuFlyout _flyout;
	private readonly string _slotKey;
	private readonly Func<TContext> _createContext;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher? _commands;
	private readonly IShortcutReader? _shortcuts;
	private readonly IUiComponentRegistry? _components;
	private readonly CancellationToken _ct;
	private readonly UiSubscriptionScope _hostScope = new();
	private readonly UiSubscriptionScope _itemScope = new();
	private readonly List<BoundNode> _rootNodes = [];
	private bool _disposed;

	public SlotMenuHost(
		MenuFlyout flyout,
		string slotKey,
		Func<TContext> createContext,
		IUiSlotReader slots,
		ICommandDispatcher? commands = null,
		IShortcutReader? shortcuts = null,
		IUiComponentRegistry? components = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( flyout );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( createContext );
		ArgumentNullException.ThrowIfNull( slots );

		this._flyout = flyout;
		this._slotKey = slotKey;
		this._createContext = createContext;
		this._slots = slots;
		this._commands = commands;
		this._shortcuts = shortcuts;
		this._components = components;
		this._ct = ct;

		this._flyout.Opening += this.OnFlyoutOpening;
		this._hostScope.Add( () => this._flyout.Opening -= this.OnFlyoutOpening );

		this._slots.SlotChanged += this.OnSlotChanged;
		this._hostScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._shortcuts is not null ) {
			this._shortcuts.ShortcutsChanged += this.OnShortcutsChanged;
			this._hostScope.Add( () => this._shortcuts.ShortcutsChanged -= this.OnShortcutsChanged );
		}

		this.Rebuild();
	}

	public string SlotKey => this._slotKey;

	public void Rebuild()
	{
		if( this._disposed ) {
			return;
		}

		this._itemScope.Clear();
		this._rootNodes.Clear();
		this._flyout.Items.Clear();

		IReadOnlyList<MenuContribution<TContext>> contributions = this._slots.Get<MenuContribution<TContext>>( this._slotKey );
		if( contributions.Count == 0 ) {
			return;
		}

		List<MenuContribution<TContext>> roots = [];
		Dictionary<string, List<MenuContribution<TContext>>> byParent = new( StringComparer.Ordinal );
		for( int i = 0; i < contributions.Count; i++ ) {
			MenuContribution<TContext> spec = contributions[ i ];
			if( string.IsNullOrWhiteSpace( spec.ParentSubmenuId ) ) {
				roots.Add( spec );
			} else {
				string parentId = spec.ParentSubmenuId.Trim();
				if( !byParent.TryGetValue( parentId, out List<MenuContribution<TContext>>? children ) ) {
					children = [];
					byParent[ parentId ] = children;
				}
				children.Add( spec );
			}
		}

		HashSet<string> visited = new( StringComparer.Ordinal );
		this.PopulateLevel( this._flyout.Items, roots, byParent, this._rootNodes, this._itemScope, visited );
		UpdateSeparatorVisibility( this._flyout.Items );
	}

	public void RefreshState()
	{
		if( this._disposed ) {
			return;
		}

		TContext ctx = this._createContext();
		this.RefreshLevel( this._rootNodes, this._flyout.Items, ctx );
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._hostScope.Dispose();
		this._itemScope.Dispose();
		this._rootNodes.Clear();
		this._flyout.Items.Clear();
	}

	private void OnFlyoutOpening( object? sender, object e )
	{
		this.RefreshState();
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( this._disposed || !string.Equals( change.SlotKey, this._slotKey, StringComparison.Ordinal ) ) {
			return;
		}
		UiDispatcher.RunOrPost( this.Rebuild );
	}

	private void OnShortcutsChanged()
	{
		if( this._disposed ) {
			return;
		}
		UiDispatcher.RunOrPost( this.Rebuild );
	}

	private void PopulateLevel(
		IList<MenuFlyoutItemBase> targetItems,
		IReadOnlyList<MenuContribution<TContext>> specs,
		Dictionary<string, List<MenuContribution<TContext>>> byParent,
		List<BoundNode> targetNodes,
		UiSubscriptionScope scope,
		HashSet<string> visited )
	{
		string? previousGroup = null;
		bool hasNonSeparator = false;

		for( int i = 0; i < specs.Count; i++ ) {
			MenuContribution<TContext> spec = specs[ i ];
			if( spec.Kind == MenuItemKind.Separator ) {
				MenuFlyoutSeparator explicitSep = new();
				targetItems.Add( explicitSep );
				targetNodes.Add( new BoundNode( spec, explicitSep, StaticChildren: null, DynamicChildScope: null ) );
				continue;
			}

			string? currentGroup = string.IsNullOrWhiteSpace( spec.Anchor.Group ) ? null : spec.Anchor.Group;
			if( hasNonSeparator && !string.Equals( previousGroup, currentGroup, StringComparison.Ordinal ) ) {
				targetItems.Add( new MenuFlyoutSeparator() );
			}

			BoundNode? node = this.BuildNode( spec, byParent, scope, visited );
			if( node is null ) {
				continue;
			}

			targetItems.Add( node.Element );
			targetNodes.Add( node );
			previousGroup = currentGroup;
			hasNonSeparator = true;
		}
	}

	private BoundNode? BuildNode(
		MenuContribution<TContext> spec,
		Dictionary<string, List<MenuContribution<TContext>>> byParent,
		UiSubscriptionScope scope,
		HashSet<string> visited )
	{
		switch( spec.Kind ) {
			case MenuItemKind.Action: {
				MenuFlyoutItem item = new()
				{
					Text = spec.Label,
					Icon = SlotIconFactory.CreateIconElement( spec.IconKey ),
				};
				this.ApplyShortcutHint( item, spec.ShortcutId );
				RoutedEventHandler handler = ( _, _ ) => this.ExecuteContribution( spec );
				item.Click += handler;
				scope.Add( () => item.Click -= handler );
				return new BoundNode( spec, item, StaticChildren: null, DynamicChildScope: null );
			}

			case MenuItemKind.Toggle: {
				ToggleMenuFlyoutItem toggle = new()
				{
					Text = spec.Label,
					Icon = SlotIconFactory.CreateIconElement( spec.IconKey ),
				};
				this.ApplyShortcutHint( toggle, spec.ShortcutId );
				RoutedEventHandler handler = ( _, _ ) => this.ExecuteContribution( spec );
				toggle.Click += handler;
				scope.Add( () => toggle.Click -= handler );
				return new BoundNode( spec, toggle, StaticChildren: null, DynamicChildScope: null );
			}

			case MenuItemKind.Submenu: {
				MenuFlyoutSubItem sub = new()
				{
					Text = spec.Label,
					Icon = SlotIconFactory.CreateIconElement( spec.IconKey ),
				};
				List<BoundNode> childNodes = [];
				if( visited.Add( spec.ContributionId ) ) {
					try {
						if( byParent.TryGetValue( spec.ContributionId, out List<MenuContribution<TContext>>? childSpecs ) ) {
							this.PopulateLevel( sub.Items, childSpecs, byParent, childNodes, scope, visited );
						}
					} finally {
						visited.Remove( spec.ContributionId );
					}
				}
				return new BoundNode( spec, sub, childNodes, DynamicChildScope: null );
			}

			case MenuItemKind.DynamicSubmenu: {
				MenuFlyoutSubItem sub = new()
				{
					Text = spec.Label,
					Icon = SlotIconFactory.CreateIconElement( spec.IconKey ),
				};
				UiSubscriptionScope dynamicScope = new();
				scope.Add( dynamicScope );
				List<BoundNode> staticChildNodes = [];
				if( visited.Add( spec.ContributionId ) ) {
					try {
						if( byParent.TryGetValue( spec.ContributionId, out List<MenuContribution<TContext>>? staticSpecs ) ) {
							for( int i = 0; i < staticSpecs.Count; i++ ) {
								if( this.BuildNode( staticSpecs[ i ], byParent, scope, visited ) is { } child ) {
									staticChildNodes.Add( child );
								}
							}
						}
					} finally {
						visited.Remove( spec.ContributionId );
					}
				}
				return new BoundNode( spec, sub, staticChildNodes, dynamicScope );
			}

			case MenuItemKind.CustomElement: {
				if( string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey ) || this._components is null ) {
					return null;
				}
				TContext ctx = this._createContext();
				if( this._components.TryCreateElement( spec.CustomComponentFactoryKey, ctx, out UIElement? custom )
					&& custom is MenuFlyoutItemBase menuItem ) {
					return new BoundNode( spec, menuItem, StaticChildren: null, DynamicChildScope: null );
				}
				return null;
			}

			default:
			return null;
		}
	}

	private void RefreshLevel( List<BoundNode> nodes, IList<MenuFlyoutItemBase> items, TContext ctx )
	{
		for( int i = 0; i < nodes.Count; i++ ) {
			BoundNode node = nodes[ i ];
			MenuContribution<TContext> spec = node.Spec;

			bool visible = spec.IsVisible is null || spec.IsVisible( ctx );
			node.Element.Visibility = visible.ToVisibility();
			if( !visible ) {
				continue;
			}

			switch( spec.Kind ) {
				case MenuItemKind.Action: {
					MenuFlyoutItem item = (MenuFlyoutItem)node.Element;
					item.IsEnabled = this.EvaluateCanExecute( spec, ctx );
					this.ApplyShortcutHint( item, spec.ShortcutId );
					break;
				}

				case MenuItemKind.Toggle: {
					ToggleMenuFlyoutItem toggle = (ToggleMenuFlyoutItem)node.Element;
					toggle.IsEnabled = this.EvaluateCanExecute( spec, ctx );
					if( spec.IsChecked is not null ) {
						toggle.IsChecked = spec.IsChecked( ctx );
					}
					this.ApplyShortcutHint( toggle, spec.ShortcutId );
					break;
				}

				case MenuItemKind.Submenu: {
					MenuFlyoutSubItem sub = (MenuFlyoutSubItem)node.Element;
					if( node.StaticChildren is not null ) {
						this.RefreshLevel( node.StaticChildren, sub.Items, ctx );
					}
					bool anyVisibleChild = HasAnyVisibleNonSeparator( sub.Items );
					sub.Visibility = anyVisibleChild.ToVisibility();
					sub.IsEnabled = anyVisibleChild && this.EvaluateCanExecute( spec, ctx );
					break;
				}

				case MenuItemKind.DynamicSubmenu: {
					MenuFlyoutSubItem sub = (MenuFlyoutSubItem)node.Element;
					this.RebuildDynamicSubmenu( node, sub, ctx );
					bool anyVisibleChild = HasAnyVisibleNonSeparator( sub.Items );
					sub.Visibility = anyVisibleChild.ToVisibility();
					sub.IsEnabled = anyVisibleChild && this.EvaluateCanExecute( spec, ctx );
					break;
				}
			}
		}

		UpdateSeparatorVisibility( items );
	}

	private void RebuildDynamicSubmenu( BoundNode node, MenuFlyoutSubItem sub, TContext ctx )
	{
		node.DynamicChildScope?.Clear();
		sub.Items.Clear();

		IReadOnlyList<MenuContribution<TContext>>? dynamicSpecs = node.Spec.DynamicChildren?.Invoke( ctx );
		List<BoundNode> dynamicNodes = [];
		Dictionary<string, List<MenuContribution<TContext>>> emptyNested = new( StringComparer.Ordinal );
		HashSet<string> visited = new( StringComparer.Ordinal );

		if( dynamicSpecs is { Count: > 0 } && node.DynamicChildScope is not null ) {
			this.PopulateLevel( sub.Items, dynamicSpecs, emptyNested, dynamicNodes, node.DynamicChildScope, visited );
		}

		if( node.StaticChildren is { Count: > 0 } ) {
			if( sub.Items.Count > 0 ) {
				sub.Items.Add( new MenuFlyoutSeparator() );
			}
			for( int i = 0; i < node.StaticChildren.Count; i++ ) {
				sub.Items.Add( node.StaticChildren[ i ].Element );
				dynamicNodes.Add( node.StaticChildren[ i ] );
			}
		}

		this.RefreshLevel( dynamicNodes, sub.Items, ctx );
	}

	private bool EvaluateCanExecute( MenuContribution<TContext> spec, TContext ctx )
	{
		if( spec.CanExecute is not null && !spec.CanExecute( ctx ) ) {
			return false;
		}
		if( !string.IsNullOrWhiteSpace( spec.CommandId ) && this._commands is not null && spec.ExecuteAsync is null ) {
			return this._commands.CanExecute( spec.CommandId, ctx );
		}
		return true;
	}

	private void ApplyShortcutHint( MenuFlyoutItem item, string? shortcutId )
	{
		if( string.IsNullOrWhiteSpace( shortcutId ) || this._shortcuts is null ) {
			return;
		}
		ShortcutDescriptor? descriptor = this._shortcuts.GetById( shortcutId );
		item.KeyboardAcceleratorTextOverride = descriptor is not null
			? descriptor.Chord.ToDisplayString()
			: string.Empty;
	}

	private async void ExecuteContribution( MenuContribution<TContext> spec )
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
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( SlotMenuHost ), $"Menu action '{spec.ContributionId}' failed: {ex.Message}", ex );
		}
	}

	private static bool HasAnyVisibleNonSeparator( IList<MenuFlyoutItemBase> items )
	{
		for( int i = 0; i < items.Count; i++ ) {
			if( items[ i ] is not MenuFlyoutSeparator && items[ i ].Visibility == Visibility.Visible ) {
				return true;
			}
		}
		return false;
	}

	private static void UpdateSeparatorVisibility( IList<MenuFlyoutItemBase> items )
	{
		bool seenVisibleItem = false;
		MenuFlyoutSeparator? pendingSeparator = null;

		for( int i = 0; i < items.Count; i++ ) {
			MenuFlyoutItemBase current = items[ i ];
			if( current is MenuFlyoutSeparator sep ) {
				sep.Visibility = Visibility.Collapsed;
				if( seenVisibleItem ) {
					pendingSeparator = sep;
				}
				continue;
			}

			if( current.Visibility == Visibility.Visible ) {
				if( pendingSeparator is not null ) {
					pendingSeparator.Visibility = Visibility.Visible;
					pendingSeparator = null;
				}
				seenVisibleItem = true;
			}
		}
	}
}