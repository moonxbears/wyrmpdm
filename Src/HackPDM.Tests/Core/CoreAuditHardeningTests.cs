using System.Collections.Specialized;
using System.ComponentModel;

using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class CoreAuditHardeningTests
{
	[WindowsFact]
	public async Task FilterVersionsForDownloadAsync_StrictLatest_LockedWindowsFile_FailsAsUnreadableLocal()
	{
		using ScopedOdooEnvironment env = new();
		(string localPath, HpVersion version) = PrepareStrictLatestUnreadableScenario( env );
		using FileStream exclusiveLock = new( localPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None );
		await AssertStrictLatestUnreadableLocalAsync( version );
	}

	[NonRootUnixFact]
	[System.Runtime.Versioning.UnsupportedOSPlatform( "windows" )]
	public async Task FilterVersionsForDownloadAsync_StrictLatest_UnreadableUnixFile_FailsAsUnreadableLocal()
	{
		using ScopedOdooEnvironment env = new();
		(string localPath, HpVersion version) = PrepareStrictLatestUnreadableScenario( env );
		File.SetUnixFileMode( localPath, UnixFileMode.None );
		try {
			await AssertStrictLatestUnreadableLocalAsync( version );
		} finally {
			File.SetUnixFileMode( localPath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		}
	}

	private static (string LocalPath, HpVersion Version) PrepareStrictLatestUnreadableScenario( ScopedOdooEnvironment env )
	{
		byte[] remoteBytes = "remote-v2"u8.ToArray();
		string localPath = env.WriteVaultText( "locked.txt", "local-v1" );
		HpVersion version = TestKit.HpVer(
			101,
			"locked.txt",
			remoteBytes,
			winPath: env.Vault,
			wcn: PwaPaths.ToServerName( localPath ) );
		return (localPath, version);
	}

	private static async Task AssertStrictLatestUnreadableLocalAsync( HpVersion version )
	{
		List<VersionSkipReason> skipReasons = [];
		VersionFilterResult result = await VersionFileService.FilterVersionsForDownloadAsync(
			[ version ],
			strictLatest: true,
			onSkip: ( reason, _, _ ) => skipReasons.Add( reason ),
			token: CancellationToken.None );

		Assert.Empty( result.Ready );
		Assert.Single( result.Failed );
		Assert.Equal( [ VersionSkipReason.UnreadableLocal ], skipReasons );
	}

	[Fact]
	public async Task PdmOperationStream_CancellationOnFullChannel_TerminatesPromptlyWithoutDeadlock()
	{
		using CancellationTokenSource cts = new();
		TaskCompletionSource producerReachedOverflow = new( TaskCreationOptions.RunContinuationsAsynchronously );

		IAsyncEnumerable<PdmOperationEvent<int>> stream = PdmOperationStream.RunAsync<int>(
			async ( progress, token ) => {
				for( int i = 0; i < 200; i++ ) {
					progress.Report( new PdmProgressEvent(
						"op-1",
						"pdm.test",
						PdmProgressKind.Log,
						Message: $"Event {i}" ) );
					if( i == 140 )
						producerReachedOverflow.TrySetResult();
				}

				await Task.Delay( Timeout.InfiniteTimeSpan, token );
				return PdmResult<int>.Success( 1 );
			},
			cts.Token );

		List<PdmOperationEvent<int>> received = [];
		await using IAsyncEnumerator<PdmOperationEvent<int>> enumerator = stream.GetAsyncEnumerator( cts.Token );

		Assert.True( await enumerator.MoveNextAsync().AsTask().Wait5s() );
		received.Add( enumerator.Current );

		await producerReachedOverflow.Task.Wait5s();
		cts.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>( async () => {
			while( await enumerator.MoveNextAsync() )
				received.Add( enumerator.Current );
		} ).Wait5s();

		Assert.NotEmpty( received );
	}

	[Fact]
	public async Task ObservableRingBuffer_ReentrantSubscriber_DoesNotDeadlockAndPreservesState()
	{
		ObservableRingBuffer<int> buffer = new( capacity: 3 );
		bool reentered = false;
		int observedCountInCallback = -1;
		int observedCrossThreadCount = -1;
		List<NotifyCollectionChangedAction> actions = [];

		buffer.CollectionChanged += ( _, e ) => {
			actions.Add( e.Action );
			if( !reentered && e.Action == NotifyCollectionChangedAction.Add ) {
				reentered = true;
				observedCountInCallback = buffer.Count;
				using ManualResetEventSlim crossThreadDone = new( false );
				Task crossThreadRead = Task.Run( () => {
					observedCrossThreadCount = buffer.Count;
					crossThreadDone.Set();
				} );
				Assert.True( crossThreadDone.Wait( TimeSpan.FromSeconds( 5 ) ) );
				_ = crossThreadRead;
				buffer.Add( 99 );
			}
		};

		buffer.Add( 1 );
		await Task.CompletedTask;

		Assert.True( reentered );
		Assert.Equal( 1, observedCountInCallback );
		Assert.Equal( 1, observedCrossThreadCount );
		Assert.Equal( [ 1, 99 ], [ .. buffer ] );
		Assert.Contains( NotifyCollectionChangedAction.Add, actions );

		buffer.AddRange( [ 2, 3, 4 ] );
		Assert.Equal( [ 2, 3, 4 ], [ .. buffer ] );

		bool clearedInHandler = false;
		buffer.PropertyChanged += ( _, e ) => {
			if( !clearedInHandler && e.PropertyName == nameof( ObservableRingBuffer<int>.Capacity ) ) {
				clearedInHandler = true;
				buffer.Clear();
			}
		};
		buffer.Resize( 2 );
		Assert.True( clearedInHandler );
		Assert.Empty( buffer );
	}

	[Fact]
	public async Task PdmReadClient_SearchEntriesAsync_AccountsForOffsetAndLimit_AndClampsMaxResults()
	{
		RecordingQuerySearch fakeSearch = new( [
			new SearchRow { Id = 1, Name = "a.txt", Directory = "root" },
			new SearchRow { Id = 2, Name = "b.txt", Directory = "root" },
			new SearchRow { Id = 3, Name = "c.txt", Directory = "root" },
			new SearchRow { Id = 4, Name = "d.txt", Directory = "root" },
			new SearchRow { Id = 5, Name = "e.txt", Directory = "root" },
		] );
		PdmReadClient client = new( querySearch: fakeSearch );

		PdmResult<SearchResultsDto> paged = await client.SearchEntriesAsync(
			new SearchEntriesQuery( NamePattern: "*.txt", Offset: 2, Limit: 2 ) );

		Assert.True( paged.IsSuccess );
		Assert.NotNull( fakeSearch.LastQuery );
		Assert.Equal( 5, fakeSearch.LastQuery!.MaxResults );
		Assert.Equal( [ 3, 4 ], [ .. paged.Value!.Items.Select( static item => item.EntryId ) ] );
		Assert.True( paged.Value.HasMore );

		PdmResult<SearchResultsDto> clamped = await client.SearchEntriesAsync(
			new SearchEntriesQuery( NamePattern: "*.txt", Offset: 4800, Limit: 500 ) );
		Assert.True( clamped.IsSuccess );
		Assert.Equal( 5000, fakeSearch.LastQuery!.MaxResults );
	}

	[Fact]
	public async Task PdmReadClient_DetailQueries_RejectNonPositiveEntryId()
	{
		PdmReadClient client = new();

		PdmResult<IReadOnlyList<VersionRelationDto>> parents = await client.GetEntryParentsAsync( new EntryDetailQuery( 0 ) );
		PdmResult<IReadOnlyList<VersionRelationDto>> children = await client.GetEntryChildrenAsync( new EntryDetailQuery( -3 ) );
		PdmResult<IReadOnlyList<VersionPropertyDto>> props = await client.GetEntryPropertiesAsync( new EntryDetailQuery( 0 ) );

		Assert.False( parents.IsSuccess );
		Assert.Equal( PdmErrorCode.InvalidInput, parents.Error?.Code );
		Assert.False( children.IsSuccess );
		Assert.Equal( PdmErrorCode.InvalidInput, children.Error?.Code );
		Assert.False( props.IsSuccess );
		Assert.Equal( PdmErrorCode.InvalidInput, props.Error?.Code );
	}

	[Fact]
	public async Task OdooRpc_FetchChunksAsync_ValidatesChunkSize_AndFastPathsEmptyItems()
	{
		await Assert.ThrowsAsync<ArgumentOutOfRangeException>( () =>
			OdooRpc.FetchChunksAsync<int, int>(
				[ 1, 2 ],
				chunkSize: 0,
				pause: null,
				static ( _, _ ) => Task.FromResult( 0 ),
				CancellationToken.None ) );

		await Assert.ThrowsAsync<ArgumentOutOfRangeException>( () =>
			OdooRpc.FetchChunksAsync<int, int>(
				[ 1, 2 ],
				chunkSize: -5,
				pause: null,
				static ( _, _ ) => Task.FromResult( 0 ),
				CancellationToken.None ) );

		bool fetchInvoked = false;
		int[] emptyPages = await OdooRpc.FetchChunksAsync<int, int>(
			[],
			chunkSize: 10,
			pause: null,
			( _, _ ) => {
				fetchInvoked = true;
				return Task.FromResult( 1 );
			},
			CancellationToken.None );
		Assert.False( fetchInvoked );
		Assert.Empty( emptyPages );

		int[][] chunkPages = await OdooRpc.FetchChunksAsync<int, int[]>(
			[ 1, 2, 3, 4, 5 ],
			chunkSize: 2,
			pause: null,
			static ( chunk, _ ) => Task.FromResult( chunk.ToArray() ),
			CancellationToken.None,
			parallelism: 2 );
		Assert.Equal( 3, chunkPages.Length );
		Assert.Equal( [ 1, 2 ], chunkPages[ 0 ] );
		Assert.Equal( [ 3, 4 ], chunkPages[ 1 ] );
		Assert.Equal( [ 5 ], chunkPages[ 2 ] );
	}

	[Fact]
	public void HackFile_ModifiedDateSetter_DoesNotMutateDiskTimestamp()
	{
		using TempDir dir = new( "hackfile-mtime" );
		string path = dir.WriteText( "part.txt", "data" );
		DateTime originalUtc = new( 2020, 1, 2, 3, 4, 5, DateTimeKind.Utc );
		File.SetLastWriteTimeUtc( path, originalUtc );

		HackFile hack = new( path );
		DateTime inMemoryOnly = new( 2025, 6, 7, 8, 9, 10, DateTimeKind.Utc );
		hack.ModifiedDate = inMemoryOnly;

		Assert.Equal( inMemoryOnly, hack.ModifiedDate );
		Assert.Equal( originalUtc, File.GetLastWriteTimeUtc( path ) );

		DateTime explicitUtc = new( 2024, 5, 6, 7, 8, 9, DateTimeKind.Utc );
		hack.SetLastWriteTime( explicitUtc );
		Assert.Equal( explicitUtc, File.GetLastWriteTimeUtc( path ) );
	}

	[Fact]
	public void ProfileStore_Template_DoesNotContainHardcodedLanIp()
	{
		SavedProfileData template = ProfileStore.Template;
		Assert.Equal( string.Empty, template.OdooAddress );
	}

	[Fact]
	public async Task ContentTransfer_DownloadToTempFileAsync_StagingDirectoryFailure_ReturnsFailureResult()
	{
		using TempDir temp = new( "ct-staging-fail" );
		string blockingFile = temp.WriteText( "file-instead-of-dir", "blocker" );
		HpVersion version = TestKit.HpVer( 501, "part.bin", "payload"u8.ToArray() );

		Result<string> result = await ContentTransfer.DownloadToTempFileAsync(
			version,
			stagingDirectory: Path.Combine( blockingFile, "nested" ),
			token: CancellationToken.None );

		Assert.False( result.Ok );
		Assert.Contains( "could not write a temporary file", result.Error, StringComparison.OrdinalIgnoreCase );
	}

	private sealed class RecordingQuerySearch( List<SearchRow> rows ) : IQuerySearch
	{
		public EntrySearchQuery? LastQuery { get; private set; }

		public Task<List<SearchRow>> SearchAsync( EntrySearchQuery query, CancellationToken token = default )
		{
			this.LastQuery = query;
			return Task.FromResult( rows.Take( query.MaxResults ).ToList() );
		}

		public Task<Result<List<SearchRow>>> SearchWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
		{
			this.LastQuery = query;
			return Task.FromResult( Result<List<SearchRow>>.Success( rows.Take( query.MaxResults ).ToList() ) );
		}

		public IEnumerable<SearchPropertiesRow> GetSearchableProperties() => [];
		public IReadOnlyList<string> TreeSegmentsBelowRoot( SearchRow row ) => [];
	}
}