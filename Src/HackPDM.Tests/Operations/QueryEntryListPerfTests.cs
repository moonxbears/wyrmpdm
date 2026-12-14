using HackPDM.Core.Pdm;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class QueryEntryListPerfTests
{
	[Fact]
	public async Task LoadAsync_SkipsCheckoutNodeRpc_WhenGetEntriesIncludesCheckoutNode()
	{
		OdooLookupCache lookups = new()
		{
			MyNode = new HpNode { id = 5, name = "pc-a" },
			HpNodes = [ new HpNode { id = 5, name = "pc-a" }, new HpNode { id = 9, name = "pc-b" } ],
			IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "alice" } },
			HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
		};

		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_entries", _ => new Dictionary<string, object?>
			{
				[ "11" ] = new
				{
					id = 11,
					type = "txt",
					checkout = 10,
					checkout_node = new object[] { 9, "pc-b" },
					fullname = @"root\checked_other.txt",
					size = 3,
					latest = 101,
					release = 0,
					latest_checksum = "aaaa",
					deleted = false,
				},
				[ "12" ] = new
				{
					id = 12,
					type = "txt",
					checkout = 0,
					checkout_node = false,
					fullname = @"root\clean.txt",
					size = 3,
					latest = 102,
					release = 0,
					latest_checksum = "bbbb",
					deleted = false,
				},
			} )
			.On( HpEntry.ModelName, "search_read", _ => Array.Empty<object>() )
			.Host()
			.WithLookups( lookups );

		QueryEntryList query = new();
		EntryListResult result = await query.LoadAsync(
			1, "root", includeDeleted: false, filterUnknownTypes: false, progress: null, CancellationToken.None );

		Assert.DoesNotContain( host.Calls, static c => c.Is( HpEntry.ModelName, "search_read" ) );
		Assert.Equal( 2, result.Rows.Count );

		EntryRow otherRow = Assert.Single( result.Rows, static r => r.Id == 11 );
		Assert.True( otherRow.IsCheckedOutByMeOnOtherNode );
		Assert.Equal( 9, otherRow.CheckoutNodeId );
		Assert.Equal( "pc-b", otherRow.CheckoutNodeName );

		EntryRow cleanRow = Assert.Single( result.Rows, static r => r.Id == 12 );
		Assert.False( cleanRow.IsCheckedOutByMeOnOtherNode );
		Assert.Null( cleanRow.CheckoutNodeId );
	}

	[Fact]
	public async Task LoadAsync_FallsBackToCheckoutNodeRpc_WhenGetEntriesOmitsCheckoutNode()
	{
		OdooLookupCache lookups = new()
		{
			MyNode = new HpNode { id = 5, name = "pc-a" },
			HpNodes = [ new HpNode { id = 5, name = "pc-a" }, new HpNode { id = 9, name = "pc-b" } ],
			IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "alice" } },
			HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
		};

		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_entries", _ => new Dictionary<string, object?>
			{
				[ "21" ] = OdooRows.GetEntriesItem( 21, "txt", @"root\legacy.txt", 3, 201, "cccc", checkout: 10 ),
			} )
			.OnRows( HpEntry.ModelName, "search_read", new { id = 21, checkout_node = OdooRows.M2O( 9, "pc-b" ) } )
			.Host()
			.WithLookups( lookups );

		QueryEntryList query = new();
		EntryListResult result = await query.LoadAsync(
			1, "root", includeDeleted: false, filterUnknownTypes: false, progress: null, CancellationToken.None );

		Assert.Contains( host.Calls, static c => c.Is( HpEntry.ModelName, "search_read" ) );
		EntryRow row = Assert.Single( result.Rows );
		Assert.True( row.IsCheckedOutByMeOnOtherNode );
		Assert.Equal( 9, row.CheckoutNodeId );
		Assert.Equal( "pc-b", row.CheckoutNodeName );
	}

	[Fact]
	public async Task OdooLookupCache_IdToNode_ResolvesO1InShapeRemoteRowAndFetchCheckoutNodes()
	{
		HpNode nodeA = new() { id = 5, name = "pc-a" };
		HpNode nodeB = new() { id = 12, name = "workstation-12" };
		OdooLookupCache lookups = new()
		{
			MyNode = nodeA,
			HpNodes = [ nodeA, nodeB ],
			IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "alice" } },
		};

		Assert.True( lookups.IdToNode.TryGetValue( 12, out HpNode? cachedNode ) );
		Assert.Same( nodeB, cachedNode );

		OdooDefaults defaults = new() { OdooId = 10, Lookups = lookups };
		RemoteEntryDto entry = new(
			"part.sldprt", 41, "sldprt", CheckoutUserId: 10, null, @"root\part.sldprt",
			128, 301, null, "deadbeef", DateTime.UtcNow, Deleted: false,
			CheckoutNodeId: 12, CheckoutNodeName: null );

		EntryRow row = QueryEntryList.ShapeRemoteRow( entry, local: null, defaults, directoryId: 1 );
		Assert.True( row.IsCheckedOutByMeOnOtherNode );
		Assert.Equal( 12, row.CheckoutNodeId );
		Assert.Equal( "workstation-12", row.CheckoutNodeName );

		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read", new { id = 41, checkout_node = 12 } )
			.Host()
			.WithLookups( lookups );

		Dictionary<int, (int? NodeId, string? NodeName)> resolvedMap =
			await OdooVersionQueries.FetchCheckoutNodesByEntryIdsAsync( [ 41 ], CancellationToken.None );

		Assert.True( resolvedMap.TryGetValue( 41, out (int? NodeId, string? NodeName) pair ) );
		Assert.Equal( 12, pair.NodeId );
		Assert.Equal( "workstation-12", pair.NodeName );
	}

	[Fact]
	public void OdooLookupCache_TryResolveTypeAndCategory_SinglePassAndShapeLocalRow()
	{
		HpCategory creoCat = new() { id = 11, name = "Creo" };
		HpCategory swCat = new() { id = 12, name = "SolidWorks" };
		HpCategory docCat = new() { id = 13, name = "Docs" };
		HpType creoType = new() { id = 1, file_ext = "prt", type_regex = @"\.prt\.\d+$", cat_id = 11 };
		HpType swType = new() { id = 2, file_ext = "sldprt", cat_id = 12 };

		OdooLookupCache lookups = new()
		{
			HpTypes = [ creoType, swType ],
			HpCategories = [ creoCat, swCat, docCat ],
			IdToCategory = new() { [ 11 ] = creoCat, [ 12 ] = swCat, [ 13 ] = docCat },
			ExtToType = new( StringComparer.OrdinalIgnoreCase ) { [ ".sldprt" ] = swType },
			ExtToCat = new( StringComparer.OrdinalIgnoreCase ) { [ ".md" ] = docCat },
		};

		Assert.True( lookups.TryResolveTypeAndCategory( @"sub\housing.prt.4", out HpType? regexType, out HpCategory? regexCat ) );
		Assert.Same( creoType, regexType );
		Assert.Same( creoCat, regexCat );

		Assert.True( lookups.TryResolveTypeAndCategory( "bracket.SLDPRT", out HpType? extType, out HpCategory? extCat ) );
		Assert.Same( swType, extType );
		Assert.Same( swCat, extCat );

		Assert.False( lookups.TryResolveTypeAndCategory( "readme.md", out HpType? docType, out HpCategory? docCatResolved ) );
		Assert.Null( docType );
		Assert.Same( docCat, docCatResolved );
		Assert.True( lookups.TryResolveCategory( "readme.md", out HpCategory? resolvedOnlyCat ) );
		Assert.Same( docCat, resolvedOnlyCat );

		OdooDefaults defaults = new() { Lookups = lookups };
		HackFile localCad = new( "housing.prt.4", @"C:\Vault\housing.prt.4", "4", fileSize: 512 );
		EntryRow? shaped = QueryEntryList.ShapeLocalRow( localCad, filterUnknownTypes: true, defaults, directoryId: 7 );
		Assert.NotNull( shaped );
		Assert.Equal( "prt", shaped!.Type );
		Assert.Same( creoCat, shaped.Category );
	}

	[Fact]
	public void QueryTree_LocalTreePathSet_AndShape_DiscoversNestedLocalDirectories()
	{
		using TempDir root = new( "treetest" );
		root.SubDir( "Assemblies", "SubA" );
		root.SubDir( "Drawings" );

		(HashSet<string> paths, bool rootExists) = QueryTree.LocalTreePathSet( root.Path, "root", CancellationToken.None );
		Assert.True( rootExists );
		Assert.Contains( @"root\Assemblies", paths );
		Assert.Contains( @"root\Assemblies\SubA", paths );
		Assert.Contains( @"root\Drawings", paths );

		SubdirectoryDto remote = new( 1, "root", [ new SubdirectoryDto( 2, "Assemblies", [], [], IsDeleted: false ) ], [], IsDeleted: false );
		DirectoryNode tree = QueryTree.Shape( remote, "root", paths, rootExists );

		DirectoryNode? assemblies = tree.FindBySegments( [ "Assemblies" ] );
		Assert.NotNull( assemblies );
		Assert.True( assemblies!.ExistsLocally );

		DirectoryNode? subA = tree.FindBySegments( [ "Assemblies", "SubA" ] );
		Assert.NotNull( subA );
		Assert.True( subA!.ExistsLocally );
		Assert.False( subA.IsRemote );

		DirectoryNode? drawings = tree.FindBySegments( [ "Drawings" ] );
		Assert.NotNull( drawings );
		Assert.True( drawings!.ExistsLocally );
	}

	[Fact]
	public void FileManagerState_CachesMultipleFolders_EvictsLruWithMruPromotion_AndRespectsMaxCachedEntries()
	{
		FileManagerState state = new();
		for( int i = 0; i < FileManagerState.MaxCachedFolders; i++ ) {
			state.RememberEntries( $@"root\Folder{i:D2}", includeDeleted: false, MakeEntryResult( $"f{i}.txt" ) );
		}

		// Touch Folder00 so Folder01 becomes LRU before adding a 17th folder
		Assert.True( state.TryGetEntries( @"root\Folder00", includeDeleted: false, out _ ) );
		state.RememberEntries( @"root\Folder16", includeDeleted: false, MakeEntryResult( "f16.txt" ) );

		Assert.True( state.TryGetEntries( @"root\Folder00", includeDeleted: false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\Folder01", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetEntries( @"root\Folder02", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetEntries( @"root\Folder16", includeDeleted: false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\Folder16", includeDeleted: true, out _ ) );

		List<EntryRow> hugeRows = new( FileManagerState.MaxCachedEntries + 1 );
		for( int i = 0; i < FileManagerState.MaxCachedEntries + 1; i++ ) {
			hugeRows.Add( new EntryRow { Name = $"row{i}.txt" } );
		}
		state.RememberEntries( @"root\Folder16", includeDeleted: false, new EntryListResult( hugeRows, hugeRows.Count, 0, 0 ) );
		Assert.False( state.TryGetEntries( @"root\Folder16", includeDeleted: false, out _ ) );
	}

	[Fact]
	public void FileManagerState_MarkStaleAndReset_ClearMultiFolderEntriesCache()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\A", includeDeleted: false, MakeEntryResult( "a.txt" ) );
		state.RememberEntries( @"root\B", includeDeleted: false, MakeEntryResult( "b.txt" ) );

		state.MarkStale( FileManagerRefresh.Tree );
		Assert.True( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );

		state.MarkStale( FileManagerRefresh.Entries );
		Assert.False( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );

		state.RememberEntries( @"root\A", includeDeleted: false, MakeEntryResult( "a.txt" ) );
		state.RememberEntries( @"root\B", includeDeleted: false, MakeEntryResult( "b.txt" ) );
		state.Reset();

		Assert.False( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );
	}

	[Fact]
	public void FileManagerState_LocalFilesChanged_InvalidatesMatchingCachedFolders_AndPreservesLiveActiveFolder()
	{
		using ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
		};

		FileManagerState state = new();
		state.RememberEntries( @"root\A", includeDeleted: false, MakeEntryResult( "a.txt" ) );
		state.RememberEntries( @"root\B", includeDeleted: false, MakeEntryResult( "b.txt" ) );
		state.SelectedPath = @"root\B";

		string changedInA = Path.Combine( env.Vault, "A", "part.sldprt" );
		string changedInB = Path.Combine( env.Vault, "B", "asm.sldasm" );

		// File change in cached background folder A evicts A while leaving active B clean
		state.LocalFilesChanged( [ new LocalFileChange( changedInA, LocalChangeKind.Updated ) ] );
		Assert.False( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );
		Assert.Equal( FileManagerRefresh.None, state.Stale );

		// While LivePages > 0, background cached folders affected by changes are still evicted,
		// while active B stays preserved without marking Stale
		state.RememberEntries( @"root\A", includeDeleted: false, MakeEntryResult( "a.txt" ) );
		state.SelectedPath = @"root\B";
		state.LivePages = 1;
		state.LocalFilesChanged(
		[
			new LocalFileChange( changedInA, LocalChangeKind.Updated ),
			new LocalFileChange( changedInB, LocalChangeKind.Updated ),
		] );
		Assert.Equal( FileManagerRefresh.None, state.Stale );
		Assert.False( state.TryGetEntries( @"root\A", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );

		// When LivePages == 0, change in active B marks Entries stale and invalidates cache
		state.LivePages = 0;
		state.LocalFilesChanged( [ new LocalFileChange( changedInB, LocalChangeKind.Updated ) ] );
		Assert.True( ( state.Stale & FileManagerRefresh.Entries ) != 0 );
		Assert.False( state.TryGetEntries( @"root\B", includeDeleted: false, out _ ) );
	}

	private static EntryListResult MakeEntryResult( string fileName )
		=> new( [ new EntryRow { Name = fileName } ], 1, 0, 0 );
}