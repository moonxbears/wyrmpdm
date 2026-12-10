using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;

using HackPDM.Presentation.Imaging;

namespace HackPDM.Tests.Core;

public sealed class CoreRefactorContractsTests : IDisposable
{
	private readonly TempDir _tempDir = new( "contracts" );
	public void Dispose() => _tempDir.Dispose();

	[Fact]
	public void HpUser_AllFields_IsTwoFieldSubset_WhileTrySetFieldAndToOdooCoverAllSevenFields()
	{
		Assert.Equal( [ nameof( HpUser.name ), nameof( HpUser.active ) ], HpUser.AllFields );

		HpUser user = new() { id = 15 };
		(string Field, object Value, object ExpectedOut)[] fields =
		[
			( nameof( HpUser.name ), "Alice", "Alice" ),
			( nameof( HpUser.login ), "alice", "alice" ),
			( nameof( HpUser.email ), "alice@example.com", "alice@example.com" ),
			( nameof( HpUser.signature ), "Sig", "Sig" ),
			( nameof( HpUser.login_date ), "2025-02-03 04:05:06", "2025-02-03 04:05:06" ),
			( nameof( HpUser.active ), true, 1 ),
			( nameof( HpUser.company_id ), new object[] { 3, "Acme" }, 3 ),
		];
		foreach( var (field, value, _) in fields )
			Assert.True( user.TrySetField( field, value ) );
		Assert.False( user.TrySetField( "unknown_field", "ignored" ) );

		Assert.Equal( "Alice", user.name );
		Assert.Equal( "alice", user.login );
		Assert.Equal( "alice@example.com", user.email );
		Assert.Equal( "Sig", user.signature );
		Assert.Equal( new DateTime( 2025, 2, 3, 4, 5, 6 ), user.login_date );
		Assert.True( user.active );
		Assert.Equal( 3, user.company_id?.id );
		Assert.Equal( "Acme", user.company_id?.name );

		Dictionary<string, object?> outbound = user.ToOdoo();
		Assert.Equal( 7, outbound.Count );
		foreach( var (field, _, expected) in fields )
			Assert.Equal( expected, outbound[ field ] );
	}

	private sealed class GetterSpyRecord
	{
		public string? Keep { get; set; }
		public int ExcludedGetterCalls { get; set; }
	}

	private sealed class ColdExcludedModel : HpRecord<ColdExcludedModel>, IOdooModel<ColdExcludedModel>
	{
		public static string ModelName => "hp.cold.excluded";
		public static OdooFieldMap<ColdExcludedModel> FieldMap { get; } = new(
			OdooField<ColdExcludedModel>.String( "name", static ( r, v ) => r.Name = v, static r => r.Name ),
			OdooField<ColdExcludedModel>.Bytes( "heavy_blob", static ( r, v ) => r.HeavyBlob = v, static r => r.HeavyBlob ) );
		public new static string[] UsualExcludedFields { get; } = [ "heavy_blob" ];

		public string? Name { get; set; }
		public byte[]? HeavyBlob { get; set; }
	}

	[Fact]
	public void HpRecord_UsualExcludedFields_ResolvesOnColdDerivedType_WithoutPriorInitialization()
	{
		string[] coldBase = Assert.IsType<string[]>( HpRecord<ColdExcludedModel>.UsualExcludedFields );
		Assert.Equal( [ "heavy_blob" ], coldBase );
		Assert.Equal( [ "heavy_blob" ], ColdExcludedModel.UsualExcludedFields );

		string[] versionBase = Assert.IsType<string[]>( HpRecord<HpVersion>.UsualExcludedFields );
		Assert.Equal( [ nameof( HpVersion.preview_image ), nameof( HpVersion.file_contents ) ], versionBase );
		Assert.Equal( [ nameof( HpVersion.preview_image ), nameof( HpVersion.file_contents ) ], HpVersion.UsualExcludedFields );
	}

	[Fact]
	public void OdooFieldMap_ToOdoo_SkipsExcludedFieldGettersBeforeEvaluation_AndHpVersionExcludesBlobs()
	{
		OdooFieldMap<GetterSpyRecord> spyMap = new(
			OdooField<GetterSpyRecord>.String( "keep", static ( r, v ) => r.Keep = v, static r => r.Keep ),
			OdooField<GetterSpyRecord>.String( "heavy_blob", static ( _, _ ) => { }, static r =>
			{
				r.ExcludedGetterCalls++;
				throw new InvalidOperationException( "Excluded field getter should not be invoked." );
			} ) );

		GetterSpyRecord spy = new() { Keep = "ok" };
		Dictionary<string, object?> filtered = spyMap.ToOdoo( spy, [ "heavy_blob" ] );
		Assert.Equal( 0, spy.ExcludedGetterCalls );
		Assert.Equal( "ok", Assert.Single( filtered ).Value );

		HpVersion version = new()
		{
			id = 42,
			name = "part.sldprt",
			checksum = "abc",
			preview_image = [ 1, 2, 3 ],
			file_contents = [ 4, 5, 6 ],
		};
		Dictionary<string, object?> withoutBlobs = HpVersion.FieldMap.ToOdoo( version, HpVersion.UsualExcludedFields );
		Assert.False( withoutBlobs.ContainsKey( nameof( HpVersion.preview_image ) ) );
		Assert.False( withoutBlobs.ContainsKey( nameof( HpVersion.file_contents ) ) );
		Assert.Equal( "part.sldprt", withoutBlobs[ nameof( HpVersion.name ) ] );
		Assert.Equal( "abc", withoutBlobs[ nameof( HpVersion.checksum ) ] );

		Dictionary<string, object?> computed = version.ComputeValues( includeEmpty: false, excludedFields: HpVersion.UsualExcludedFields );
		Assert.False( computed.ContainsKey( nameof( HpVersion.preview_image ) ) );
		Assert.False( computed.ContainsKey( nameof( HpVersion.file_contents ) ) );
		Assert.Equal( 42, computed[ nameof( HpRecordBase.id ) ] );
	}

	[Fact]
	public void IrAttachment_RoundTrips_ViaRepositoryPopulateFromJsonAndToOdoo()
	{
		Assert.Equal( "ir.attachment", IrAttachment.ModelName );
		Assert.Equal( [
			nameof( IrAttachment.name ), nameof( IrAttachment.res_model ), nameof( IrAttachment.checksum ),
			nameof( IrAttachment.mimetype ), nameof( IrAttachment.type ), nameof( IrAttachment.file_size ),
			nameof( IrAttachment.res_id ),
		], IrAttachment.AllFields );

		const string json = """
			[{"id":88,"name":"bracket.step","res_model":"hp.version","checksum":"deadbeef",
			  "mimetype":"application/octet-stream","type":"binary","file_size":1024,
			  "res_id":[77,"bracket.step"],"description":"extra-unmapped"}]
			""";
		using JsonDocument doc = JsonDocument.Parse( json );
		IrAttachment att = Assert.Single( Repository<IrAttachment>.PopulateFromJson( doc.RootElement ) );

		Assert.True( att.IsRecord );
		Assert.Equal( 88, att.id );
		Assert.Equal( "bracket.step", att.name );
		Assert.Equal( "hp.version", att.res_model );
		Assert.Equal( "deadbeef", att.checksum );
		Assert.Equal( "application/octet-stream", att.mimetype );
		Assert.Equal( "binary", att.type );
		Assert.Equal( 1024, att.file_size );
		Assert.Equal( 77, att.res_id?.id );
		Assert.Equal( "bracket.step", att.res_id?.name );
		Assert.Equal( "extra-unmapped", att.HashedValues[ "description" ] );

		Dictionary<string, object?> outbound = att.ToOdoo();
		Assert.Equal( "bracket.step", outbound[ nameof( IrAttachment.name ) ] );
		Assert.Equal( "hp.version", outbound[ nameof( IrAttachment.res_model ) ] );
		Assert.Equal( 77, outbound[ nameof( IrAttachment.res_id ) ] );
		Assert.Equal( 1024, outbound[ nameof( IrAttachment.file_size ) ] );
	}

