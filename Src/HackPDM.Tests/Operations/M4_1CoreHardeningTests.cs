namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class M4_1CoreHardeningTests
{
	private static EntrySearchQuery PropQuery( params SearchPropertiesRow[] props )
		=> new( "", "ilike", false, false, false, 50, props );

	[Fact]
	public void OdooConnectionSettings_OdooDbSetter_UpdatesBackingFieldWhenSettingsIsNull()
		=> Assert.Equal( "odoopdm", new OdooConnectionSettings( null ) { OdooDb = "odoopdm" }.OdooDb );

	[Fact]
	public async Task OdooDefaults_InitializeAsync_RespectsCancellationToken()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		OdooDefaults.Instance.OdooId = 0;
		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => OdooDefaults.Instance.InitializeAsync( TestKit.Canceled ) );
		Assert.Empty( host.Calls );
	}

	[Fact]
	public async Task CommitAsync_SetsNewlyCommittedAndUpdatedFilesReadOnlyLocally()
	{
		await using OdooTestHost host = OdooMock.Commit( 910 ).Host();
		string filePath = host.WriteVaultText( "committed.txt", "committed payload" );
		Assert.False( new FileInfo( filePath ).IsReadOnly );

		PdmResult<CommitOutcomeDto> commitRes = await host.Workflow().ExecuteCommitAsync(
			new ExecuteCommitCommand( LocalPaths: [ filePath ] ) );
		Assert.True( commitRes.IsSuccess, commitRes.Error?.Message );
		Assert.True( new FileInfo( filePath ).IsReadOnly );
	}

	[Fact]
	public async Task CheckoutAndUnCheckout_DefaultToSelectedOnly_AndExpandOnlyWhenRequested()
	{
		List<int[]> checkoutVersionCalls = [];
		List<int[]> uncheckoutEntryIds = [];
		(int Id, string Name, int VerId)[] catalog =
			[ ( 10, "asm.sldasm", 110 ), ( 20, "part.sldprt", 120 ), ( 30, "bolt.sldprt", 130 ) ];

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 10, 20, 30 } )
			.On( HpEntry.ModelName, "search_read", call =>
			{
				string domainJson = call.DomainJson;
				object? coUser = domainJson.Contains( "checkout_user" ) ? OdooRows.M2O( 10, "test" ) : null;
				return catalog
					.Where( c => domainJson.Contains( c.Id.ToString() ) )
					.Select( c => OdooRows.Entry( c.Id, c.Name, c.VerId, $@"root\{c.Name}", coUser ) ).ToList();
			} )
			.On( HpVersion.ModelName, "checkout_entry", call =>
			{
				lock( checkoutVersionCalls )
					checkoutVersionCalls.Add( call.Args[ 5 ].ValueKind == JsonValueKind.Array
						? call.IntArrayArg( 5 ) : [ call.IntArg( 5 ) ] );
				return true;
			} )
			.On( HpEntry.ModelName, "write", call =>
			{
				lock( uncheckoutEntryIds )
					uncheckoutEntryIds.Add( call.IntArrayArg( 5 ) );
				return true;
			} )
			.Host().WithNode();

		PdmWorkflowService service = host.Workflow();
		PdmResult<CheckoutOutcomeDto> singleCheckout = await service.ExecuteCheckoutAsync(
			new ExecuteCheckoutCommand( EntryIds: [ 10 ], DownloadLatestFirst: false, IncludeDependencies: false ) );
		Assert.True( singleCheckout.IsSuccess, singleCheckout.Error?.Message );
		Assert.Equal( [ 110 ], checkoutVersionCalls.SelectMany( x => x ).Order().ToArray() );

		checkoutVersionCalls.Clear();
		PdmResult<CheckoutOutcomeDto> depCheckout = await service.ExecuteCheckoutAsync(
			new ExecuteCheckoutCommand( EntryIds: [ 10 ], DownloadLatestFirst: false, IncludeDependencies: true ) );
		Assert.True( depCheckout.IsSuccess, depCheckout.Error?.Message );
		Assert.Equal( [ 110, 120, 130 ], checkoutVersionCalls.SelectMany( x => x ).Order().ToArray() );

		PdmResult<UnCheckoutOutcomeDto> uncoRes = await service.ExecuteUnCheckoutAsync(
			new ExecuteUnCheckoutCommand( [ 10 ], IncludeDependencies: false, RevertLocalChanges: false ) );
		Assert.True( uncoRes.IsSuccess, uncoRes.Error?.Message );
		Assert.Equal( [ 10 ], uncheckoutEntryIds.SelectMany( x => x ).Order().ToArray() );

		PdmResult<CheckoutPlanDto> planRes = await service.PlanCheckoutAsync(
			new PlanCheckoutRequest( EntryIds: [ 10 ], IncludeDependencies: true ) );
		Assert.True( planRes.IsSuccess, planRes.Error?.Message );
		Assert.Equal( [ 10 ], planRes.Value!.RequestedEntryIds );
		Assert.Equal( [ 20, 30 ], planRes.Value.DependencyEntryIds.Order().ToArray() );
	}

	[Fact]
	public async Task UnCheckoutAsync_KeepsLocallyModifiedFilesWritableWithWarning_AndRevertsWhenRequested()
	{
		byte[] serverBytes = "server-v1"u8.ToArray();
		byte[] localEditedBytes = "local-uncommitted-edit"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 10, "edited.txt", 110, @"root\edited.txt", OdooRows.M2O( 10, "test" ) ) )
			.OnRows( HpVersion.ModelName, "read", OdooRows.Version( 110, "edited.txt", serverBytes, includeContents: true ) )
			.On( HpEntry.ModelName, "write", true ).Host();

		string localPath = host.WriteVaultBytes( "edited.txt", localEditedBytes );
		RecordingReporter reporter = new();
		PdmWorkflowService service = host.Workflow( reporter );

		PdmResult<UnCheckoutPlanDto> planRes = await service.PlanUnCheckoutAsync(
			new PlanUnCheckoutRequest( [ 10 ], IncludeDependencies: false ) );
		Assert.True( planRes.IsSuccess, planRes.Error?.Message );
		Assert.Equal( [ localPath ], planRes.Value!.ModifiedLocalPaths );

		PdmResult<UnCheckoutOutcomeDto> keepRes = await service.ExecuteUnCheckoutAsync(
			new ExecuteUnCheckoutCommand( [ 10 ], IncludeDependencies: false, RevertLocalChanges: false ) );
		Assert.True( keepRes.IsSuccess, keepRes.Error?.Message );
		Assert.False( new FileInfo( localPath ).IsReadOnly );
		Assert.Equal( localEditedBytes, await File.ReadAllBytesAsync( localPath ) );
		Assert.Contains( reporter.Logs, l => l.Status == StatusMessage.WARNING && l.Message.Contains( "writable" ) );

		PdmResult<UnCheckoutOutcomeDto> revertRes = await service.ExecuteUnCheckoutAsync(
			new ExecuteUnCheckoutCommand( [ 10 ], IncludeDependencies: false, RevertLocalChanges: true ) );
		Assert.True( revertRes.IsSuccess, revertRes.Error?.Message );
		Assert.True( new FileInfo( localPath ).IsReadOnly );
		Assert.Equal( serverBytes, await File.ReadAllBytesAsync( localPath ) );
	}

	[Fact]
	public async Task InlineDownload_RejectsChecksumMismatch_InDownloadOperationsAndVersionFileService()
	{
		byte[] goodBytes = "expected-content"u8.ToArray();
		byte[] corruptBytes = "corrupted-content"u8.ToArray();
		string expectedSha = TestKit.Sha1Hex( goodBytes );
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read", OdooRows.Version( 701, "check.txt", checksum: expectedSha,
				size: goodBytes.Length, fileContents: Convert.ToBase64String( corruptBytes ) ) )
			.Host();

		HpVersion ver = TestKit.HpVer( 701, "check.txt", checksum: expectedSha, size: goodBytes.Length, wcn: @"root\check.txt" );
		Assert.Null( await ver.DownloadContentsAsync() );

		OpDownload.DownloadSummary summary = new();
		await OpDownload.DownloadAdaptiveAsync( [ ver ], CancellationToken.None, summary );
		Assert.Equal( 0, summary.Downloaded );
		Assert.Contains( "checksum", Assert.Single( summary.Failed ), StringComparison.OrdinalIgnoreCase );
		Assert.False( File.Exists( Path.Combine( host.Vault, "check.txt" ) ) );
	}

	[Fact]
	public async Task HistoricalDownload_KeepsFileWritableOnlyWhenParentEntryCheckedOutToCurrentUser()
	{
		byte[] v1Owned = "v1-owned"u8.ToArray();
		byte[] v1Unowned = "v1-unowned"u8.ToArray();
		static object ReadEntryCheckout( RpcCall call )
		{
			List<object> rows = [];
			if( call.DomainJson.Contains( "11" ) )
				rows.Add( new { id = 11, checkout_user = OdooRows.M2O( 10, "me" ) } );
			if( call.DomainJson.Contains( "12" ) )
				rows.Add( new { id = 12, checkout_user = false } );
			return rows;
		}

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call => call.IntArrayArg( 5 ).Select( vid =>
			{
				bool owned = vid == 101;
				return OdooRows.Version( vid, owned ? "owned.txt" : "unowned.txt", owned ? v1Owned : v1Unowned,
					includeContents: true, entryId: owned ? 11 : 12, checkoutUser: false );
			} ).ToList() )
			.On( HpEntry.ModelName, "search_read", ReadEntryCheckout )
			.On( HpEntry.ModelName, "read", ReadEntryCheckout ).Host();

		PdmResult<DownloadOutcomeDto> dlRes = await host.Workflow().ExecuteDownloadVersionsAsync(
			new ExecuteDownloadVersionsCommand( [ 101, 102 ], DownloadTargetKind.WorkingFolder ) );
		Assert.True( dlRes.IsSuccess, dlRes.Error?.Message );
		Assert.Empty( dlRes.Value!.FailedVersionIds );

		string ownedPath = Path.Combine( host.Vault, "owned.txt" );
		string unownedPath = Path.Combine( host.Vault, "unowned.txt" );
		Assert.False( new FileInfo( ownedPath ).IsReadOnly );
		Assert.True( new FileInfo( unownedPath ).IsReadOnly );

		EntryFileService entryFiles = new();
		async Task VerifyTempMoveReadOnlyAsync( int versionId, string path, bool expectReadOnly )
		{
			HpVersion? hist = await entryFiles.GetVersionAsync( versionId );
			Assert.NotNull( hist );
			await entryFiles.DownloadVersionAsync( hist!, toTemp: true );
			FileOps.TryDelete( path );
			await entryFiles.ExecuteMoveAsync( hist!, entryFiles.PlanMove( hist!, toTemp: false ) );
			Assert.Equal( expectReadOnly, new FileInfo( path ).IsReadOnly );
		}
		await VerifyTempMoveReadOnlyAsync( 101, ownedPath, expectReadOnly: false );
		await VerifyTempMoveReadOnlyAsync( 102, unownedPath, expectReadOnly: true );
	}

	[Fact]
	public async Task EntrySearchService_SurfacesErrors_ValidatesPropertyTypes_UsesVersionId_AndFiltersDeletedFalse()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersionProperty.ModelName, "search_read", call =>
				call.DomainJson.Contains( "[7]" ) || call.DomainJson.Contains( ",7]" )
					? [ OdooRows.PropHit( 1, 101, 55, "A.txt" ), OdooRows.PropHit( 2, 202, 66, "B.txt", "v2" ) ]
					: (object[])[ OdooRows.PropHit( 3, 102, 55, "A.txt", "v2" ), OdooRows.PropHit( 4, 202, 66, "B.txt", "v2" ) ] )
			.On( HpEntry.ModelName, "search_read", call =>
			{
				string domain = call.DomainJson;
				if( domain.Contains( "202" ) && !domain.Contains( "101" ) )
					return new object[] { OdooRows.Entry( 66, "B.txt", dirCompleteName: "root / Parts" ) };
				if( domain.Contains( "\"deleted\", \"=\", false" ) || domain.Contains( "\"deleted\",\"=\",false" ) )
					return new object[] { OdooRows.Entry( 1, "active.txt", dirCompleteName: "root" ) };
				return new object[]
				{
					OdooRows.Entry( 1, "active.txt", dirCompleteName: "root" ),
					OdooRows.Entry( 2, "deleted.txt", dirCompleteName: "root" ),
				};
			} )
			.Host().WithProperties( ( 7, "Mass", "number" ), ( 8, "Approved", "yesno" ), ( 9, "CreatedOn", "date" ) );

		QuerySearch search = new();
		foreach( var (id, badVal, expectedErr) in new (int, string, string?)[]
		{
			( 7, "not-a-number", "number" ), ( 8, "maybe", null ), ( 9, "not-a-date", null ),
		} ) {
			Result<List<SearchRow>> bad = await search.SearchWithStatusAsync(
				PropQuery( new SearchPropertiesRow { ID = id, Comparer = Operators.Equal, Value = badVal } ) );
			Assert.False( bad.Ok );
			if( expectedErr is not null )
				Assert.Contains( expectedErr, bad.Error );
		}
		Assert.Empty( host.Calls );

		Result<List<SearchRow>> multiProp = await search.SearchWithStatusAsync( PropQuery(
			new SearchPropertiesRow { ID = 7, Comparer = Operators.GreaterThan, Value = "1.0" },
			new SearchPropertiesRow { ID = 8, Comparer = Operators.Equal, Value = "Yes" } ) );
		Assert.True( multiProp.Ok, multiProp.Error );
		Assert.Equal( 66, Assert.Single( multiProp.Value! ).Id );

		host.ClearCalls();
		Result<List<SearchRow>> activeOnly = await search.SearchWithStatusAsync(
			new EntrySearchQuery( "", "ilike", false, false, false, 50, [] ) );
		Assert.True( activeOnly.Ok, activeOnly.Error );
		Assert.Single( activeOnly.Value! );
		string sentDomain = Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).DomainJson;
		Assert.Contains( "deleted", sentDomain );
		Assert.Contains( "dir_id.deleted", sentDomain );
	}

	[Fact]
	public async Task EntrySearchService_ServerFailure_IsNotSwallowed_AndLocalScanIsCaseInsensitive()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "search_read", "AccessError", "search denied" ).Host();
		QuerySearch search = new();
		EntrySearchQuery query = new( "x", "ilike", false, false, false, 50, [] );

		Result<List<SearchRow>> failed = await search.SearchWithStatusAsync( query );
		Assert.False( failed.Ok );
		Assert.Contains( "search denied", failed.Error );
		await Assert.ThrowsAsync<InvalidOperationException>( () => search.SearchAsync( query ) );

		host.WriteVaultText( "UPPER_Case_Part.txt", "local" );
		await using MockOdooServer emptyRemote = OdooMock.Create().Server();
		OdooDefaults.Instance.OdooAddress = emptyRemote.BaseUrl;
		OdooDefaults.Instance.OdooUrl = emptyRemote.BaseUrl;
		List<SearchRow> localHits = await search.SearchAsync(
			new EntrySearchQuery( "case_part", "ilike", false, false, LocalOnly: true, 50, [] ) );
		Assert.Equal( "UPPER_Case_Part.txt", Assert.Single( localHits ).Name );
	}

	[Fact]
	public async Task EntryFileService_AndEntryListService_PropagateCancellationToken()
	{
		using ScopedOdooEnvironment env = new();
		EntryFileService fileSvc = new();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => fileSvc.OpenLatestRemoteAsync( 1, TestKit.Canceled ) );
		EntryRow[] remoteRows = [ new EntryRow { Id = 1, Name = "a.txt", Status = FileStatus.Ro } ];
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			fileSvc.OpenEntriesAsync( remoteRows, EntryOpenMode.LatestRemote, TestKit.Canceled ) );
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			new QueryEntryList().RefreshRowAsync( null, Path.Combine( env.Vault, "a.txt" ), false, TestKit.Canceled ) );
	}

	[Fact]
	public async Task SearchEntries_DeletedTrue_QueriesServerDirectly_EvenWhenLocalVaultEmpty()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 901, "retired_part.txt", dirCompleteName: "root / Projects / Archive" ) )
			.Host();
		Assert.Empty( Directory.GetFiles( host.Vault ) );

		Result<List<SearchRow>> res = await new QuerySearch().SearchWithStatusAsync(
			new EntrySearchQuery( "retired_part", "ilike", false, true, false, 50, [] ) );
		Assert.True( res.Ok, res.Error );
		SearchRow hit = Assert.Single( res.Value! );
		Assert.Equal( 901, hit.Id );
		Assert.Equal( "retired_part.txt", hit.Name );
		Assert.Equal( "root / Projects / Archive", hit.Directory );
		Assert.Contains( "\"deleted\",\"=\",true", Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).DomainJson );
	}

	[Fact]
	public async Task ExecuteCommitAsync_PreTryCancellationAndFailure_ClearsActiveCommitState()
	{
		await using OdooTestHost host = OdooMock.Commit( 910 ).Host();
		string filePath = host.WriteVaultText( "pre-try-cancel.txt", "payload" );

		using CancellationTokenSource cts = new();
		DocumentParserRegistry parsers = new();
		parsers.Add( new CancelingMetadataParser( cts ) );
		PdmWorkflowService cancelSvc = PdmWorkflowService.Create(
			new RecordingReporter( pausable: true ),
			documentParsers: parsers );

		PdmResult<CommitOutcomeDto> cancelRes = await cancelSvc.ExecuteCommitAsync(
			new ExecuteCommitCommand( LocalPaths: [ filePath ] ),
			ct: cts.Token );

		Assert.False( cancelRes.IsSuccess );
		Assert.Equal( PdmErrorCode.Cancelled, cancelRes.Error?.Code );
		Assert.False( cancelSvc.HasActiveCommit );
		await cancelSvc.WaitActiveCommitCleanupAsync( TimeSpan.FromSeconds( 5 ) ).Wait5s();

		PdmWorkflowService failSvc = PdmWorkflowService.Create( new ThrowOnBeginReporter() );
		PdmResult<CommitOutcomeDto> failRes = await failSvc.ExecuteCommitAsync(
			new ExecuteCommitCommand( LocalPaths: [ filePath ] ) );

		Assert.False( failRes.IsSuccess );
		Assert.False( failSvc.HasActiveCommit );
		await failSvc.WaitActiveCommitCleanupAsync( TimeSpan.FromSeconds( 5 ) ).Wait5s();
	}

	private sealed class CancelingMetadataParser( CancellationTokenSource cts ) : IDocumentMetadataParser
	{
		public string ParserId => "test.canceling-parser";
		public int Priority => 0;

		public bool CanHandle( string filePath, ReadOnlySpan<byte> headerBytes )
			=> filePath.EndsWith( ".txt", StringComparison.OrdinalIgnoreCase );

		public Task<IReadOnlyList<string>> ReadDependenciesAsync( string filePath, CancellationToken ct )
		{
			cts.Cancel();
			return Task.FromResult<IReadOnlyList<string>>( [] );
		}

		public Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync( string filePath, CancellationToken ct )
			=> Task.FromResult<IReadOnlyDictionary<string, string>>( new Dictionary<string, string>() );

		public Task<byte[]?> ExtractPreviewBytesAsync( string filePath, CancellationToken ct )
			=> Task.FromResult<byte[]?>( null );
	}

	private sealed class ThrowOnBeginReporter : IOperationReporter
	{
		public OperationPauseController? PauseController => null;
		public void Log( StatusMessage status, string message ) { }
		public void ShowWindow() { }
		public CancellationTokenSource BeginOperation() => throw new InvalidOperationException( "begin-failed" );
		public CancellationTokenSource BeginOperation( bool canPause ) => throw new InvalidOperationException( "begin-failed" );
		public void Cancel() { }
		public void SetTotal( int total ) { }
		public void SetProcessed( int processed ) { }
		public void Advance( int processed, int skipped = 0 ) { }
		public void AddDownloadedBytes( long bytes ) { }
		public void AddUploadedBytes( long bytes ) { }
		public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes ) { }
		public void Complete() { }
		public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;
	}
}