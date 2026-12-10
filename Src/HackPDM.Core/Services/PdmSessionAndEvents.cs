using System.Runtime.CompilerServices;
using System.Threading.Channels;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

/// <summary>Default <see cref="IPdmSessionContext"/> backed by <see cref="OdooDefaults"/> and <see cref="HackDefaults"/>.</summary>
public sealed class DefaultPdmSessionContext(
	IPdmOperationLock? operationLock = null,
	LoginSession? loginSession = null,
	PdmExecutionPolicy? policy = null ) : IPdmSessionContext
{
	private readonly string _sessionId = Guid.NewGuid().ToString( "N" );

	public IPdmOperationLock OperationLock { get; } = operationLock ?? new PdmOperationLock();
	public PdmExecutionPolicy Policy { get; } = policy ?? PdmExecutionPolicy.DesktopDefault;

	public event Action<PdmSessionSnapshot>? Changed;

	public PdmSessionSnapshot Current
	{
		get
		{
			OdooDefaults odoo = OdooDefaults.Instance;
			OdooConnectionSettings conn = odoo.Connection;
			HackDefaults hack = HackDefaults.Instance;
			int userId = odoo.OdooId;
			string? url = conn.OdooUrl;
			string? db = conn.OdooDb;
			string? user = conn.OdooUser;
			bool isAuthenticated = userId > 0 && ( loginSession?.IsLoggedIn ?? true );
			bool isPdmAdmin = isAuthenticated
				&& ( ( loginSession?.IsCurrentUserPdmAdmin ?? false ) || odoo.IsCurrentUserPdmAdmin );
			return new PdmSessionSnapshot(
				SessionId: _sessionId,
				AccountKey: $"{url ?? ""}|{db ?? ""}|{user ?? ""}",
				OdooUrl: url,
				Database: db,
				Username: user,
				UserId: userId,
				NodeId: odoo.MyNode?.id,
				NodeName: odoo.MyNode?.name,
				RootDirectoryId: odoo.HpDirectoryRoot?.id,
				VaultRootPath: hack.PwaPathAbsolute,
				TempRootPath: PdmConstants.TemporaryPath,
				IsAuthenticated: isAuthenticated,
				VersionMismatchMessage: loginSession?.VersionMismatchMessage,
				PersistDownloadResume: hack.PersistDownloadResume,
				IsPdmAdmin: isPdmAdmin,
				CredentialStoreDegraded: CrossPlatformCredentialManager.IsDegraded );
		}
	}

	public void NotifyChanged() => Changed?.Invoke( Current );
}

/// <summary>Policy evaluator enforcing narrowing invariants between session and per-call policies.</summary>
public sealed class PdmPolicyGate : IPdmPolicyGate
{
	public PdmResult Authorize( OperationDescriptor operation, PdmCallContext call, IPdmSessionContext session )
	{
		ArgumentNullException.ThrowIfNull( operation );
		ArgumentNullException.ThrowIfNull( call );
		ArgumentNullException.ThrowIfNull( session );

		PdmExecutionPolicy sessionPolicy = session.Policy;
		PdmExecutionPolicy? callPolicy = call.NarrowedPolicy;

		bool readOnly = sessionPolicy.ReadOnly || ( callPolicy?.ReadOnly ?? false );
		bool allowDestructive = sessionPolicy.AllowDestructive && ( callPolicy?.AllowDestructive ?? true );
		bool requirePlanDigest = sessionPolicy.RequirePlanConfirmationToken || ( callPolicy?.RequirePlanConfirmationToken ?? false );

		if( ( sessionPolicy.DeniedOperations?.Contains( operation.Name ) ?? false )
			|| ( callPolicy?.DeniedOperations?.Contains( operation.Name ) ?? false ) )
		{
			return PdmResult.Failure( PdmErrorCode.PolicyDenied, $"Operation '{operation.Name}' is denied by execution policy." );
		}

		if( readOnly && !operation.Capabilities.HasFlag( PdmOperationCapabilities.ReadOnly ) )
			return PdmResult.Failure( PdmErrorCode.PolicyDenied, $"Operation '{operation.Name}' is denied under read-only policy." );

		if( !allowDestructive && operation.Capabilities.HasFlag( PdmOperationCapabilities.Destructive ) )
			return PdmResult.Failure( PdmErrorCode.PolicyDenied, $"Destructive operation '{operation.Name}' is denied by execution policy." );

		PdmSessionSnapshot snap = session.Current;
		if( operation.Capabilities.HasFlag( PdmOperationCapabilities.RequiresAuth ) && !snap.IsAuthenticated )
			return PdmResult.Failure( PdmErrorCode.Unauthenticated, $"Operation '{operation.Name}' requires an authenticated session." );

		if( requirePlanDigest && operation.Capabilities.HasFlag( PdmOperationCapabilities.RequiresPlanDigest ) )
			return PdmResult.Success(); // Caller must also validate matching PlanDigest during Execute*.

		return PdmResult.Success();
	}
}

