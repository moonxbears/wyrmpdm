using System.Diagnostics.CodeAnalysis;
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

	public PdmSessionSnapshot Current {
		get {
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

/// <summary>
/// Non-removable Core safety policy evaluator enforcing monotonic narrowing between session and
/// per-call policies, read-only and destructive gates, conditional destructive command flags,
/// authentication preconditions, and plan confirmation tokens.
/// </summary>
public sealed class CoreSafetyPolicyEvaluator : IPdmPolicyEvaluator
{
	public const string BuiltInPolicyId = "kernel.policy.coreSafety";
	public static CoreSafetyPolicyEvaluator Instance { get; } = new();

	public string PolicyId => BuiltInPolicyId;
	public int Priority => int.MinValue;

	/// <summary>Computes the monotonic intersection of a baseline policy and an optional narrowed policy.</summary>
	public static PdmExecutionPolicy NarrowPolicy( PdmExecutionPolicy baseline, PdmExecutionPolicy? narrowed )
	{
		ArgumentNullException.ThrowIfNull( baseline );
		if( narrowed is null )
			return baseline;

		HashSet<string>? denied = null;
		if( baseline.DeniedOperations is { Count: > 0 } ) {
			denied = new HashSet<string>( baseline.DeniedOperations, StringComparer.OrdinalIgnoreCase );
		}
		if( narrowed.DeniedOperations is { Count: > 0 } ) {
			denied ??= new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			denied.UnionWith( narrowed.DeniedOperations );
		}

		return new PdmExecutionPolicy(
			ReadOnly: baseline.ReadOnly || narrowed.ReadOnly,
			AllowDestructive: baseline.AllowDestructive && narrowed.AllowDestructive,
			RequirePlanConfirmationToken: baseline.RequirePlanConfirmationToken || narrowed.RequirePlanConfirmationToken,
			DeniedOperations: denied,
			MaxConcurrentReads: Math.Min( baseline.MaxConcurrentReads, narrowed.MaxConcurrentReads ) );
	}

	public PdmResult Evaluate(
		OperationDescriptor operation,
		PdmCallContext call,
		IPdmSessionContext session,
		object? command )
	{
		ArgumentNullException.ThrowIfNull( operation );
		ArgumentNullException.ThrowIfNull( call );
		ArgumentNullException.ThrowIfNull( session );

		PdmExecutionPolicy effective = NarrowPolicy( session.Policy, call.NarrowedPolicy );

		if( effective.DeniedOperations?.Contains( operation.Name ) is true ) {
			return PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				$"Operation '{operation.Name}' is denied by execution policy." );
		}

		if( effective.ReadOnly && !operation.Capabilities.HasFlag( PdmOperationCapabilities.ReadOnly ) ) {
			return PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				$"Operation '{operation.Name}' is denied under read-only policy." );
		}

		if( !effective.AllowDestructive && operation.Capabilities.HasFlag( PdmOperationCapabilities.Destructive ) ) {
			return PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				$"Destructive operation '{operation.Name}' is denied by execution policy." );
		}

		PdmSessionSnapshot snap = session.Current;
		if( operation.Capabilities.HasFlag( PdmOperationCapabilities.RequiresAuth ) && !snap.IsAuthenticated ) {
			return PdmResult.Failure(
				PdmErrorCode.Unauthenticated,
				$"Operation '{operation.Name}' requires an authenticated session." );
		}

		if( command is not null ) {
			PdmResult flagResult = EvaluateCommandDestructiveFlags( effective, command );
			if( !flagResult.IsSuccess )
				return flagResult;

			if( effective.RequirePlanConfirmationToken
				&& operation.Capabilities.HasFlag( PdmOperationCapabilities.RequiresPlanDigest )
				&& TryExtractExpectedPlanDigest( command, out string? expectedDigest )
				&& string.IsNullOrWhiteSpace( expectedDigest ) ) {
				return PdmResult.Failure(
					PdmErrorCode.PreconditionFailed,
					$"Operation '{operation.Name}' requires ExpectedPlanDigest under the active execution policy." );
			}
		}

		return PdmResult.Success();
	}

	private static PdmResult EvaluateCommandDestructiveFlags( PdmExecutionPolicy effective, object command )
	{
		if( effective.AllowDestructive )
			return PdmResult.Success();

		return command switch {
			ExecuteGetLatestCommand { OverwriteLocalModified: true } => PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				"Overwriting locally modified files is denied under non-destructive policy." ),
			ExecuteUnCheckoutCommand { RevertLocalChanges: true } => PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				"Reverting local uncommitted changes is denied under non-destructive policy." ),
			ExecuteUnCheckoutCommand { ForceOtherMachine: true } => PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				"Force-releasing a checkout held on another machine is denied under non-destructive policy." ),
			ExecuteLogicalDeleteCommand { DeleteUnmodifiedLocalFiles: true } => PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				"Deleting unmodified local files during logical delete is denied under non-destructive policy." ),
			ExecuteDownloadVersionsCommand { ConflictResolution: FileConflictResolution.Overwrite } => PdmResult.Failure(
				PdmErrorCode.PolicyDenied,
				"FileConflictResolution.Overwrite is denied under non-destructive policy; use Skip or Fail." ),
			_ => PdmResult.Success(),
		};
	}

	private static bool TryExtractExpectedPlanDigest( object command, out string? expectedDigest )
	{
		switch( command ) {
			case ExecuteGetLatestCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteCheckoutCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteUnCheckoutCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteCommitCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteLogicalDeleteCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteRestoreCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecutePermanentDeleteCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteDownloadVersionsCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			case ExecuteLocalDeleteCommand cmd:
			expectedDigest = cmd.ExpectedPlanDigest;
			return true;
			default:
			expectedDigest = null;
			return false;
		}
	}
}

