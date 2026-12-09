using System.Collections.Concurrent;

namespace HackPDM.Tests.Mocks;

/// <summary>An ISettingsProvider kept in memory; like the real provider, setting null removes the key.</summary>
internal sealed class InMemorySettingsProvider : ISettingsProvider
{
	private readonly ConcurrentDictionary<string, object?> _values = new();

	public T? Get<T>( string key, T? defaultValue = default )
		=> _values.TryGetValue( key, out object? v ) && v is T t ? t : defaultValue;

	public void Set<T>( string key, T value )
	{
		if( value is null )
			_values.TryRemove( key, out _ );
		else
			_values[ key ] = value;
	}

	public bool Contains( string key ) => _values.ContainsKey( key );
	public void Remove( string key ) => _values.TryRemove( key, out _ );
}

/// <summary>Collects everything a workflow or OpRunner reports instead of showing a status window.</summary>
internal sealed class RecordingReporter( bool pausable = false ) : IOperationReporter
{
	public ConcurrentQueue<(StatusMessage Status, string Message)> Logs { get; } = new();
	public ConcurrentQueue<(string Caption, string Message)> Notices { get; } = new();
	public IEnumerable<string> Lines => Logs.Select( l => $"{l.Status}: {l.Message}" );
	public IEnumerable<string> Errors => Logs.Where( l => l.Status == StatusMessage.ERROR ).Select( l => $"{l.Status}: {l.Message}" );
	public OperationPauseController? PauseController { get; private set; }
	public CancellationTokenSource? CurrentCancellation { get; private set; }
	public int BeginCount { get; private set; }
	public int CompletedCount { get; private set; }
	public bool? LastCanPause { get; private set; }
	public int Total { get; private set; }
	public int Processed { get; private set; }
	public int Skipped { get; private set; }
	public long DownloadedBytes { get; private set; }
	public long UploadedBytes { get; private set; }

	public void Log( StatusMessage status, string message ) => Logs.Enqueue( ( status, message ) );
	public void ShowWindow() { }
	public CancellationTokenSource BeginOperation() => BeginOperation( canPause: false );

	public CancellationTokenSource BeginOperation( bool canPause )
	{
		BeginCount++;
		LastCanPause = canPause;
		CurrentCancellation?.Dispose();
		CurrentCancellation = new CancellationTokenSource();
		PauseController = pausable && canPause ? new OperationPauseController() : null;
		return CurrentCancellation;
	}

	public void Cancel() => CurrentCancellation?.Cancel();
	public void SetTotal( int total ) => Total = total;
	public void SetProcessed( int processed ) => Processed = processed;
	public void AddDownloadedBytes( long bytes ) => DownloadedBytes += bytes;
	public void AddUploadedBytes( long bytes ) => UploadedBytes += bytes;

	public void Advance( int processed, int skipped = 0 )
	{
		Processed += processed + skipped;
		Skipped += skipped;
	}

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
	{
		Total = total;
		Processed = processed;
		Skipped = skipped;
		DownloadedBytes += downloadedBytes;
	}

	public void Complete()
	{
		PauseController?.ResetForCompletion();
		CompletedCount++;
	}

	public Task NotifyAsync( string message, string caption = "Status" )
	{
		Notices.Enqueue( ( caption, message ) );
		return Task.CompletedTask;
	}

	public void Clear()
	{
		Logs.Clear();
		Notices.Clear();
	}

	public string Dump() => string.Join( "\n", Lines )
		+ "\n-- notices --\n"
		+ string.Join( "\n", Notices.Select( n => $"{n.Caption}: {n.Message}" ) );
}

/// <summary>Configurable fake IPdmWorkflowService supporting both instant stub mode and gated cancellation testing.</summary>
internal sealed class FakeWorkflowService( bool waitOnGate = false ) : IPdmWorkflowService
{
	public IPdmOperationLock OperationLock { get; } = new PdmOperationLock();
	public bool HasActiveCommit => false;
	public bool ThrowInternalCancel { get; set; }
	public TaskCompletionSource Entered { get; } = TestKit.Tcs();
	public TaskCompletionSource Gate { get; } = TestKit.Tcs();

