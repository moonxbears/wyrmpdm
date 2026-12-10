namespace HackPDM.Tests.Client;

public sealed class ApplicationSettingsViewLayoutTests
{
	private static SettingsSectionContribution MakeSection( string id, string key, Type pageType, int order )
	{
		return new SettingsSectionContribution(
			id,
			key,
			key,
			"\uE713",
			ArgbColor.FromPacked( 0xFF_66C4C8 ),
			ArgbColor.FromPacked( 0xFF_157880 ),
			pageType,
			new SlotAnchor( Order: order ) );
	}

	[Fact]
	public void OrderSections_SortsByOrder_FiltersBlankKeys_AndDeduplicatesCaseInsensitively()
	{
		SettingsSectionContribution[] raw =
		[
			MakeSection( "settings.about", "About", typeof( string ), 40 ),
			MakeSection( "settings.blank", "   ", typeof( decimal ), 5 ),
			MakeSection( "settings.status", "Status", typeof( int ), 20 ),
			MakeSection( "settings.appearance", "Appearance", typeof( object ), 10 ),
			MakeSection( "settings.status.dup", "status", typeof( long ), 25 ),
			MakeSection( "settings.extra", "Diagnostics", typeof( double ), 20 ),
		];

		IReadOnlyList<SettingsSectionContribution> ordered = SettingsSectionNavigationRules.OrderSections( raw );

		Assert.Equal( 4, ordered.Count );
		Assert.Equal( "Appearance", ordered[ 0 ].SectionKey );
		Assert.Equal( "Status", ordered[ 1 ].SectionKey );
		Assert.Equal( "Diagnostics", ordered[ 2 ].SectionKey );
		Assert.Equal( "About", ordered[ 3 ].SectionKey );
	}

	[Theory]
	[InlineData( "Appearance", 0 )]
	[InlineData( "status", 1 )]
	[InlineData( "  ABOUT  ", 2 )]
	[InlineData( "Unknown", -1 )]
	[InlineData( "", -1 )]
	[InlineData( "   ", -1 )]
	[InlineData( null, -1 )]
	public void FindSectionIndex_MatchesTrimmedCaseInsensitively( string? key, int expectedIndex )
	{
		IReadOnlyList<SettingsSectionContribution> sections =
		[
			MakeSection( "settings.appearance", "Appearance", typeof( object ), 10 ),
			MakeSection( "settings.status", "Status", typeof( int ), 20 ),
			MakeSection( "settings.about", "About", typeof( string ), 40 ),
		];

		int index = SettingsSectionNavigationRules.FindSectionIndex( sections, key );

		Assert.Equal( expectedIndex, index );
	}

	[Fact]
	public void ResolveTargetSectionIndex_HandlesEmptyInitialCurrentMatchedAndFallback()
	{
		IReadOnlyList<SettingsSectionContribution> empty = [];
		Assert.Equal( -1, SettingsSectionNavigationRules.ResolveTargetSectionIndex( empty, "About", -1 ) );
		Assert.Equal( -1, SettingsSectionNavigationRules.ResolveTargetSectionIndex( empty, null, 0 ) );

		IReadOnlyList<SettingsSectionContribution> sections =
		[
			MakeSection( "settings.appearance", "Appearance", typeof( object ), 10 ),
			MakeSection( "settings.status", "Status", typeof( int ), 20 ),
			MakeSection( "settings.about", "About", typeof( string ), 40 ),
		];

		// Initial open without request selects first tab
		Assert.Equal( 0, SettingsSectionNavigationRules.ResolveTargetSectionIndex( sections, null, -1 ) );
		// Already on a valid tab without request preserves current tab
		Assert.Equal( 2, SettingsSectionNavigationRules.ResolveTargetSectionIndex( sections, null, 2 ) );
		// Out-of-range current index without request recovers to first tab
		Assert.Equal( 0, SettingsSectionNavigationRules.ResolveTargetSectionIndex( sections, null, 99 ) );
		// Explicit request selects matching section (case-insensitive)
		Assert.Equal( 1, SettingsSectionNavigationRules.ResolveTargetSectionIndex( sections, "STATUS", 0 ) );
		// Explicit unknown request falls back to first section so content frame is never blank
		Assert.Equal( 0, SettingsSectionNavigationRules.ResolveTargetSectionIndex( sections, "NonExistent", 2 ) );
	}

	[Theory]
	[InlineData( -1, 0, SettingsSlideDirection.None )]
	[InlineData( -1, 2, SettingsSlideDirection.None )]
	[InlineData( 0, 0, SettingsSlideDirection.None )]
	[InlineData( 1, -1, SettingsSlideDirection.None )]
	[InlineData( 0, 1, SettingsSlideDirection.Left )]
	[InlineData( 0, 2, SettingsSlideDirection.Left )]
	[InlineData( 2, 1, SettingsSlideDirection.Right )]
	[InlineData( 2, 0, SettingsSlideDirection.Right )]
	public void ComputeSlideDirection_ReturnsExpectedDirectionForTabTransitions(
		int currentIndex,
		int targetIndex,
		SettingsSlideDirection expected )
	{
		SettingsSlideDirection actual = SettingsSectionNavigationRules.ComputeSlideDirection( currentIndex, targetIndex );
		Assert.Equal( expected, actual );
	}

	[Fact]
	public void ShouldNavigateFrame_SkipsSamePageAndNullTarget()
	{
		Assert.True( SettingsSectionNavigationRules.ShouldNavigateFrame( null, typeof( string ) ) );
		Assert.True( SettingsSectionNavigationRules.ShouldNavigateFrame( typeof( int ), typeof( string ) ) );
		Assert.False( SettingsSectionNavigationRules.ShouldNavigateFrame( typeof( string ), typeof( string ) ) );
		Assert.False( SettingsSectionNavigationRules.ShouldNavigateFrame( typeof( string ), null ) );
	}
}