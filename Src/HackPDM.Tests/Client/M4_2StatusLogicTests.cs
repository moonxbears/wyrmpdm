using System.Diagnostics;


namespace HackPDM.Tests.Client;

public sealed class M4_2StatusLogicTests
{
	private static void Enqueue( LogDrainBuffer buffer, StatusMessage status, string message, int history = 200 )
		=> buffer.Enqueue( new BasicStatusMessage { Status = status, Message = message }, history );

	private static void EnqueueMany( LogDrainBuffer buffer, int count, StatusMessage status, string prefix, int history = 200 )
	{
		for( int i = 0; i < count; i++ )
			Enqueue( buffer, status, $"{prefix} {i}", history );
	}

	private static void StartOp( TransferProgressModel model, int token, int maxCount )
	{
		model.SetInProcess( true, token );
		model.ResetProgress( maxCount, expectedToken: token );
	}

	private static void AssertComplete( TransferProgressModel model, int token, bool expectInProcess, bool expectStillCompleted )
	{
		var (applied, wasInProcess, completed, _) = model.CompleteProgress( expectedToken: token );
		Assert.True( applied );
		Assert.True( wasInProcess );
		Assert.Equal( token, completed );
		Assert.Equal( expectInProcess, model.IsInProcess );
		Assert.Equal( expectStillCompleted, model.IsStillCompleted( token ) );
	}

	[Fact]
	public void LogDrainBuffer_PreservesOrderAndCoalescesProcessingBurstWithinCap()
	{
		LogDrainBuffer buffer = new();
		Enqueue( buffer, StatusMessage.INFO, "Start" );
		EnqueueMany( buffer, 40, StatusMessage.PROCESSING, "File" );
		Enqueue( buffer, StatusMessage.SUCCESS, "DoneFile" );
		Enqueue( buffer, StatusMessage.WARNING, "MinorWarn" );
		Enqueue( buffer, StatusMessage.ERROR, "BadErr" );

		Assert.True( buffer.Drain( string.Empty, out LogDrainBatch batch ) );
		Assert.True( batch.Status.Count <= LogDrainBuffer.IncrementalBatchCap );
		Assert.Contains( batch.Status, m => m.Message == "DoneFile" && m.Status == StatusMessage.SUCCESS );
		Assert.Equal( "DoneFile", batch.LatestProcessingMessage );
		Assert.Single( batch.Info );
		Assert.Single( batch.Warnings );
		Assert.Single( batch.ErrorsOnly );
		Assert.Equal( 2, batch.Error.Count );
		Assert.False( buffer.HasPending );
	}

	[Fact]
	public void TransferProgressModel_ResetsStaleStateOnNewOpAndAvoids100PercentOnCancelOrError()
	{
		long nowTick = 0;
		TransferProgressModel model = new( () => nowTick, Stopwatch.Frequency );

		static void AssertSnap( TransferProgressModel m, int max, int processed, OperationOutcome outcome )
		{
			var s = m.CaptureSnapshot();
			Assert.Equal( max, s.MaxCount );
			Assert.Equal( processed, s.TotalProcessed );
			Assert.Equal( outcome, s.LastOutcome );
		}

		// Operation 1 completes 5/5 -> reaches 100%
		Assert.True( model.SetInProcess( true, token: 1 ).Changed );
		model.ResetProgress( 5, expectedToken: 1 );
		Assert.Equal( 5, model.CaptureSnapshot().MaxCount );
		Assert.True( model.Advance( 3, 0, expectedToken: 1 ) );
		Assert.True( model.CompleteProgress( expectedToken: 1 ).Applied );
		AssertSnap( model, max: 5, processed: 5, OperationOutcome.Succeeded );

		// Operation 2 starts with indeterminate progress -> stale counters reset (S3-09)
		Assert.True( model.SetInProcess( true, token: 2 ).Changed );
		AssertSnap( model, max: 0, processed: 0, OperationOutcome.None );

		// Operation 2 cancelled halfway must NOT snap to 100% (S3-09)
		model.ResetProgress( 10, expectedToken: 2 );
		Assert.Equal( 10, model.CaptureSnapshot().MaxCount );
		Assert.True( model.Advance( 4, 0, expectedToken: 2 ) );
		model.CompleteProgress( expectedToken: 2, wasCancelled: true );
		AssertSnap( model, max: 10, processed: 4, OperationOutcome.Cancelled );

		// Operation 3 with error logged does NOT snap to 100%
		StartOp( model, token: 3, maxCount: 8 );
		model.Advance( 2, 0, expectedToken: 3 );
		model.RecordLogOutcome( StatusMessage.ERROR );
		model.CompleteProgress( expectedToken: 3 );
		AssertSnap( model, max: 8, processed: 2, OperationOutcome.Failed );
	}

