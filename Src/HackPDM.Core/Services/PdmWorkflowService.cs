using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

/// <summary>
/// Canonical sealed implementation of <see cref="IPdmWorkflowService"/>.
/// </summary>
public sealed partial class PdmWorkflowService : IPdmWorkflowService
{
	private sealed record ResolvedCheckoutPlan(
		IReadOnlyList<int> SelectedEntryIds,
		IReadOnlyList<int> DependencyEntryIds,
		IReadOnlyList<string> ModifiedLocalPaths );

	private sealed class RollbackTracker
	{
		public bool RolledBack { get; private set; }
		public Exception? Error { get; private set; }

		public void Mark( Exception? error )
		{
			this.RolledBack = true;
			this.Error ??= error;
		}
	}

	private readonly IOperationReporter _reporter;
	private readonly ILocalFileWatcher? _localFiles;
	private readonly OpDownloadResume _resumeStore;
	private readonly IPdmOperationLock _operationLock;
	private readonly IPdmSessionContext _sessionContext;
	private readonly PdmEventStream? _eventStream;
	private readonly IPdmPolicyGate _policyGate;
	private readonly IPdmCallContextAccessor _callContextAccessor;
	private readonly IPdmWorkflowInterceptorRegistry _workflowInterceptors;
	private readonly IPreviewValidatorRegistry _previewValidators;
	private readonly IDocumentParserRegistry _documentParsers;
	private readonly IOperationCatalog _catalog = CoreOperationCatalog.Instance;
	private readonly Lock _stateGate = new();
	private DownloadCheckpointTracker? _activeDownloadCheckpoint;
	private bool _shutdownPreservingDownload;
	private int _activeCommitCount;
	private Task? _activeCommitTask;

	internal PdmWorkflowService(
		IOperationReporter? reporter = null,
		ILocalFileWatcher? localFiles = null,
		OpDownloadResume? resumeStore = null,
		IPdmOperationLock? operationLock = null,
		IPdmSessionContext? sessionContext = null,
		PdmEventStream? eventStream = null,
		IPdmPolicyGate? policyGate = null,
		IPdmCallContextAccessor? callContextAccessor = null,
		IPdmWorkflowInterceptorRegistry? workflowInterceptors = null,
		IPreviewValidatorRegistry? previewValidators = null,
		IDocumentParserRegistry? documentParsers = null )
	{
		this._reporter = reporter ?? NullOperationReporter.Instance;
		this._localFiles = localFiles;
		this._resumeStore = resumeStore ?? OpDownloadResume.Default;
		this._operationLock = operationLock ?? sessionContext?.OperationLock ?? new PdmOperationLock();
		this._sessionContext = sessionContext ?? new DefaultPdmSessionContext( this._operationLock );
		this._eventStream = eventStream;
		this._policyGate = policyGate ?? new PdmPolicyGate();
		this._callContextAccessor = callContextAccessor ?? new PdmCallContextAccessor();
		this._workflowInterceptors = workflowInterceptors ?? new PdmWorkflowInterceptorRegistry();
		this._previewValidators = previewValidators ?? new PreviewValidatorRegistry();
		this._documentParsers = documentParsers ?? DocumentParserRegistry.Default;
	}

	public static PdmWorkflowService Create(
		IOperationReporter? reporter = null,
		ILocalFileWatcher? localFiles = null,
		IPdmOperationLock? operationLock = null,
		IPdmSessionContext? sessionContext = null,
		PdmEventStream? eventStream = null,
		IPdmPolicyGate? policyGate = null,
		IPdmCallContextAccessor? callContextAccessor = null,
		IPdmWorkflowInterceptorRegistry? workflowInterceptors = null,
		IPreviewValidatorRegistry? previewValidators = null,
		IDocumentParserRegistry? documentParsers = null )
	{
		return new PdmWorkflowService(
			reporter,
			localFiles,
			OpDownloadResume.Default,
			operationLock,
			sessionContext,
			eventStream,
			policyGate,
			callContextAccessor,
			workflowInterceptors,
			previewValidators,
			documentParsers );
	}

	public event Action? ResumableDownloadChanged;

	public IPdmOperationLock OperationLock => this._operationLock;
	public bool HasActiveCommit => Volatile.Read( ref this._activeCommitCount ) > 0;

