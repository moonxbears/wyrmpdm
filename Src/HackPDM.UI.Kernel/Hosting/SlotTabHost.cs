using System;
using System.Collections.Generic;

using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Static convenience entry points for attaching reactive workspace and inspector <see cref="TabView"/> hosts.</summary>
public static class SlotTabHost
{
	public static SlotWorkspaceTabHost AttachWorkspaceTabs(
		TabView tabView,
		string slotKey,
		IEditionServiceProvider services,
		Func<WorkspaceTabContribution, UIElement?>? fallbackContentFactory = null,
		string? initialTabId = null )
	{
		ArgumentNullException.ThrowIfNull( services );
		return new SlotWorkspaceTabHost(
			tabView,
			slotKey,
			services.Slots,
			services.GetOptional<IUiComponentRegistry>(),
			fallbackContentFactory,
			initialTabId );
	}

	public static SlotInspectorTabHost AttachInspectorTabs(
		TabView tabView,
		string slotKey,
		IEditionServiceProvider services,
		Func<InspectorTabContribution, UIElement?>? contentFactory = null,
		string? initialTabId = null )
	{
		ArgumentNullException.ThrowIfNull( services );
		return new SlotInspectorTabHost(
			tabView,
			slotKey,
			services.Slots,
			contentFactory,
			initialTabId );
	}
}

/// <summary>
/// Reactive <see cref="TabView"/> host projecting <see cref="WorkspaceTabContribution"/> snapshots while preserving
/// active tab selection across slot updates and cleanly disposing all handlers.
/// </summary>
public sealed class SlotWorkspaceTabHost : IDisposable
{
	private sealed record BoundTab( WorkspaceTabContribution Spec, TabViewItem Item );

	private readonly TabView _tabView;
	private readonly string _slotKey;
	private readonly IUiSlotReader _slots;
	private readonly IUiComponentRegistry? _components;
	private readonly Func<WorkspaceTabContribution, UIElement?>? _fallbackContentFactory;
	private readonly UiSubscriptionScope _scope = new();
	private readonly List<BoundTab> _tabs = [];
	private readonly Dictionary<string, TabViewItem> _itemsByTabId = new( StringComparer.OrdinalIgnoreCase );
	private string? _selectedTabId;
	private bool _suppressSelectionChanged;
	private bool _disposed;

	public SlotWorkspaceTabHost(
		TabView tabView,
		string slotKey,
		IUiSlotReader slots,
		IUiComponentRegistry? components = null,
		Func<WorkspaceTabContribution, UIElement?>? fallbackContentFactory = null,
		string? initialTabId = null )
	{
		ArgumentNullException.ThrowIfNull( tabView );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( slots );

		this._tabView = tabView;
		this._slotKey = slotKey;
		this._slots = slots;
		this._components = components;
		this._fallbackContentFactory = fallbackContentFactory;
		this._selectedTabId = initialTabId;

		this._tabView.SelectionChanged += this.OnTabViewSelectionChanged;
		this._scope.Add( () => this._tabView.SelectionChanged -= this.OnTabViewSelectionChanged );

		this._slots.SlotChanged += this.OnSlotChanged;
		this._scope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		this.Rebuild();
	}

	public string? SelectedTabId => this._selectedTabId;

	public event Action<string>? SelectionChanged;

	public TabViewItem? GetTabItem( string tabId )
	{
		if( string.IsNullOrWhiteSpace( tabId ) ) {
			return null;
		}
		return this._itemsByTabId.TryGetValue( tabId, out TabViewItem? item ) ? item : null;
	}

	public bool SelectTab( string tabId )
	{
		if( this._disposed || string.IsNullOrWhiteSpace( tabId ) ) {
			return false;
		}
		if( !this._itemsByTabId.TryGetValue( tabId, out TabViewItem? item ) || item.Visibility != Visibility.Visible ) {
			return false;
		}
		this._selectedTabId = tabId;
		if( !ReferenceEquals( this._tabView.SelectedItem, item ) ) {
			this._tabView.SelectedItem = item;
		}
		return true;
	}

