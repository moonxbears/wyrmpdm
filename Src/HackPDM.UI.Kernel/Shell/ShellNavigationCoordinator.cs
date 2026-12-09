using System;
using System.Collections.Generic;

using HackPDM.Core.Contracts;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Shell;

/// <summary>
/// Slot-driven navigation coordinator for <see cref="HomeView"/>.
/// Resolves navigation rail pages, session gates, keyboard shortcuts, and back-stack pruning
/// strictly from <see cref="UiSlotKeys.NavRailPages"/>.
/// </summary>
internal sealed class ShellNavigationCoordinator
{
	private readonly IReadOnlyList<NavPageContribution> _pages;
	private readonly Dictionary<NavPageId, NavPageContribution> _byId;
	private readonly Dictionary<Type, NavPageContribution> _byType;

	public ShellNavigationCoordinator( IUiSlotReader slots )
	{
		_pages = slots.Get<NavPageContribution>( UiSlotKeys.NavRailPages );
		_byId = new Dictionary<NavPageId, NavPageContribution>( _pages.Count );
		_byType = new Dictionary<Type, NavPageContribution>( _pages.Count );
		foreach( NavPageContribution page in _pages )
		{
			_byId[ page.PageId ] = page;
			_byType[ page.PageType ] = page;
		}
	}

	public IReadOnlyList<NavPageContribution> Pages => _pages;

	public NavPageContribution? FindById( NavPageId id )
		=> _byId.GetValueOrDefault( id );

	public NavPageContribution? FindByPageType( Type? pageType )
		=> pageType is not null && _byType.TryGetValue( pageType, out NavPageContribution? spec ) ? spec : null;

	public Type? ResolvePageType( NavPageId id )
		=> _byId.GetValueOrDefault( id )?.PageType;

	public bool IsBlocked( NavPageContribution target, IPdmSessionContext session )
		=> ShellNavigationRules.IsBlockedBySession(
			target,
			isAuthenticated: session.Current.IsAuthenticated,
			isVersionMismatch: session.Current.VersionMismatchMessage is not null );

	public NavigationSlideAxis ChooseSlideDirection( NavPageId from, NavPageId to )
	{
		if( from == to )
			return NavigationSlideAxis.Up;
		NavPageContribution? fromSpec = FindById( from );
		NavPageContribution? toSpec = FindById( to );
		if( from == NavPageId.ProfileManager && toSpec is { RequiresActiveSession: true } )
			return NavigationSlideAxis.Left;
		if( fromSpec is not null && toSpec is not null )
			return toSpec.Order > fromSpec.Order ? NavigationSlideAxis.Up : NavigationSlideAxis.Down;
		return NavigationSlideAxis.Up;
	}

	public NavPageId? ResolveShortcut( int oneBasedIndex )
		=> ShellNavigationRules.ResolveShortcutPage( _pages, oneBasedIndex );

	public void PruneStaleBackStack( Frame navFrame, bool isSessionActive )
	{
		for( int i = navFrame.BackStack.Count - 1; i >= 0; i-- )
		{
			Type pageType = navFrame.BackStack[ i ].SourcePageType;
			bool isNotLoggedIn = pageType == typeof( NotLoggedInView );
			NavPageContribution? spec = FindByPageType( pageType );
			if( ShellNavigationRules.IsStaleBackStackPage( spec, isSessionActive, isNotLoggedIn ) )
				navFrame.BackStack.RemoveAt( i );
		}
	}
}
