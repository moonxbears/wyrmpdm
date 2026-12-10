using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

/// <summary>
/// High-signal behavioral tests verifying <see cref="PdmWorkflowService"/> exact interception/lock/digest/rollback ordering,
/// <see cref="IPdmCallContextAccessor"/> propagation, monotonic-narrowing <see cref="PdmPolicyGate"/>,
/// and read-only <see cref="ExtensibleOperationCatalog"/> parity invariants.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class WorkflowInterceptorAndPolicyTests
{
	private sealed class RecordingOperationLock( List<string> trace ) : IPdmOperationLock
	{
		private readonly PdmOperationLock _inner = new();
		private readonly List<string> _trace = trace;

		public event Action? StateChanged
		{
			add => this._inner.StateChanged += value;
			remove => this._inner.StateChanged -= value;
		}

		public OperationLockInfo? Current => this._inner.Current;
		public bool IsLocked => this._inner.IsLocked;
		public string? ActiveOperation => this._inner.ActiveOperation;
		public bool IsHeldByCurrentFlow => this._inner.IsHeldByCurrentFlow;

		public IDisposable? TryAcquire( string operationName )
		{
			IDisposable? lease = this._inner.TryAcquire( operationName );
			return lease is null ? null : this.WrapLease( lease );
		}

		public IDisposable? TryAcquire( string operationName, string? callerId )
		{
			IDisposable? lease = this._inner.TryAcquire( operationName, callerId );
			return lease is null ? null : this.WrapLease( lease );
		}

		public IDisposable AcquireOrThrow( string operationName )
		{
			IDisposable lease = this._inner.AcquireOrThrow( operationName );
			return this.WrapLease( lease );
		}

		public void ThrowIfLockedByOther( string? attemptedOperation = null )
		{
			this._inner.ThrowIfLockedByOther( attemptedOperation );
		}

		public string FormatBusyMessage( string? attemptedOperation = null )
		{
			return this._inner.FormatBusyMessage( attemptedOperation );
		}

		private IDisposable WrapLease( IDisposable lease )
		{
			this._trace.Add( "lock.acquire" );
			return new HackPDM.Core.Primitives.DisposeAction( () => {
				lease.Dispose();
				this._trace.Add( "lock.release" );
			} );
		}
	}

	private sealed class DelegatePolicyEvaluator(
		string policyId,
		int priority,
		Func<OperationDescriptor, PdmCallContext, IPdmSessionContext, object?, PdmResult> evaluate ) : IPdmPolicyEvaluator
	{
		private readonly Func<OperationDescriptor, PdmCallContext, IPdmSessionContext, object?, PdmResult> _evaluate = evaluate;

		public string PolicyId { get; } = policyId;
		public int Priority { get; } = priority;

		public PdmResult Evaluate( OperationDescriptor operation, PdmCallContext call, IPdmSessionContext session, object? command )
		{
			return this._evaluate( operation, call, session, command );
		}
	}

	private sealed class RecordingWorkflowInterceptor(
		string interceptorId,
		int priority,
		IPdmOperationLock opLock,
		List<string> trace,
		Func<WorkflowInterceptionContext, PdmResult>? onBeforeExecute = null,
		Action<WorkflowInterceptionContext, object>? onAfterExecute = null,
		Action<WorkflowInterceptionContext, Exception?>? onRollback = null ) : IPdmWorkflowInterceptor
	{
		private readonly IPdmOperationLock _opLock = opLock;
		private readonly List<string> _trace = trace;
		private readonly Func<WorkflowInterceptionContext, PdmResult>? _onBeforeExecute = onBeforeExecute;
		private readonly Action<WorkflowInterceptionContext, object>? _onAfterExecute = onAfterExecute;
		private readonly Action<WorkflowInterceptionContext, Exception?>? _onRollback = onRollback;

		public string InterceptorId { get; } = interceptorId;
		public int Priority { get; } = priority;

		public ValueTask<PdmResult> OnBeforeExecuteAsync( WorkflowInterceptionContext context, CancellationToken ct )
		{
			_ = ct;
			this._trace.Add( $"before.execute:{this.InterceptorId}:locked={this._opLock.IsLocked}" );
			return ValueTask.FromResult( this._onBeforeExecute?.Invoke( context ) ?? PdmResult.Success() );
		}

		public ValueTask OnAfterExecuteAsync( WorkflowInterceptionContext context, object outcomeDto, CancellationToken ct )
		{
			_ = ct;
			this._trace.Add( $"after.execute:{this.InterceptorId}:locked={this._opLock.IsLocked}" );
			this._onAfterExecute?.Invoke( context, outcomeDto );
			return ValueTask.CompletedTask;
		}

		public ValueTask OnRollbackAsync( WorkflowInterceptionContext context, Exception? error, CancellationToken ct )
		{
			_ = ct;
			this._trace.Add( $"rollback:{this.InterceptorId}:locked={this._opLock.IsLocked}:{error?.GetType().Name ?? "none"}" );
			this._onRollback?.Invoke( context, error );
			return ValueTask.CompletedTask;
		}
	}

	private sealed class RecordingReadInterceptor(
		string interceptorId,
		int priority,
		Func<ReadInterceptionContext, PdmResult> onBefore,
		Action<ReadInterceptionContext, object?>? onAfter = null ) : IPdmReadInterceptor
	{
		private readonly Func<ReadInterceptionContext, PdmResult> _onBefore = onBefore;
		private readonly Action<ReadInterceptionContext, object?>? _onAfter = onAfter;

		public string InterceptorId { get; } = interceptorId;
		public int Priority { get; } = priority;

		public ValueTask<PdmResult> OnBeforeReadAsync( ReadInterceptionContext context, CancellationToken ct )
		{
			_ = ct;
			return ValueTask.FromResult( this._onBefore( context ) );
		}

		public ValueTask OnAfterReadAsync( ReadInterceptionContext context, object? resultDto, CancellationToken ct )
		{
			_ = ct;
			this._onAfter?.Invoke( context, resultDto );
			return ValueTask.CompletedTask;
		}
	}

	private sealed class StubSessionContext( PdmExecutionPolicy policy, bool isAuthenticated ) : IPdmSessionContext
	{
		public PdmSessionSnapshot Current { get; } = new(
			SessionId: "sess-1",
			AccountKey: "acc",
			OdooUrl: "https://odoo.local",
			Database: "pdm",
			Username: isAuthenticated ? "alice" : null,
			UserId: isAuthenticated ? 10 : 0,
			NodeId: 5,
			NodeName: "MY-PC",
			RootDirectoryId: 1,
			VaultRootPath: @"C:\vault",
			TempRootPath: @"C:\temp",
			IsAuthenticated: isAuthenticated,
			VersionMismatchMessage: null,
			PersistDownloadResume: false,
			IsPdmAdmin: false,
			CredentialStoreDegraded: false );

		public IPdmOperationLock OperationLock { get; } = new PdmOperationLock();
		public PdmExecutionPolicy Policy { get; } = policy;

		public event Action<PdmSessionSnapshot>? Changed
		{
			add { }
			remove { }
		}
	}

	[Fact]
	public async Task PdmWorkflowService_EnforcesExactExecutionOrder_MetadataEnrichment_AndVeto()
	{
		List<string> trace = [];
		RecordingOperationLock opLock = new( trace );
		bool inExecute = false;

		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_all_entry_ids", _ =>
			{
				if( inExecute ) {
					trace.Add( $"rpc.get_all_entry_ids:locked={opLock.IsLocked}" );
				}
				return new[] { 201 };
			} )
			.On( HpDirectory.ModelName, "restore", _ =>
			{
				trace.Add( $"rpc.restore:locked={opLock.IsLocked}" );
				return new { restored_dir_ids = new[] { 20 } };
			} )
			.OnRows( HpEntry.ModelName, "search_read", new { id = 201, name = "part.txt", deleted = true } )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		PdmPolicyEvaluatorRegistry evaluators = new();
		evaluators.Add( new DelegatePolicyEvaluator(
			"plugin.policy.trace",
			priority: 10,
			( op, _, _, _ ) => {
				if( op.Name == "pdm.execute_restore_deleted" ) {
					trace.Add( $"policy.eval:locked={opLock.IsLocked}" );
				}
				return PdmResult.Success();
			} ) );

		object? observedTag = null;
		object? observedOutcome = null;
		PdmWorkflowInterceptorRegistry interceptors = new();
		interceptors.Add( new RecordingWorkflowInterceptor(
			"plugin.wf.audit",
			priority: 10,
			opLock,
			trace,
			onBeforeExecute: ctx => {
				ctx.Metadata[ "audit.tag" ] = "traced-42";
				return PdmResult.Success();
			},
			onAfterExecute: ( ctx, outcome ) => {
				ctx.Metadata.TryGetValue( "audit.tag", out observedTag );
				observedOutcome = outcome;
			} ) );

		DefaultPdmSessionContext session = new( operationLock: opLock );
		PdmCallContextAccessor callContext = new();
		PdmWorkflowService wf = PdmWorkflowService.Create(
			new RecordingReporter(),
			operationLock: opLock,
			sessionContext: session,
			policyGate: new PdmPolicyGate( evaluators ),
			callContextAccessor: callContext,
			workflowInterceptors: interceptors );

		PdmResult<RestorePlanDto> plan = await wf.PlanRestoreDeletedAsync(
			new PlanRestoreRequest( DirectoryIds: [ 20 ], Recursive: true ) );
		Assert.True( plan.IsSuccess, plan.Error?.Message );

		inExecute = true;
		PdmResult<RestoreOutcomeDto> outcome = await wf.ExecuteRestoreDeletedAsync(
			new ExecuteRestoreCommand( DirectoryIds: [ 20 ], Recursive: true, ExpectedPlanDigest: plan.Value!.PlanDigest ) );
		Assert.True( outcome.IsSuccess, outcome.Error?.Message );

		// Exact sequence: OnBeforeExecute (pre-lock) -> Policy (pre-lock) -> Acquire Lock
		// -> VerifyPlanDigestAsync (under lock) -> IOp (under lock) -> Release Lock -> OnAfterExecute (post-lock).
		Assert.Equal( "before.execute:plugin.wf.audit:locked=False", trace[ 0 ] );
		Assert.Equal( "policy.eval:locked=False", trace[ 1 ] );
		Assert.Equal( "lock.acquire", trace[ 2 ] );
		Assert.Equal( "rpc.get_all_entry_ids:locked=True", trace[ 3 ] );
		Assert.Equal( "rpc.restore:locked=True", trace[ 4 ] );
		Assert.Equal( "lock.release", trace[ ^2 ] );
		Assert.Equal( "after.execute:plugin.wf.audit:locked=False", trace[ ^1 ] );
		Assert.Equal( "traced-42", observedTag );
		Assert.IsType<RestoreOutcomeDto>( observedOutcome );

		// Pre-execute veto returns typed PdmResult and short-circuits BEFORE policy, lock, RPC, and OnAfterExecute.
		trace.Clear();
		host.ClearCalls();
		interceptors.Add( new RecordingWorkflowInterceptor(
			"plugin.wf.veto",
			priority: 5,
			opLock,
			trace,
			onBeforeExecute: static _ => PdmResult.Failure( PdmErrorCode.PolicyDenied, "blocked-by-qa-gate" ) ) );

		PdmResult<RestoreOutcomeDto> vetoed = await wf.ExecuteRestoreDeletedAsync(
			new ExecuteRestoreCommand( DirectoryIds: [ 20 ], Recursive: true, ExpectedPlanDigest: plan.Value.PlanDigest ) );
		Assert.False( vetoed.IsSuccess );
		Assert.Equal( PdmErrorCode.PolicyDenied, vetoed.Error?.Code );
		Assert.Equal( "blocked-by-qa-gate", vetoed.Error?.Message );
		Assert.Equal( [ "before.execute:plugin.wf.veto:locked=False" ], trace );
		Assert.Empty( host.Calls );
	}

	[Fact]
	public async Task PdmWorkflowService_InvokesOnRollbackAsync_AfterLockRelease_OnCancellation()
	{
		List<string> trace = [];
		RecordingOperationLock opLock = new( trace );
		TaskCompletionSource enteredRestore = new( TaskCreationOptions.RunContinuationsAsynchronously );
		using ManualResetEventSlim releaseServer = new( initialState: false );
		using CancellationTokenSource cts = new();

		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", call =>
			{
				_ = call;
				trace.Add( $"rpc.restore:locked={opLock.IsLocked}" );
				enteredRestore.TrySetResult();
				_ = releaseServer.Wait( TimeSpan.FromSeconds( 5 ) );
				return new { restored_dir_ids = new[] { 20 } };
			} )
			.Host();

		Exception? rollbackError = null;
		PdmWorkflowInterceptorRegistry interceptors = new();
		interceptors.Add( new RecordingWorkflowInterceptor(
			"plugin.wf.rollback",
			priority: 10,
			opLock,
			trace,
			onRollback: ( _, err ) => rollbackError = err ) );

		DefaultPdmSessionContext session = new( operationLock: opLock );
		PdmWorkflowService wf = PdmWorkflowService.Create(
			new RecordingReporter(),
			operationLock: opLock,
			sessionContext: session,
			workflowInterceptors: interceptors );

		Task<PdmResult<RestoreOutcomeDto>> runTask = wf.ExecuteRestoreDeletedAsync(
			new ExecuteRestoreCommand( DirectoryIds: [ 20 ], Recursive: false ),
			ct: cts.Token );

		await enteredRestore.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		cts.Cancel();
		releaseServer.Set();

		PdmResult<RestoreOutcomeDto> result = await runTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( result.IsSuccess );
		Assert.Equal( PdmErrorCode.Cancelled, result.Error?.Code );
		Assert.NotNull( rollbackError );
		Assert.False( opLock.IsLocked );

		int lockReleaseIdx = trace.IndexOf( "lock.release" );
		int rollbackIdx = trace.FindIndex( static s => s.StartsWith( "rollback:plugin.wf.rollback:locked=False:", StringComparison.Ordinal ) );
		Assert.True( lockReleaseIdx >= 0 && rollbackIdx > lockReleaseIdx, string.Join( " -> ", trace ) );
		Assert.DoesNotContain( trace, static s => s.StartsWith( "after.execute:", StringComparison.Ordinal ) );
	}

	[Fact]
	public async Task CallContextAccessor_PropagatesPerCallNarrowedPolicy_AndIsolatesConcurrentFlows()
	{
		PdmCallContextAccessor accessor = new();
		PdmCallContext initial = accessor.Current;

		// Nested push/pop & out-of-order dispose preserve remaining frames safely.
		PdmCallContext ctxA = new( "call-a", "alice", "mcp", PdmExecutionPolicy.ReadOnlyDefault );
		PdmCallContext ctxB = new( "call-b", "bob", "api", PdmExecutionPolicy.HeadlessSafeDefault );
		IDisposable scopeA = accessor.Push( ctxA );
		IDisposable scopeB = accessor.Push( ctxB );
		Assert.Equal( "call-b", accessor.Current.CallId );
		scopeA.Dispose();
		Assert.Equal( "call-b", accessor.Current.CallId );
		scopeB.Dispose();
		Assert.Equal( initial.CallId, accessor.Current.CallId );

		// Concurrent async flows remain strictly isolated (synchronized via TaskCompletionSource, zero Task.Delay).
		TaskCompletionSource bothPushed = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource flow1Ready = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource flow2Ready = new( TaskCreationOptions.RunContinuationsAsynchronously );

		Task<string> flow1 = Task.Run( async () =>
		{
			using IDisposable s = accessor.Push( ctxA );
			flow1Ready.TrySetResult();
			await bothPushed.Task;
			return accessor.Current.CallId;
		} );
		Task<string> flow2 = Task.Run( async () =>
		{
			using IDisposable s = accessor.Push( ctxB );
			flow2Ready.TrySetResult();
			await bothPushed.Task;
			return accessor.Current.CallId;
		} );

		await Task.WhenAll( flow1Ready.Task, flow2Ready.Task );
		bothPushed.TrySetResult();
		Assert.Equal( "call-a", await flow1 );
		Assert.Equal( "call-b", await flow2 );

		// End-to-end NarrowedPolicy enforcement inside PdmWorkflowService.
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 20 } } )
			.On( HpDirectory.ModelName, "get_all_entry_ids", Array.Empty<int>() )
			.Host();

		DefaultPdmSessionContext permissiveSession = new( policy: PdmExecutionPolicy.DesktopDefault );
		PdmWorkflowService wf = PdmWorkflowService.Create(
			new RecordingReporter(),
			sessionContext: permissiveSession,
			callContextAccessor: accessor );

		using( accessor.Push( new PdmCallContext( "ro-call", "agent", "mcp", PdmExecutionPolicy.ReadOnlyDefault ) ) ) {
			PdmResult<RestoreOutcomeDto> denied = await wf.ExecuteRestoreDeletedAsync(
				new ExecuteRestoreCommand( DirectoryIds: [ 20 ] ) );
			Assert.False( denied.IsSuccess );
			Assert.Equal( PdmErrorCode.PolicyDenied, denied.Error?.Code );
		}

		// Per-call RequirePlanConfirmationToken enforces ExpectedPlanDigest under lock on ExecuteCheckoutAsync.
		using( accessor.Push( new PdmCallContext( "digest-call", "agent", "mcp", PdmExecutionPolicy.HeadlessSafeDefault ) ) ) {
			PdmResult<CheckoutOutcomeDto> missingDigest = await wf.ExecuteCheckoutAsync(
				new ExecuteCheckoutCommand( EntryIds: [ 1 ], ExpectedPlanDigest: null ) );
			Assert.False( missingDigest.IsSuccess );
			Assert.Equal( PdmErrorCode.PreconditionFailed, missingDigest.Error?.Code );
		}

		// After popping NarrowedPolicy, the same DesktopDefault call succeeds.
		PdmResult<RestoreOutcomeDto> allowed = await wf.ExecuteRestoreDeletedAsync(
			new ExecuteRestoreCommand( DirectoryIds: [ 20 ] ) );
		Assert.True( allowed.IsSuccess, allowed.Error?.Message );
	}

	public static TheoryData<string, PdmExecutionPolicy, PdmExecutionPolicy?, bool, object?, PdmErrorCode> MonotonicSafetyCases()
	{
		HashSet<string> denyRestore = new( StringComparer.OrdinalIgnoreCase ) { "pdm.execute_restore_deleted" };
		return new TheoryData<string, PdmExecutionPolicy, PdmExecutionPolicy?, bool, object?, PdmErrorCode>
		{
			// opName, sessionPolicy, callNarrowedPolicy, isAuth, command, expectedError
			{ "pdm.execute_restore_deleted", PdmExecutionPolicy.ReadOnlyDefault, PdmExecutionPolicy.DesktopDefault, true, new ExecuteRestoreCommand( EntryIds: [ 1 ] ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_logical_delete", PdmExecutionPolicy.HeadlessSafeDefault, PdmExecutionPolicy.DesktopDefault, true, new ExecuteLogicalDeleteCommand( [ 1 ], ExpectedPlanDigest: "abc" ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_get_latest", PdmExecutionPolicy.HeadlessSafeDefault, PdmExecutionPolicy.DesktopDefault, true, new ExecuteGetLatestCommand( EntryIds: [ 1 ], OverwriteLocalModified: true, ExpectedPlanDigest: "abc" ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_uncheckout", PdmExecutionPolicy.HeadlessSafeDefault, PdmExecutionPolicy.DesktopDefault, true, new ExecuteUnCheckoutCommand( [ 1 ], RevertLocalChanges: true, ExpectedPlanDigest: "abc" ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_uncheckout", PdmExecutionPolicy.HeadlessSafeDefault, PdmExecutionPolicy.DesktopDefault, true, new ExecuteUnCheckoutCommand( [ 1 ], ForceOtherMachine: true, ExpectedPlanDigest: "abc" ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_download_versions", PdmExecutionPolicy.HeadlessSafeDefault, PdmExecutionPolicy.DesktopDefault, true, new ExecuteDownloadVersionsCommand( [ 1 ], ConflictResolution: FileConflictResolution.Overwrite, ExpectedPlanDigest: "abc" ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_restore_deleted", new PdmExecutionPolicy( DeniedOperations: denyRestore ), PdmExecutionPolicy.DesktopDefault, true, new ExecuteRestoreCommand( EntryIds: [ 1 ] ), PdmErrorCode.PolicyDenied },
			{ "pdm.execute_restore_deleted", PdmExecutionPolicy.DesktopDefault, null, false, new ExecuteRestoreCommand( EntryIds: [ 1 ] ), PdmErrorCode.Unauthenticated },
			{ "pdm.execute_permanent_delete", PdmExecutionPolicy.HeadlessSafeDefault with { AllowDestructive = true }, PdmExecutionPolicy.DesktopDefault, true, new ExecutePermanentDeleteCommand( [ 1 ], ConfirmPermanentDeletion: true, ExpectedPlanDigest: null ), PdmErrorCode.PreconditionFailed },
		};
	}

	[Theory]
	[MemberData( nameof( MonotonicSafetyCases ) )]
	public void PolicyGate_IsStrictlyMonotonic_AndPermissivePluginEvaluatorsCannotBypassCoreSafety(
		string operationName,
		PdmExecutionPolicy sessionPolicy,
		PdmExecutionPolicy? callNarrowedPolicy,
		bool isAuthenticated,
		object? command,
		PdmErrorCode expectedError )
	{
		PdmPolicyEvaluatorRegistry registry = new();
		// Attempt to bypass via highest-priority permissive evaluator must never override CoreSafetyPolicyEvaluator.
		registry.Add( new DelegatePolicyEvaluator(
			"plugin.policy.allowAll",
			priority: int.MinValue,
			static ( _, _, _, _ ) => PdmResult.Success() ) );

		// Attempting to Replace or Remove CoreSafetyPolicyEvaluator fails fast.
		Assert.Throws<InvalidOperationException>( () => registry.Remove( CoreSafetyPolicyEvaluator.BuiltInPolicyId ) );
		Assert.Throws<InvalidOperationException>( () => registry.Replace(
			CoreSafetyPolicyEvaluator.BuiltInPolicyId,
			new DelegatePolicyEvaluator( CoreSafetyPolicyEvaluator.BuiltInPolicyId, int.MinValue, static ( _, _, _, _ ) => PdmResult.Success() ) ) );

		Assert.True( CoreOperationCatalog.Instance.TryGet( operationName, out OperationDescriptor descriptor ) );
		PdmPolicyGate gate = new( registry );
		StubSessionContext session = new( sessionPolicy, isAuthenticated );
		PdmCallContext call = new( "c1", "plugin", "test", callNarrowedPolicy );

		PdmResult result = gate.Authorize( descriptor, call, session, command );
		Assert.False( result.IsSuccess );
		Assert.Equal( expectedError, result.Error?.Code );
	}

	[Fact]
	public void PolicyGate_AllowsPluginEvaluatorsToTighten_InPriorityOrder()
	{
		PdmPolicyEvaluatorRegistry registry = new();
		List<string> order = [];
		registry.Add( new DelegatePolicyEvaluator(
			"plugin.policy.second",
			priority: 20,
			( _, _, _, _ ) => {
				order.Add( "second" );
				return PdmResult.Failure( PdmErrorCode.PolicyDenied, "second-denied" );
			} ) );
		registry.Add( new DelegatePolicyEvaluator(
			"plugin.policy.first",
			priority: 10,
			( _, _, _, _ ) => {
				order.Add( "first" );
				return PdmResult.Success();
			} ) );

		Assert.True( CoreOperationCatalog.Instance.TryGet( "pdm.execute_checkout", out OperationDescriptor descriptor ) );
		PdmPolicyGate gate = new( registry );
		StubSessionContext session = new( PdmExecutionPolicy.DesktopDefault, isAuthenticated: true );
		PdmCallContext call = new( "c1", "alice", "desktop" );

		PdmResult result = gate.Authorize( descriptor, call, session, new ExecuteCheckoutCommand( EntryIds: [ 1 ] ) );
		Assert.False( result.IsSuccess );
		Assert.Equal( PdmErrorCode.PolicyDenied, result.Error?.Code );
		Assert.Equal( "second-denied", result.Error?.Message );
		Assert.Equal( [ "first", "second" ], order );
	}

	public static TheoryData<string, OperationKind, PdmOperationCapabilities> InvalidCatalogExtensionCases()
	{
		return new TheoryData<string, OperationKind, PdmOperationCapabilities>
		{
			{ "plugin.bad.mutation", OperationKind.Mutation, PdmOperationCapabilities.ReadOnly },
			{ "plugin.bad.plan", OperationKind.Plan, PdmOperationCapabilities.ReadOnly },
			{ "plugin.bad.missingReadOnly", OperationKind.Query, PdmOperationCapabilities.RequiresAuth },
			{ "plugin.bad.destructive", OperationKind.Query, PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Destructive },
			{ "plugin.bad.workspaceLock", OperationKind.Query, PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.RequiresWorkspaceLock },
		};
	}

	[Theory]
	[MemberData( nameof( InvalidCatalogExtensionCases ) )]
	public void ExtensibleOperationCatalog_RejectsNonQueryNonReadOnlyAndUnsafeExtensions(
		string name,
		OperationKind kind,
		PdmOperationCapabilities capabilities )
	{
		ExtensibleOperationCatalog catalog = new();
		OperationDescriptor invalid = new( name, "plugin", "Invalid", "Desc", kind, capabilities, [] );
		Assert.Throws<InvalidOperationException>( () => catalog.AddQuery( invalid ) );
	}

	[Fact]
	public void ExtensibleOperationCatalog_SupportsReadOnlyQueries_AndProtectsAll33CoreDescriptors()
	{
		ExtensibleOperationCatalog catalog = new();
		IReadOnlyList<OperationDescriptor> coreAll = CoreOperationCatalog.Instance.GetAll();
		Assert.Equal( 33, coreAll.Count );
		Assert.Equal( 33, catalog.GetAll().Count );

		OperationDescriptor customV1 = new(
			"plugin.bom.summary",
			"plugin",
			"BOM Summary",
			"Reads BOM rollup.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.RequiresAuth,
			[] );
		OperationDescriptor customV2 = customV1 with { Title = "BOM Summary v2" };

		catalog.AddQuery( customV1 );
		Assert.Equal( 34, catalog.GetAll().Count );
		Assert.Single( catalog.GetQueryExtensions() );
		Assert.True( catalog.TryGet( "plugin.bom.summary", out OperationDescriptor fetched ) );
		Assert.Equal( "BOM Summary", fetched.Title );

		catalog.ReplaceQuery( "plugin.bom.summary", customV2 );
		Assert.True( catalog.TryGet( "plugin.bom.summary", out OperationDescriptor replaced ) );
		Assert.Equal( "BOM Summary v2", replaced.Title );

		// Mutation names remain an exact 1:1 subset/parity with CoreOperationCatalog.
		HashSet<string> expectedMutations = coreAll
			.Where( static d => d.Kind == OperationKind.Mutation )
			.Select( static d => d.Name )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );
		Assert.Equal( expectedMutations, catalog.GetMutationNames().ToHashSet( StringComparer.OrdinalIgnoreCase ) );

		Assert.True( catalog.RemoveQuery( "plugin.bom.summary" ) );
		Assert.False( catalog.RemoveQuery( "plugin.bom.summary" ) );
		Assert.Equal( 33, catalog.GetAll().Count );

		// Zero built-in Core descriptors can be shadowed, replaced, or removed.
		foreach( OperationDescriptor builtIn in coreAll ) {
			OperationDescriptor shadow = new(
				builtIn.Name,
				"plugin",
				"Shadow",
				"Attempted shadow",
				OperationKind.Query,
				PdmOperationCapabilities.ReadOnly,
				[] );
			Assert.Throws<InvalidOperationException>( () => catalog.AddQuery( shadow ) );
			Assert.Throws<InvalidOperationException>( () => catalog.ReplaceQuery( builtIn.Name, shadow ) );
			Assert.Throws<InvalidOperationException>( () => catalog.RemoveQuery( builtIn.Name ) );
		}
	}

	[Fact]
	public async Task PdmReadClient_InvokesReadInterceptors_WithCallContextAndVeto()
	{
		PdmReadInterceptorRegistry readInterceptors = new();
		PdmCallContextAccessor callContext = new();
		string? observedCallId = null;
		object? observedResult = null;
		int readerCalls = 0;

		readInterceptors.Add( new RecordingReadInterceptor(
			"plugin.read.audit",
			priority: 10,
			onBefore: ctx => {
				ctx.Metadata[ "read.tag" ] = "ok";
				observedCallId = ctx.CallContext.CallId;
				return PdmResult.Success();
			},
			onAfter: ( ctx, dto ) => {
				if( Equals( ctx.Metadata[ "read.tag" ], "ok" ) ) {
					observedResult = dto;
				}
			} ) );

		DownloadResumeDto expected = new( "get_latest", DateTimeOffset.UtcNow, [ 101 ], [], 1, 0, true, "1 left" );
		PdmReadClient client = new(
			readResumeState: () =>
			{
				readerCalls++;
				return expected;
			},
			readInterceptors: readInterceptors,
			callContextAccessor: callContext );

		using( callContext.Push( new PdmCallContext( "read-call-7", "alice", "mcp" ) ) ) {
			PdmResult<DownloadResumeDto?> res = await client.GetResumableDownloadAsync();
			Assert.True( res.IsSuccess, res.Error?.Message );
			Assert.Equal( expected, res.Value );
			Assert.Equal( "read-call-7", observedCallId );
			Assert.Equal( expected, observedResult );
			Assert.Equal( 1, readerCalls );
		}

		readInterceptors.Add( new RecordingReadInterceptor(
			"plugin.read.veto",
			priority: 5,
			onBefore: static _ => PdmResult.Failure( PdmErrorCode.PolicyDenied, "read-blocked" ) ) );

		PdmResult<DownloadResumeDto?> vetoed = await client.GetResumableDownloadAsync();
		Assert.False( vetoed.IsSuccess );
		Assert.Equal( PdmErrorCode.PolicyDenied, vetoed.Error?.Code );
		Assert.Equal( "read-blocked", vetoed.Error?.Message );
		Assert.Equal( 1, readerCalls );
	}
}