	public void RefreshState()
	{
		if( this._disposed ) {
			return;
		}

		for( int i = 0; i < this._tabs.Count; i++ ) {
			BoundTab bound = this._tabs[ i ];
			if( bound.Spec.GetHeader is not null ) {
				bound.Item.Header = bound.Spec.GetHeader();
			}
			bool visible = bound.Spec.IsVisible is null || bound.Spec.IsVisible();
			bound.Item.Visibility = visible.ToVisibility();
		}

		this.EnsureValidSelection();
	}

	public void Rebuild()
	{
		if( this._disposed ) {
			return;
		}

		string? desiredTabId = this._selectedTabId;
		this._suppressSelectionChanged = true;
		try {
			this._tabs.Clear();
			this._itemsByTabId.Clear();
			this._tabView.TabItems.Clear();

			IReadOnlyList<WorkspaceTabContribution> specs = this._slots.Get<WorkspaceTabContribution>( this._slotKey );
			for( int i = 0; i < specs.Count; i++ ) {
				WorkspaceTabContribution spec = specs[ i ];
				TabViewItem item = this.CreateTabItem( spec );
				this._tabView.TabItems.Add( item );
				this._tabs.Add( new BoundTab( spec, item ) );
				this._itemsByTabId[ spec.TabId ] = item;
			}

			this.RestoreSelection( desiredTabId );
		} finally {
			this._suppressSelectionChanged = false;
		}

		if( !string.IsNullOrEmpty( this._selectedTabId )
			&& !string.Equals( this._selectedTabId, desiredTabId, StringComparison.OrdinalIgnoreCase ) ) {
			this.SelectionChanged?.Invoke( this._selectedTabId );
		}
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._scope.Dispose();
		this._tabs.Clear();
		this._itemsByTabId.Clear();
		this._tabView.TabItems.Clear();
	}

	private TabViewItem CreateTabItem( WorkspaceTabContribution spec )
	{
		UIElement? content = null;
		if( !string.IsNullOrWhiteSpace( spec.ContentComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.ContentComponentFactoryKey, spec, out UIElement? created ) ) {
			content = created;
		} else if( this._fallbackContentFactory is not null ) {
			content = this._fallbackContentFactory( spec );
		}

		if( content is not null && this._components is not null ) {
			content = this._components.ApplyDecorators( spec.ContributionId, content, spec );
		}

		bool visible = spec.IsVisible is null || spec.IsVisible();
		return new TabViewItem {
			Header = spec.GetHeader?.Invoke() ?? spec.Header,
			IconSource = SlotIconFactory.CreateIconSource( spec.IconKey ),
			IsClosable = spec.CanClose,
			Tag = spec.TabId,
			Content = content,
			Visibility = visible.ToVisibility(),
		};
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( this._disposed || !string.Equals( change.SlotKey, this._slotKey, StringComparison.Ordinal ) ) {
			return;
		}
		UiDispatcher.RunOrPost( this.Rebuild );
	}

