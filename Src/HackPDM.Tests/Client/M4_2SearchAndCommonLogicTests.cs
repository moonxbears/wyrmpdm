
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
	public void OperatorFiltering_DropsRelationalOperatorsFiltersByTypeAndFormatsUnsetDistinctly()
	{
		IReadOnlyList<Operators> fileOps = SearchRules.GetFileNameOperators();
		Assert.Contains( Operators.ILike, fileOps );
		Assert.Contains( Operators.Equal, fileOps );
		Assert.DoesNotContain( Operators.ChildOf, fileOps );
		Assert.DoesNotContain( Operators.ParentOf, fileOps );
		Assert.DoesNotContain( Operators.Unset, fileOps );
		Assert.DoesNotContain( Operators.GreaterThan, fileOps );

		IReadOnlyList<Operators> textOps = SearchRules.GetPropertyOperators( "text" );
		IReadOnlyList<Operators> numOps = SearchRules.GetPropertyOperators( "number" );
		IReadOnlyList<Operators> dateOps = SearchRules.GetPropertyOperators( "date" );
		IReadOnlyList<Operators> yesNoOps = SearchRules.GetPropertyOperators( "yesno" );

		foreach( IReadOnlyList<Operators> list in new[] { textOps, numOps, dateOps, yesNoOps } )
		{
			Assert.DoesNotContain( Operators.ChildOf, list );
			Assert.DoesNotContain( Operators.ParentOf, list );
			Assert.Contains( Operators.Equal, list );
			Assert.Contains( Operators.NotEqual, list );
			Assert.Contains( Operators.Unset, list );
		}

		Assert.Contains( Operators.ILike, textOps );
		Assert.Contains( Operators.In, textOps );
		Assert.Contains( Operators.NotIn, textOps );
		Assert.DoesNotContain( Operators.GreaterThan, textOps );

		Assert.Contains( Operators.GreaterThan, numOps );
		Assert.Contains( Operators.In, numOps );
		Assert.DoesNotContain( Operators.ILike, numOps );

		Assert.Contains( Operators.LessThanOrEqual, dateOps );
		Assert.Contains( Operators.In, dateOps );
		Assert.DoesNotContain( Operators.ILike, dateOps );

		Assert.Equal( [ Operators.Equal, Operators.NotEqual, Operators.Unset ], yesNoOps );

		Assert.Equal( "=", SearchRules.FormatOperatorLabel( Operators.Equal ) );
		Assert.Equal( SearchRules.UnsetOperatorLabel, SearchRules.FormatOperatorLabel( Operators.Unset ) );
		Assert.NotEqual(
			SearchRules.FormatOperatorLabel( Operators.Equal ),
			SearchRules.FormatOperatorLabel( Operators.Unset ) );

		IReadOnlyList<OperatorsRow> textRows = SearchRules.GetPropertyOperatorRows( "text" );
		Assert.Equal( textRows.Count, textRows.Select( static r => r.Text ).Distinct( StringComparer.Ordinal ).Count() );
	}

	[Fact]
	public void ValidatePropertyFilter_HandlesUnsetEmptyValueInNotInListsAndRejectsDisallowedOperators()
	{
		SearchPropertiesRow prop = new() { ID = 7, Name = "Weight" };

		// Unset requires no value across all property types and normalizes to empty string
		Assert.False( SearchRules.OperatorRequiresValue( Operators.Unset ) );
		foreach( string propType in new[] { "text", "number", "date", "yesno" } )
		{
			Assert.True( SearchRules.ValidatePropertyFilter( prop, SearchRules.CreateOperatorRow( Operators.Unset ), "", propType ).IsValid );
			Assert.True( SearchRules.ValidatePropertyFilter( prop, SearchRules.CreateOperatorRow( Operators.Unset ), null, propType ).IsValid );
		}
		Assert.Equal( string.Empty, SearchRules.NormalizePropertyFilterValue( Operators.Unset, "ignored" ) );

		// ChildOf / ParentOf and mismatched operators are rejected
		Assert.False( SearchRules.ValidatePropertyFilter( prop, new OperatorsRow { Operator = Operators.ChildOf }, "1", "text" ).IsValid );
		Assert.False( SearchRules.ValidatePropertyFilter( prop, new OperatorsRow { Operator = Operators.ParentOf }, "1", "number" ).IsValid );
		Assert.False( SearchRules.ValidatePropertyFilter( prop, SearchRules.CreateOperatorRow( Operators.ILike ), "12", "number" ).IsValid );
		Assert.False( SearchRules.ValidatePropertyFilter( prop, SearchRules.CreateOperatorRow( Operators.GreaterThan ), "true", "yesno" ).IsValid );

		// In / NotIn split comma-separated values and validate each element by type
		OperatorsRow inOp = SearchRules.CreateOperatorRow( Operators.In );
		OperatorsRow notInOp = SearchRules.CreateOperatorRow( Operators.NotIn );
		Assert.Equal( [ "Steel", "Aluminum" ], SearchRules.SplitListValues( " Steel , , Aluminum " ) );
		Assert.Equal( "Steel, Aluminum", SearchRules.NormalizePropertyFilterValue( Operators.In, " Steel , , Aluminum " ) );
		Assert.False( SearchRules.ValidatePropertyFilter( prop, inOp, " , ", "text" ).IsValid );
		Assert.True( SearchRules.ValidatePropertyFilter( prop, inOp, "Steel, Aluminum", "text" ).IsValid );
		Assert.True( SearchRules.ValidatePropertyFilter( prop, inOp, "1, 2.5, -3", "number" ).IsValid );
		Assert.False( SearchRules.ValidatePropertyFilter( prop, notInOp, "1, bad, 3", "number" ).IsValid );
		Assert.True( SearchRules.ValidatePropertyFilter( prop, inOp, "2026-01-01, 2026-12-31", "date" ).IsValid );
		Assert.False( SearchRules.ValidatePropertyFilter( prop, notInOp, "2026-01-01, invalid", "date" ).IsValid );
	}

	[Fact]
	public void SearchQueryLogic_ParsesMaxResultsBuildsQueryFormatsStatusAndTracksSession()
	{
		Assert.True( SearchRules.TryParseMaxResults( "250", out int max ) );
		Assert.Equal( 250, max );
		Assert.False( SearchRules.TryParseMaxResults( "0", out _ ) );

		SearchPropertiesRow[] active = [ new SearchPropertiesRow { ID = 7, Comparer = Operators.Equal, Value = "12.5" } ];
		EntrySearchQuery localQuery = SearchRules.BuildQuery(
			"*.sldprt", "ilike", false, false, localOnly: true, 100, active, allVersions: true, presentLocally: true );
		Assert.Empty( localQuery.Properties );
		Assert.False( localQuery.AllVersions );
		Assert.False( localQuery.PresentLocally );

		EntrySearchQuery remoteQuery = SearchRules.BuildQuery(
			"bracket", "ilike", checkedOutMe: false, deletedRemotely: true, localOnly: false, 50, active,
			allVersions: true, presentLocally: true );
		Assert.Single( remoteQuery.Properties );
		Assert.True( remoteQuery.AllVersions );
		Assert.True( remoteQuery.PresentLocally );
		Assert.True( remoteQuery.DeletedRemotely );

		Assert.True( SearchRules.IsLocalOnlyEnabled( false, false, false, false ) );
		Assert.False( SearchRules.IsLocalOnlyEnabled( false, false, allVersions: true, presentLocally: false ) );
		Assert.False( SearchRules.IsLocalOnlyEnabled( false, false, allVersions: false, presentLocally: true ) );
		Assert.False( SearchRules.AreRemoteFiltersEnabled( localOnly: true ) );
		Assert.True( SearchRules.AreRemoteFiltersEnabled( localOnly: false ) );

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