	public bool PrepareForShutdown()
	{
		bool persist = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? active;
		lock( this._stateGate ) {
			active = this._activeDownloadCheckpoint;
			if( active is not null && persist )
				this._shutdownPreservingDownload = true;
		}
		if( active is not null ) {
			if( persist )
				active.FlushSync();
			else
				active.Clear();
		}
		return this.HasActiveCommit;
	}

	public async Task WaitActiveCommitCleanupAsync( TimeSpan timeout )
	{
		Task? task;
		lock( this._stateGate )
			task = this._activeCommitTask;
		if( task is null || task.IsCompleted )
			return;
		try {
			await task.WaitAsync( timeout ).ConfigureAwait( false );
		} catch( TimeoutException ex ) {
			HackLogger.Warn(
				nameof( PdmWorkflowService ),
				$"Timed out waiting for active commit cleanup after {timeout.TotalMilliseconds:F0}ms: {ex.Message}",
				ex );
		} catch( OperationCanceledException ) {
			// Active commit wait was cancelled.
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( PdmWorkflowService ), $"Active commit cleanup failed: {ex.Message}", ex );
		}
	}

	public Task<PdmResult<SessionStatusDto>> SignInAsync(
		SignInCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.sign_in",
			lockLabel: null,
			command,
			verifyDigestUnderLockAsync: null,
			async ( _, token ) => {
				OdooDefaults odoo = OdooDefaults.Instance;
				if( !string.IsNullOrWhiteSpace( command.OdooUrl ) )
					odoo.OdooUrl = command.OdooUrl.Trim();
				if( !string.IsNullOrWhiteSpace( command.Database ) )
					odoo.OdooDb = command.Database.Trim();
				if( !string.IsNullOrWhiteSpace( command.Username ) )
					odoo.OdooUser = command.Username.Trim();
				if( command.Password is not null )
					odoo.OdooPass = command.Password;
				odoo.OdooUseHttps = command.UseHttps;

				string opId = Guid.NewGuid().ToString( "N" );
				IProgress<string>? stringProgress = progress is null
					? null
					: new Progress<string>( msg => progress.Report( new PdmProgressEvent(
						opId, "pdm.sign_in", PdmProgressKind.Log, Message: msg, TimestampUtc: DateTimeOffset.UtcNow ) ) );

				odoo.OdooId = 0;
				await odoo.InitializeAsync( stringProgress, token ).ConfigureAwait( false );

				string? mismatch = null;
				if( command.VerifyClientVersion ) {
					string? req = odoo.Lookups.HpSettings?.FirstOrDefault( static s => s.name == PdmConstants.ClientVersionKey )?.char_value;
					VersionCheckResult verCheck = ClientUpdate.CheckVersion( ClientUpdate.Current, req );
					if( !verCheck.IsAllowed )
						mismatch = verCheck.Reason;
				}

				bool isAdmin = await IsCurrentUserPdmAdminInternalAsync( token ).ConfigureAwait( false );
				( this._sessionContext as DefaultPdmSessionContext )?.NotifyChanged();
				this._eventStream?.Publish( PdmDomainEventKind.SessionStateChanged, message: odoo.OdooUser );

				return PdmResult<SessionStatusDto>.Success( new SessionStatusDto(
					IsAuthenticated: odoo.OdooId > 0,
					UserId: odoo.OdooId,
					Username: odoo.OdooUser,
					Database: odoo.OdooDb,
					OdooUrl: odoo.OdooUrl,
					NodeId: odoo.MyNode?.id,
					NodeName: odoo.MyNode?.name,
					RootDirectoryId: odoo.HpDirectoryRoot?.id,
					VaultRootPath: HackDefaults.Instance.PwaPathAbsolute,
					TempRootPath: PdmConstants.TemporaryPath,
					VersionMismatchMessage: mismatch,
					IsPdmAdmin: isAdmin,
					CredentialStoreDegraded: CrossPlatformCredentialManager.IsDegraded ) );
			},
			ct );
	}

	public Task<PdmResult> SignOutAsync( CancellationToken ct = default )
	{
		return this.RunExecuteVoidPipelineAsync(
			"pdm.sign_out",
			lockLabel: null,
			requestOrCommand: "pdm.sign_out",
			( _, token ) => {
				token.ThrowIfCancellationRequested();
				OdooDefaults odoo = OdooDefaults.Instance;
				odoo.OdooId = 0;
				odoo.Lookups = OdooLookupCache.Empty;
				( this._sessionContext as DefaultPdmSessionContext )?.NotifyChanged();
				this._eventStream?.Publish( PdmDomainEventKind.SessionStateChanged );
				return Task.FromResult( PdmResult.Success() );
			},
			ct );
	}

	// =========================================================================
	// Uniform Plan & Execute Interception / Policy / Lock / Event Pipelines
	// =========================================================================

	private async Task<PdmResult<TPlan>> RunPlanPipelineAsync<TPlan>(
		string operationName,
		object request,
		Func<CancellationToken, Task<PdmResult<TPlan>>> computePlanAsync,
		CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		PdmCallContext call = this._callContextAccessor.Current;
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors = this._workflowInterceptors.GetAll();
		WorkflowInterceptionContext interceptionCtx = new(
			operationName, call, this._sessionContext, request, new Dictionary<string, object?>( StringComparer.Ordinal ) );

		try {
			PdmResult veto = await RunBeforePlanInterceptorsAsync( interceptors, interceptionCtx, ct ).ConfigureAwait( false );
			if( !veto.IsSuccess )
				return PdmResult<TPlan>.Failure( veto.Error! );

			PdmResult auth = this.AuthorizeOperation( operationName, call, request );
			if( !auth.IsSuccess )
				return PdmResult<TPlan>.Failure( auth.Error! );

			PdmResult<TPlan> result = await computePlanAsync( ct ).ConfigureAwait( false );
			if( result.IsSuccess && result.Value is not null )
				await RunAfterPlanInterceptorsSafeAsync( interceptors, interceptionCtx, result.Value, ct ).ConfigureAwait( false );
			return result;
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			return PdmResult<TPlan>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		} catch( Exception ex ) {
			return PdmResult<TPlan>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	private async Task<PdmResult<TOutcome>> RunExecutePipelineAsync<TOutcome>(
		string operationName,
		string? lockLabel,
		object requestOrCommand,
		Func<PdmCallContext, Task<PdmError?>>? verifyDigestUnderLockAsync,
		Func<RollbackTracker, CancellationToken, Task<PdmResult<TOutcome>>> executeCoreAsync,
		CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		PdmCallContext call = this._callContextAccessor.Current;
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors = this._workflowInterceptors.GetAll();
		WorkflowInterceptionContext interceptionCtx = new(
			operationName, call, this._sessionContext, requestOrCommand, new Dictionary<string, object?>( StringComparer.Ordinal ) );

		try {
			PdmResult veto = await RunBeforeExecuteInterceptorsAsync( interceptors, interceptionCtx, ct ).ConfigureAwait( false );
			if( !veto.IsSuccess )
				return PdmResult<TOutcome>.Failure( veto.Error! );
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			return PdmResult<TOutcome>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		} catch( Exception ex ) {
			return PdmResult<TOutcome>.Failure( ClassifyWorkflowException( ex, ct ) );
		}

		PdmResult auth = this.AuthorizeOperation( operationName, call, requestOrCommand );
		if( !auth.IsSuccess )
			return PdmResult<TOutcome>.Failure( auth.Error! );

		IDisposable? operationLease = null;
		if( lockLabel is { Length: > 0 } ) {
			try {
				operationLease = this._operationLock.AcquireOrThrow( lockLabel );
			} catch( PdmOperationInProgressException ex ) {
				return PdmResult<TOutcome>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
			}
		}

		string operationId = Guid.NewGuid().ToString( "N" );
		RollbackTracker rollback = new();
		PdmResult<TOutcome> result;
		bool digestFailed = false;

		this._eventStream?.Publish(
			PdmDomainEventKind.OperationStarted,
			callId: call.CallId,
			operationId: operationId,
			operationName: operationName,
			callerId: call.CallerPrincipal );

		try {
			if( verifyDigestUnderLockAsync is not null ) {
				PdmError? digestError = await verifyDigestUnderLockAsync( call ).ConfigureAwait( false );
				if( digestError is not null ) {
					digestFailed = true;
					result = PdmResult<TOutcome>.Failure( digestError );
				} else {
					result = await executeCoreAsync( rollback, ct ).ConfigureAwait( false );
				}
			} else {
				result = await executeCoreAsync( rollback, ct ).ConfigureAwait( false );
			}
		} catch( PdmOperationInProgressException ex ) {
			result = PdmResult<TOutcome>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		} catch( OperationCanceledException ex ) when( ct.IsCancellationRequested ) {
			rollback.Mark( ex );
			result = PdmResult<TOutcome>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		} catch( Exception ex ) {
			rollback.Mark( ex );
			result = PdmResult<TOutcome>.Failure( ClassifyWorkflowException( ex, ct ) );
		} finally {
			operationLease?.Dispose();
		}

		this._eventStream?.Publish(
			PdmDomainEventKind.OperationCompleted,
			callId: call.CallId,
			operationId: operationId,
			operationName: operationName,
			callerId: call.CallerPrincipal,
			message: result.IsSuccess ? null : result.Error?.Message );

		if( rollback.RolledBack ) {
			await RunRollbackInterceptorsSafeAsync( interceptors, interceptionCtx, rollback.Error ).ConfigureAwait( false );
		} else if( !digestFailed && result.Value is not null ) {
			await RunAfterExecuteInterceptorsSafeAsync( interceptors, interceptionCtx, result.Value, ct ).ConfigureAwait( false );
		}

		return result;
	}

	private async Task<PdmResult> RunExecuteVoidPipelineAsync(
		string operationName,
		string? lockLabel,
		object requestOrCommand,
		Func<RollbackTracker, CancellationToken, Task<PdmResult>> executeCoreAsync,
		CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		PdmCallContext call = this._callContextAccessor.Current;
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors = this._workflowInterceptors.GetAll();
		WorkflowInterceptionContext interceptionCtx = new(
			operationName, call, this._sessionContext, requestOrCommand, new Dictionary<string, object?>( StringComparer.Ordinal ) );

		try {
			PdmResult veto = await RunBeforeExecuteInterceptorsAsync( interceptors, interceptionCtx, ct ).ConfigureAwait( false );
			if( !veto.IsSuccess )
				return veto;
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			return PdmResult.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		} catch( Exception ex ) {
			return PdmResult.Failure( ClassifyWorkflowException( ex, ct ) );
		}

		PdmResult auth = this.AuthorizeOperation( operationName, call, requestOrCommand );
		if( !auth.IsSuccess )
			return auth;

		IDisposable? operationLease = null;
		if( lockLabel is { Length: > 0 } ) {
			try {
				operationLease = this._operationLock.AcquireOrThrow( lockLabel );
			} catch( PdmOperationInProgressException ex ) {
				return PdmResult.Failure( PdmErrorCode.OperationInProgress, ex.Message );
			}
		}

		string operationId = Guid.NewGuid().ToString( "N" );
		RollbackTracker rollback = new();
		PdmResult result;

		this._eventStream?.Publish(
			PdmDomainEventKind.OperationStarted,
			callId: call.CallId,
			operationId: operationId,
			operationName: operationName,
			callerId: call.CallerPrincipal );

		try {
			result = await executeCoreAsync( rollback, ct ).ConfigureAwait( false );
		} catch( PdmOperationInProgressException ex ) {
			result = PdmResult.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		} catch( OperationCanceledException ex ) when( ct.IsCancellationRequested ) {
			rollback.Mark( ex );
			result = PdmResult.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		} catch( Exception ex ) {
			rollback.Mark( ex );
			result = PdmResult.Failure( ClassifyWorkflowException( ex, ct ) );
		} finally {
			operationLease?.Dispose();
		}

		this._eventStream?.Publish(
			PdmDomainEventKind.OperationCompleted,
			callId: call.CallId,
			operationId: operationId,
			operationName: operationName,
			callerId: call.CallerPrincipal,
			message: result.IsSuccess ? null : result.Error?.Message );

		if( rollback.RolledBack ) {
			await RunRollbackInterceptorsSafeAsync( interceptors, interceptionCtx, rollback.Error ).ConfigureAwait( false );
		} else {
			await RunAfterExecuteInterceptorsSafeAsync( interceptors, interceptionCtx, result, ct ).ConfigureAwait( false );
		}

		return result;
	}

	private PdmResult AuthorizeOperation( string operationName, PdmCallContext call, object? command )
	{
		if( !this._catalog.TryGet( operationName, out OperationDescriptor descriptor ) )
			throw new InvalidOperationException( $"Operation '{operationName}' is not registered in CoreOperationCatalog." );

		return this._policyGate.Authorize( descriptor, call, this._sessionContext, command );
	}

	private static async ValueTask<PdmResult> RunBeforePlanInterceptorsAsync(
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors,
		WorkflowInterceptionContext context,
		CancellationToken ct )
	{
		for( int i = 0; i < interceptors.Count; i++ ) {
			PdmResult res = await interceptors[ i ].OnBeforePlanAsync( context, ct ).ConfigureAwait( false );
			if( !res.IsSuccess )
				return res;
		}
		return PdmResult.Success();
	}

	private static async ValueTask RunAfterPlanInterceptorsSafeAsync(
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors,
		WorkflowInterceptionContext context,
		object planDto,
		CancellationToken ct )
	{
		for( int i = 0; i < interceptors.Count; i++ ) {
			try {
				await interceptors[ i ].OnAfterPlanAsync( context, planDto, ct ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PdmWorkflowService ),
					$"Workflow interceptor '{interceptors[ i ].InterceptorId}' failed in OnAfterPlanAsync: {ex.Message}", ex );
			}
		}
	}

	private static async ValueTask<PdmResult> RunBeforeExecuteInterceptorsAsync(
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors,
		WorkflowInterceptionContext context,
		CancellationToken ct )
	{
		for( int i = 0; i < interceptors.Count; i++ ) {
			PdmResult res = await interceptors[ i ].OnBeforeExecuteAsync( context, ct ).ConfigureAwait( false );
			if( !res.IsSuccess )
				return res;
		}
		return PdmResult.Success();
	}

	private static async ValueTask RunAfterExecuteInterceptorsSafeAsync(
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors,
		WorkflowInterceptionContext context,
		object outcomeDto,
		CancellationToken ct )
	{
		for( int i = 0; i < interceptors.Count; i++ ) {
			try {
				await interceptors[ i ].OnAfterExecuteAsync( context, outcomeDto, ct ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PdmWorkflowService ),
					$"Workflow interceptor '{interceptors[ i ].InterceptorId}' failed in OnAfterExecuteAsync: {ex.Message}", ex );
			}
		}
	}

	private static async ValueTask RunRollbackInterceptorsSafeAsync(
		IReadOnlyList<IPdmWorkflowInterceptor> interceptors,
		WorkflowInterceptionContext context,
		Exception? error )
	{
		for( int i = 0; i < interceptors.Count; i++ ) {
			try {
				await interceptors[ i ].OnRollbackAsync( context, error, CancellationToken.None ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PdmWorkflowService ),
					$"Workflow interceptor '{interceptors[ i ].InterceptorId}' failed in OnRollbackAsync: {ex.Message}", ex );
			}
		}
	}

	private DownloadResumeState? GetResumableDownload()
		=> OpDownloadResume.GetStoredForCurrentAccount( this._resumeStore );

	private void ClearResumableDownloadCore()
	{
		DownloadCheckpointTracker? active;
		lock( this._stateGate )
			active = this._activeDownloadCheckpoint;
		active?.Clear();
		this._resumeStore.Clear();
		this.ResumableDownloadChanged?.Invoke();
		this._eventStream?.Publish( PdmDomainEventKind.ResumableDownloadChanged );
	}

	private IOperationReporter CreateReporter(
		string operationName, string caption, IProgress<PdmProgressEvent>? progress, OperationPauseController? pause = null )
	{
		_ = caption;
		return progress is not null
			? new ProgressOperationReporter( Guid.NewGuid().ToString( "N" ), operationName, progress, pause )
			: this._reporter;
	}

	private static PdmError ClassifyWorkflowException( Exception ex, CancellationToken ct )
	{
		if( ex is OperationCanceledException && ct.IsCancellationRequested )
			return new PdmError( PdmErrorCode.Cancelled, "Operation cancelled." );
		if( ex is PdmOperationInProgressException )
			return new PdmError( PdmErrorCode.OperationInProgress, ex.Message );
		if( ex is OdooException )
			return new PdmError( PdmErrorCode.UpstreamError, ex.Message );
		if( ex is IOException or UnauthorizedAccessException )
			return new PdmError( PdmErrorCode.IoError, ex.Message );
		return OdooTransport.ClassifyException( ex, ct );
	}

	private Action<OperationPauseState> MakePauseHandler(
		string pausedMessage, string resumingMessage, Action? onPaused = null, IOperationReporter? targetReporter = null )
	{
		IOperationReporter sink = targetReporter ?? this._reporter;
		return state => {
			if( state == OperationPauseState.Paused ) {
				onPaused?.Invoke();
				sink.Log( StatusMessage.INFO, pausedMessage );
			} else if( state == OperationPauseState.Running ) {
				sink.Log( StatusMessage.INFO, resumingMessage );
			}
		};
	}

	private Task<OpRunResult<TRes>> RunDownloadOpWithReporterAsync<TReq, TPlan, TOutcome, TRes>(
		IOperationReporter sinkReporter,
		string caption, string resumeKind, string label,
		IEnumerable<int>? pendingEntryIds, IEnumerable<int>? checkoutEntryIds,
		DownloadResumeState? existingState, bool flushInitially,
		IOp<TReq, TPlan, TOutcome, TRes> op,
		Func<Func<DownloadCheckpointTracker?>, TReq> buildRequest,
		OperationPauseController? pause,
		RollbackTracker rollback,
		CancellationToken externalToken,
		bool overwriteLocalModified = false )
	{
		bool persistEnabled = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? checkpoint = null;
		string pausedMsg = persistEnabled
			? "Download paused at a safe stopping point. Click Resume to continue (or close the app to resume later)."
			: "Download paused at a safe stopping point. Click Resume to continue.";

		return OpRunner.RunAsync(
			op,
			buildRequest( () => checkpoint ),
			new OpContext( sinkReporter, sinkReporter.Log, this._localFiles, operationLock: null, pause ),
			new OpRunOptions(
				OperationName: null, Caption: caption, CanPause: true, SuspendWatcher: true,
				OnPauseChanged: this.MakePauseHandler( pausedMsg, "Resuming download...", () => checkpoint?.FlushSync(), sinkReporter ),
				OnCancelledAsync: ext => this.HandleDownloadCancellationAsync( checkpoint, sinkReporter, ext ),
				BeforeRun: _ => {
					if( persistEnabled ) {
						checkpoint = new DownloadCheckpointTracker(
							this._resumeStore, OpDownloadResume.CurrentAccountKey(),
							HackDefaults.Instance?.PwaPathAbsolute ?? string.Empty, resumeKind, label,
							pendingEntryIds, checkoutEntryIds, existingState, overwriteLocalModified );
						if( flushInitially )
							checkpoint.FlushSync();
					}
					lock( this._stateGate ) {
						this._shutdownPreservingDownload = false;
						this._activeDownloadCheckpoint = checkpoint;
					}
				},
				FinallyAction: () => {
					checkpoint?.Complete();
					lock( this._stateGate ) {
						if( ReferenceEquals( this._activeDownloadCheckpoint, checkpoint ) )
							this._activeDownloadCheckpoint = null;
						this._shutdownPreservingDownload = false;
					}
					this.ResumableDownloadChanged?.Invoke();
					this._eventStream?.Publish( PdmDomainEventKind.ResumableDownloadChanged );
				},
				OnRollback: rollback.Mark ),
			externalToken );
	}

	private Task HandleDownloadCancellationAsync(
		DownloadCheckpointTracker? checkpoint, IOperationReporter sinkReporter, CancellationToken externalToken )
	{
		bool preserve;
		lock( this._stateGate )
			preserve = this._shutdownPreservingDownload;
		if( preserve && checkpoint is not null && checkpoint.HasWork() ) {
			checkpoint.FlushSync();
			return Task.CompletedTask;
		}
		checkpoint?.Clear();
		return externalToken.IsCancellationRequested ? Task.CompletedTask : sinkReporter.NotifyAsync( "Cancelled Download" );
	}
}