	private void OnTabViewSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( this._suppressSelectionChanged || this._disposed ) {
			return;
		}
		if( this._tabView.SelectedItem is TabViewItem item && item.Tag is string tabId ) {
			this._selectedTabId = tabId;
			this.SelectionChanged?.Invoke( tabId );
		}
	}

	private void RestoreSelection( string? desiredTabId )
	{
		if( !string.IsNullOrEmpty( desiredTabId )
			&& this._itemsByTabId.TryGetValue( desiredTabId, out TabViewItem? match )
			&& match.Visibility == Visibility.Visible ) {
			this._selectedTabId = desiredTabId;
			this._tabView.SelectedItem = match;
			return;
		}

		this.SelectFirstVisibleLocked();
	}

	private void EnsureValidSelection()
	{
		if( !string.IsNullOrEmpty( this._selectedTabId )
			&& this._itemsByTabId.TryGetValue( this._selectedTabId, out TabViewItem? current )
			&& current.Visibility == Visibility.Visible ) {
			return;
		}

		string? prior = this._selectedTabId;
		this._suppressSelectionChanged = true;
		try {
			this.SelectFirstVisibleLocked();
		} finally {
			this._suppressSelectionChanged = false;
		}
		if( !string.IsNullOrEmpty( this._selectedTabId )
			&& !string.Equals( prior, this._selectedTabId, StringComparison.OrdinalIgnoreCase ) ) {
			this.SelectionChanged?.Invoke( this._selectedTabId );
		}
	}

	private void SelectFirstVisibleLocked()
	{
		for( int i = 0; i < this._tabs.Count; i++ ) {
			if( this._tabs[ i ].Item.Visibility == Visibility.Visible ) {
				this._selectedTabId = this._tabs[ i ].Spec.TabId;
				this._tabView.SelectedItem = this._tabs[ i ].Item;
				return;
			}
		}
		this._selectedTabId = null;
		this._tabView.SelectedItem = null;
	}
}

/// <summary>
/// Reactive <see cref="TabView"/> host projecting <see cref="InspectorTabContribution"/> snapshots for entry details.
/// </summary>
public sealed class SlotInspectorTabHost : IDisposable
{
	private sealed record BoundTab( InspectorTabContribution Spec, TabViewItem Item );

	private readonly TabView _tabView;
	private readonly string _slotKey;
	private readonly IUiSlotReader _slots;
	private readonly Func<InspectorTabContribution, UIElement?>? _contentFactory;
	private readonly UiSubscriptionScope _scope = new();
	private readonly List<BoundTab> _tabs = [];
	private readonly Dictionary<string, TabViewItem> _itemsByTabId = new( StringComparer.OrdinalIgnoreCase );
	private EntryRow? _lastEntry;
	private string? _selectedTabId;
	private bool _suppressSelectionChanged;
	private bool _disposed;

	public SlotInspectorTabHost(
		TabView tabView,
		string slotKey,
		IUiSlotReader slots,
		Func<InspectorTabContribution, UIElement?>? contentFactory = null,
		string? initialTabId = null )
	{
		ArgumentNullException.ThrowIfNull( tabView );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( slots );

		this._tabView = tabView;
		this._slotKey = slotKey;
		this._slots = slots;
		this._contentFactory = contentFactory;
		this._selectedTabId = initialTabId;

		this._tabView.SelectionChanged += this.OnTabViewSelectionChanged;
		this._scope.Add( () => this._tabView.SelectionChanged -= this.OnTabViewSelectionChanged );

		this._slots.SlotChanged += this.OnSlotChanged;
		this._scope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		this.Rebuild();
	}

	public string? SelectedTabId => this._selectedTabId;

	public event Action<string>? SelectionChanged;

	public TabViewItem? GetTabItem( string tabId )
	{
		if( string.IsNullOrWhiteSpace( tabId ) ) {
			return null;
		}
		return this._itemsByTabId.TryGetValue( tabId, out TabViewItem? item ) ? item : null;
	}

	public bool SelectTab( string tabId )
	{
		if( this._disposed || string.IsNullOrWhiteSpace( tabId ) ) {
			return false;
		}
		if( !this._itemsByTabId.TryGetValue( tabId, out TabViewItem? item ) || item.Visibility != Visibility.Visible ) {
			return false;
		}
		this._selectedTabId = tabId;
		if( !ReferenceEquals( this._tabView.SelectedItem, item ) ) {
			this._tabView.SelectedItem = item;
		}
		return true;
	}

