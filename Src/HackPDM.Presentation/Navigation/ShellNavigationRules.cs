namespace HackPDM.Presentation.Navigation;

/// <summary>Action to perform when navigating to a page that is already active in the shell frame.</summary>
public enum SamePageNavigationAction
{
	None,
	RefreshNotLoggedIn,
	ApplyPendingSettingsSection,
}

/// <summary>Pure-C# shell navigation authorization, back-stack pruning, and shortcut resolution rules.</summary>
public static class ShellNavigationRules
{
	public static bool IsBlockedBySession( NavPageContribution target, bool isAuthenticated, bool isVersionMismatch )
		=> ( isVersionMismatch && !target.AllowOnVersionMismatch )
		|| ( !isAuthenticated && target.RequiresActiveSession );

	public static bool IsStaleBackStackPage( NavPageContribution? spec, bool isSessionActive, bool isNotLoggedInPage )
		=> isSessionActive ? isNotLoggedInPage : spec?.RequiresActiveSession == true;

	public static NavPageId? ResolveShortcutPage( IReadOnlyList<NavPageContribution> orderedPages, int oneBasedIndex )
		=> oneBasedIndex >= 1 && oneBasedIndex <= orderedPages.Count
			? orderedPages[ oneBasedIndex - 1 ].PageId
			: null;

	public static SamePageNavigationAction ResolveSamePageAction(
		bool isNotLoggedInPage,
		bool isSettingsPage,
		bool hasPendingSettingsSection )
	{
		if( isNotLoggedInPage )
			return SamePageNavigationAction.RefreshNotLoggedIn;
		if( isSettingsPage && hasPendingSettingsSection )
			return SamePageNavigationAction.ApplyPendingSettingsSection;
		return SamePageNavigationAction.None;
	}
}
