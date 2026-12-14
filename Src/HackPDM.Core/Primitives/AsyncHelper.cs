namespace HackPDM.Core.Primitives;

/// <summary>One-shot thread-safe disposable action guard (also serves as a shared no-op disposable).</summary>
internal sealed class DisposeAction( Action? onDispose ) : IDisposable
{
	public static readonly IDisposable NoOp = new DisposeAction( null );
	private Action? _onDispose = onDispose;

	public void Dispose() => Interlocked.Exchange( ref _onDispose, null )?.Invoke();
}

/// <summary>Receives log lines, progress, and final notifications from long-running PDM workflows.</summary>
public interface IOperationReporter
{
	void Log( StatusMessage status, string message );
	void ShowWindow();
	CancellationTokenSource BeginOperation();
	CancellationTokenSource BeginOperation( bool canPause ) => BeginOperation();
	OperationPauseController? PauseController => null;
	void Cancel();
	void SetTotal( int total );
	void Advance( int processed, int skipped = 0 );
	void SetProcessed( int processed );
	void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
	{
		SetTotal( total );
		if( processed > 0 || skipped > 0 )
			Advance( processed, skipped );
		if( downloadedBytes > 0 )
			AddDownloadedBytes( downloadedBytes );
	}
	void AddDownloadedBytes( long bytes );
	void AddUploadedBytes( long bytes );
	void BeginDownloadTransfer() { }
	void EndDownloadTransfer() { }
	void BeginUploadTransfer() { }
	void EndUploadTransfer() { }
	void Complete();
	Task NotifyAsync( string message, string caption = "Status" );
}

/// <summary>Async background runner and condition-polling helpers.</summary>
public static class AsyncHelper
{
	public static async Task<bool> WaitUntil(
		Func<bool> eval, int pollingMs = 1000, int msTimeout = -1, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( eval );
		int stepMs = Math.Max( 1, pollingMs );
		long? deadline = msTimeout > 0 ? Environment.TickCount64 + msTimeout : null;

		while( !eval() )
		{
			int delay = stepMs;
			if( deadline is { } limit )
			{
				long remaining = limit - Environment.TickCount64;
				if( remaining <= 0 )
					return false;
				delay = (int)Math.Min( stepMs, remaining );
			}
			try
			{
				await Task.Delay( delay, token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException )
			{
				return false;
			}
		}
		return true;
	}

	internal static ParallelOptions ParallelOptions( int maxDegreeOfParallelism, CancellationToken token )
		=> new() { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = token };

	public static async Task<bool> AsyncRunner(
		Func<Task> function, string statusHeader = "Status", CancellationTokenSource? tokenSource = null )
	{
		ArgumentNullException.ThrowIfNull( function );
		_ = statusHeader;
		CancellationToken token = tokenSource?.Token ?? CancellationToken.None;
		try
		{
			token.ThrowIfCancellationRequested();
			await function().ConfigureAwait( false );
			return true;
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			return false;
		}
	}
}