using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Contracts;

namespace HackPDM.Core.Application;

/// <summary>
/// Read-only view of an operation request or plan plus a mutable non-safety metadata bag.
/// Interceptors may veto or enrich audit metadata, but NEVER mutate safety-critical fields
/// (ExpectedPlanDigest, OverwriteLocalModified, RevertLocalChanges, ForceOtherMachine,
/// FileConflictResolution.Overwrite, DeleteUnmodifiedLocalFiles, or user + node ownership).
/// </summary>
public sealed record WorkflowInterceptionContext(
	string OperationName,
	PdmCallContext CallContext,
	IPdmSessionContext Session,
	object ReadOnlyRequestOrPlan,
	IDictionary<string, object?> Metadata );

/// <summary>
/// Scoped async-flow accessor carrying per-call <see cref="PdmCallContext"/> (including
/// <see cref="PdmCallContext.NarrowedPolicy"/>) into sealed <see cref="IPdmWorkflowService"/>
/// and <see cref="IPdmReadClient"/> implementations without altering port signatures.
/// </summary>
public interface IPdmCallContextAccessor
{
	PdmCallContext Current { get; }
	IDisposable Push( PdmCallContext context );
}

/// <summary>
/// Core-hosted workflow interceptor executed inside sealed <c>PdmWorkflowService</c>.
/// Execution order: <see cref="OnBeforeExecuteAsync"/> (before lock) -&gt; policy chain
/// -&gt; acquire <see cref="IPdmOperationLock"/> -&gt; plan digest verification (under lock)
/// -&gt; typed operation execution -&gt; release lock -&gt; observe-only <see cref="OnAfterExecuteAsync"/> / <see cref="OnRollbackAsync"/>.
/// </summary>
public interface IPdmWorkflowInterceptor
{
	string InterceptorId { get; }
	int Priority { get; }

	ValueTask<PdmResult> OnBeforePlanAsync( WorkflowInterceptionContext context, CancellationToken ct )
	{
		return ValueTask.FromResult( PdmResult.Success() );
	}

	ValueTask OnAfterPlanAsync( WorkflowInterceptionContext context, object planDto, CancellationToken ct )
	{
		return ValueTask.CompletedTask;
	}

	ValueTask<PdmResult> OnBeforeExecuteAsync( WorkflowInterceptionContext context, CancellationToken ct )
	{
		return ValueTask.FromResult( PdmResult.Success() );
	}

	ValueTask OnAfterExecuteAsync( WorkflowInterceptionContext context, object outcomeDto, CancellationToken ct )
	{
		return ValueTask.CompletedTask;
	}

	ValueTask OnRollbackAsync( WorkflowInterceptionContext context, Exception? error, CancellationToken ct )
	{
		return ValueTask.CompletedTask;
	}
}

/// <summary>Priority-ordered registry of <see cref="IPdmWorkflowInterceptor"/> hooks.</summary>
public interface IPdmWorkflowInterceptorRegistry
{
	void Add( IPdmWorkflowInterceptor interceptor );
	void Replace( string interceptorId, IPdmWorkflowInterceptor replacement );
	bool Remove( string interceptorId );
	bool TryGet( string interceptorId, [MaybeNullWhen( false )] out IPdmWorkflowInterceptor interceptor );
	IReadOnlyList<IPdmWorkflowInterceptor> GetAll();
}

/// <summary>Read-only context passed to <see cref="IPdmReadInterceptor"/> hooks inside sealed <c>PdmReadClient</c>.</summary>
public sealed record ReadInterceptionContext(
	string OperationName,
	PdmCallContext CallContext,
	object? Query,
	IDictionary<string, object?> Metadata );

/// <summary>Core-hosted read interceptor executed inside sealed <c>PdmReadClient</c>.</summary>
public interface IPdmReadInterceptor
{
	string InterceptorId { get; }
	int Priority { get; }

	ValueTask<PdmResult> OnBeforeReadAsync( ReadInterceptionContext context, CancellationToken ct )
	{
		return ValueTask.FromResult( PdmResult.Success() );
	}

	ValueTask OnAfterReadAsync( ReadInterceptionContext context, object? resultDto, CancellationToken ct )
	{
		return ValueTask.CompletedTask;
	}
}

/// <summary>Priority-ordered registry of <see cref="IPdmReadInterceptor"/> hooks.</summary>
public interface IPdmReadInterceptorRegistry
{
	void Add( IPdmReadInterceptor interceptor );
	void Replace( string interceptorId, IPdmReadInterceptor replacement );
	bool Remove( string interceptorId );
	bool TryGet( string interceptorId, [MaybeNullWhen( false )] out IPdmReadInterceptor interceptor );
	IReadOnlyList<IPdmReadInterceptor> GetAll();
}