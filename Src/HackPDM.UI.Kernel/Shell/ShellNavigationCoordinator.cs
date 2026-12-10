using System;
using System.Collections.Generic;

using HackPDM.Core.Application;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;

namespace HackPDM.Shell;

/// <summary>Recorded navigation history entry used by <see cref="ShellNavigationCoordinator"/>.</summary>
internal sealed record NavHistoryEntry(
	NavPageId? PageId,
	Type PageType,
	string WindowPresetKey,
	object? Parameter = null );

/// <summary>
/// Reactive slot-driven navigation coordinator for <see cref="HomeView"/>.
/// Resolves navigation rail pages, session gates, shortcuts, and back-stack history
/// strictly from <see cref="UiSlotKeys.NavRailPages"/>.
/// </summary>
internal sealed class ShellNavigationCoordinator
{
	private readonly IUiSlotReader _slots;
	private readonly List<NavHistoryEntry> _backStack = [];
	private IReadOnlyList<NavPageContribution> _pages = [];
	private Dictionary<NavPageId, NavPageContribution> _byId = [];
	private Dictionary<Type, NavPageContribution> _byType = [];

	public ShellNavigationCoordinator( IUiSlotReader slots )
	{
		ArgumentNullException.ThrowIfNull( slots );
		this._slots = slots;
		this.Reload();
	}

	public IReadOnlyList<NavPageContribution> Pages => this._pages;
	public bool CanGoBack => this._backStack.Count > 0;

	public void Reload()
	{
		IReadOnlyList<NavPageContribution> pages = ShellNavigationRules.GetOrderedPages( this._slots );
		Dictionary<NavPageId, NavPageContribution> byId = new( pages.Count );
		Dictionary<Type, NavPageContribution> byType = new( pages.Count );
		for( int i = 0; i < pages.Count; i++ ) {
			NavPageContribution page = pages[ i ];
			byId[ page.PageId ] = page;
			byType[ page.PageType ] = page;
		}
		this._pages = pages;
		this._byId = byId;
		this._byType = byType;
	}

	public NavPageContribution? FindById( NavPageId id )
	{
		return this._byId.GetValueOrDefault( id );
	}

	public NavPageContribution? FindByPageType( Type? pageType )
	{
		return pageType is not null && this._byType.TryGetValue( pageType, out NavPageContribution? spec ) ? spec : null;
	}

	public Type? ResolvePageType( NavPageId id )
	{
		return this._byId.GetValueOrDefault( id )?.PageType;
	}

	public bool IsBlocked( NavPageContribution target, IPdmSessionContext session )
	{
		return ShellNavigationRules.IsBlockedBySession(
			target,
			isAuthenticated: session.Current.IsAuthenticated,
			isVersionMismatch: session.Current.VersionMismatchMessage is not null );
	}

	public NavigationSlideAxis ChooseSlideDirection( NavPageId from, NavPageId to )
	{
		if( from == to ) {
			return NavigationSlideAxis.Up;
		}
		NavPageContribution? fromSpec = this.FindById( from );
		NavPageContribution? toSpec = this.FindById( to );
		if( from == NavPageId.ProfileManager && toSpec is { RequiresActiveSession: true } ) {
			return NavigationSlideAxis.Left;
		}
		if( fromSpec is not null && toSpec is not null ) {
			return toSpec.Order > fromSpec.Order ? NavigationSlideAxis.Up : NavigationSlideAxis.Down;
		}
		return NavigationSlideAxis.Up;
	}

	public NavPageId? ResolveShortcut( int oneBasedIndex )
	{
		return ShellNavigationRules.ResolveShortcutPage( this._pages, oneBasedIndex );
	}

	public void PushHistory( NavHistoryEntry entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		this._backStack.Add( entry );
	}

	public bool TryPopHistory( out NavHistoryEntry? entry )
	{
		if( this._backStack.Count == 0 ) {
			entry = null;
			return false;
		}
		int last = this._backStack.Count - 1;
		entry = this._backStack[ last ];
		this._backStack.RemoveAt( last );
		return true;
	}

	public void PruneStaleBackStack( bool isSessionActive )
	{
		for( int i = this._backStack.Count - 1; i >= 0; i-- ) {
			Type pageType = this._backStack[ i ].PageType;
			bool isNotLoggedIn = pageType == typeof( NotLoggedInView );
			NavPageContribution? spec = this.FindByPageType( pageType );
			bool stillRegistered = isNotLoggedIn || spec is not null;
			if( !stillRegistered || ShellNavigationRules.IsStaleBackStackPage( spec, isSessionActive, isNotLoggedIn ) ) {
				this._backStack.RemoveAt( i );
			}
		}
	}

	public void ClearHistory()
	{
		this._backStack.Clear();
	}
}