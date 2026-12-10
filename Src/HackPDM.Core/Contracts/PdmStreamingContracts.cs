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

		SynchronousChannelProgress<TOutcome> progress = new( channel.Writer );

		Task<PdmResult<TOutcome>> work = Task.Run( async () =>
		{
			try
			{
				PdmResult<TOutcome> outcome = await run( progress, ct ).ConfigureAwait( false );
				await progress.FlushAsync().ConfigureAwait( false );
				await channel.Writer.WriteAsync( new PdmOperationEvent<TOutcome>( Outcome: outcome ), CancellationToken.None ).ConfigureAwait( false );
				channel.Writer.TryComplete();
				return outcome;
			}
			catch( OperationCanceledException ) when( ct.IsCancellationRequested )
			{
				await progress.FlushAsync().ConfigureAwait( false );
				PdmResult<TOutcome> cancelled = PdmResult<TOutcome>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
				await channel.Writer.WriteAsync( new PdmOperationEvent<TOutcome>( Outcome: cancelled ), CancellationToken.None ).ConfigureAwait( false );
				channel.Writer.TryComplete();
				return cancelled;
			}
			catch( Exception ex )
			{
				await progress.FlushAsync().ConfigureAwait( false );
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

	private sealed class SynchronousChannelProgress<TOutcome>( ChannelWriter<PdmOperationEvent<TOutcome>> writer )
		: IProgress<PdmProgressEvent>
	{
		private readonly Lock _gate = new();
		private List<Task>? _overflowWrites;

		public void Report( PdmProgressEvent ev )
		{
			PdmOperationEvent<TOutcome> item = new( Progress: ev );
			if( ev.Kind == PdmProgressKind.TransferBytes ) {
				writer.TryWrite( item );
				return;
			}
			// Lifecycle, phase, log, warning, and terminal events require guaranteed delivery.
			if( writer.TryWrite( item ) )
				return;

			Task overflow = WriteOverflowSafeAsync( writer, item );
			lock( _gate )
				( _overflowWrites ??= [] ).Add( overflow );
		}

		public Task FlushAsync()
		{
			Task[]? pending;
			lock( _gate ) {
				if( _overflowWrites is not { Count: > 0 } )
					return Task.CompletedTask;
				pending = [ .. _overflowWrites ];
				_overflowWrites.Clear();
			}
			return Task.WhenAll( pending );
		}

		private static async Task WriteOverflowSafeAsync(
			ChannelWriter<PdmOperationEvent<TOutcome>> channelWriter,
			PdmOperationEvent<TOutcome> item )
		{
			try {
				await channelWriter.WriteAsync( item, CancellationToken.None ).ConfigureAwait( false );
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