using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Characterization;

/// <summary>Golden values for the Odoo search domain the search window sends over the wire.</summary>
[Collection( SharedStateCollection.Name )]
public class EntrySearchDomainTests
{
	private static EntrySearchQuery Query(
		string fileName = "", string comparer = "ilike", bool mine = false, bool deleted = false, bool localOnly = false )
		=> new( fileName, comparer, mine, deleted, localOnly, MaxResults: 100, Properties: [] );

	private static object?[] Term( string field, string op, object? val ) => [ field, op, val ];
	private static async Task<object?[]> DomainOf( EntrySearchQuery query )
		=> [ .. ( await QuerySearch.BuildDomainWithStatusAsync( query ) ).Domain.ToRpc() ];

	[Fact]
	public async Task EmptyQuery_ExcludesDeletedEntriesAndDirectories()
		=> Assert.Equal( [ Term( "deleted", "=", false ), Term( "dir_id.deleted", "=", false ) ], await DomainOf( Query() ) );

	[Fact]
	public async Task Name_UsesChosenComparer()
		=> Assert.Equal(
			[ Term( "name", "ilike", "brack" ), Term( "deleted", "=", false ), Term( "dir_id.deleted", "=", false ) ],
			await DomainOf( Query( "brack" ) ) );

	[Fact]
	public async Task AllRemoteFilters_InOrder()
		=> Assert.Equal(
			[
				Term( "name", "=", "bracket.txt" ),
				Term( "checkout_user", "=", OdooDefaults.Instance.OdooId ),
				Term( "deleted", "=", true ),
			],
			await DomainOf( Query( "bracket.txt", "=", mine: true, deleted: true ) ) );

	[Fact]
	public async Task LocalOnly_IgnoresRemoteFilters()
		=> Assert.Equal(
			[ Term( "name", "ilike", "x" ) ],
			await DomainOf( Query( "x", mine: true, deleted: true, localOnly: true ) ) );

	[Fact]
	public void TreeSegmentsBelowRoot_Remote_SplitsCompleteName()
	{
		SearchRow row = new() { Id = 42, Name = "bracket.txt", Directory = "root / Projects / Parts" };
		Assert.Equal( [ "Projects", "Parts" ], new QuerySearch().TreeSegmentsBelowRoot( row ) );
	}

	[Fact]
	public void TreeSegmentsBelowRoot_Local_IsRelativeToWorkingFolder()
	{
		using PwaScope pwa = new();
		QuerySearch service = new();
		Assert.Equal( [ "Projects", "Parts" ],
			service.TreeSegmentsBelowRoot( new SearchRow { Directory = Path.Combine( pwa.Absolute, "Projects", "Parts" ) } ) );
		Assert.Empty( service.TreeSegmentsBelowRoot( new SearchRow { Directory = pwa.Absolute } ) );
	}

	[Fact]
	public void TreeSegmentsBelowRoot_RemoteSlashAndBackslash_MatchesPwaPaths()
	{
		QuerySearch service = new();
		foreach( string remotePath in new[] { "root / Sub / Nested", "root/Sub/Nested", @"root\Sub\Nested", "root", "" } )
		{
			SearchRow row = new() { Id = 77, Name = "part.sldprt", Directory = remotePath };
			Assert.Equal( PwaPaths.SegmentsBelowRoot( remotePath ), service.TreeSegmentsBelowRoot( row ) );
		}
	}

