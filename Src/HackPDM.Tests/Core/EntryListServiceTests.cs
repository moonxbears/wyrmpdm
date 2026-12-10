using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public class EntryListServiceTests
{
	[Fact]
	public async Task LoadAsync_LocalOnlyDirectory_ListsAllFilesAndPrePopulatesLocalFile()
	{
		using PwaScope scope = new( create: true );
		string sub = Directory.CreateDirectory( Path.Combine( scope.Absolute, "LocalFolder" ) ).FullName;
		File.WriteAllText( Path.Combine( sub, "part.txt" ), "abc" );
		File.WriteAllText( Path.Combine( sub, ".hidden.txt" ), "hidden" );

		EntryListResult result = await new QueryEntryList().LoadAsync(
			null, @"root\LocalFolder", false, false, null, CancellationToken.None );

		Assert.Equal( 0, result.RemoteCount );
		Assert.Equal( 2, result.LocalOnlyCount );
		Assert.Equal( 0, result.LocalAndRemoteCount );
		Assert.Equal( [ ".hidden.txt", "part.txt" ],
			result.Rows.Select( r => r.Name ?? string.Empty ).Order( StringComparer.Ordinal ).ToArray() );
		Assert.All( result.Rows, row => Assert.True( row.LocalFile?.Exists is true ) );
	}

	[Fact]
	public async Task LoadAsync_WhenCancelled_ThrowsOperationCanceledException()
	{
		using PwaScope scope = new( create: true );
		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => new QueryEntryList().LoadAsync( null, "root", false, false, null, TestKit.Canceled ) );
	}

	[Fact]
	public void ShapeLocalRow_UsesTypeRegexForMultiPartExtensions_AndPopulatesDirectoryId()
	{
		OdooLookupCache previous = OdooDefaults.Instance.Lookups;
		try {
			HpCategory creoCat = new() { id = 11, name = "Creo" };
			HpType creoType = new() { id = 1, file_ext = "prt", type_regex = @"\.prt\.\d+$", cat_id = 11 };
			OdooDefaults defaults = new()
			{
				OdooId = 7,
				Lookups = new OdooLookupCache
				{
					RestrictTypes = true,
					HpTypes = [ creoType ],
					HpCategories = [ creoCat ],
					IdToCategory = new() { [ 11 ] = creoCat },
					EntryFilterPatterns = [ @"^~\$" ],
				},
			};
			OdooDefaults.Instance.Lookups = defaults.Lookups;

			EntryRow creoRow = QueryEntryList.ShapeLocalRow(
				new HackFile( "bracket.prt.25", null, ".25", fileSize: 120 ),
				filterUnknownTypes: false,
				defaults,
				directoryId: 42 );
			Assert.Equal( FileStatus.Lo, creoRow.Status );
			Assert.Equal( "prt", creoRow.Type );
			Assert.Equal( 42, creoRow.DirectoryId );
			Assert.Same( creoCat, creoRow.Category );

			defaults.Lookups = defaults.Lookups with { RestrictTypes = false };
			OdooDefaults.Instance.Lookups = defaults.Lookups;
			EntryRow ignoredRow = QueryEntryList.ShapeLocalRow(
				new HackFile( "~$temp.sldprt", null, ".sldprt", fileSize: 16 ),
				filterUnknownTypes: false,
				defaults,
				directoryId: 42 );
			Assert.Equal( FileStatus.If, ignoredRow.Status );
		} finally {
			OdooDefaults.Instance.Lookups = previous;
		}
	}

	[Fact]
	public void ShapeRemoteRow_WorkstationNodeLock_MarksOtherNodeAsCo_AndPopulatesCheckoutNodeAndDirectoryId()
	{
		OdooDefaults defaults = new()
		{
			OdooId = 7,
			Lookups = new OdooLookupCache
			{
				MyNode = new HpNode { id = 3, name = "MY-PC" },
				HpNodes = [ new HpNode { id = 3, name = "MY-PC" }, new HpNode { id = 9, name = "OTHER-PC" } ],
				IdToUser = new() { [ 7 ] = new HpUser { id = 7, name = "Alice" } },
			},
		};

		RemoteEntryDto sameNodeRemote = new(
			"same.sldprt", 10, "sldprt", CheckoutUserId: 7, null, @"root\same.sldprt",
			100, 101, null, "aaaa", DateTime.UtcNow, Deleted: false, CheckoutNodeId: 3, CheckoutNodeName: "MY-PC" );
		EntryRow sameRow = QueryEntryList.ShapeRemoteRow( sameNodeRemote, local: null, defaults, directoryId: 55 );
		Assert.Equal( FileStatus.Cm, sameRow.Status );
		Assert.False( sameRow.IsCheckedOutByMeOnOtherNode );
		Assert.Equal( 55, sameRow.DirectoryId );
		Assert.Equal( 3, sameRow.CheckoutNodeId );
		Assert.Equal( "MY-PC", sameRow.CheckoutNodeName );
		Assert.Equal( "Alice", sameRow.CheckoutText );

		RemoteEntryDto otherNodeRemote = new(
			"other.sldprt", 11, "sldprt", CheckoutUserId: 7, null, @"root\other.sldprt",
			100, 102, null, "bbbb", DateTime.UtcNow, Deleted: false, CheckoutNodeId: 9, CheckoutNodeName: null );
		EntryRow otherRow = QueryEntryList.ShapeRemoteRow( otherNodeRemote, local: null, defaults, directoryId: 55 );
		Assert.Equal( FileStatus.Co, otherRow.Status );
		Assert.True( otherRow.IsCheckedOutByMeOnOtherNode );
		Assert.Equal( 9, otherRow.CheckoutNodeId );
		Assert.Equal( "OTHER-PC", otherRow.CheckoutNodeName );
		Assert.Equal( "Checked out by you on OTHER-PC", otherRow.CheckoutText );
	}

	[Fact]
	public void ChecksumCache_UsesBoundedLruEviction_InsteadOfClearCliff()
	{
		using TempDir temp = new( "lru-cache" );
		FileInfo f1 = new( temp.WriteText( "a.txt", "alpha" ) );
		FileInfo f2 = new( temp.WriteText( "b.txt", "beta" ) );
		FileInfo f3 = new( temp.WriteText( "c.txt", "gamma" ) );
		FileInfo f4 = new( temp.WriteText( "d.txt", "delta" ) );

		QueryEntryList list = new( maxCachedChecksums: 3 );
		Assert.NotNull( list.GetOrComputeChecksum( f1 ) );
		Assert.NotNull( list.GetOrComputeChecksum( f2 ) );
		Assert.NotNull( list.GetOrComputeChecksum( f3 ) );
		Assert.Equal( 3, list.ChecksumCacheCount );

		// Touch f1 so f2 becomes the least-recently-used entry, then add f4
		Assert.NotNull( list.GetOrComputeChecksum( f1 ) );
		Assert.NotNull( list.GetOrComputeChecksum( f4 ) );
		Assert.Equal( 3, list.ChecksumCacheCount );
	}

	[Fact]
	public async Task QueryTree_AndPdmReadClient_HonorCustomRootName_AndPropagateIsDeleted()
	{
		SubdirectoryDto dto = new(
			Id: 5, Name: "", Directories:
			[
				new SubdirectoryDto( 10, "Active", [], [], IsDeleted: false ),
				new SubdirectoryDto( 11, "Archived", [], [], IsDeleted: true ),
			],
			Entries: [], IsDeleted: false );

		DirectoryNode shaped = QueryTree.Shape( dto, "Engineering", new HashSet<string>(), rootExists: true );
		Assert.Equal( "Engineering", shaped.Name );
		Assert.False( shaped.FindChild( "Active" )!.IsDeleted );
		Assert.True( shaped.FindChild( "Archived" )!.IsDeleted );

		DirectoryNode? filtered = shaped.Filter( "Arch" );
		Assert.NotNull( filtered );
		Assert.True( filtered!.FindChild( "Archived" )!.IsDeleted );

		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "search_read", _ => new object[]
			{
				new { id = 5, name = "Engineering", parent_id = false, deleted = false },
				new { id = 11, name = "Archived", parent_id = new object[] { 5, "Engineering" }, deleted = true },
			} )
			.Host()
			.WithRootDir( id: 5, name: "Engineering" );

		PdmReadClient client = new();
		PdmResult<DirectoryTreeNodeDto> res = await client.GetDirectoryTreeAsync( new DirectoryTreeQuery( IncludeDeleted: true ) );
		Assert.True( res.IsSuccess );
		Assert.Equal( "Engineering", res.Value!.Name );
		DirectoryTreeNodeDto child = Assert.Single( res.Value.Children );
		Assert.Equal( 11, child.Id );
		Assert.True( child.IsDeleted );
	}

	[Fact]
	public async Task QueryEntryDetails_PopulatesHistoryRelDate_AllVersionsParents_AndLocalChildren()
	{
		DateTime releaseStamp = new( 2026, 3, 15, 10, 30, 0 );
		List<string> requestedRelations = [];

		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "related_browse", call =>
			{
				string rel = call.Args[ 6 ].GetString() ?? "";
				requestedRelations.Add( rel );
				return rel switch
				{
					"version_ids" => (object[])[ new { id = 200, create_uid = OdooRows.M2O( 10, "Alice" ), file_size = 512 } ],
					"version_ids.parent_ids" =>
					[
						new { id = 301, name = "asm1.sldasm", directory_complete_name = "root / Assemblies" },
						new { id = 301, name = "asm1.sldasm", directory_complete_name = "root / Assemblies" },
						new { id = 302, name = "asm2.sldasm", directory_complete_name = "root / Assemblies" },
					],
					_ => Array.Empty<object>(),
				};
			} )
			.On( "hp.release", "search_read", _ => new object[]
			{
				new { id = 1, release_version_id = new object[] { 200, "v200" }, release_stamp = "2026-03-15 10:30:00" },
			} )
			.Host();

		QueryEntryDetails details = new();
		EntryRow remoteEntry = new() { Id = 10, LatestId = 200, Status = FileStatus.Ok };

		HistoryRow history = Assert.Single( await details.GetHistoryAsync( remoteEntry ) );
		Assert.Equal( 200, history.Version );
		Assert.Equal( releaseStamp, history.RelDate );

		List<ParentRow> allParents = await details.GetParentsAsync( remoteEntry, allVersions: true );
		Assert.Contains( "version_ids.parent_ids", requestedRelations );
		Assert.Equal( [ 302, 301 ], allParents.Select( static p => p.Version ).ToArray() );

		// Local CAD children scan for Lo entry using fake ISwDocumentReader
		string asmPath = host.WriteVaultText( "Assemblies/main.sldasm", "dummy" );
		string childPath = host.WriteVaultText( "Parts/bolt.sldprt", "dummy" );
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		try {
			SolidWorksUtil.DocMgr = new StubSwReader( [[ "bolt.sldprt", childPath ] ] );
			EntryRow localAsm = new()
			{
				Id = null,
				Name = "main.sldasm",
				FullName = asmPath,
				ReprType = EntryReprType.Local,
				Status = FileStatus.Lo,
			};
			ChildrenRow child = Assert.Single( await details.GetChildrenAsync( localAsm ) );
			Assert.Equal( "bolt.sldprt", child.Name );
			Assert.Equal( "Parts", child.BasePath );
		} finally {
			SolidWorksUtil.DocMgr = prevDocMgr;
		}
	}

	[Fact]
	public async Task PdmReadClient_ForceReloadLookups_UsesCachedAdmin_AndMapsEntryDtoDirectoryAndNode()
	{
		int hasGroupCalls = 0;
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpNode.ModelName, "search_read", new { id = 3, name = Environment.MachineName.ToLowerInvariant() } )
			.OnRows( HpDirectory.ModelName, "search_read", new { id = 1, name = "root", parent_id = false, deleted = false } )
			.OnRows( HpSetting.ModelName, "search_read",
				new { id = 1, name = PdmConstants.RestrictTypesKey, type = "bool", bool_value = true },
				new { id = 2, name = PdmConstants.RestrictPropKey, type = "bool", bool_value = false } )
			.OnRows( HpEntryNameFilter.ModelName, "search_read",
				new { id = 7, name_proto = "~$*", name_regex = @"^~\$", description = "SolidWorks lock file" } )
			.OnRows( HpType.ModelName, "search_read",
				new { id = 5, description = "Creo Part", file_ext = "prt", type_regex = @"\.prt\.\d+$" } )
			.On( "res.users", "has_group", _ =>
			{
				hasGroupCalls++;
				return true;
			} )
			.On( HpDirectory.ModelName, "get_entries", new Dictionary<string, object?>
			{
				[ "part.sldprt" ] = new Dictionary<string, object?>
				{
					[ "id" ] = 100,
					[ "type" ] = "sldprt",
					[ "checkout" ] = 10,
					[ "checkout_node" ] = new object[] { 77, "WS-CAD-02" },
					[ "fullname" ] = "root / part.sldprt",
					[ "size" ] = 512,
					[ "latest" ] = 200,
					[ "deleted" ] = false,
				},
			} )
			.Host();

		PdmReadClient client = new();
		PdmResult<LookupTablesDto> lookupsRes = await client.GetLookupTablesAsync( new LookupTablesQuery( ForceReload: true ) );
		Assert.True( lookupsRes.IsSuccess );
		FileTypeDto ft = Assert.Single( lookupsRes.Value!.FileTypes );
		Assert.Equal( @"\.prt\.\d+$", ft.TypeRegex );
		EntryFilterDto filter = Assert.Single( lookupsRes.Value.EntryFilters );
		Assert.Equal( "~$*", filter.Name );
		Assert.Equal( @"^~\$", filter.Regex );
		Assert.True( filter.Ignored );
		Assert.Equal( "SolidWorks lock file", filter.Description );
		Assert.True( lookupsRes.Value.RestrictTypes );
		Assert.False( lookupsRes.Value.RestrictProperties );
		Assert.True( lookupsRes.Value.IsComplete );
		Assert.Equal( 1, hasGroupCalls );

		// Cached admin status should not issue another has_group RPC
		PdmResult<bool> adminRes = await client.IsCurrentUserPdmAdminAsync();
		Assert.True( adminRes.IsSuccess );
		Assert.True( adminRes.Value );
		Assert.Equal( 1, hasGroupCalls );

		PdmResult<EntryListPageDto> pageRes = await client.ListDirectoryEntriesAsync( new ListEntriesQuery( DirectoryId: 42 ) );
		Assert.True( pageRes.IsSuccess );
		EntryDto dto = Assert.Single( pageRes.Value!.Entries );
		Assert.Equal( 100, dto.EntryId );
		Assert.Equal( 42, dto.DirectoryId );
		Assert.Equal( 77, dto.CheckoutNodeId );
		Assert.Equal( "WS-CAD-02", dto.CheckoutNodeName );
	}

	[Fact]
	public async Task PdmReadClient_GetLookupTablesAsync_MarksIncomplete_WhenSettingsRpcFails()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpSetting.ModelName, "search_read", "AccessError", "settings denied" )
			.OnRows( HpType.ModelName, "search_read",
				new { id = 5, description = "STEP", file_ext = "step" } )
			.Host();

		PdmReadClient client = new();

		// Authenticated ForceReload fails closed on settings error
		PdmResult<LookupTablesDto> refreshRes = await client.GetLookupTablesAsync( new LookupTablesQuery( ForceReload: true ) );
		Assert.False( refreshRes.IsSuccess );
		Assert.Equal( PdmErrorCode.UpstreamError, refreshRes.Error?.Code );

		// Read-only / cached partial lookup load surfaces IsComplete=false with null restriction flags
		OdooDefaults.Instance.OdooId = 0;
		PdmResult<LookupTablesDto> partialRes = await client.GetLookupTablesAsync( new LookupTablesQuery( ForceReload: true ) );
		Assert.True( partialRes.IsSuccess, partialRes.Error?.Message );
		Assert.False( partialRes.Value!.IsComplete );
		Assert.Null( partialRes.Value.RestrictTypes );
		Assert.Null( partialRes.Value.RestrictProperties );
	}

	private sealed class StubSwReader( List<string[]> dependencies ) : ISwDocumentReader
	{
		public List<string[]>? GetDependencies( string fileName, bool noInterrupt = false ) => dependencies;
		public List<Tuple<string, string, string, object>>? GetProperties( string fileName ) => [];
		public byte[]? GetPreviewPng( string fileName ) => null;
	}
}