/// <summary>
/// Default priority-ordered <see cref="IPdmPolicyEvaluatorRegistry"/> pre-populated with
/// non-removable <see cref="CoreSafetyPolicyEvaluator"/>.
/// </summary>
public sealed class PdmPolicyEvaluatorRegistry : IPdmPolicyEvaluatorRegistry
{
	private readonly CoreOrderedRegistry<IPdmPolicyEvaluator> _registry = new(
		static e => e.PolicyId,
		static e => e.Priority,
		"Policy evaluator" );

	public PdmPolicyEvaluatorRegistry()
	{
		this._registry.Add( CoreSafetyPolicyEvaluator.Instance, nonRemovable: true );
	}

	public void Add( IPdmPolicyEvaluator evaluator )
	{
		this._registry.Add( evaluator );
	}

	public void Replace( string policyId, IPdmPolicyEvaluator replacement )
	{
		this._registry.Replace( policyId, replacement );
	}

	public bool Remove( string policyId )
	{
		return this._registry.Remove( policyId );
	}

	public bool TryGet( string policyId, [MaybeNullWhen( false )] out IPdmPolicyEvaluator evaluator )
	{
		return this._registry.TryGet( policyId, out evaluator );
	}

	public IReadOnlyList<IPdmPolicyEvaluator> GetAll()
	{
		return this._registry.GetAll();
	}
}

/// <summary>
/// Composable monotonic-narrowing policy gate running non-removable <see cref="CoreSafetyPolicyEvaluator"/>
/// followed by all registered <see cref="IPdmPolicyEvaluator"/> instances (any denial wins).
/// </summary>
public sealed class PdmPolicyGate : IPdmPolicyGate
{
	private readonly IPdmPolicyEvaluatorRegistry _evaluators;

	public PdmPolicyGate() : this( evaluatorRegistry: null )
	{
	}

	public PdmPolicyGate( IPdmPolicyEvaluatorRegistry? evaluatorRegistry )
	{
		this._evaluators = evaluatorRegistry ?? new PdmPolicyEvaluatorRegistry();
	}

	public IPdmPolicyEvaluatorRegistry Evaluators => this._evaluators;

	public PdmResult Authorize( OperationDescriptor operation, PdmCallContext call, IPdmSessionContext session )
	{
		return this.Authorize( operation, call, session, command: null );
	}

	public PdmResult Authorize(
		OperationDescriptor operation,
		PdmCallContext call,
		IPdmSessionContext session,
		object? command )
	{
		ArgumentNullException.ThrowIfNull( operation );
		ArgumentNullException.ThrowIfNull( call );
		ArgumentNullException.ThrowIfNull( session );

		// Always enforce CoreSafetyPolicyEvaluator unconditionally first (zero bypass possible).
		PdmResult coreResult = CoreSafetyPolicyEvaluator.Instance.Evaluate( operation, call, session, command );
		if( !coreResult.IsSuccess )
			return coreResult;