	[Fact]
	public void TransferProgressModel_RejectsStaleTokenUpdatesAndEnforcesMultiPhaseAutoClose()
	{
		TransferProgressModel model = new();
		model.BeginOuterScope();
		StartOp( model, token: 10, maxCount: 6 );

		// Stale token 9 updates ignored (S3-20)
		Assert.False( model.ResetProgress( 99, expectedToken: 9 ) );
		Assert.False( model.Advance( 5, 0, expectedToken: 9 ) );
		Assert.False( model.AddDownloadedBytes( 4096, allowTimer: false, expectedToken: 9 ).Accepted );

		// Phase 1 completes with a warning, then Phase 2 runs inside same outer scope (S3-08)
		model.RecordLogOutcome( StatusMessage.WARNING );
		model.CompleteProgress( expectedToken: 10 );
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		StartOp( model, token: 11, maxCount: 2 );
		model.CompleteProgress( expectedToken: 11 );
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		model.EndOuterScope();
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		// Clean single-phase outer scope can auto-close when enabled
		model.BeginOuterScope();
		StartOp( model, token: 12, maxCount: 1 );
		model.CompleteProgress( expectedToken: 12 );
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );
		Assert.True( model.EndOuterScope() );
		Assert.True( model.CanAutoClose( autoCloseEnabled: true ) );
		Assert.False( model.CanAutoClose( autoCloseEnabled: false ) );
	}

	[Fact]
	public void TransferProgressModel_ComputesEtaAndFormatsUiState()
	{
		long tick = 1000;
		TransferProgressModel model = new( () => tick, 1000 );
		StartOp( model, token: 1, maxCount: 10 );

		tick = 2000;
		model.Advance( 5, 0, expectedToken: 1 );
		var snap = model.CaptureSnapshot();
		var ui = TransferProgressModel.BuildUiState( in snap, statusCount: 3 );

		Assert.True( ui.IsInProcess );
		Assert.False( ui.IsIndeterminate );
		Assert.Equal( "5/10 (50%)", ui.CompactProgressText );
		Assert.Equal( "ETA 1s", ui.EtaText );
		Assert.Equal( "Processing 5/10", ui.ProcessingSummaryText );
	}

	[Fact]
	public void TransferProgressModel_RejectsStaleSetInProcessFalseAndCompletesOverlappingOpsOutOfOrder()
	{
		TransferProgressModel model = new();

		// Probe 1A.13: stale or unknown SetInProcess(false, token) must NOT clear active token
		model.SetInProcess( true, token: 1 );
		model.CompleteProgress( expectedToken: 1 );
		model.SetInProcess( true, token: 2 );
		foreach( int badToken in new[] { 1, 999 } )
		{
			Assert.False( model.SetInProcess( false, token: badToken ).Changed );
			Assert.True( model.IsInProcess );
			Assert.Equal( 2, model.ActiveToken );
		}
		model.CompleteProgress( expectedToken: 2 );
		Assert.False( model.IsInProcess );

		// Probe 1A.14a: op1 starts, op2 overlaps, op1 finishes first, then op2 finishes
		model.SetInProcess( true, token: 10 );
		model.SetInProcess( true, token: 20 );
		Assert.Equal( 20, model.ActiveToken );
		AssertComplete( model, token: 10, expectInProcess: true, expectStillCompleted: false );
		Assert.Equal( 20, model.ActiveToken );
		Assert.False( model.CompleteProgress( expectedToken: 10 ).Applied );
		AssertComplete( model, token: 20, expectInProcess: false, expectStillCompleted: true );

		// Probe 1A.14b: op2 finishes first -> op1 promoted and completes cleanly
		StartOp( model, token: 30, maxCount: 4 );
		model.SetInProcess( true, token: 40 );
		Assert.True( model.CompleteProgress( expectedToken: 40 ).Applied );
		Assert.True( model.IsInProcess );
		Assert.Equal( 30, model.ActiveToken );
		Assert.True( model.Advance( 2, 0, expectedToken: 30 ) );
		AssertComplete( model, token: 30, expectInProcess: false, expectStillCompleted: true );

		// Overlapping SetInProcess(false, op1) keeps op2 active until op2 clears
		model.SetInProcess( true, token: 50 );
		model.SetInProcess( true, token: 60 );
		Assert.False( model.SetInProcess( false, token: 50 ).Changed );
		Assert.True( model.IsInProcess );
		Assert.Equal( 60, model.ActiveToken );
		Assert.True( model.TryClearInProcess( 60 ).Changed );
		Assert.False( model.IsInProcess );
	}

	[Fact]
	public void LogDrainBuffer_PreservesFoundDuringBurstAndCapsNonTransientStatusToIncrementalLimit()
	{
		// Probe 1D.8b: FOUND is priority (goes to Info) and must not be evicted by PROCESSING burst
		LogDrainBuffer burstBuffer = new();
		Enqueue( burstBuffer, StatusMessage.FOUND, "42 entries", history: 10 );
		EnqueueMany( burstBuffer, 100, StatusMessage.PROCESSING, "Item", history: 10 );

		Assert.True( burstBuffer.Drain( string.Empty, out LogDrainBatch foundBatch ) );
		BasicStatusMessage info = Assert.Single( foundBatch.Info );
		Assert.Equal( StatusMessage.FOUND, info.Status );
		Assert.Equal( "42 entries", info.Message );
		Assert.True( foundBatch.Status.Count <= LogDrainBuffer.IncrementalBatchCap );

		// Probe 1D.8: 15 SUCCESS + 50 PROCESSING drain in <= 10 chunks without losing SUCCESS or Reset
		LogDrainBuffer buffer = new();
		EnqueueMany( buffer, 15, StatusMessage.SUCCESS, "Ok" );
		EnqueueMany( buffer, 50, StatusMessage.PROCESSING, "Proc" );

		ObservableRingBuffer<BasicStatusMessage> ring = new( 200, newestFirst: true );
		Func<int> resetCount = TestKit.TrackResets( ring );

		List<string> emittedSuccess = [];
		int drainCount = 0;
		string latest = string.Empty;
		while( buffer.Drain( latest, out LogDrainBatch batch ) )
		{
			drainCount++;
			latest = batch.LatestProcessingMessage;
			Assert.True( batch.Status.Count <= LogDrainBuffer.IncrementalBatchCap );
			ring.AddRange( batch.Status );
			emittedSuccess.AddRange(
				batch.Status.Where( m => m.Status == StatusMessage.SUCCESS && m.Message is not null ).Select( m => m.Message! ) );
		}

		Assert.False( buffer.HasPending );
		Assert.Equal( 2, drainCount );
		Assert.Equal( 0, resetCount() );
		Assert.Equal( Enumerable.Range( 0, 15 ).Select( i => $"Ok {i}" ), emittedSuccess );
	}

	[Fact]
	public void TransferProgressModel_TracksMonotonicSeverityTotalsBeyondHistoryLengthAndResetsOnlyOnLogClear()
	{
		const int historyCap = 10;
		TransferProgressModel model = new();
		ObservableRingBuffer<BasicStatusMessage> infoRing = new( historyCap, newestFirst: true );
		ObservableRingBuffer<BasicStatusMessage> warnRing = new( historyCap, newestFirst: true );
		ObservableRingBuffer<BasicStatusMessage> errRing = new( historyCap, newestFirst: true );

		// Idle logs still increment cumulative session totals without affecting operation outcomes
		model.RecordLogOutcome( StatusMessage.INFO );
		model.RecordLogOutcome( StatusMessage.FOUND );
		model.RecordLogOutcome( StatusMessage.SKIP );
		model.RecordLogOutcome( StatusMessage.OTHER );
		model.RecordLogOutcome( StatusMessage.PROCESSING );
		model.RecordLogOutcome( StatusMessage.SUCCESS );
		Assert.Equal( new LogSeverityTotals( Info: 4, Warnings: 0, Errors: 0 ), model.CaptureLogTotals() );

		// Operation 1 logs 25 warnings and 15 errors into ring buffers capped at 10
		StartOp( model, token: 1, maxCount: 40 );
		for( int i = 0; i < 25; i++ )
		{
			model.RecordLogOutcome( StatusMessage.WARNING );
			warnRing.Add( new BasicStatusMessage { Status = StatusMessage.WARNING, Message = $"Warn {i}" } );
		}
		for( int i = 0; i < 15; i++ )
		{
			model.RecordLogOutcome( StatusMessage.ERROR );
			errRing.Add( new BasicStatusMessage { Status = StatusMessage.ERROR, Message = $"Err {i}" } );
		}
		for( int i = 0; i < 12; i++ )
		{
			model.RecordLogOutcome( StatusMessage.INFO );
			infoRing.Add( new BasicStatusMessage { Status = StatusMessage.INFO, Message = $"Info {i}" } );
		}

		// Clearing logs while in-process must NOT reset totals
		Assert.False( model.TryClearForLogClear().Cleared );
		Assert.Equal( 16, model.TotalInfoCount );
		Assert.Equal( 25, model.TotalWarningCount );
		Assert.Equal( 15, model.TotalErrorCount );
		Assert.Equal( historyCap, infoRing.Count );
		Assert.Equal( historyCap, warnRing.Count );
		Assert.Equal( historyCap, errRing.Count );

		model.CompleteProgress( expectedToken: 1 );
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		// Starting a clean Operation 2 resets per-op outcome (CanAutoClose succeeds) but keeps cumulative totals monotonic
		StartOp( model, token: 2, maxCount: 1 );
		model.CompleteProgress( expectedToken: 2 );
		Assert.True( model.CanAutoClose( autoCloseEnabled: true ) );
		Assert.Equal( 16, model.TotalInfoCount );
		Assert.Equal( 25, model.TotalWarningCount );
		Assert.Equal( 15, model.TotalErrorCount );

		// Explicit ClearLogs while idle resets monotonic counters to zero
		Assert.True( model.TryClearForLogClear().Cleared );
		Assert.Equal( new LogSeverityTotals( 0, 0, 0 ), model.CaptureLogTotals() );
	}

	[Fact]
	public void TransferProgressModel_FormatsHoverPopupTitleAndOverflowWhenRingBufferCapsHistory()
	{
		Assert.Equal( "Warnings (0)", TransferProgressModel.FormatHoverPopupTitle( "Warnings", retainedCount: 0, totalCount: 0 ) );
		Assert.Equal( "Warnings (5)", TransferProgressModel.FormatHoverPopupTitle( "Warnings", retainedCount: 5, totalCount: 5 ) );
		Assert.Equal( "Warnings (15)", TransferProgressModel.FormatHoverPopupTitle( "Warnings", retainedCount: 15, totalCount: 15 ) );
		Assert.Equal( "Warnings (10 of 25)", TransferProgressModel.FormatHoverPopupTitle( "Warnings", retainedCount: 10, totalCount: 25 ) );

		Assert.Equal( string.Empty, TransferProgressModel.FormatHoverOverflowText( displayedCount: 5, retainedCount: 5, totalCount: 5 ) );
		Assert.Equal( "+7 more in full Status Log…", TransferProgressModel.FormatHoverOverflowText( displayedCount: 8, retainedCount: 15, totalCount: 15 ) );
		Assert.Equal(
			"+2 more in full Status Log (15 older trimmed)…",
			TransferProgressModel.FormatHoverOverflowText( displayedCount: 8, retainedCount: 10, totalCount: 25 ) );
		Assert.Equal(
			"5 older trimmed from Status Log…",
			TransferProgressModel.FormatHoverOverflowText( displayedCount: 8, retainedCount: 8, totalCount: 13 ) );
	}
}