	[Theory]
	[InlineData( "\"UnknownValue\"" )]
	[InlineData( "\"\"" )]
	[InlineData( "\"   \"" )]
	[InlineData( "\"0\"" )]
	[InlineData( "\"99\"" )]
	[InlineData( "99" )]
	[InlineData( "-1" )]
	[InlineData( "null" )]
	[InlineData( "true" )]
	[InlineData( "{ \"nested\": 1 }" )]
	[InlineData( "[ 1, 2 ]" )]
	public void NonZeroEnumFallbacks_PreserveNonZeroDefaults_OnCorruptOrUnknownJson( string rawToken )
	{
		string json = $$"""
			{"WindowSettings":{"Windows":{"Probe":{"Title":"Probe","WindowKind":{{rawToken}} } } },
			 "WorkspaceLayout":{"DetailsDock":{{rawToken}},"PreviewPlacement":{{rawToken}} } }
			""";
		AppUiConfig parsed = JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions )!;
		Assert.Equal( WindowKind.Overlapped, parsed.Win.PresetWindowConfig[ "Probe" ].WindowKind );
		Assert.Equal( DetailsDockPosition.Bottom, parsed.WorkspaceLayout.DetailsDock );
		Assert.Equal( PreviewDockPlacement.AfterDetails, parsed.WorkspaceLayout.PreviewPlacement );
	}

	[Fact]
	public void SafeEnumJsonConverters_WriteOutOfRangeValuesUsingFallbackNames_AndParseCaseInsensitively()
	{
		const string json = """
			{"WindowSettings":{"Windows":{"Probe":{"Title":"Probe","WindowKind":"compactoverlay"}}},
			 "WorkspaceLayout":{"FoldersDock":"right","DetailsDock":"right","PreviewPlacement":"beforedetails"}}
			""";
		AppUiConfig parsed = JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions )!;
		Assert.Equal( WindowKind.CompactOverlay, parsed.Win.PresetWindowConfig[ "Probe" ].WindowKind );
		Assert.Equal( FolderDockSide.Right, parsed.WorkspaceLayout.FoldersDock );
		Assert.Equal( DetailsDockPosition.Right, parsed.WorkspaceLayout.DetailsDock );
		Assert.Equal( PreviewDockPlacement.BeforeDetails, parsed.WorkspaceLayout.PreviewPlacement );

		string serialized = JsonSerializer.Serialize(
			new WindowConfigData { Title = "Probe", WindowKind = WindowKind.CompactOverlay },
			AppUiConfigJsonContext.Default.WindowConfigData );
		Assert.Contains( "\"WindowKind\":\"CompactOverlay\"", serialized );
	}

	[Fact]
	public async Task AtomicFileStore_WriteAndRollbackTempOnError_LeavesTargetUntouched()
	{
		string target = _tempDir.Combine( "nested", "data.json" );
		string dir = Path.GetDirectoryName( target )!;
		void AssertTarget( string expected )
		{
			Assert.Equal( expected, File.ReadAllText( target ) );
			Assert.Empty( Directory.GetFiles( dir, "*.tmp" ) );
		}

		AtomicFileStore.WriteAtomic( target, "{\"v\":1}" );
		AssertTarget( "{\"v\":1}" );
		await AtomicFileStore.WriteAtomicAsync( target, "{\"v\":2}"u8.ToArray(), flushToDisk: true );
		AssertTarget( "{\"v\":2}" );
		Assert.Throws<InvalidOperationException>( () => AtomicFileStore.WriteAtomic(
			target, "{\"v\":999}", prepareTempFile: _ => throw new InvalidOperationException( "abort before move" ) ) );
		AssertTarget( "{\"v\":2}" );
	}

	[Fact]
	public async Task AtomicFileStore_ConcurrentWriters_AlwaysLeaveValidPayloadAndNoTempFiles()
	{
		string concurrentDir = _tempDir.Combine( "concurrent" );
		string target = Path.Combine( concurrentDir, "shared.txt" );
		string[] payloads = [ .. Enumerable.Range( 0, 12 ).Select( i => $"PAYLOAD-{i:D2}-{new string( 'X', 2048 )}" ) ];

		static async Task RunAllAtOnceAsync( int count, Action<int> action )
		{
			using ManualResetEventSlim go = new( false );
			Task[] tasks = [ .. Enumerable.Range( 0, count ).Select( i => Task.Run( () =>
			{
				go.Wait();
				action( i );
			} ) ) ];
			go.Set();
			await Task.WhenAll( tasks );
		}

		await RunAllAtOnceAsync( payloads.Length, i => {
			string distinctTarget = Path.Combine( concurrentDir, $"distinct-{i}.txt" );
			AtomicFileStore.WriteAtomic( distinctTarget, payloads[ i ] );
			Assert.Equal( payloads[ i ], File.ReadAllText( distinctTarget ) );
		} );

		int successes = 0;
		await RunAllAtOnceAsync( payloads.Length, i => {
			for( int round = 0; round < 5; round++ ) {
				try {
					AtomicFileStore.WriteAtomic( target, payloads[ i ] );
					Interlocked.Increment( ref successes );
				} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) { }
			}
		} );

		Assert.True( successes > 0 );
		Assert.Contains( File.ReadAllText( target ), payloads );
		Assert.Empty( Directory.GetFiles( concurrentDir, "*.tmp" ) );
	}

	[Fact]
	public void AtomicFileStore_TryBackUp_HasBackup_AndTryDelete_WorkAcrossEdgeCases()
	{
		string target = _tempDir.Combine( "backups", "config.json" );
		Assert.Null( AtomicFileStore.TryBackUp( target ) );
		Assert.False( AtomicFileStore.HasBackup( target ) );

		AtomicFileStore.WriteAtomic( target, "corrupt-1" );
		string? firstBackup = AtomicFileStore.TryBackUp( target, suffix: "corrupt", useUtcTimestamp: true );
		string? secondBackup = AtomicFileStore.TryBackUp( target, suffix: "corrupt", useUtcTimestamp: true );
		Assert.NotNull( firstBackup );
		Assert.NotNull( secondBackup );
		Assert.NotEqual( firstBackup, secondBackup );
		Assert.True( File.Exists( firstBackup ) );
		Assert.True( File.Exists( secondBackup ) );
		Assert.True( AtomicFileStore.HasBackup( target, suffix: "corrupt" ) );
		Assert.False( AtomicFileStore.HasBackup( target, suffix: "other" ) );

		File.SetAttributes( target, FileAttributes.ReadOnly );
		AtomicFileStore.TryDelete( target );
		Assert.False( File.Exists( target ) );
		foreach( string? p in new[] { target, null, string.Empty } )
			AtomicFileStore.TryDelete( p );
	}

	[Fact]
	public async Task AtomicFileStore_UnixFileMode0600_AppliesOnUnixAndSucceedsOnWindows()
	{
		UnixFileMode mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
		string syncPath = _tempDir.Combine( "perms", "sync.dat" );
		string asyncPath = _tempDir.Combine( "perms", "async.dat" );

		AtomicFileStore.WriteAtomic( syncPath, "secret-sync"u8, unixMode: mode0600 );
		await AtomicFileStore.WriteAtomicAsync( asyncPath, "secret-async"u8.ToArray(), unixMode: mode0600 );

		Assert.Equal( "secret-sync", File.ReadAllText( syncPath ) );
		Assert.Equal( "secret-async", File.ReadAllText( asyncPath ) );
		if( !OperatingSystem.IsWindows() ) {
			Assert.Equal( mode0600, File.GetUnixFileMode( syncPath ) );
			Assert.Equal( mode0600, File.GetUnixFileMode( asyncPath ) );
		}
	}

	private sealed class ProbeOp(
		Func<string, string>? prep = null,
		Func<string, OpContext, Task<int>>? execute = null,
		Func<int, string>? finish = null,
		Action<string>? rollback = null ) : IOp<string, string, int, string>
	{
		public ValueTask<string> PrepAsync( string request, OpContext context )
			=> ValueTask.FromResult( prep is not null ? prep( request ) : $"plan-{request}" );
		public Task<int> ExecuteAsync( string plan, OpContext context )
			=> execute is not null ? execute( plan, context ) : Task.FromResult( 1 );
		public ValueTask<string> FinishAsync( int outcome, OpContext context )
			=> ValueTask.FromResult( finish is not null ? finish( outcome ) : "ok" );
		public Task RollbackAsync( string plan, OpContext context )
		{
			rollback?.Invoke( plan );
			return Task.CompletedTask;
		}
	}

	private static ProbeOp CreateCancellableOp( TaskCompletionSource entered, List<string> rolledBack ) => new(
		execute: async ( _, ctx ) => {
			entered.SetResult();
			await Task.Delay( Timeout.InfiniteTimeSpan, ctx.Token );
			return 1;
		},
		rollback: rolledBack.Add );

	[Fact]
	public async Task OpRunner_ExecutesPrepExecuteFinishInOrder_AndRejectsWhenLockBusy()
	{
		List<string> trace = [];
		PdmOperationLock opLock = new();
		RecordingReporter reporter = new();

		ProbeOp op = new(
			prep: req =>
			{
				Assert.True( opLock.IsHeldByCurrentFlow );
				trace.Add( $"prep:{req}" );
				return $"plan:{req}";
			},
			execute: ( plan, ctx ) =>
			{
				trace.Add( $"exec:{plan}" );
				ctx.Log( StatusMessage.INFO, "step" );
				return Task.FromResult( 42 );
			},
			finish: outcome =>
			{
				trace.Add( $"finish:{outcome}" );
				return $"done:{outcome}";
			} );

		OpRunResult<string> result = await OpRunner.RunAsync(
			op, "item", new OpContext( reporter, operationLock: opLock ), new OpRunOptions( OperationName: "Probe" ) );
		Assert.True( result.Completed );
		Assert.Equal( "done:42", result.Value );
		Assert.Equal( [ "prep:item", "exec:plan:item", "finish:42" ], trace );
		Assert.False( opLock.IsLocked );
		Assert.Equal( 1, reporter.BeginCount );
		Assert.Equal( 1, reporter.CompletedCount );
		Assert.Contains( reporter.Logs, l => l.Message == "step" );

		await using( await TestKit.HoldLockAsync( opLock, "OtherOp" ) ) {
			RecordingReporter busyReporter = new();
			int prepCalls = 0;
			ProbeOp rejectedOp = new( prep: _ =>
			{
				Interlocked.Increment( ref prepCalls );
				return "p";
			} );

			PdmOperationInProgressException ex = await Assert.ThrowsAsync<PdmOperationInProgressException>( () =>
				OpRunner.RunAsync( rejectedOp, "x",
					new OpContext( busyReporter, operationLock: opLock ),
					new OpRunOptions( OperationName: "BlockedOp" ) ) );
			Assert.Equal( "OtherOp", ex.ActiveOperation );
			Assert.Equal( "BlockedOp", ex.AttemptedOperation );
			Assert.Equal( 0, prepCalls );
			Assert.Equal( 0, busyReporter.BeginCount );
			Assert.Equal( 0, busyReporter.CompletedCount );
		}
	}

	[Fact]
	public async Task OpRunner_RollbackHook_RunsOnlyWhenPlanExists_AndDoesNotMaskOriginalError()
	{
		int prepRollbackCount = 0;
		RecordingReporter prepReporter = new();
		ProbeOp prepFailOp = new(
			prep: _ => throw new InvalidOperationException( "prep failed" ),
			rollback: _ => prepRollbackCount++ );

		await Assert.ThrowsAsync<InvalidOperationException>(
			() => OpRunner.RunAsync( prepFailOp, "req", new OpContext( prepReporter ) ) );
		Assert.Equal( 0, prepRollbackCount );
		Assert.Equal( 1, prepReporter.CompletedCount );

		List<string> rolledBackPlans = [];
		RecordingReporter execReporter = new();
		ProbeOp execFailOp = new(
			execute: ( _, _ ) => throw new IOException( "disk full" ),
			rollback: plan =>
			{
				rolledBackPlans.Add( plan );
				throw new InvalidOperationException( "rollback secondary failure" );
			} );

		IOException thrown = await Assert.ThrowsAsync<IOException>(
			() => OpRunner.RunAsync( execFailOp, "A", new OpContext( execReporter ) ) );
		Assert.Equal( "disk full", thrown.Message );
		Assert.Equal( [ "plan-A" ], rolledBackPlans );
		Assert.Equal( 1, execReporter.CompletedCount );
	}

	[Fact]
	public async Task OpRunner_Cancellation_TriggersRollback_ForReporterAndExternalTokens()
	{
		static async Task<ProbeOp> RunCancelledCaseAsync( string req, bool cancelExternal, bool expectThrow )
		{
			RecordingReporter reporter = new();
			List<string> rolledBack = [];
			int cancelledCallbacks = 0;
			using CancellationTokenSource externalCts = new();
			TaskCompletionSource entered = TestKit.Tcs();
			ProbeOp op = CreateCancellableOp( entered, rolledBack );

			Task<OpRunResult<string>> runTask = OpRunner.RunAsync(
				op, req, new OpContext( reporter ),
				new OpRunOptions( OnCancelledAsync: _ =>
				{
					cancelledCallbacks++;
					return Task.CompletedTask;
				} ),
				externalToken: cancelExternal ? externalCts.Token : default );

			await entered.Task.Wait5s();
			if( cancelExternal )
				await externalCts.CancelAsync();
			else
				reporter.Cancel();

			if( expectThrow )
				await Assert.ThrowsAnyAsync<OperationCanceledException>( () => runTask.Wait5s() );
			else {
				OpRunResult<string> result = await runTask.Wait5s();
				Assert.False( result.Completed );
				Assert.Null( result.Value );
			}
			Assert.Equal( [ $"plan-{req}" ], rolledBack );
			Assert.Equal( 1, cancelledCallbacks );
			Assert.Equal( 1, reporter.CompletedCount );
			return op;
		}

		// 1. Reporter cancellation returns Completed=false, runs rollback and OnCancelledAsync
		ProbeOp sampleOp = await RunCancelledCaseAsync( "R", cancelExternal: false, expectThrow: false );
		// 2. External token cancellation throws OperationCanceledException after single rollback & callback
		await RunCancelledCaseAsync( "E", cancelExternal: true, expectThrow: true );

		// 3. Pre-cancelled external token rejects immediately without BeginOperation
		RecordingReporter preReporter = new();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			OpRunner.RunAsync( sampleOp, "P", new OpContext( preReporter ), externalToken: TestKit.Canceled ) );
		Assert.Equal( 0, preReporter.BeginCount );
	}

	[Fact]
	public async Task OpRunner_PauseAndResume_GatesWorkScopeAndWaitIfPaused()
	{
		RecordingReporter reporter = new( pausable: true );
		ConcurrentQueue<OperationPauseState> observedStates = new();
		TaskCompletionSource inWorkScope = TestKit.Tcs();
		TaskCompletionSource releaseWorkScope = TestKit.Tcs();
		TaskCompletionSource reachedWaitGate = TestKit.Tcs();

		ProbeOp pauseOp = new(
			execute: async ( _, ctx ) =>
			{
				using( ctx.EnterWorkScope() )
				{
					inWorkScope.SetResult();
					await releaseWorkScope.Task;
				}
				reachedWaitGate.SetResult();
				await ctx.WaitIfPausedAsync();
				return 7;
			},
			finish: outcome => $"res:{outcome}" );

		Task<OpRunResult<string>> runTask = OpRunner.RunAsync(
			pauseOp, "req", new OpContext( reporter ),
			new OpRunOptions( CanPause: true, OnPauseChanged: observedStates.Enqueue ) );

		await inWorkScope.Task.Wait5s();
		reporter.PauseController!.RequestPause();
		Assert.Equal( OperationPauseState.Pausing, reporter.PauseController.State );

		releaseWorkScope.SetResult();
		await reachedWaitGate.Task.Wait5s();
		await TestKit.WaitUntilAsync( () => reporter.PauseController.State == OperationPauseState.Paused );
		Assert.Equal( OperationPauseState.Paused, reporter.PauseController.State );
		Assert.False( runTask.IsCompleted );

		reporter.PauseController.Resume();
		OpRunResult<string> done = await runTask.Wait5s();
		Assert.True( done.Completed );
		Assert.Equal( "res:7", done.Value );
		Assert.True( reporter.LastCanPause );
		Assert.Contains( OperationPauseState.Pausing, observedStates );
		Assert.Contains( OperationPauseState.Paused, observedStates );
		Assert.Contains( OperationPauseState.Running, observedStates );
	}

	[Fact]
	public void QueryTree_Shape_MergesRemoteAndLocalInMemoryWithoutDiskOrRpc()
	{
		SubdirectoryDto remote = new( 1, "root", [ new( 2, "Zebra", [], [] ), new( 3, "Alpha", [], [] ) ], [] );
		HashSet<string> localPaths = new( StringComparer.Ordinal ) { "root/alpha", @"root\LocalOnly\Sub" };

		DirectoryNode root = QueryTree.Shape( remote, "root", localPaths, rootExists: true );
		Assert.True( root.ExistsLocally );
		Assert.Equal( [ "Alpha", "LocalOnly", "Zebra" ], root.Children.Select( c => c.Name ).ToArray() );

		DirectoryNode AssertNode( string name, bool isRemote, bool existsLocally )
		{
			DirectoryNode node = root.FindChild( name )!;
			Assert.Equal( isRemote, node.IsRemote );
			Assert.Equal( existsLocally, node.ExistsLocally );
			return node;
		}
		AssertNode( "Alpha", isRemote: true, existsLocally: true );
		AssertNode( "Zebra", isRemote: true, existsLocally: false );
		Assert.Equal( "Sub", Assert.Single( AssertNode( "LocalOnly", isRemote: false, existsLocally: true ).Children ).Name );
	}

	[Fact]
	public void QueryEntryList_Shape_ProjectsRemoteAndLocalRowsInMemory()
	{
		OdooDefaults defaults = new()
		{
			OdooId = 10,
			Lookups = new OdooLookupCache
			{
				RestrictTypes = true,
				IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "Me" } },
				ExtToType = new( StringComparer.OrdinalIgnoreCase ) { [ ".txt" ] = new HpType { id = 1, file_ext = "txt" } },
			},
		};
		RemoteEntryDto[] remote =
		[
			new( "ok.txt", 1, "txt", null, null, @"root\ok.txt", 3, 11, null, "aaaa", DateTime.UtcNow, Deleted: false ),
			new( "missing.txt", 2, "txt", null, null, @"root\missing.txt", 5, 12, null, "bbbb", DateTime.UtcNow, Deleted: false ),
			new( "deleted.txt", 3, "txt", 10, null, @"root\deleted.txt", 5, 13, null, "cccc", DateTime.UtcNow, Deleted: true ),
		];
		HackFile?[] resolvedLocals =
		[
			new HackFile( "ok.txt", null, ".txt", modifiedDate: DateTime.UtcNow, sha1Checksum: "aaaa", fileSize: 3 ),
			null, null,
		];
		HackFile[] localOnly = [ new( "new.txt", null, ".txt", fileSize: 10 ), new( "weird.bin", null, ".bin", fileSize: 10 ) ];

		EntryListResult shaped = QueryEntryList.Shape( remote, resolvedLocals, localOnly, defaults, filterUnknownTypes: false );
		Assert.Equal( 3, shaped.RemoteCount );
		Assert.Equal( 2, shaped.LocalOnlyCount );
		Assert.Equal( 1, shaped.LocalAndRemoteCount );
		Assert.Equal( 5, shaped.Rows.Count );
		Assert.Equal( EntryReprType.Remote, shaped.Rows[ 1 ].ReprType );
		Assert.Equal(
			[ FileStatus.Ok, FileStatus.Ro, FileStatus.Dt, FileStatus.Lo, FileStatus.Ft ],
			shaped.Rows.Select( r => r.Status ).ToArray() );
	}

	[Fact]
	public void QueryEntryDetails_ShapeMethods_ProjectRowsInMemory()
	{
		HpUser alice = new() { id = 7, name = "Alice" };
		Dictionary<int, HpUser> users = new() { [ 7 ] = alice };

		HpVersion v1 = new()
		{
			id = 101,
			name = "part.sldprt",
			checksum = "sha1",
			file_size = 512,
			file_modify_stamp = new DateTime( 2025, 1, 1 ),
			dir_id = new Many2One { id = 4, name = "root / Parts" },
			HashedValues = { [ "create_uid" ] = new object[] { 7, "Alice" } },
		};
		HpVersion v2 = new()
			{ id = 102, name = "part.sldprt", file_size = 1024, WinPathway = "Parts", HashedValues = { [ "create_uid" ] = 7 } };

		List<HistoryRow> history = QueryEntryDetails.ShapeHistory( [ v1, v2 ], users );
		Assert.Equal( [ 102, 101 ], history.Select( h => h.Version ).ToArray() );
		Assert.All( history, h => Assert.Same( alice, h.ModUser ) );

		List<ParentRow> parents = QueryEntryDetails.ShapeRelatedRows(
			[ v1, v2 ],
			static v => new ParentRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway },
			static r => r.Version );
		Assert.Equal( [ 102, 101 ], parents.Select( p => p.Version ).ToArray() );

		HpVersionProperty[] props =
		[
			new() { id = 0, prop_name = "Ignored", text_value = "skip" },
			new() { id = 1, version_id = 101, sw_config_name = "Default", prop_name = "Material", text_value = "Steel" },
			new() { id = 2, version_id = 102, sw_config_name = "", prop_name = "Mass", number_value = 2.5d },
		];
		List<PropertiesRow> shapedProps = QueryEntryDetails.ShapeProperties( props );
		Assert.Equal( 2, shapedProps.Count );
		Assert.Equal( 102, shapedProps[ 0 ].Version );
		Assert.Equal( PropertyType.Number, shapedProps[ 0 ].Type );
		Assert.Equal( 2.5d, shapedProps[ 0 ].ValueData );
		Assert.Equal( 101, shapedProps[ 1 ].Version );
		Assert.Equal( PropertyType.Text, shapedProps[ 1 ].Type );
		Assert.Equal( "Steel", shapedProps[ 1 ].ValueData );

		Assert.Empty( QueryEntryDetails.ShapeVersionInfo( null ) );
		VersionRow info = Assert.Single( QueryEntryDetails.ShapeVersionInfo( v1 ) );
		Assert.Equal( 101, info.Id );
		Assert.Equal( "root / Parts", info.OdooCompletePath );
	}

	[Fact]
	public void QuerySearch_And_QueryDependencies_ShapeMethods_WorkPurelyInMemory()
	{
		OdooRow[] serverRows =
		[
			new() { [ nameof( HpEntry.id ) ] = 1, [ nameof( HpEntry.name ) ] = "a.txt", [ "directory_complete_name" ] = "root / A" },
			new() { [ nameof( HpEntry.id ) ] = 2, [ nameof( HpEntry.name ) ] = "b.txt", [ "directory_complete_name" ] = "root / B" },
		];
		SearchRow singleServer = Assert.Single( QuerySearch.ShapeServerRows( serverRows, maxResults: 1 ) );
		Assert.Equal( 1, singleServer.Id );
		Assert.Equal( "a.txt", singleServer.Name );
		Assert.Equal( "root / A", singleServer.Directory );

		(FileInfo File, string ServerDirectory)[] localFiles =
		[
			( new FileInfo( _tempDir.Combine( "matched.txt" ) ), "root / Sub" ),
			( new FileInfo( _tempDir.Combine( "local1.txt" ) ), "root / Sub" ),
			( new FileInfo( _tempDir.Combine( "local2.txt" ) ), "root / Sub" ),
		];
		Dictionary<string, HashSet<string>> remoteMap = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "MATCHED.TXT" ] = new( StringComparer.OrdinalIgnoreCase ) { "ROOT / SUB" },
		};
		SearchRow singleLocal = Assert.Single( QuerySearch.ShapeLocalOnlyRows( localFiles, remoteMap, maxResults: 1 ) );
		Assert.Null( singleLocal.Id );
		Assert.Equal( "local1.txt", singleLocal.Name );

		HpVersion mineHistorical = new() { id = 1, entry_id = 10, checkout_user = null };
		HpVersion otherHistorical = new() { id = 2, entry_id = 20, checkout_user = null };
		HpVersion alreadySet = new() { id = 3, entry_id = 10, checkout_user = 99 };
		HpEntry[] entries = [ new() { id = 10, checkout_user = 5 }, new() { id = 20, checkout_user = 9 } ];
		QueryDependencies.ShapeCheckoutOwnership( [ mineHistorical, otherHistorical, alreadySet ], entries, currentUserId: 5 );

		Assert.True( mineHistorical.IsEntryCheckedOutToCurrentUser );
		Assert.False( otherHistorical.IsEntryCheckedOutToCurrentUser );
		Assert.Null( alreadySet.IsEntryCheckedOutToCurrentUser );
	}

	[Fact]
	public void PdmDtos_Order1TrailingFields_RoundTripThroughSourceGeneratedJson()
	{
		SessionStatusDto session = new(
			IsAuthenticated: true, UserId: 42, Username: "alice", Database: "pdm", OdooUrl: "https://odoo.test",
			NodeId: 7, NodeName: "WS-01", RootDirectoryId: 1, VaultRootPath: @"C:\vault", TempRootPath: @"C:\temp",
			VersionMismatchMessage: null, IsPdmAdmin: true, CredentialStoreDegraded: true );
		SessionStatusDto? sessionOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( session, PdmContractsJsonContext.Default.SessionStatusDto ),
			PdmContractsJsonContext.Default.SessionStatusDto );
		Assert.Equal( session, sessionOut );

		FileTypeDto fileType = new( 5, "Creo Part", "prt", null, 2, false, TypeRegex: @"\.prt\.\d+$" );
		FileTypeDto? fileTypeOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( fileType, PdmContractsJsonContext.Default.FileTypeDto ),
			PdmContractsJsonContext.Default.FileTypeDto );
		Assert.Equal( fileType, fileTypeOut );

		DirectoryTreeQuery treeQuery = new( IncludeEntryCounts: true, IncludeDeleted: true );
		DirectoryTreeQuery? treeQueryOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( treeQuery, PdmContractsJsonContext.Default.DirectoryTreeQuery ),
			PdmContractsJsonContext.Default.DirectoryTreeQuery );
		Assert.Equal( treeQuery, treeQueryOut );

		DirectoryTreeNodeDto treeNode = new( 2, "OldDir", "root / OldDir", 1, 0, [], IsDeleted: true );
		DirectoryTreeNodeDto? treeNodeOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( treeNode, PdmContractsJsonContext.Default.DirectoryTreeNodeDto ),
			PdmContractsJsonContext.Default.DirectoryTreeNodeDto );
		Assert.NotNull( treeNodeOut );
		Assert.True( treeNodeOut!.IsDeleted );

		EntryDto entry = new(
			"part.sldprt", @"root\part.sldprt", "sldprt", "SolidWorks Part", "Parts", "alice",
			@"C:\vault\part.sldprt", 10, 2, 100, 3, 512, "deadbeef", null, null, FileStatus.Co,
			Deleted: false, LocalOnly: false, CheckedOutToCurrentUser: false, CheckoutNodeId: 77, CheckoutNodeName: "WS-CAD-02" );
		EntryDto? entryOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( entry, PdmContractsJsonContext.Default.EntryDto ),
			PdmContractsJsonContext.Default.EntryDto );
		Assert.Equal( entry, entryOut );

		EntryDetailQuery detailQuery = new( EntryId: 10, VersionId: 100, AllVersions: true );
		EntryDetailQuery? detailQueryOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( detailQuery, PdmContractsJsonContext.Default.EntryDetailQuery ),
			PdmContractsJsonContext.Default.EntryDetailQuery );
		Assert.Equal( detailQuery, detailQueryOut );

		SearchEntriesQuery searchQuery = new( NamePattern: "part", PresentLocally: true, AllVersions: true );
		SearchEntriesQuery? searchQueryOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( searchQuery, PdmContractsJsonContext.Default.SearchEntriesQuery ),
			PdmContractsJsonContext.Default.SearchEntriesQuery );
		Assert.Equal( searchQuery, searchQueryOut );

		PlanUnCheckoutRequest planUnco = new( [ 5 ], IncludeDependencies: true, ForceOtherMachine: true );
		PlanUnCheckoutRequest? planUncoOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( planUnco, PdmContractsJsonContext.Default.PlanUnCheckoutRequest ),
			PdmContractsJsonContext.Default.PlanUnCheckoutRequest );
		Assert.True( planUncoOut!.ForceOtherMachine );

		ExecuteUnCheckoutCommand execUnco = new( [ 5 ], IncludeDependencies: true, RevertLocalChanges: false, ExpectedPlanDigest: "abc", ForceOtherMachine: true );
		ExecuteUnCheckoutCommand? execUncoOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( execUnco, PdmContractsJsonContext.Default.ExecuteUnCheckoutCommand ),
			PdmContractsJsonContext.Default.ExecuteUnCheckoutCommand );
		Assert.True( execUncoOut!.ForceOtherMachine );

		UnCheckoutOutcomeDto uncoOutcome = new( [ 5 ], 1, 0, ItemErrors: null, FailedCount: 2 );
		UnCheckoutOutcomeDto? uncoOutcomeOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( uncoOutcome, PdmContractsJsonContext.Default.UnCheckoutOutcomeDto ),
			PdmContractsJsonContext.Default.UnCheckoutOutcomeDto );
		Assert.Equal( 2, uncoOutcomeOut!.FailedCount );

		PlanLogicalDeleteRequest planDel = new( [ 5 ], DeleteUnmodifiedLocalFiles: true );
		PlanLogicalDeleteRequest? planDelOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( planDel, PdmContractsJsonContext.Default.PlanLogicalDeleteRequest ),
			PdmContractsJsonContext.Default.PlanLogicalDeleteRequest );
		Assert.True( planDelOut!.DeleteUnmodifiedLocalFiles );

		ExecuteLogicalDeleteCommand execDel = new( [ 5 ], ExpectedPlanDigest: "def", DeleteUnmodifiedLocalFiles: true );
		ExecuteLogicalDeleteCommand? execDelOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( execDel, PdmContractsJsonContext.Default.ExecuteLogicalDeleteCommand ),
			PdmContractsJsonContext.Default.ExecuteLogicalDeleteCommand );
		Assert.True( execDelOut!.DeleteUnmodifiedLocalFiles );

		PlanRestoreRequest planRestore = new( EntryIds: [ 5 ], DirectoryId: 2, Recursive: true, DirectoryIds: [ 2, 3 ] );
		PlanRestoreRequest? planRestoreOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( planRestore, PdmContractsJsonContext.Default.PlanRestoreRequest ),
			PdmContractsJsonContext.Default.PlanRestoreRequest );
		Assert.Equal<int>( [ 2, 3 ], planRestoreOut!.DirectoryIds! );

		ExecuteRestoreCommand execRestore = new( EntryIds: [ 5 ], DirectoryId: 2, Recursive: true, ExpectedPlanDigest: "ghi", DirectoryIds: [ 2, 3 ] );
		ExecuteRestoreCommand? execRestoreOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( execRestore, PdmContractsJsonContext.Default.ExecuteRestoreCommand ),
			PdmContractsJsonContext.Default.ExecuteRestoreCommand );
		Assert.Equal<int>( [ 2, 3 ], execRestoreOut!.DirectoryIds! );

		RestoreOutcomeDto restoreOutcome = new( [ 5 ], 0, RestoredDirectoryIds: [ 2, 3 ], RestoredDirectoryCount: 2 );
		RestoreOutcomeDto? restoreOutcomeOut = JsonSerializer.Deserialize(
			JsonSerializer.Serialize( restoreOutcome, PdmContractsJsonContext.Default.RestoreOutcomeDto ),
			PdmContractsJsonContext.Default.RestoreOutcomeDto );
		Assert.Equal<int>( [ 2, 3 ], restoreOutcomeOut!.RestoredDirectoryIds! );
		Assert.Equal( 2, restoreOutcomeOut.RestoredDirectoryCount );
	}

	[Fact]
	public void OperationCatalog_ExposesOrder1Parameters_AndPreservesPlanDigestCapability()
	{
		CoreOperationCatalog catalog = CoreOperationCatalog.Instance;

		Assert.True( catalog.TryGet( "pdm.directory_tree", out OperationDescriptor treeDesc ) );
		Assert.Contains( treeDesc.Parameters, static p => p.Name == "includeDeleted" );

		Assert.True( catalog.TryGet( "pdm.entry_details", out OperationDescriptor detailDesc ) );
		Assert.Contains( detailDesc.Parameters, static p => p.Name == "allVersions" );

		Assert.True( catalog.TryGet( "pdm.search_entries", out OperationDescriptor searchDesc ) );
		Assert.Contains( searchDesc.Parameters, static p => p.Name == "presentLocally" );
		Assert.Contains( searchDesc.Parameters, static p => p.Name == "allVersions" );

		Assert.True( catalog.TryGet( "pdm.execute_uncheckout", out OperationDescriptor uncoDesc ) );
		Assert.Contains( uncoDesc.Parameters, static p => p.Name == "forceOtherMachine" );

		Assert.True( catalog.TryGet( "pdm.execute_logical_delete", out OperationDescriptor delDesc ) );
		Assert.Contains( delDesc.Parameters, static p => p.Name == "deleteUnmodifiedLocalFiles" );

		Assert.True( catalog.TryGet( "pdm.execute_restore_deleted", out OperationDescriptor restoreDesc ) );
		Assert.Contains( restoreDesc.Parameters, static p => p.Name == "directoryIds" );
		Assert.Contains( restoreDesc.Parameters, static p => p.Name == "expectedPlanDigest" );

		Assert.True( catalog.TryGet( "pdm.execute_commit", out OperationDescriptor commitDesc ) );
		Assert.Contains( commitDesc.Parameters, static p => p.Name == "comment" );
		Assert.Contains( commitDesc.Parameters, static p => p.Name == "directoryId" );
		Assert.Contains( commitDesc.Parameters, static p => p.Name == "recursive" );

		Assert.True( catalog.TryGet( "pdm.execute_download_versions", out OperationDescriptor dlDesc ) );
		Assert.Contains( dlDesc.Parameters, static p => p.Name == "expectedPlanDigest" );

		Assert.True( catalog.TryGet( "pdm.execute_resume_download", out OperationDescriptor resumeDesc ) );
		Assert.Equal( OperationKind.Mutation, resumeDesc.Kind );
		Assert.True( resumeDesc.Capabilities.HasFlag( PdmOperationCapabilities.RequiresAuth ) );
		Assert.True( resumeDesc.Capabilities.HasFlag( PdmOperationCapabilities.RequiresWorkspaceLock ) );
		Assert.True( resumeDesc.Capabilities.HasFlag( PdmOperationCapabilities.SupportsProgress ) );
		Assert.True( resumeDesc.Capabilities.HasFlag( PdmOperationCapabilities.SupportsPause ) );
		Assert.Equal( typeof( DownloadOutcomeDto ), resumeDesc.ResponseClrType );

		Assert.True( catalog.TryGet( "pdm.clear_resumable_download", out OperationDescriptor clearDesc ) );
		Assert.Equal( OperationKind.Mutation, clearDesc.Kind );
		Assert.True( clearDesc.Capabilities.HasFlag( PdmOperationCapabilities.Idempotent ) );
		Assert.True( clearDesc.Capabilities.HasFlag( PdmOperationCapabilities.RequiresWorkspaceLock ) );
		Assert.Equal( typeof( PdmResult ), clearDesc.ResponseClrType );
	}

	[Fact]
	public void LookupTablesDto_AndEntryFilterDto_RoundTripEnrichedFieldsThroughSourceGenJson()
	{
		LookupTablesDto input = new(
			EntryFilters: [ new EntryFilterDto( 7, "~$*", @"^~\$", Ignored: true, Description: "SolidWorks lock file" ) ],
			FileTypes: [ new FileTypeDto( 5, "Creo Part", "prt", null, 11, Ignored: false, TypeRegex: @"\.prt\.\d+$" ) ],
			Properties: [ new PropertyDefDto( 3, "Material", "text" ) ],
			Categories: [ new CategoryDto( 11, "Creo" ) ],
			RestrictTypes: true,
			RestrictProperties: false,
			IsComplete: false );

		string json = JsonSerializer.Serialize( input, PdmContractsJsonContext.Default.LookupTablesDto );
		LookupTablesDto? output = JsonSerializer.Deserialize( json, PdmContractsJsonContext.Default.LookupTablesDto );

		Assert.NotNull( output );
		EntryFilterDto filter = Assert.Single( output.EntryFilters );
		Assert.Equal( "SolidWorks lock file", filter.Description );
		Assert.True( output.RestrictTypes );
		Assert.False( output.RestrictProperties );
		Assert.False( output.IsComplete );
	}

	[Fact]
	public void PdmWorkflowService_Create_ExposesOpsFreePublicFactory_WithZeroPublicOpsConstructors()
	{
		ConstructorInfo[] publicCtors = typeof( PdmWorkflowService ).GetConstructors( BindingFlags.Public | BindingFlags.Instance );
		Assert.Empty( publicCtors );

		MethodInfo? factory = typeof( PdmWorkflowService ).GetMethod(
			nameof( PdmWorkflowService.Create ),
			BindingFlags.Public | BindingFlags.Static );
		Assert.NotNull( factory );
		foreach( ParameterInfo param in factory.GetParameters() )
			Assert.DoesNotContain( "HackPDM.Core.Ops", param.ParameterType.FullName ?? string.Empty, StringComparison.Ordinal );

		IPdmWorkflowService created = PdmWorkflowService.Create();
		Assert.NotNull( created );
		Assert.NotNull( created.OperationLock );
	}

	[Fact]
	public void PngEncoder_FromBgra_EncodesValidPngChunks_AndValidatesArguments()
	{
		byte[] bgra = [ 0x10, 0x20, 0x40, 0x80, 0x00, 0xFF, 0x00, 0xFF ];
		byte[] png = PngEncoder.FromBgra( bgra, width: 2, height: 1 );

		Assert.True( PreviewImageValidator.IsPng( png ) );
		Assert.Equal( 13u, BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( 8, 4 ) ) );
		Assert.Equal( "IHDR"u8.ToArray(), png.AsSpan( 12, 4 ).ToArray() );
		Assert.Equal( 2u, BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( 16, 4 ) ) );
		Assert.Equal( 1u, BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( 20, 4 ) ) );
		Assert.Equal( "IEND"u8.ToArray(), png.AsSpan( png.Length - 8, 4 ).ToArray() );

		Assert.Throws<ArgumentNullException>( () => PngEncoder.FromBgra( null!, 1, 1 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => PngEncoder.FromBgra( bgra, 0, 1 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => PngEncoder.FromBgra( bgra, 1, 0 ) );
		Assert.Throws<ArgumentException>( () => PngEncoder.FromBgra( new byte[ 3 ], 1, 1 ) );
	}

	[Fact]
	public void OdooLookupCache_TryResolveType_MatchesTypeRegexMultiPartExtensions_AndFallsBackToExt()
	{
		HpCategory creoCat = new() { id = 11, name = "Creo" };
		HpCategory swCat = new() { id = 12, name = "SolidWorks" };
		HpType creoType = new() { id = 1, file_ext = "prt", type_regex = @"\.prt\.\d+$", cat_id = 11 };
		HpType swType = new() { id = 2, file_ext = "sldprt", cat_id = 12 };
		HpType invalidRegexType = new() { id = 3, file_ext = "step", type_regex = "[unclosed" };

		OdooLookupCache cache = new()
		{
			HpTypes = [ creoType, swType, invalidRegexType ],
			HpCategories = [ creoCat, swCat ],
			IdToCategory = new() { [ 11 ] = creoCat, [ 12 ] = swCat },
			ExtToType = new( StringComparer.OrdinalIgnoreCase ) { [ ".sldprt" ] = swType, [ ".step" ] = invalidRegexType },
			ExtToCat = new( StringComparer.OrdinalIgnoreCase ) { [ ".sldprt" ] = swCat },
		};

		Assert.True( cache.TryResolveType( "bracket.prt.25", out HpType? resolvedCreo ) );
		Assert.Same( creoType, resolvedCreo );
		Assert.True( cache.TryResolveType( @"Projects\Sub\BRACKET.PRT.7", out HpType? resolvedNested ) );
		Assert.Same( creoType, resolvedNested );
		Assert.True( cache.TryResolveCategory( "bracket.prt.25", out HpCategory? resolvedCreoCat ) );
		Assert.Same( creoCat, resolvedCreoCat );

		Assert.True( cache.TryResolveType( "plate.SLDPRT", out HpType? resolvedSw ) );
		Assert.Same( swType, resolvedSw );
		Assert.True( cache.TryResolveType( "model.step", out HpType? resolvedStep ) );
		Assert.Same( invalidRegexType, resolvedStep );
		Assert.False( cache.TryResolveType( "unknown.xyz", out HpType? missing ) );
		Assert.Null( missing );
		Assert.False( cache.TryResolveType( null, out _ ) );

		// Initializer-only cache (without pre-populated ExtToType) still resolves by HpTypes file_ext
		OdooLookupCache initOnly = new() { HpTypes = [ new() { id = 9, file_ext = ".sldasm" } ] };
		Assert.True( initOnly.TryResolveType( "asm.SLDASM", out HpType? initResolved ) );
		Assert.Equal( 9, initResolved?.id );
	}

	[Fact]
	public void OdooLookupCache_EnforceSandboxIsolation_DefaultsToEnabled_AndRespectsFalse()
	{
		Assert.True( OdooLookupCache.Empty.IsSandboxIsolationEnforced );
		Assert.True( new OdooLookupCache { EnforceSandboxIsolation = null }.IsSandboxIsolationEnforced );
		Assert.True( new OdooLookupCache { EnforceSandboxIsolation = true }.IsSandboxIsolationEnforced );
		Assert.False( new OdooLookupCache { EnforceSandboxIsolation = false }.IsSandboxIsolationEnforced );
	}

	[Fact]
	public void HpEntry_CanUnCheckOut_EnforcesWorkstationNodeLock_UnlessForceOtherMachine()
	{
		HpEntry sameNode = new() { id = 1, checkout_user = 7, checkout_node = new Many2One { id = 3, name = "MY-PC" } };
		HpEntry otherNode = new() { id = 2, checkout_user = 7, checkout_node = new Many2One { id = 9, name = "OTHER-PC" } };
		HpEntry noNode = new() { id = 3, checkout_user = 7, checkout_node = null };
		HpEntry otherUser = new() { id = 4, checkout_user = 8, checkout_node = new Many2One { id = 3, name = "MY-PC" } };

		Assert.False( sameNode.IsCheckedOutByUserOnOtherNode( userId: 7, nodeId: 3 ) );
		Assert.True( sameNode.CanUnCheckOut( userId: 7, nodeId: 3, forceOtherMachine: false ) );

		Assert.True( otherNode.IsCheckedOutByUserOnOtherNode( userId: 7, nodeId: 3 ) );
		Assert.False( otherNode.CanUnCheckOut( userId: 7, nodeId: 3, forceOtherMachine: false ) );
		Assert.True( otherNode.CanUnCheckOut( userId: 7, nodeId: 3, forceOtherMachine: true ) );

		Assert.False( noNode.IsCheckedOutByUserOnOtherNode( userId: 7, nodeId: 3 ) );
		Assert.True( noNode.CanUnCheckOut( userId: 7, nodeId: 3, forceOtherMachine: false ) );

		Assert.False( otherUser.CanUnCheckOut( userId: 7, nodeId: 3, forceOtherMachine: true ) );
	}

	[Fact]
	public void OdooDirectoryDtos_AndVersionQueries_MapCheckoutNodeAndDeletedState()
	{
		Dictionary<string, object?> row = new()
		{
			[ "id" ] = 10,
			[ "type" ] = "sldprt",
			[ "checkout" ] = 7,
			[ "checkout_node" ] = new object[] { 77, "WS-CAD-02" },
			[ "fullname" ] = "root / part.sldprt",
			[ "size" ] = 1024L,
			[ "latest" ] = 100,
			[ "deleted" ] = false,
		};
		RemoteEntryDto parsed = RemoteEntryDto.FromRow( "part.sldprt", row );
		Assert.Equal( 77, parsed.CheckoutNodeId );
		Assert.Equal( "WS-CAD-02", parsed.CheckoutNodeName );

		Dictionary<string, object?> altRow = new()
		{
			[ "id" ] = 11,
			[ "checkout" ] = 7,
			[ "checkout_node_id" ] = 88,
			[ "checkout_node_name" ] = "WS-LAPTOP",
		};
		RemoteEntryDto parsedAlt = RemoteEntryDto.FromRow( "plate.sldprt", altRow );
		Assert.Equal( 88, parsedAlt.CheckoutNodeId );
		Assert.Equal( "WS-LAPTOP", parsedAlt.CheckoutNodeName );

		SubdirectoryDto dir = SubdirectoryDto.FromRow( new Dictionary<string, object?>
		{
			[ "id" ] = 5,
			[ "name" ] = "Archived",
			[ "deleted" ] = true,
		} );
		Assert.True( dir.IsDeleted );

		HpVersion sameNodeVer = new() { id = 1, entry_id = 10, checkout_user = null };
		HpVersion otherNodeVer = new() { id = 2, entry_id = 20, checkout_user = null };
		HpEntry[] entries =
		[
			new() { id = 10, checkout_user = 7, checkout_node = 3 },
			new() { id = 20, checkout_user = 7, checkout_node = 9 },
		];
		OdooVersionQueries.ShapeCheckoutOwnership( [ sameNodeVer, otherNodeVer ], entries, currentUserId: 7, currentNodeId: 3 );
		Assert.True( sameNodeVer.IsEntryCheckedOutToCurrentUser );
		Assert.False( otherNodeVer.IsEntryCheckedOutToCurrentUser );
	}

	[Fact]
	public void EntryRow_DirectoryId_AndOtherMachineCheckoutText_WorkAccurately()
	{
		RemoteEntryDto remote = new( "part.sldprt", Id: 100, "sldprt", 7, null, @"root\part.sldprt", 128, 200, null, "abc", null, Deleted: false, CheckoutNodeId: 9, CheckoutNodeName: "OTHER-PC" );
		EntryRow row = new()
		{
			Id = 100,
			DirectoryId = 42,
			Remote = remote,
			Checkout = new HpUser { id = 7, name = "Alice" },
			CheckoutNodeId = 9,
			CheckoutNodeName = "OTHER-PC",
			IsCheckedOutByMeOnOtherNode = true,
		};

		IEntryFileSource source = row;
		Assert.Equal( 100, source.EntryId );
		Assert.Equal( 42, source.DirectoryId );
		Assert.Equal( "Checked out by you on OTHER-PC", row.CheckoutText );

		row.CheckoutNodeName = null;
		Assert.Equal( "Checked out by you on node #9", row.CheckoutText );

		row.IsCheckedOutByMeOnOtherNode = false;
		Assert.Equal( "Alice", row.CheckoutText );
	}

	[Fact]
	public void PdmEnums_RemovedDeadFileStatusDs_AndExposeSandboxSettingKey()
	{
		Assert.DoesNotContain( "Ds", Enum.GetNames<FileStatus>() );
		Assert.Equal( 64, ( ushort )HackResult.SandboxedDependency );
		Assert.Equal( "enforce_sandbox_isolation", PdmConstants.EnforceSandboxIsolationKey );
	}
}