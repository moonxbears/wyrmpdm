using System.Diagnostics.CodeAnalysis;

using HackPDM.Core.Contracts;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Application;

public sealed record PdmSessionSnapshot(
	string SessionId,
	string AccountKey,
	string? OdooUrl,
	string? Database,
	string? Username,
	int UserId,
	int? NodeId,
	string? NodeName,
	int? RootDirectoryId,
	string VaultRootPath,
	string TempRootPath,
	bool IsAuthenticated,
	string? VersionMismatchMessage,
	bool PersistDownloadResume,
	bool IsPdmAdmin = false,
	bool CredentialStoreDegraded = false );

public interface IPdmSessionContext
{
	PdmSessionSnapshot Current { get; }
	IPdmOperationLock OperationLock { get; }
	PdmExecutionPolicy Policy { get; }
	event Action<PdmSessionSnapshot>? Changed;
}

public sealed record OperationLockInfo(
	string OperationId,
	string OperationName,
	DateTimeOffset StartedAtUtc,
	string? CallerId );

/// <summary>Thrown when a state-changing or file-opening PDM action is attempted while another PDM workflow is active.</summary>
public sealed class PdmOperationInProgressException : InvalidOperationException
{
	public PdmOperationInProgressException( string? activeOperation, string? attemptedOperation = null )
		: base( FormatBusy( activeOperation, attemptedOperation ) )
	{
		this.ActiveOperation = activeOperation;
		this.AttemptedOperation = attemptedOperation;
	}

	private PdmOperationInProgressException( string message, string? activeOperation, string? attemptedOperation )
		: base( message )
	{
		this.ActiveOperation = activeOperation;
		this.AttemptedOperation = attemptedOperation;
	}

	public string? ActiveOperation { get; }
	public string? AttemptedOperation { get; }

	public static PdmOperationInProgressException FromMessage(
		string? message,
		string? activeOperation = null,
		string? attemptedOperation = null )
	{
		string resolved = string.IsNullOrWhiteSpace( message )
			? FormatBusy( activeOperation, attemptedOperation )
			: message;
		return new PdmOperationInProgressException( resolved, activeOperation, attemptedOperation );
	}

	public static string FormatBusy( string? activeOperation, string? attemptedOperation = null )
	{
		string running = string.IsNullOrWhiteSpace( activeOperation ) ? "Another PDM operation" : activeOperation;
		return string.IsNullOrWhiteSpace( attemptedOperation )
			? $"{running} is currently running. Wait for it to finish or cancel it before continuing."
			: $"Cannot start {attemptedOperation} while {running} is running.";
	}
}

/// <summary>Exclusive, async-flow-reentrant lock guarding state-changing PDM operations.</summary>
public interface IPdmOperationLock
{
	public static IPdmOperationLock NoOp => NoOpOperationLock.Instance;
	event Action? StateChanged;
	OperationLockInfo? Current => null;
	bool IsLocked { get; }
	string? ActiveOperation { get; }
	bool IsHeldByCurrentFlow { get; }
	IDisposable? TryAcquire( string operationName );
	IDisposable? TryAcquire( string operationName, string? callerId ) => TryAcquire( operationName );
	IDisposable AcquireOrThrow( string operationName );
	void ThrowIfLockedByOther( string? attemptedOperation = null );
	string FormatBusyMessage( string? attemptedOperation = null );
}

internal sealed class NoOpOperationLock : IPdmOperationLock
{
	public static NoOpOperationLock Instance { get; } = new();
	public event Action? StateChanged { add { } remove { } }
	public bool IsLocked => false;
	public string? ActiveOperation => null;
	public bool IsHeldByCurrentFlow => false;
	public IDisposable? TryAcquire( string operationName ) => DisposeAction.NoOp;
	public IDisposable AcquireOrThrow( string operationName ) => DisposeAction.NoOp;
	public void ThrowIfLockedByOther( string? attemptedOperation = null ) { }
	public string FormatBusyMessage( string? attemptedOperation = null ) => PdmOperationInProgressException.FormatBusy( null, attemptedOperation );
}

public interface IPdmEventStream
{
	IAsyncEnumerable<PdmDomainEvent> SubscribeAsync( PdmEventFilter filter, CancellationToken ct = default );
	IReadOnlyList<PdmDomainEvent> GetSince( long afterSequence, int max = 200, PdmDomainEventKind? kind = null );
	PdmDomainEvent PublishCustom( string eventType, string? payloadJson = null, string? message = null );
}

public sealed record PdmExecutionPolicy(
	bool ReadOnly = false,
	bool AllowDestructive = true,
	bool RequirePlanConfirmationToken = false,
	IReadOnlySet<string>? DeniedOperations = null,
	int MaxConcurrentReads = 8 )
{
	public static PdmExecutionPolicy DesktopDefault { get; } = new();
	public static PdmExecutionPolicy HeadlessSafeDefault { get; } = new(
		ReadOnly: false, AllowDestructive: false, RequirePlanConfirmationToken: true );
	public static PdmExecutionPolicy ReadOnlyDefault { get; } = new(
		ReadOnly: true, AllowDestructive: false );
}

public sealed record PdmCallContext(
	string CallId,
	string CallerPrincipal,
	string Transport,
	PdmExecutionPolicy? NarrowedPolicy = null );

/// <summary>Composable policy rule evaluated monotonically alongside non-removable Core safety checks.</summary>
public interface IPdmPolicyEvaluator
{
	string PolicyId { get; }
	int Priority { get; }
	PdmResult Evaluate( OperationDescriptor operation, PdmCallContext call, IPdmSessionContext session, object? command );
}

/// <summary>Ordered registry of <see cref="IPdmPolicyEvaluator"/> instances where Core safety is non-removable.</summary>
public interface IPdmPolicyEvaluatorRegistry
{
	void Add( IPdmPolicyEvaluator evaluator );
	void Replace( string policyId, IPdmPolicyEvaluator replacement );
	bool Remove( string policyId );
	bool TryGet( string policyId, [MaybeNullWhen( false )] out IPdmPolicyEvaluator evaluator );
	IReadOnlyList<IPdmPolicyEvaluator> GetAll();
}

public interface IPdmPolicyGate
{
	PdmResult Authorize( OperationDescriptor operation, PdmCallContext call, IPdmSessionContext session );

	PdmResult Authorize( OperationDescriptor operation, PdmCallContext call, IPdmSessionContext session, object? command )
	{
		return this.Authorize( operation, call, session );
	}
}

public enum LocalChangeKind
{
	Created,
	Updated,
	Deleted,
}

public sealed record LocalFileChange( string FullPath, LocalChangeKind Kind, bool IsDirectory = false );

public interface ILocalFileWatcher
{
	event Action<IReadOnlyList<LocalFileChange>>? Changed;
	event Action? Overflowed;
	void Watch( string? folder );
	IDisposable Suspend() => DisposeAction.NoOp;
}