		IReadOnlyList<IPdmPolicyEvaluator> evaluators = this._evaluators.GetAll();
		for( int i = 0; i < evaluators.Count; i++ ) {
			IPdmPolicyEvaluator evaluator = evaluators[ i ];
			if( ReferenceEquals( evaluator, CoreSafetyPolicyEvaluator.Instance )
				|| string.Equals( evaluator.PolicyId, CoreSafetyPolicyEvaluator.BuiltInPolicyId, StringComparison.Ordinal ) ) {
				continue;
			}

			PdmResult evalResult = evaluator.Evaluate( operation, call, session, command );
			if( !evalResult.IsSuccess )
				return evalResult;
		}

		return PdmResult.Success();
	}
}

/// <summary>Bounded replay + live async-enumerable stream of <see cref="PdmDomainEvent"/> items.</summary>
public sealed class PdmEventStream : IPdmEventStream, IDisposable
{
	private const int MaxRetainedEvents = 500;
	private readonly Lock _gate = new();
	private readonly Queue<PdmDomainEvent> _history = new( MaxRetainedEvents );
	private readonly List<Subscriber> _subscribers = [];
	private long _sequence;
	private bool _disposed;

	private sealed record Subscriber( PdmEventFilter Filter, Channel<PdmDomainEvent> Channel );

	public PdmDomainEvent PublishCustom( string eventType, string? payloadJson = null, string? message = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( eventType );
		return this.Publish(
			PdmDomainEventKind.Custom,
			message: message,
			eventType: eventType,
			payloadJson: payloadJson );
	}

	public PdmDomainEvent Publish(
		PdmDomainEventKind kind,
		string? callId = null,
		string? operationId = null,
		string? operationName = null,
		string? callerId = null,
		IReadOnlyList<string>? changedPaths = null,
		bool? isLocked = null,
		string? message = null,
		string? eventType = null,
		string? payloadJson = null )
	{
		PdmDomainEvent ev;
		Subscriber[] subs;
		lock( this._gate ) {
			ev = new PdmDomainEvent(
				Sequence: Interlocked.Increment( ref this._sequence ),
				TimestampUtc: DateTimeOffset.UtcNow,
				Kind: kind,
				CallId: callId,
				OperationId: operationId,
				OperationName: operationName,
				CallerId: callerId,
				ChangedPaths: changedPaths,
				IsLocked: isLocked,
				Message: message,
				EventType: eventType,
				PayloadJson: payloadJson );

			if( this._history.Count >= MaxRetainedEvents )
				this._history.Dequeue();
			this._history.Enqueue( ev );
			subs = [ .. this._subscribers ];
		}

		foreach( Subscriber sub in subs ) {
			if( Matches( sub.Filter, ev ) )
				sub.Channel.Writer.TryWrite( ev );
		}
		return ev;
	}

	public void Dispose()
	{
		Subscriber[] subs;
		lock( this._gate ) {
			if( this._disposed )
				return;
			this._disposed = true;
			subs = [ .. this._subscribers ];
			this._subscribers.Clear();
		}
		for( int i = 0; i < subs.Length; i++ )
			subs[ i ].Channel.Writer.TryComplete();
	}

	public IReadOnlyList<PdmDomainEvent> GetSince( long afterSequence, int max = 200, PdmDomainEventKind? kind = null )
	{
		int limit = Math.Clamp( max, 1, MaxRetainedEvents );
		lock( _gate ) {
			List<PdmDomainEvent> result = new( Math.Min( limit, _history.Count ) );
			foreach( PdmDomainEvent ev in _history ) {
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
		lock( _gate ) {
			if( filter.AfterSequence is { } after ) {
				foreach( PdmDomainEvent ev in _history ) {
					if( ev.Sequence > after && Matches( filter, ev ) )
						backlog.Add( ev );
				}
			}
			_subscribers.Add( sub );
		}

		try {
			foreach( PdmDomainEvent ev in backlog )
				yield return ev;

			await foreach( PdmDomainEvent ev in channel.Reader.ReadAllAsync( ct ).ConfigureAwait( false ) )
				yield return ev;
		} finally {
			lock( _gate )
				_subscribers.Remove( sub );
			channel.Writer.TryComplete();
		}
	}

	private static bool Matches( PdmEventFilter filter, PdmDomainEvent ev )
	{
		if( filter.Kinds is not null && !filter.Kinds.Contains( ev.Kind ) )
			return false;
		if( !string.IsNullOrWhiteSpace( filter.EventType )
			&& !string.Equals( filter.EventType, ev.EventType, StringComparison.Ordinal ) ) {
			return false;
		}
		return true;
	}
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