/// <summary>Bounded replay + live async-enumerable stream of <see cref="PdmDomainEvent"/> items.</summary>
public sealed class PdmEventStream : IPdmEventStream
{
	private const int MaxRetainedEvents = 500;
	private readonly Lock _gate = new();
	private readonly Queue<PdmDomainEvent> _history = new( MaxRetainedEvents );
	private readonly List<Subscriber> _subscribers = [];
	private long _sequence;

	private sealed record Subscriber( PdmEventFilter Filter, Channel<PdmDomainEvent> Channel );

	public PdmDomainEvent Publish(
		PdmDomainEventKind kind,
		string? callId = null,
		string? operationId = null,
		string? operationName = null,
		string? callerId = null,
		IReadOnlyList<string>? changedPaths = null,
		bool? isLocked = null,
		string? message = null )
	{
		PdmDomainEvent ev;
		Subscriber[] subs;
		lock( _gate )
		{
			ev = new PdmDomainEvent(
				Sequence: Interlocked.Increment( ref _sequence ),
				TimestampUtc: DateTimeOffset.UtcNow,
				Kind: kind,
				CallId: callId,
				OperationId: operationId,
				OperationName: operationName,
				CallerId: callerId,
				ChangedPaths: changedPaths,
				IsLocked: isLocked,
				Message: message );

			if( _history.Count >= MaxRetainedEvents )
				_history.Dequeue();
			_history.Enqueue( ev );
			subs = [ .. _subscribers ];
		}

		foreach( Subscriber sub in subs )
		{
			if( Matches( sub.Filter, ev ) )
				sub.Channel.Writer.TryWrite( ev );
		}
		return ev;
	}

	public IReadOnlyList<PdmDomainEvent> GetSince( long afterSequence, int max = 200, PdmDomainEventKind? kind = null )
	{
		int limit = Math.Clamp( max, 1, MaxRetainedEvents );
		lock( _gate )
		{
			List<PdmDomainEvent> result = new( Math.Min( limit, _history.Count ) );
			foreach( PdmDomainEvent ev in _history )
			{
				if( ev.Sequence <= afterSequence )
					continue;
				if( kind is { } filterKind && ev.Kind != filterKind )
					continue;
				result.Add( ev );
				if( result.Count >= limit )
					break;
			}
			return result;
		}
	}

	public async IAsyncEnumerable<PdmDomainEvent> SubscribeAsync(
		PdmEventFilter filter, [EnumeratorCancellation] CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( filter );
		Channel<PdmDomainEvent> channel = Channel.CreateBounded<PdmDomainEvent>(
			new BoundedChannelOptions( 256 ) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false } );
		Subscriber sub = new( filter, channel );

