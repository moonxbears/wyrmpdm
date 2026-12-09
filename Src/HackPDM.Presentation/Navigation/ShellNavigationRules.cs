namespace HackPDM.Presentation.Navigation;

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
}
