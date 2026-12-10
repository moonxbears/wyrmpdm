namespace HackPDM.Tests.Client;

public sealed class SettingsNavigationTests
{
	private sealed class RecordingNavigationService( Action<NavPageId>? onNavigate = null ) : INavigationService
	{
		public List<NavPageId> History { get; } = [];

		public void NavigateTo( NavPageId page )
		{
			History.Add( page );
			onNavigate?.Invoke( page );
		}
	}

	private static readonly IReadOnlyList<SettingsSectionContribution> LiteSections =
	[
		CreateSection( "settings.appearance.lite", "Appearance", typeof( object ), 10 ),
		CreateSection( "settings.status", "Status", typeof( int ), 20 ),
		CreateSection( "settings.about", "About", typeof( string ), 40 ),
	];

	private static SettingsSectionContribution CreateSection( string id, string key, Type pageType, int order )
	{
		return new SettingsSectionContribution(
			id,
			key,
			key,
			"\uE713",
			ArgbColor.FromPacked( 0xFF_AABBCC ),
			ArgbColor.FromPacked( 0xFF_334455 ),
			pageType,
			new SlotAnchor( Order: order ) );
	}

	private static NavPageContribution CreateNavPage(
		NavPageId id,
		int order,
		bool requiresActiveSession = false,
		bool allowOnVersionMismatch = false )
	{
		return new NavPageContribution(
			$"nav.{id.Value}",
			id,
			typeof( object ),
			id.Value,
			new SlotAnchor( Order: order ),
			$"{id.Value}RailItem",
			"\uE713",
			id.Value,
			id.Value,
			new NavIconColors(
				ArgbColor.FromPacked( 0xFF_AAAAAA ),
				ArgbColor.FromPacked( 0xFF_FFFFFF ),
				ArgbColor.FromPacked( 0xFF_444444 ),
				ArgbColor.FromPacked( 0xFF_000000 ) ),
			requiresActiveSession,
			allowOnVersionMismatch );
	}

	[Fact]
	public void OpenSettingsSection_QueuesSectionAndNavigatesToSettings_ConsumedOnce()
	{
		SettingsSectionNavigationState state = new();
		RecordingNavigationService navigation = new();
		ISettingsNavigationService service = new SettingsSectionNavigator( navigation, state );

		service.OpenSettingsSection( "About" );

		Assert.Single( navigation.History );
		Assert.Equal( NavPageId.Settings, navigation.History[ 0 ] );
		Assert.True( state.HasPendingSection );
		Assert.Equal( "About", state.PeekPendingSection() );
		Assert.Equal( "About", state.ConsumePendingSection() );
		Assert.False( state.HasPendingSection );
		Assert.Null( state.ConsumePendingSection() );
	}

	[Fact]
	public void OpenSettingsSection_WhenAlreadyOnSettingsPage_AppliesPendingSectionAndDoesNotLeak()
	{
		SettingsSectionNavigationState state = new();
		NavPageId activePage = NavPageId.FileManager;
		int activeSectionIndex = -1;

		void ApplyPendingOrInitial()
		{
			string? pending = state.ConsumePendingSection();
			activeSectionIndex = SettingsSectionNavigationRules.ResolveTargetSectionIndex(
				LiteSections,
				pending,
				activeSectionIndex );
		}

		RecordingNavigationService navigation = new( target =>
		{
			if( activePage == target )
			{
				SamePageNavigationAction action = ShellNavigationRules.ResolveSamePageAction(
					isNotLoggedInPage: false,
					isSettingsPage: target == NavPageId.Settings,
					hasPendingSettingsSection: state.HasPendingSection );
				if( action == SamePageNavigationAction.ApplyPendingSettingsSection )
					ApplyPendingOrInitial();
				return;
			}

			activePage = target;
			if( target == NavPageId.Settings )
			{
				activeSectionIndex = -1;
				ApplyPendingOrInitial();
			}
		} );

		ISettingsNavigationService service = new SettingsSectionNavigator( navigation, state );

		// 1. Navigate from FileManager directly to Status section
		service.OpenSettingsSection( "Status" );
		Assert.Equal( NavPageId.Settings, activePage );
		Assert.Equal( 1, activeSectionIndex );
		Assert.False( state.HasPendingSection );

		// 2. While ALREADY on Settings, request About section (same-page re-navigation bug regression test)
		service.OpenSettingsSection( "About" );
		Assert.Equal( NavPageId.Settings, activePage );
		Assert.Equal( 2, activeSectionIndex );
		Assert.False( state.HasPendingSection );

		// 3. Navigate away and return to Settings via rail with no pending request -> lands cleanly on default section 0
		navigation.NavigateTo( NavPageId.FileManager );
		Assert.False( state.HasPendingSection );
		navigation.NavigateTo( NavPageId.Settings );
		Assert.Equal( 0, activeSectionIndex );
	}