		List<PdmDomainEvent> backlog = [];
		lock( _gate )
		{
			if( filter.AfterSequence is { } after )
			{
				foreach( PdmDomainEvent ev in _history )
				{
					if( ev.Sequence > after && Matches( filter, ev ) )
						backlog.Add( ev );
				}
			}
			_subscribers.Add( sub );
		}

		try
		{
			foreach( PdmDomainEvent ev in backlog )
				yield return ev;

			await foreach( PdmDomainEvent ev in channel.Reader.ReadAllAsync( ct ).ConfigureAwait( false ) )
				yield return ev;
		}
		finally
		{
			lock( _gate )
				_subscribers.Remove( sub );
			channel.Writer.TryComplete();
		}
	}

	private static bool Matches( PdmEventFilter filter, PdmDomainEvent ev )
		=> filter.Kinds is null || filter.Kinds.Contains( ev.Kind );
}

internal sealed class NullOperationReporter : IOperationReporter
{
	public static NullOperationReporter Instance { get; } = new();
	public void Log( StatusMessage status, string message ) { }
	public void ShowWindow() { }
	public CancellationTokenSource BeginOperation() => new();
	public void Cancel() { }
	public void SetTotal( int total ) { }
	public void Advance( int processed, int skipped = 0 ) { }
	public void SetProcessed( int processed ) { }
	public void AddDownloadedBytes( long bytes ) { }
	public void AddUploadedBytes( long bytes ) { }
	public void Complete() { }
	public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;
}

internal sealed class ProgressOperationReporter(
	string operationId,
	string operationName,
	IProgress<PdmProgressEvent>? progress,
	OperationPauseController? pauseController = null ) : IOperationReporter
{
	private int _total;
	private int _processed;
	private int _skipped;
	private long _bytes;

	public OperationPauseController? PauseController { get; } = pauseController;

	public void Log( StatusMessage status, string message )
		=> Emit( status == StatusMessage.WARNING ? PdmProgressKind.Warning : PdmProgressKind.Log, message: message );

	public void ShowWindow() { }
	public CancellationTokenSource BeginOperation()
	{
		Emit( PdmProgressKind.Started );
		return new CancellationTokenSource();
	}
	public CancellationTokenSource BeginOperation( bool canPause ) => BeginOperation();
	public void Cancel() => Emit( PdmProgressKind.Cancelled );

	public void SetTotal( int total )
	{
		Interlocked.Exchange( ref _total, total );
		Emit( PdmProgressKind.PhaseChanged );
	}

	public void Advance( int processed, int skipped = 0 )
	{
		if( processed > 0 )
			Interlocked.Add( ref _processed, processed );
		if( skipped > 0 )
			Interlocked.Add( ref _skipped, skipped );
		Emit( PdmProgressKind.ItemProcessed );
	}

	public void SetProcessed( int processed )
	{
		Interlocked.Exchange( ref _processed, processed );
		Emit( PdmProgressKind.ItemProcessed );
	}

	public void AddDownloadedBytes( long bytes )
	{
		if( bytes <= 0 )
			return;
		Interlocked.Add( ref _bytes, bytes );
		Emit( PdmProgressKind.TransferBytes );
	}

	public void AddUploadedBytes( long bytes )
	{
		if( bytes <= 0 )
			return;
		Interlocked.Add( ref _bytes, bytes );
		Emit( PdmProgressKind.TransferBytes );
	}

	public void Complete() => Emit( PdmProgressKind.Completed );
	public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;

	private void Emit( PdmProgressKind kind, string? message = null )
		=> progress?.Report( new PdmProgressEvent(
			OperationId: operationId,
			OperationName: operationName,
			Kind: kind,
			Processed: Volatile.Read( ref _processed ),
			Total: Volatile.Read( ref _total ),
			Skipped: Volatile.Read( ref _skipped ),
			BytesTransferred: Volatile.Read( ref _bytes ),
			Message: message,
			TimestampUtc: DateTimeOffset.UtcNow ) );
}
