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

		SynchronousChannelProgress<TOutcome> progress = new( channel.Writer, ct );
		Task<PdmResult<TOutcome>> work = ProduceAsync( run, channel.Writer, progress, ct );

		try {
			await foreach( PdmOperationEvent<TOutcome> item in channel.Reader.ReadAllAsync( ct ).ConfigureAwait( false ) )
				yield return item;
		} finally {
			channel.Writer.TryComplete();
			try {
				await work.ConfigureAwait( false );
			} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			}
		}
	}

	private static async Task<PdmResult<TOutcome>> ProduceAsync<TOutcome>(
		Func<IProgress<PdmProgressEvent>, CancellationToken, Task<PdmResult<TOutcome>>> run,
		ChannelWriter<PdmOperationEvent<TOutcome>> writer,
		SynchronousChannelProgress<TOutcome> progress,
		CancellationToken ct )
	{
		PdmResult<TOutcome> outcome;
		try {
			outcome = await run( progress, ct ).ConfigureAwait( false );
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			outcome = PdmResult<TOutcome>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		} catch( Exception ex ) {
			outcome = PdmResult<TOutcome>.Failure( PdmErrorCode.InternalError, ex.Message );
		}

		try {
			await progress.FlushAsync().ConfigureAwait( false );
			await writer.WriteAsync( new PdmOperationEvent<TOutcome>( Outcome: outcome ), ct ).ConfigureAwait( false );
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
		} catch( ChannelClosedException ) {
		} finally {
			writer.TryComplete();
		}
		return outcome;
	}

	private sealed class SynchronousChannelProgress<TOutcome>(
		ChannelWriter<PdmOperationEvent<TOutcome>> writer,
		CancellationToken ct )
		: IProgress<PdmProgressEvent>
	{
		private readonly Lock _gate = new();
		private List<Task>? _overflowWrites;

		public void Report( PdmProgressEvent ev )
		{
			if( ct.IsCancellationRequested )
				return;

			PdmOperationEvent<TOutcome> item = new( Progress: ev );
			if( ev.Kind == PdmProgressKind.TransferBytes ) {
				writer.TryWrite( item );
				return;
			}
			// Lifecycle, phase, log, warning, and terminal events require guaranteed delivery.
			if( writer.TryWrite( item ) )
				return;

			Task overflow = WriteOverflowSafeAsync( writer, item, ct );
			lock( this._gate )
				( this._overflowWrites ??= [] ).Add( overflow );
		}

		public Task FlushAsync()
		{
			Task[]? pending;
			lock( this._gate ) {
				if( this._overflowWrites is not { Count: > 0 } )
					return Task.CompletedTask;
				pending = [ .. this._overflowWrites ];
				this._overflowWrites.Clear();
			}
			return Task.WhenAll( pending );
		}

		private static async Task WriteOverflowSafeAsync(
			ChannelWriter<PdmOperationEvent<TOutcome>> channelWriter,
			PdmOperationEvent<TOutcome> item,
			CancellationToken cancellationToken )
		{
			try {
				await channelWriter.WriteAsync( item, cancellationToken ).ConfigureAwait( false );
			} catch( OperationCanceledException ) when( cancellationToken.IsCancellationRequested ) {
			} catch( ChannelClosedException ) {
			}
		}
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
	Custom,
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
	string? Message = null,
	string? EventType = null,
	string? PayloadJson = null );

public sealed record PdmEventFilter(
	IReadOnlySet<PdmDomainEventKind>? Kinds = null,
	long? AfterSequence = null,
	string? EventType = null );