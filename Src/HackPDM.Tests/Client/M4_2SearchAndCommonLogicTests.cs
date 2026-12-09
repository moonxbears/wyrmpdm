
namespace HackPDM.Tests.Client;

public sealed class M4_2SearchAndCommonLogicTests
{
	[Theory]
	[InlineData( false, true, "1", "number", false )]
	[InlineData( true, false, "1", "number", false )]
	[InlineData( true, true, "abc", "number", false )]
	[InlineData( true, true, "NaN", "number", false )]
	[InlineData( true, true, "12.5", "number", true )]
	[InlineData( true, true, "maybe", "yesno", false )]
	[InlineData( true, true, "Yes", "yesno", true )]
	[InlineData( true, true, "0", "yesno", true )]
	[InlineData( true, true, "not-a-date", "date", false )]
	[InlineData( true, true, "2026-12-03", "date", true )]
	public void ValidatePropertyFilter_ValidatesTypedValues(
		bool hasProp, bool hasOp, string value, string propType, bool expectedValid )
		=> Assert.Equal( expectedValid, SearchRules.ValidatePropertyFilter(
			hasProp ? new SearchPropertiesRow { ID = 7, Name = "Weight" } : null,
			hasOp ? new OperatorsRow { Operator = Operators.Equal } : null,
			value, propType ).IsValid );

	[Fact]
	public void SearchQueryLogic_ParsesMaxResultsBuildsQueryFormatsStatusAndTracksSession()
	{
		Assert.True( SearchRules.TryParseMaxResults( "250", out int max ) );
		Assert.Equal( 250, max );
		Assert.False( SearchRules.TryParseMaxResults( "0", out _ ) );

		SearchPropertiesRow[] active = [ new SearchPropertiesRow { ID = 7, Comparer = Operators.Equal, Value = "12.5" } ];
		Assert.Empty( SearchRules.BuildQuery( "*.sldprt", "ilike", false, false, localOnly: true, 100, active ).Properties );

		Assert.Equal( "Search failed: RPC timeout", SearchRules.FormatSearchStatusText( Result<List<SearchRow>>.Fail( "RPC timeout" ) ) );
		Assert.Equal( "No matching files found.", SearchRules.FormatSearchStatusText( Result<List<SearchRow>>.Success( [] ) ) );
		Assert.Equal( "1 file found",
			SearchRules.FormatSearchStatusText( Result<List<SearchRow>>.Success( [ new() { Name = "a" } ] ) ) );

		object lookupsA = new();
		object lookupsB = new();
		Assert.False( SearchRules.HasSessionOrLookupsChanged( "u1@db1", "U1@DB1", lookupsA, lookupsA ) );
		Assert.True( SearchRules.HasSessionOrLookupsChanged( "u1@db1", "u2@db1", lookupsA, lookupsA ) );
		Assert.True( SearchRules.HasSessionOrLookupsChanged( "u1@db1", "u1@db1", lookupsA, lookupsB ) );
	}

	[Fact]
	public void EntrySelectionLogic_PlansShiftCtrlAndToggleSelectionsAccurately()
	{
		object[] items = [ "A", "B", "C", "D" ];
		var (shiftTarget, nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			items, currentSelected: [ "A" ], anchorIndex: 1, clickedIndex: 3, clickedItem: "D", ctrl: false, shift: true );
		Assert.Equal( 1, nextAnchor );
		Assert.Equal( [ "B", "C", "D" ], shiftTarget );

		var (ctrlTarget, _) = EntrySelectionRules.ComputeExtendedSelection(
			items, currentSelected: [ "A" ], anchorIndex: 1, clickedIndex: 2, clickedItem: "C",
			ctrl: true, shift: false, justAddedByControl: new HashSet<object> { "C" } );
		Assert.Equal( [ "A", "C" ], ctrlTarget );

		var (removed, changed, wasBefore) = EntrySelectionRules.ComputeToggleSelection( [ "A", "B" ], "B" );
		Assert.True( changed );
		Assert.True( wasBefore );
		Assert.Equal( [ "A" ], removed );
	}

	[Theory]
	[InlineData( new[] { "A", "B" }, new[] { "B", "A" }, true )]
	[InlineData( new[] { "A" }, new[] { "B" }, false )]
	[InlineData( new[] { "A", "B" }, new[] { "A", "A" }, false )]
	[InlineData( new[] { "A", "A" }, new[] { "A", "B" }, false )]
	[InlineData( new[] { "A", "A", "B" }, new[] { "B", "A", "A" }, true )]
	public void EntrySelectionLogic_SelectionMatches_ComparesMultisets( string[] left, string[] right, bool expected )
		=> Assert.Equal( expected, EntrySelectionRules.SelectionMatches( left, right ) );
}