	[Fact]
	public void OpenSettingsSection_TrimsSectionKey_AndIgnoresBlankKeysWithoutBlockingNavigation()
	{
		SettingsSectionNavigationState state = new();
		RecordingNavigationService navigation = new();
		SettingsSectionNavigator service = new( navigation, state );

		service.OpenSettingsSection( "   " );
		Assert.Single( navigation.History );
		Assert.Equal( NavPageId.Settings, navigation.History[ 0 ] );
		Assert.False( state.HasPendingSection );

		service.OpenSettingsSection( "  About  " );
		Assert.Equal( 2, navigation.History.Count );
		Assert.True( state.HasPendingSection );
		Assert.Equal( "About", state.ConsumePendingSection() );
	}

	[Fact]
	public void NavigationState_RapidRequests_LastRequestWins_AndClearDropsPending()
	{
		SettingsSectionNavigationState state = new();

		Assert.True( state.RequestSection( "Status" ) );
		Assert.True( state.RequestSection( "About" ) );
		Assert.Equal( "About", state.PeekPendingSection() );

		state.ClearPendingSection();
		Assert.False( state.HasPendingSection );
		Assert.Null( state.ConsumePendingSection() );
		Assert.False( state.RequestSection( null ) );
		Assert.False( state.RequestSection( "\t  " ) );
	}

	[Theory]
	[InlineData( true, false, false, SamePageNavigationAction.RefreshNotLoggedIn )]
	[InlineData( true, true, true, SamePageNavigationAction.RefreshNotLoggedIn )]
	[InlineData( false, true, true, SamePageNavigationAction.ApplyPendingSettingsSection )]
	[InlineData( false, true, false, SamePageNavigationAction.None )]
	[InlineData( false, false, true, SamePageNavigationAction.None )]
	[InlineData( false, false, false, SamePageNavigationAction.None )]
	public void ResolveSamePageAction_RoutesNotLoggedInSettingsAndDefaultCorrectly(
		bool isNotLoggedInPage,
		bool isSettingsPage,
		bool hasPendingSettingsSection,
		SamePageNavigationAction expected )
	{
		SamePageNavigationAction actual = ShellNavigationRules.ResolveSamePageAction(
			isNotLoggedInPage,
			isSettingsPage,
			hasPendingSettingsSection );

		Assert.Equal( expected, actual );
	}

	[Fact]
	public void ShellNavigationRules_PreservesSessionGateBackStackPruningAndShortcutMapping()
	{
		NavPageContribution files = CreateNavPage( NavPageId.FileManager, 10, requiresActiveSession: true );
		NavPageContribution profiles = CreateNavPage( NavPageId.ProfileManager, 30, allowOnVersionMismatch: true );
		NavPageContribution settings = CreateNavPage( NavPageId.Settings, 100, allowOnVersionMismatch: true );
		IReadOnlyList<NavPageContribution> ordered = [ files, profiles, settings ];

		Assert.True( ShellNavigationRules.IsBlockedBySession( files, isAuthenticated: false, isVersionMismatch: false ) );
		Assert.True( ShellNavigationRules.IsBlockedBySession( files, isAuthenticated: true, isVersionMismatch: true ) );
		Assert.False( ShellNavigationRules.IsBlockedBySession( files, isAuthenticated: true, isVersionMismatch: false ) );
		Assert.False( ShellNavigationRules.IsBlockedBySession( settings, isAuthenticated: false, isVersionMismatch: true ) );

		Assert.True( ShellNavigationRules.IsStaleBackStackPage( null, isSessionActive: true, isNotLoggedInPage: true ) );
		Assert.True( ShellNavigationRules.IsStaleBackStackPage( files, isSessionActive: false, isNotLoggedInPage: false ) );
		Assert.False( ShellNavigationRules.IsStaleBackStackPage( settings, isSessionActive: false, isNotLoggedInPage: false ) );

		Assert.Equal( NavPageId.FileManager, ShellNavigationRules.ResolveShortcutPage( ordered, 1 ) );
		Assert.Equal( NavPageId.ProfileManager, ShellNavigationRules.ResolveShortcutPage( ordered, 2 ) );
		Assert.Equal( NavPageId.Settings, ShellNavigationRules.ResolveShortcutPage( ordered, 3 ) );
		Assert.Null( ShellNavigationRules.ResolveShortcutPage( ordered, 0 ) );
		Assert.Null( ShellNavigationRules.ResolveShortcutPage( ordered, 4 ) );
	}
}