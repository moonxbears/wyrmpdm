using System;
using System.Collections.Generic;

using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Navigation;

/// <summary>Action to perform when navigating to a page that is already active in the shell frame.</summary>
public enum SamePageNavigationAction
{
	None,
	RefreshNotLoggedIn,
	ApplyPendingSettingsSection,
}

/// <summary>Pure-C# shell navigation authorization, slot lookup, back-stack pruning, and shortcut resolution rules.</summary>
public static class ShellNavigationRules
{
	public static IReadOnlyList<NavPageContribution> GetOrderedPages( IUiSlotReader slots )
	{
		ArgumentNullException.ThrowIfNull( slots );
		return slots.Get<NavPageContribution>( UiSlotKeys.NavRailPages );
	}

	public static IReadOnlyList<NavRailItemContribution> GetRailItems( IUiSlotReader slots, string slotKey )
	{
		ArgumentNullException.ThrowIfNull( slots );
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		return slots.Get<NavRailItemContribution>( slotKey );
	}

	public static NavPageContribution? FindPageById( IReadOnlyList<NavPageContribution> pages, NavPageId pageId )
	{
		ArgumentNullException.ThrowIfNull( pages );
		for( int i = 0; i < pages.Count; i++ ) {
			if( pages[ i ].PageId == pageId ) {
				return pages[ i ];
			}
		}
		return null;
	}

	public static NavPageContribution? FindPageByType( IReadOnlyList<NavPageContribution> pages, Type? pageType )
	{
		ArgumentNullException.ThrowIfNull( pages );
		if( pageType is null ) {
			return null;
		}
		for( int i = 0; i < pages.Count; i++ ) {
			if( pages[ i ].PageType == pageType ) {
				return pages[ i ];
			}
		}
		return null;
	}

	public static bool IsBlockedBySession( NavPageContribution target, bool isAuthenticated, bool isVersionMismatch )
	{
		ArgumentNullException.ThrowIfNull( target );
		return ( isVersionMismatch && !target.AllowOnVersionMismatch )
			|| ( !isAuthenticated && target.RequiresActiveSession );
	}

	public static bool IsStaleBackStackPage( NavPageContribution? spec, bool isSessionActive, bool isNotLoggedInPage )
	{
		return isSessionActive ? isNotLoggedInPage : spec?.RequiresActiveSession == true;
	}

	public static NavPageId? ResolveShortcutPage( IReadOnlyList<NavPageContribution> orderedPages, int oneBasedIndex )
	{
		ArgumentNullException.ThrowIfNull( orderedPages );
		return oneBasedIndex >= 1 && oneBasedIndex <= orderedPages.Count
			? orderedPages[ oneBasedIndex - 1 ].PageId
			: null;
	}

	public static NavPageId? ResolveShortcutPage( IUiSlotReader slots, int oneBasedIndex )
	{
		return ResolveShortcutPage( GetOrderedPages( slots ), oneBasedIndex );
	}

	public static SamePageNavigationAction ResolveSamePageAction(
		bool isNotLoggedInPage,
		bool isSettingsPage,
		bool hasPendingSettingsSection )
	{
		if( isNotLoggedInPage ) {
			return SamePageNavigationAction.RefreshNotLoggedIn;
		}
		if( isSettingsPage && hasPendingSettingsSection ) {
			return SamePageNavigationAction.ApplyPendingSettingsSection;
		}
		return SamePageNavigationAction.None;
	}
}