	private async Task RunAsync( CancellationToken token = default )
	{
		if( !waitOnGate )
			return;
		token.ThrowIfCancellationRequested();
		Entered.TrySetResult();
		if( ThrowInternalCancel )
			throw new OperationCanceledException( "user clicked cancel" );
		await Gate.Task.WaitAsync( token );
	}

	private async Task<PdmResult<T>> RunResultAsync<T>( T value, CancellationToken token = default )
	{
		await RunAsync( token );
		return PdmResult<T>.Success( value );
	}

	private async Task<PdmResult> RunVoidResultAsync( CancellationToken token = default )
	{
		await RunAsync( token );
		return PdmResult.Success();
	}

	public Task<PdmResult<SessionStatusDto>> SignInAsync(
		SignInCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
		=> RunResultAsync( new SessionStatusDto( true, 1, "test", "db", "https://localhost", 1, "node", 1, @"C:\vault", @"C:\temp" ), ct );

	public Task<PdmResult> SignOutAsync( CancellationToken ct = default )
		=> RunVoidResultAsync( ct );

	public Task<PdmResult<GetLatestPlanDto>> PlanGetLatestAsync(
		PlanGetLatestRequest request, CancellationToken ct = default )
		=> RunResultAsync( new GetLatestPlanDto( "d", request.DirectoryId, request.Recursive, request.EntryIds ?? [], [], [], [], 0 ), ct );

	public Task<PdmResult<DownloadOutcomeDto>> ExecuteGetLatestAsync(
		ExecuteGetLatestCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default )
		=> RunResultAsync( new DownloadOutcomeDto( 0, 0, 0, 0, false, [] ), ct );

	public Task<PdmResult<CheckoutPlanDto>> PlanCheckoutAsync(
		PlanCheckoutRequest request, CancellationToken ct = default )
		=> RunResultAsync( new CheckoutPlanDto( "d", request.EntryIds ?? [], request.EntryIds ?? [], [], [], [] ), ct );

	public Task<PdmResult<CheckoutOutcomeDto>> ExecuteCheckoutAsync(
		ExecuteCheckoutCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default )
		=> RunResultAsync( new CheckoutOutcomeDto( command.EntryIds ?? [], 0, 0, 0 ), ct );

	public Task<PdmResult<UnCheckoutPlanDto>> PlanUnCheckoutAsync(
		PlanUnCheckoutRequest request, CancellationToken ct = default )
		=> RunResultAsync( new UnCheckoutPlanDto( "d", request.EntryIds, [], [] ), ct );

	public Task<PdmResult<UnCheckoutOutcomeDto>> ExecuteUnCheckoutAsync(
		ExecuteUnCheckoutCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
		=> RunResultAsync( new UnCheckoutOutcomeDto( command.EntryIds, 0, 0 ), ct );

	public Task<PdmResult<CommitPlanDto>> PlanCommitAsync(
		PlanCommitRequest request, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
		=> RunResultAsync( new CommitPlanDto( "d", request.LocalPaths ?? [], request.EntryIds ?? [], [], [], 0 ), ct );

	public Task<PdmResult<CommitOutcomeDto>> ExecuteCommitAsync(
		ExecuteCommitCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default )
		=> RunResultAsync( new CommitOutcomeDto( 0, 0, 0, 0, 0, [] ), ct );

	public Task<PdmResult<DeletePlanDto>> PlanLogicalDeleteAsync(
		PlanLogicalDeleteRequest request, CancellationToken ct = default )
		=> RunResultAsync( new DeletePlanDto( "d", request.EntryIds, [] ), ct );

	public Task<PdmResult<DeleteOutcomeDto>> ExecuteLogicalDeleteAsync(
		ExecuteLogicalDeleteCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
		=> RunResultAsync( new DeleteOutcomeDto( command.EntryIds, 0 ), ct );

	public Task<PdmResult<RestorePlanDto>> PlanRestoreDeletedAsync(
		PlanRestoreRequest request, CancellationToken ct = default )
		=> RunResultAsync( new RestorePlanDto( "d", request.EntryIds ?? [], request.DirectoryId, request.Recursive ), ct );

	public Task<PdmResult<RestoreOutcomeDto>> ExecuteRestoreDeletedAsync(
		ExecuteRestoreCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
		=> RunResultAsync( new RestoreOutcomeDto( command.EntryIds ?? [], 0 ), ct );

	public Task<PdmResult<PermanentDeletePlanDto>> PlanPermanentDeleteAsync(
		PlanPermanentDeleteRequest request, CancellationToken ct = default )
		=> RunResultAsync( new PermanentDeletePlanDto( "d", request.EntryIds, RequiresAdmin: true, CurrentUserIsAdmin: waitOnGate ), ct );

	public Task<PdmResult<DeleteOutcomeDto>> ExecutePermanentDeleteAsync(
		ExecutePermanentDeleteCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
		=> RunResultAsync( new DeleteOutcomeDto( command.EntryIds, 0, IsPermanent: true ), ct );

	public Task<PdmResult<VersionDownloadPlanDto>> PlanVersionDownloadAsync(
		PlanVersionDownloadRequest request, CancellationToken ct = default )
		=> RunResultAsync( new VersionDownloadPlanDto( "d", request.VersionIds, request.Target, [], [], 0 ), ct );

	public Task<PdmResult<DownloadOutcomeDto>> ExecuteDownloadVersionsAsync(
		ExecuteDownloadVersionsCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default )
		=> RunResultAsync( new DownloadOutcomeDto( 0, 0, 0, 0, false, [] ), ct );

	public Task<PdmResult<PreviewUploadOutcomeDto>> UploadPreviewImageAsync(
		UploadPreviewImageCommand command, CancellationToken ct = default )
		=> RunResultAsync( new PreviewUploadOutcomeDto( command.VersionId, true, command.ImageBytes?.Length ?? 0 ), ct );

	public Task<PdmResult<LocalDeletePlanDto>> PlanLocalDeleteAsync(
		PlanLocalDeleteRequest request, CancellationToken ct = default )
		=> RunResultAsync( new LocalDeletePlanDto( "d", request.LocalPaths, [] ), ct );

	public Task<PdmResult<LocalDeleteOutcomeDto>> ExecuteLocalDeleteAsync(
		ExecuteLocalDeleteCommand command, CancellationToken ct = default )
		=> RunResultAsync( new LocalDeleteOutcomeDto( command.LocalPaths, 0 ), ct );

	public Task<PdmResult<DownloadOutcomeDto>> ExecuteResumeDownloadAsync(
		IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default )
		=> RunResultAsync( new DownloadOutcomeDto( 0, 0, 0, 0, false, [] ), ct );

	public Task<PdmResult> ClearResumableDownloadAsync( CancellationToken ct = default )
		=> RunVoidResultAsync( ct );

	public bool PrepareForShutdown() => true;
	public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
}

/// <summary>Thread-safe mock logger recording <see cref="StatusMessage"/> notifications from PDM operations.</summary>
public class MockStatusLogger
{
	private readonly ConcurrentQueue<(StatusMessage Status, string Message)> _records = new();
	public int Count => _records.Count;
	public void Log( StatusMessage status, string message ) => _records.Enqueue( ( status, message ) );
	public bool HasMessageContaining( string text, StringComparison comparison = StringComparison.OrdinalIgnoreCase )
		=> _records.Any( r => r.Message.Contains( text, comparison ) );
	public static implicit operator Action<StatusMessage, string>( MockStatusLogger logger ) => logger.Log;
}