	[Fact]
	public void TryBuildPropertyFilterTerm_NormalizesDateAndRejectsInvalidTypedValues()
	{
		OdooDefaults.Instance.Lookups = TestKit.PropCache(
			( 1, "Mass", "number" ), ( 2, "Approved", "yesno" ), ( 3, "ReleasedOn", "date" ), ( 4, "Material", "text" ) );

		Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 3, Value = " 12/31/2026 " },
			out string dateField, out object? dateVal, out string? dateErr ) );
		Assert.Equal( nameof( HpVersionProperty.date_value ), dateField );
		Assert.Equal( "2026-12-31 00:00:00", dateVal );
		Assert.Null( dateErr );

		Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 3, Value = "2026-07-04 15:30:45" },
			out _, out object? dtVal, out _ ) );
		Assert.Equal( "2026-07-04 15:30:45", dtVal );

		static void AssertFails( int propId, string? val, string expectedErr )
		{
			Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
				new SearchPropertiesRow { ID = propId, Value = val }, out _, out object? outVal, out string? err ) );
			Assert.Null( outVal );
			Assert.Contains( expectedErr, err );
		}

		foreach( string? badDate in new[] { null, "", "   ", "31/12/2026", "not-a-date" } )
			AssertFails( 3, badDate, "valid date" );
		AssertFails( 1, "NaN", "valid number" );
		AssertFails( 2, "perhaps", "true/false" );
	}

	[Fact]
	public void TryBuildPropertyFilterTerm_HandlesUnsetEmptyValue_InNotInLists_AndRejectsHierarchyOps()
	{
		OdooDefaults.Instance.Lookups = TestKit.PropCache(
			( 1, "Mass", "number" ), ( 2, "Approved", "yesno" ), ( 3, "ReleasedOn", "date" ), ( 4, "Material", "text" ) );

		foreach( int propId in new[] { 1, 2, 3, 4 } )
		{
			Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
				new SearchPropertiesRow { ID = propId, Comparer = Operators.Unset, Value = "" },
				out _, out object? unsetVal, out string? unsetErr ) );
			Assert.Equal( false, unsetVal );
			Assert.Null( unsetErr );
		}

		Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 4, Comparer = Operators.In, Value = "Steel, Aluminum, " },
			out string textField, out object? textVals, out string? textErr ) );
		Assert.Equal( nameof( HpVersionProperty.text_value ), textField );
		Assert.Equal<string>( [ "Steel", "Aluminum" ], Assert.IsType<string[]>( textVals ) );
		Assert.Null( textErr );

		Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 1, Comparer = Operators.NotIn, Value = "1.5, 2.5" },
			out string numField, out object? numVals, out string? numErr ) );
		Assert.Equal( nameof( HpVersionProperty.number_value ), numField );
		Assert.Equal<object>( [ 1.5d, 2.5d ], Assert.IsType<List<object>>( numVals ) );
		Assert.Null( numErr );

		Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 4, Comparer = Operators.In, Value = " , " },
			out _, out _, out string? emptyListErr ) );
		Assert.Contains( "comma-separated", emptyListErr );

		Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 4, Comparer = Operators.ChildOf, Value = "Steel" },
			out _, out _, out string? childOfErr ) );
		Assert.Contains( "not supported", childOfErr );
	}

	[Fact]
	public async Task AllVersions_PropertySearch_FiltersByEntryId_InsteadOfLatestVersionId()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersionProperty.ModelName, "search_read",
				OdooRows.PropHit( 1, verId: 101, entryId: 50, entryName: "part.sldprt" ) )
			.Host()
			.WithProperties( ( 4, "Material", "text" ) );

		SearchPropertiesRow prop = new() { ID = 4, Name = "Material", Comparer = Operators.Equal, Value = "Steel" };

		(OdooDomain latestDomain, bool latestImpossible) = await QuerySearch.BuildDomainWithStatusAsync(
			new EntrySearchQuery( "", "ilike", false, false, false, 100, [ prop ], AllVersions: false ) );
		Assert.False( latestImpossible );
		object?[] latestTerm = (object?[])latestDomain.ToRpc()[ ^1 ]!;
		Assert.Equal( nameof( HpEntry.latest_version_id ), latestTerm[ 0 ] );
		Assert.Equal<int>( [ 101 ], Assert.IsType<int[]>( latestTerm[ 2 ] ) );

		(OdooDomain allDomain, bool allImpossible) = await QuerySearch.BuildDomainWithStatusAsync(
			new EntrySearchQuery( "", "ilike", false, false, false, 100, [ prop ], AllVersions: true ) );
		Assert.False( allImpossible );
		object?[] allTerm = (object?[])allDomain.ToRpc()[ ^1 ]!;
		Assert.Equal( nameof( HpEntry.id ), allTerm[ 0 ] );
		Assert.Equal<int>( [ 50 ], Assert.IsType<int[]>( allTerm[ 2 ] ) );
	}

	[Fact]
	public async Task LocalOnlySearch_SkipsFilteredNames_ChecksActiveRemoteEntries_AndHonorsOperationLock()
	{
		string? observedDomain = null;
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "search_read", call =>
			{
				observedDomain = call.DomainJson;
				return Array.Empty<object>();
			} )
			.Host()
			.WithLookups( new OdooLookupCache { EntryFilterPatterns = [ @"^~\$" ] } );

		host.WriteVaultText( "kept.sldprt", "ok" );
		host.WriteVaultText( "~$temp.sldprt", "ignored" );

		PdmOperationLock opLock = new();
		QuerySearch search = new( opLock );
		EntrySearchQuery localQuery = new( "", "ilike", false, false, LocalOnly: true, MaxResults: 50, Properties: [] );

		Result<List<SearchRow>> rows = await search.SearchWithStatusAsync( localQuery );
		Assert.True( rows.Ok );
		SearchRow kept = Assert.Single( rows.Value! );
		Assert.Equal( "kept.sldprt", kept.Name );
		Assert.NotNull( observedDomain );
		Assert.Contains( "\"deleted\",\"=\",false", observedDomain );

		await using( await TestKit.HoldLockAsync( opLock, "Commit" ) )
		{
			await Assert.ThrowsAsync<PdmOperationInProgressException>(
				() => search.SearchWithStatusAsync( localQuery ) );
		}
	}

	[Fact]
	public void PresentLocally_FiltersServerRowsToExistingVaultFiles()
	{
		using PwaScope pwa = new( create: true );
		Directory.CreateDirectory( Path.Combine( pwa.Absolute, "Parts" ) );
		File.WriteAllText( Path.Combine( pwa.Absolute, "Parts", "present.sldprt" ), "data" );

		OdooRow[] serverRows =
		[
			new() { [ nameof( HpEntry.id ) ] = 1, [ nameof( HpEntry.name ) ] = "present.sldprt", [ "directory_complete_name" ] = "root / Parts" },
			new() { [ nameof( HpEntry.id ) ] = 2, [ nameof( HpEntry.name ) ] = "remote_only.sldprt", [ "directory_complete_name" ] = "root / Parts" },
		];

		SearchRow onlyPresent = Assert.Single( QuerySearch.ShapeServerRows( serverRows, maxResults: 50, presentLocally: true ) );
		Assert.Equal( 1, onlyPresent.Id );
		Assert.Equal( "present.sldprt", onlyPresent.Name );
	}
}