	public void RefreshVisibility( EntryRow? selectedEntry )
	{
		if( this._disposed ) {
			return;
		}

		this._lastEntry = selectedEntry;
		for( int i = 0; i < this._tabs.Count; i++ ) {
			BoundTab bound = this._tabs[ i ];
			bool visible = bound.Spec.IsVisible is null || bound.Spec.IsVisible( selectedEntry );
			bound.Item.Visibility = visible.ToVisibility();
		}

		if( !string.IsNullOrEmpty( this._selectedTabId )
			&& this._itemsByTabId.TryGetValue( this._selectedTabId, out TabViewItem? current )
			&& current.Visibility == Visibility.Visible ) {
			return;
		}

		string? prior = this._selectedTabId;
		this._suppressSelectionChanged = true;
		try {
			this.SelectFirstVisibleLocked();
		} finally {
			this._suppressSelectionChanged = false;
		}
		if( !string.IsNullOrEmpty( this._selectedTabId )
			&& !string.Equals( prior, this._selectedTabId, StringComparison.OrdinalIgnoreCase ) ) {
			this.SelectionChanged?.Invoke( this._selectedTabId );
		}
	}

	public void Rebuild()
	{
		if( this._disposed ) {
			return;
		}

		string? desiredTabId = this._selectedTabId;
		this._suppressSelectionChanged = true;
		try {
			this._tabs.Clear();
			this._itemsByTabId.Clear();
			this._tabView.TabItems.Clear();

			IReadOnlyList<InspectorTabContribution> specs = this._slots.Get<InspectorTabContribution>( this._slotKey );
			for( int i = 0; i < specs.Count; i++ ) {
				InspectorTabContribution spec = specs[ i ];
				bool visible = spec.IsVisible is null || spec.IsVisible( this._lastEntry );
				TabViewItem item = new()
				{
					Header = spec.Header,
					IconSource = SlotIconFactory.CreateIconSource( spec.IconKey ),
					IsClosable = false,
					Tag = spec.TabId,
					Content = this._contentFactory?.Invoke( spec ),
					Visibility = visible.ToVisibility(),
				};
				this._tabView.TabItems.Add( item );
				this._tabs.Add( new BoundTab( spec, item ) );
				this._itemsByTabId[ spec.TabId ] = item;
			}

			if( !string.IsNullOrEmpty( desiredTabId )
				&& this._itemsByTabId.TryGetValue( desiredTabId, out TabViewItem? match )
				&& match.Visibility == Visibility.Visible ) {
				this._selectedTabId = desiredTabId;
				this._tabView.SelectedItem = match;
			} else {
				this.SelectFirstVisibleLocked();
			}
		} finally {
			this._suppressSelectionChanged = false;
		}

		if( !string.IsNullOrEmpty( this._selectedTabId )
			&& !string.Equals( this._selectedTabId, desiredTabId, StringComparison.OrdinalIgnoreCase ) ) {
			this.SelectionChanged?.Invoke( this._selectedTabId );
		}
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._scope.Dispose();
		this._tabs.Clear();
		this._itemsByTabId.Clear();
		this._tabView.TabItems.Clear();
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( this._disposed || !string.Equals( change.SlotKey, this._slotKey, StringComparison.Ordinal ) ) {
			return;
		}
		UiDispatcher.RunOrPost( this.Rebuild );
	}

	private void OnTabViewSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( this._suppressSelectionChanged || this._disposed ) {
			return;
		}
		if( this._tabView.SelectedItem is TabViewItem item && item.Tag is string tabId ) {
			this._selectedTabId = tabId;
			this.SelectionChanged?.Invoke( tabId );
		}
	}

	private void SelectFirstVisibleLocked()
	{
		for( int i = 0; i < this._tabs.Count; i++ ) {
			if( this._tabs[ i ].Item.Visibility == Visibility.Visible ) {
				this._selectedTabId = this._tabs[ i ].Spec.TabId;
				this._tabView.SelectedItem = this._tabs[ i ].Item;
				return;
			}
		}
		this._selectedTabId = null;
		this._tabView.SelectedItem = null;
	}
}