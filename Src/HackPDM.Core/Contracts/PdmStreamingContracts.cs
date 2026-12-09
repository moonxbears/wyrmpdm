using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace HackPDM.Core.Contracts;

public enum PdmProgressKind
{
	Started,
	PhaseChanged,
	TransferBytes,
	ItemProcessed,
	Log,
	Warning,
	Completed,
	Failed,
	Cancelled,
}

public sealed record PdmProgressEvent(
	string OperationId,
	string OperationName,
	PdmProgressKind Kind,
	string? Phase = null,
	int Processed = 0,
	int Total = 0,
	int Skipped = 0,
	long BytesTransferred = 0,
	long TotalBytes = 0,
	string? Message = null,
	DateTimeOffset TimestampUtc = default );

public sealed record PdmOperationEvent<TOutcome>(
	PdmProgressEvent? Progress = null,
	PdmResult<TOutcome>? Outcome = null );

public static class PdmOperationStream
{
	private const int BoundedCapacity = 128;

	public static async IAsyncEnumerable<PdmOperationEvent<TOutcome>> RunAsync<TOutcome>(
		Func<IProgress<PdmProgressEvent>, CancellationToken, Task<PdmResult<TOutcome>>> run,
		[EnumeratorCancellation] CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( run );

		Channel<PdmOperationEvent<TOutcome>> channel = Channel.CreateBounded<PdmOperationEvent<TOutcome>>(
			new BoundedChannelOptions( BoundedCapacity )
			{
				FullMode = BoundedChannelFullMode.Wait,
				SingleWriter = false,
				SingleReader = true,
			} );

		Progress<PdmProgressEvent> progress = new( ev =>
		{
			if( ev.Kind == PdmProgressKind.TransferBytes )
			{
				channel.Writer.TryWrite( new PdmOperationEvent<TOutcome>( Progress: ev ) );
				return;
			}
			// Lifecycle, phase, log, warning, and terminal events require guaranteed delivery.
			if( !channel.Writer.TryWrite( new PdmOperationEvent<TOutcome>( Progress: ev ) ) )
				_ = channel.Writer.WriteAsync( new PdmOperationEvent<TOutcome>( Progress: ev ), CancellationToken.None );
		} );

		Task<PdmResult<TOutcome>> work = Task.Run( async () =>
		{
			try
			{
				PdmResult<TOutcome> outcome = await run( progress, ct ).ConfigureAwait( false );
				await channel.Writer.WriteAsync( new PdmOperationEvent<TOutcome>( Outcome: outcome ), CancellationToken.None ).ConfigureAwait( false );
				channel.Writer.TryComplete();
				return outcome;
			}
			catch( OperationCanceledException ) when( ct.IsCancellationRequested )
			{
				PdmResult<TOutcome> cancelled = PdmResult<TOutcome>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
				await channel.Writer.WriteAsync( new PdmOperationEvent<TOutcome>( Outcome: cancelled ), CancellationToken.None ).ConfigureAwait( false );
				channel.Writer.TryComplete();
				return cancelled;
			}
			catch( Exception ex )
			{
				PdmResult<TOutcome> failed = PdmResult<TOutcome>.Failure( PdmErrorCode.InternalError, ex.Message );
				await channel.Writer.WriteAsync( new PdmOperationEvent<TOutcome>( Outcome: failed ), CancellationToken.None ).ConfigureAwait( false );
				channel.Writer.TryComplete();
				return failed;
			}
		}, CancellationToken.None );

		await foreach( PdmOperationEvent<TOutcome> item in channel.Reader.ReadAllAsync( ct ).ConfigureAwait( false ) )
			yield return item;

		await work.ConfigureAwait( false );
	}
}

public enum PdmDomainEventKind
{
	VaultFilesChanged,
	VaultWatcherOverflowed,
	OperationLockChanged,
	OperationStarted,
	OperationCompleted,
	SessionStateChanged,
	ResumableDownloadChanged,
}

public sealed record PdmDomainEvent(
	long Sequence,
	DateTimeOffset TimestampUtc,
	PdmDomainEventKind Kind,
	string? CallId = null,
	string? OperationId = null,
	string? OperationName = null,
	string? CallerId = null,
	IReadOnlyList<string>? ChangedPaths = null,
	bool? IsLocked = null,
	string? Message = null );

public sealed record PdmEventFilter(
	IReadOnlySet<PdmDomainEventKind>? Kinds = null,
	long? AfterSequence = null );
