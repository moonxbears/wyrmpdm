namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PdmOperationLockTests
{
	private static (PdmOperationLock Lock, Func<int> Changes) TrackedLock()
	{
		PdmOperationLock opLock = new();
		int changes = 0;
		opLock.StateChanged += () => Interlocked.Increment( ref changes );
		return (opLock, () => Volatile.Read( ref changes ));
	}

	private static async Task AssertGatedRpcHoldsLockAsync<TResult>(
		Func<RpcGate, OdooMock> buildMock, string expectedOpName,
		Func<PdmOperationLock, PdmWorkflowService, OdooTestHost, Task<TResult>> runPrimary,
		Func<PdmOperationLock, PdmWorkflowService, OdooTestHost, Task> whileLocked,
		Action<OdooTestHost>? configureHost = null,
		Action<TResult, OdooTestHost>? assertResult = null )
	{
		using RpcGate gate = new();
		await using OdooTestHost host = buildMock( gate ).Host();
		configureHost?.Invoke( host );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( opLock: opLock );

		Task<TResult> primaryTask = Task.Run( () => runPrimary( opLock, workflow, host ) );
		try {
			gate.WaitStarted( $"{expectedOpName} did not reach RPC" );
			Assert.True( opLock.IsLocked );
			Assert.Equal( expectedOpName, opLock.ActiveOperation );

			await whileLocked( opLock, workflow, host );
		} finally {
			gate.Release();
		}

		TResult outcome = await primaryTask.Wait5s();
		assertResult?.Invoke( outcome, host );
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
	}

	private static Task AssertGatedRpcHoldsLockAsync<TResult>(
		Func<RpcGate, OdooMock> buildMock, string expectedOpName,
		Func<PdmOperationLock, Task<TResult>> runPrimary,
		Func<PdmWorkflowService, Func<Task<PdmErrorCode?>>[]> getBlockedOps,
		Action<TResult>? assertResult = null )
		=> AssertGatedRpcHoldsLockAsync(
			buildMock, expectedOpName, ( opLock, _, _ ) => runPrimary( opLock ),
			async ( _, wf, _ ) => {
				foreach( Func<Task<PdmErrorCode?>> blocked in getBlockedOps( wf ) )
					Assert.Equal( PdmErrorCode.OperationInProgress, await blocked() );
			},
			assertResult: assertResult is null ? null : ( res, _ ) => assertResult( res ) );

	[Fact]
	public async Task PdmOperationLock_BlocksOtherAsyncFlows_AndReleasesCleanly()
	{
		var (opLock, changes) = TrackedLock();
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
		Assert.False( opLock.IsHeldByCurrentFlow );

		IDisposable? lease = opLock.TryAcquire( "Get Latest" );
		Assert.NotNull( lease );
		Assert.True( opLock.IsLocked );
		Assert.True( opLock.IsHeldByCurrentFlow );
		Assert.Equal( "Get Latest", opLock.ActiveOperation );
		Assert.Equal( 1, changes() );

		await TestKit.RunIndependentAsync( () => {
			Assert.True( opLock.IsLocked );
			Assert.False( opLock.IsHeldByCurrentFlow );
			Assert.Null( opLock.TryAcquire( "Commit" ) );

			PdmOperationInProgressException AssertBusy( Action action, string attempted )
			{
				PdmOperationInProgressException ex = Assert.Throws<PdmOperationInProgressException>( action );
				Assert.Equal( "Get Latest", ex.ActiveOperation );
				Assert.Equal( attempted, ex.AttemptedOperation );
				return ex;
			}
			PdmOperationInProgressException acquireEx = AssertBusy( () => opLock.AcquireOrThrow( "Commit" ), "Commit" );
			Assert.Contains( "Get Latest", acquireEx.Message );
			Assert.Contains( "Commit", acquireEx.Message );
			AssertBusy( () => opLock.ThrowIfLockedByOther( "Open" ), "Open" );
		} );

		lease!.Dispose();
		lease.Dispose();
		Assert.False( opLock.IsLocked );
		Assert.False( opLock.IsHeldByCurrentFlow );
		Assert.Null( opLock.ActiveOperation );
		Assert.Equal( 2, changes() );

		await TestKit.RunIndependentAsync( () => {
			using IDisposable? next = opLock.TryAcquire( "Commit" );
			Assert.NotNull( next );
			Assert.True( opLock.IsLocked );
			Assert.Equal( "Commit", opLock.ActiveOperation );
		} );
		Assert.False( opLock.IsLocked );
		Assert.Equal( 4, changes() );
	}

	[Fact]
	public async Task PdmOperationLock_AsyncMethodYield_DoesNotLeakOwnershipBackToCallerThread()
	{
		PdmOperationLock opLock = new();
		TaskCompletionSource resume = TestKit.Tcs();
		async Task StartOperationAsync()
		{
			using IDisposable lease = opLock.AcquireOrThrow( "Get Latest" );
			await resume.Task;
		}

		Task running = StartOperationAsync();
		Assert.True( opLock.IsLocked );
		Assert.False( opLock.IsHeldByCurrentFlow );
		Assert.Null( opLock.TryAcquire( "Commit" ) );
		Assert.Throws<PdmOperationInProgressException>( () => opLock.ThrowIfLockedByOther( "Open" ) );

		resume.SetResult();
		await running;
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task PdmOperationLock_ReentrancyOnSameAsyncFlow_StaysLockedUntilOutermostDispose()
	{
		var (opLock, changes) = TrackedLock();
		using( IDisposable outer = opLock.AcquireOrThrow( "Checkout" ) ) {
			Assert.Equal( 1, changes() );
			await Task.Yield();
			Assert.True( opLock.IsHeldByCurrentFlow );

			using( IDisposable inner = opLock.AcquireOrThrow( "Get Latest" ) ) {
				Assert.Equal( 1, changes() );
				Assert.Equal( "Checkout", opLock.ActiveOperation );
				opLock.ThrowIfLockedByOther( "Open File" );
			}

			Assert.True( opLock.IsLocked );
			Assert.True( opLock.IsHeldByCurrentFlow );
			Assert.Equal( 1, changes() );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Delete" ) ) );
		}
		Assert.False( opLock.IsLocked );
		Assert.Equal( 2, changes() );
	}

	[Fact]
	public async Task PdmOperationLock_StateChangedSubscriber_CannotInheritOwnershipOrBreakRelease()
	{
		PdmOperationLock opLock = new();
		Task<bool>? sneakyAcquire = null;
		int secondSubscriberCalls = 0;

		opLock.StateChanged += () => {
			if( opLock.IsLocked && sneakyAcquire is null )
				sneakyAcquire = Task.Run( () => {
					using IDisposable? s = opLock.TryAcquire( "Sneaky" );
					return s is not null;
				} );
			throw new InvalidOperationException( "subscriber failure must not leak lock" );
		};
		opLock.StateChanged += () => Interlocked.Increment( ref secondSubscriberCalls );

		using( IDisposable lease = opLock.AcquireOrThrow( "Commit" ) ) {
			Assert.NotNull( sneakyAcquire );
			Assert.False( await sneakyAcquire! );
			Assert.Equal( 1, secondSubscriberCalls );
		}
		Assert.False( opLock.IsLocked );
		Assert.Equal( 2, secondSubscriberCalls );
	}

	[Fact]
	public async Task PdmOperationLock_ConcurrentAcquireRace_AllowsExactlyOneWinner()
	{
		PdmOperationLock opLock = new();
		using ManualResetEventSlim go = new( false );
		using ManualResetEventSlim winnerEntered = new( false );
		using ManualResetEventSlim releaseWinner = new( false );
		using CountdownEvent losersDone = new( 31 );
		int winners = 0;

		Task[] racers = [ .. Enumerable.Range( 0, 32 ).Select( i => Task.Run( () =>
		{
			go.Wait();
			using IDisposable? lease = opLock.TryAcquire( $"Op-{i}" );
			if( lease is not null )
			{
				Interlocked.Increment( ref winners );
				winnerEntered.Set();
				Assert.True( releaseWinner.Wait( TestKit.Timeout ) );
			} else {
				losersDone.Signal();
			}
		} ) ) ];

		try {
			go.Set();
			Assert.True( winnerEntered.Wait( TestKit.Timeout ) );
			Assert.True( losersDone.Wait( TestKit.Timeout ) );
			Assert.Equal( 1, Volatile.Read( ref winners ) );
			Assert.True( opLock.IsLocked );
		} finally {
			releaseWinner.Set();
		}
		await Task.WhenAll( racers );
		Assert.Equal( 1, winners );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public void PdmOperationLock_EmptyOrWhitespaceOperationName_NormalizedSafely()
	{
		PdmOperationLock opLock = new();
		using IDisposable lease = opLock.AcquireOrThrow( "   " );
		Assert.Equal( "A PDM operation", opLock.ActiveOperation );
		Assert.Contains( "A PDM operation", opLock.FormatBusyMessage() );
	}

	[Fact]
	public async Task GetLatestInProgress_BlocksAllMutatingAndOpenActions_WhileAllowingReadOnlyInspection()
	{
		byte[] payload = "part-data-v1"u8.ToArray();
		EntryRow remoteEntry = new()
		{
			Id = 101,
			LatestId = 201,
			Name = "part.txt",
			FullName = @"root\part.txt",
			ReprType = EntryReprType.Both,
			Status = FileStatus.Ok,
		};
		HpVersion sampleVersion = new() { id = 201, name = "part.txt", windows_complete_name = @"root\part.txt" };

		await AssertGatedRpcHoldsLockAsync(
			gate => OdooMock.Create().WithVersionRead( 201, "part.txt", payload, gate, entryId: 101, withRootDir: true ),
			"Get Latest",
			async ( _, wf, _ ) => {
				PdmResult<DownloadOutcomeDto> res = await wf.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [ 101 ] ) );
				return res.IsSuccess;
			},
			async ( opLock, workflow, host ) => {
				EntryFileService entryFiles = new( opLock );
				QueryEntryDetails entryDetails = new();
				string localFile = host.WriteVaultText( "local.txt", "local" );

				foreach( Func<Task<PdmErrorCode?>> blocked in ( Func<Task<PdmErrorCode?>>[] )[
					async () => ( await workflow.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [ 101 ] ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [] ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteCommitAsync( new ExecuteCommitCommand( LocalPaths: [ localFile ] ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteCommitAsync( new ExecuteCommitCommand( LocalPaths: [] ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteCheckoutAsync( new ExecuteCheckoutCommand( EntryIds: [ 101 ], DownloadLatestFirst: false ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteCheckoutAsync( new ExecuteCheckoutCommand( EntryIds: [ 101 ], DownloadLatestFirst: true ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteUnCheckoutAsync( new ExecuteUnCheckoutCommand( [ 101 ] ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteLogicalDeleteAsync( new ExecuteLogicalDeleteCommand( [ 101 ] ) ) ).Error?.Code,
					async () => ( await workflow.ExecutePermanentDeleteAsync( new ExecutePermanentDeleteCommand( [ 101 ], ConfirmPermanentDeletion: true ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteRestoreDeletedAsync( new ExecuteRestoreCommand( DirectoryId: 1 ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteDownloadVersionsAsync( new ExecuteDownloadVersionsCommand( [ 201 ], DownloadTargetKind.WorkingFolder ) ) ).Error?.Code,
					async () => ( await workflow.ExecuteResumeDownloadAsync() ).Error?.Code,
					async () => ( await workflow.ClearResumableDownloadAsync() ).Error?.Code,
					async () => ( await workflow.UploadPreviewImageAsync( new UploadPreviewImageCommand( 201, ImageBytes: [ 0x89, 0x50, 0x4E, 0x47 ] ) ) ).Error?.Code,
				] )
					Assert.Equal( PdmErrorCode.OperationInProgress, await blocked() );

				foreach( Func<Task> action in ( Func<Task>[] )[
					() => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.Open ),
					() => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.LatestLocal ),
					() => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.LatestRemote ),
					() => entryFiles.OpenLatestRemoteAsync( 101 ),
					() => entryFiles.DownloadVersionAsync( sampleVersion, toTemp: true ),
					() => entryFiles.ExecuteMoveAsync( sampleVersion, entryFiles.PlanMove( sampleVersion, toTemp: true ) ),
				] )
					await Assert.ThrowsAsync<PdmOperationInProgressException>( action );

				foreach( Action action in ( Action[] )[
					() => entryFiles.OpenContainingFolders( [ remoteEntry ] ),
					() => entryFiles.OpenFolder( host.Vault ),
					() => entryFiles.OpenFile( localFile ),
					() => entryFiles.DeleteFiles( [ new FileInfo( localFile ) ] ),
					() => entryFiles.DeleteDirectory( host.Vault ),
				] )
					Assert.Throws<PdmOperationInProgressException>( action );

				Assert.Single( await entryDetails.GetHistoryAsync( remoteEntry ) );
				Assert.NotNull( await entryDetails.GetParentsAsync( remoteEntry ) );
				Assert.NotNull( await entryDetails.GetChildrenAsync( remoteEntry ) );
				Assert.NotNull( await entryDetails.GetPropertiesAsync( remoteEntry ) );
				Assert.Single( await entryDetails.GetVersionInfoAsync( remoteEntry ) );
				Assert.NotNull( await new QueryEntryList().LoadAsync( 1, "root", false, false, CancellationToken.None ) );
				Assert.NotNull( await new QueryTree().LoadAsync( null ) );
			},
			configureHost: h => h.WithRootDir(),
			assertResult: ( _, host ) => Assert.True( File.Exists( Path.Combine( host.Vault, "part.txt" ) ) ) );
	}

	[Fact]
	public async Task CheckoutLatestAsync_HoldsLockContinuouslyAcrossDownloadAndCheckoutPhases()
	{
		byte[] payload = "checkout-latest"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.WithVersionRead( 401, "box.txt", payload, entryId: 301 )
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 301, "box.txt", 401, @"root\box.txt", checkoutUser: false ) )
			.On( HpVersion.ModelName, "checkout_entry", true )
			.Host().WithNode();

		PdmOperationLock opLock = new();
		List<bool> transitions = [];
		opLock.StateChanged += () => transitions.Add( opLock.IsLocked );

		PdmResult<CheckoutOutcomeDto> res = await host.Workflow( opLock: opLock ).ExecuteCheckoutAsync(
			new ExecuteCheckoutCommand( EntryIds: [ 301 ], DownloadLatestFirst: true, IncludeDependencies: false ) );
		Assert.True( res.IsSuccess, res.Error?.Message );
		Assert.Equal( [ true, false ], transitions );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task CommitInProgress_RemainsLockedWhilePaused_AndReleasesOnCancel()
	{
		using ManualResetEventSlim commitCreated = new( false );
		RecordingReporter reporter = new( pausable: true );

		await using OdooTestHost host = OdooMock.Create()
			.On( HpPDMCommit.ModelName, "create", _ =>
			{
				reporter.PauseController?.RequestPause();
				commitCreated.Set();
				return 77;
			} )
			.On( HpPDMCommit.ModelName, "clear_commit", true )
			.Host();

		string filePath = host.WriteVaultText( "paused.txt", "paused payload" );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( reporter, opLock );

		Task<PdmResult<CommitOutcomeDto>> commitTask = Task.Run( () => workflow.ExecuteCommitAsync(
			new ExecuteCommitCommand( LocalPaths: [ filePath ] ) ) );
		Assert.True( commitCreated.Wait( TestKit.Timeout ) );
		await TestKit.WaitUntilAsync( () => reporter.PauseController?.State == OperationPauseState.Paused );

		Assert.Equal( OperationPauseState.Paused, reporter.PauseController?.State );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Commit", opLock.ActiveOperation );
		PdmResult<DeleteOutcomeDto> blockedDelete = await workflow.ExecuteLogicalDeleteAsync( new ExecuteLogicalDeleteCommand( [ 1 ] ) );
		Assert.Equal( PdmErrorCode.OperationInProgress, blockedDelete.Error?.Code );

		reporter.Cancel();
		_ = await commitTask.Wait5s();
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
	}

	[Fact]
	public async Task UnCheckoutAndDelete_ReleaseLockEvenWhenRpcErrors()
	{
		await using OdooTestHost host = OdooMock.Create().Default( JsonRpc.Error( "ServerError", "boom" ) ).Host();
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( opLock: opLock );

		foreach( Func<Task> op in ( Func<Task>[] )[
			() => workflow.ExecuteUnCheckoutAsync( new ExecuteUnCheckoutCommand( [ 10 ] ) ),
			() => workflow.ExecuteLogicalDeleteAsync( new ExecuteLogicalDeleteCommand( [ 10 ] ) ),
			() => workflow.ExecutePermanentDeleteAsync( new ExecutePermanentDeleteCommand( [ 10 ], ConfirmPermanentDeletion: true ) ),
		] ) {
			await op();
			Assert.False( opLock.IsLocked );
		}
	}

	[Fact]
	public async Task EntryFileService_DownloadVersionAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
	{
		byte[] payload = "version-download-lock"u8.ToArray();
		HpVersion version = TestKit.HpVer( 501, "ver.txt", payload, wcn: @"root\ver.txt" );
		await AssertGatedRpcHoldsLockAsync(
			gate => OdooMock.Create().WithVersionRead( 501, "ver.txt", payload, gate ),
			"Download Version",
			opLock => new EntryFileService( opLock ).DownloadVersionAsync( version, toTemp: false ),
			wf =>
			[
				async () => ( await wf.ExecuteLogicalDeleteAsync( new ExecuteLogicalDeleteCommand( [ 1 ] ) ) ).Error?.Code,
				async () => ( await wf.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [ 1 ] ) ) ).Error?.Code,
			],
			path => Assert.False( string.IsNullOrEmpty( path ) ) );
	}

	[Fact]
	public async Task EntryDetailsService_UploadPreviewImageAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
		=> await AssertGatedRpcHoldsLockAsync(
			gate => OdooMock.Create().OnGated( HpVersion.ModelName, "write", gate, true ),
			"Upload Preview Image",
			opLock => new PdmWorkflowService( new RecordingReporter(), operationLock: opLock )
				.UploadPreviewImageAsync( new UploadPreviewImageCommand( 601, ImageBytes: TestKit.MinimalPng ) ),
			wf =>
			[
				async () => ( await wf.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [ 1 ] ) ) ).Error?.Code,
				async () => ( await wf.ExecuteCheckoutAsync( new ExecuteCheckoutCommand( EntryIds: [ 1 ], DownloadLatestFirst: false ) ) ).Error?.Code,
			],
			res => {
				Assert.True( res.IsSuccess );
				Assert.True( res.Value!.Uploaded );
			} );

	[Fact]
	public async Task EntryFileService_OpenLatestRemoteAsync_BlocksLaunchIfPdmLockAcquiredMidDownload()
	{
		using RpcGate gate = new();
		await using OdooTestHost host = OdooMock.Create()
			.WithVersionRead( 701, "preview.txt", "preview-race"u8.ToArray(), gate ).Host();
		PdmOperationLock opLock = new();

		Task previewTask = Task.Run( () => new EntryFileService( opLock ).OpenLatestRemoteAsync( 700 ) );
		gate.WaitStarted();
		using IDisposable commitLease = opLock.AcquireOrThrow( "Commit" );
		gate.Release();
		await Assert.ThrowsAsync<PdmOperationInProgressException>( () => previewTask.Wait5s() );
	}

	[Fact]
	public async Task ClearResumableDownload_AcquiresAndReleasesLock_AndSupportsReentrancy()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:1" );
		PdmOperationLock opLock = new();
		List<(bool Locked, string? Op)> transitions = [];
		opLock.StateChanged += () => transitions.Add( (opLock.IsLocked, opLock.ActiveOperation) );

		PdmWorkflowService workflow = env.Workflow( opLock: opLock );
		Assert.True( ( await workflow.ClearResumableDownloadAsync() ).IsSuccess );
		Assert.Equal( [ (true, "Clear Saved Download"), (false, null) ], transitions );
		Assert.False( opLock.IsLocked );

		transitions.Clear();
		using( IDisposable outer = opLock.AcquireOrThrow( "Clear Saved Download" ) ) {
			Assert.True( ( await workflow.ClearResumableDownloadAsync() ).IsSuccess );
			Assert.True( opLock.IsLocked );
		}
		Assert.Equal( [ (true, "Clear Saved Download"), (false, null) ], transitions );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public void PdmOperationInProgressException_FromMessage_PreservesPreformattedMessage()
	{
		const string Preformatted = "Cannot start Checkout while Get Latest is running.";
		PdmOperationInProgressException preserved = PdmOperationInProgressException.FromMessage( Preformatted );
		Assert.Equal( Preformatted, preserved.Message );

		PdmOperationInProgressException fallback = PdmOperationInProgressException.FromMessage( "   ", "Get Latest", "Checkout" );
		Assert.Equal( PdmOperationInProgressException.FormatBusy( "Get Latest", "Checkout" ), fallback.Message );
	}

	[Fact]
	public async Task OuterScopedAcquire_AllowsReentrantGetLatestAndCheckoutWorkflows()
	{
		byte[] payload = "reentrant-lock"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.WithVersionRead( 401, "box.txt", payload, entryId: 301, withRootDir: true )
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 301, "box.txt", 401, @"root\box.txt", checkoutUser: false ) )
			.On( HpVersion.ModelName, "checkout_entry", true )
			.Host().WithRootDir().WithNode();

		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( opLock: opLock );

		using( IDisposable? lease = opLock.TryAcquire( "Get Latest" ) ) {
			Assert.NotNull( lease );
			PdmResult<DownloadOutcomeDto> getLatest = await workflow.ExecuteGetLatestAsync(
				new ExecuteGetLatestCommand( EntryIds: [ 301 ] ) );
			Assert.True( getLatest.IsSuccess, getLatest.Error?.Message );
			Assert.True( opLock.IsHeldByCurrentFlow );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Commit" ) ) );
		}
		Assert.False( opLock.IsLocked );

		using( IDisposable? lease = opLock.TryAcquire( "Checkout" ) ) {
			Assert.NotNull( lease );
			PdmResult<CheckoutOutcomeDto> checkout = await workflow.ExecuteCheckoutAsync(
				new ExecuteCheckoutCommand( EntryIds: [ 301 ], DownloadLatestFirst: true, IncludeDependencies: false ) );
			Assert.True( checkout.IsSuccess, checkout.Error?.Message );
			Assert.True( opLock.IsHeldByCurrentFlow );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Commit" ) ) );
		}
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task OdooLookupCache_LoadAsync_HonorsCancellationTokenMidRpc()
	{
		using RpcGate gate = new();
		await using OdooTestHost host = OdooMock.Create()
			.Default( _ => gate.Enter<object>( Array.Empty<object>() ) ).Host();

		using CancellationTokenSource cts = new();
		Task<OdooLookupCache> loadTask = OdooLookupCache.LoadAsync( cts.Token );
		gate.WaitStarted( "OdooLookupCache.LoadAsync did not issue RPC" );
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => loadTask.Wait5s() );
	}
}