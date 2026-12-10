using System;
using System.Collections.Generic;
using System.Globalization;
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
public sealed class PdmWorkflowService : IPdmWorkflowService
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
		} catch {
		}
	}

	// =========================================================================
	// Canonical Sealed Two-Phase IPdmWorkflowService Port
	// =========================================================================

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

	public Task<PdmResult<GetLatestPlanDto>> PlanGetLatestAsync(
		PlanGetLatestRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_get_latest",
			request,
			token => this.ComputeGetLatestPlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<DownloadOutcomeDto>> ExecuteGetLatestAsync(
		ExecuteGetLatestCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.execute_get_latest",
			lockLabel: "Get Latest",
			command,
			call => this.VerifyPlanDigestAsync(
				"pdm.execute_get_latest",
				command.ExpectedPlanDigest,
				call,
				async () => {
					PdmResult<GetLatestPlanDto> check = await this.ComputeGetLatestPlanCoreAsync(
						new PlanGetLatestRequest( command.DirectoryId, command.EntryIds, command.Recursive, command.OverwriteLocalModified ), ct )
						.ConfigureAwait( false );
					return check.IsSuccess
						? PdmResult<string>.Success( check.Value!.PlanDigest )
						: PdmResult<string>.Failure( check.Error! );
				} ),
			async ( rollback, token ) => {
				IReadOnlyList<int> seedIds = await this.ResolveTargetEntryIdsAsync(
					command.EntryIds, command.DirectoryId, command.Recursive, withDeleted: false, token ).ConfigureAwait( false );
				if( seedIds.Count == 0 )
					return PdmResult<DownloadOutcomeDto>.Success( new DownloadOutcomeDto( 0, 0, 0, 0, false, [] ) );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_get_latest", "Get Latest", progress, pause );
				OpRunResult<OpDownloadOutcome> res = await this.RunDownloadOpWithReporterAsync(
					opReporter, "Get Latest", DownloadResumeKind.GetLatest, "Get Latest",
					seedIds, null, null, flushInitially: true,
					OpDownload.Instance,
					getCheckpoint => new OpDownloadLatestRequest( seedIds, null, "Get Latest", getCheckpoint, command.OverwriteLocalModified ),
					pause, rollback, token, overwriteLocalModified: command.OverwriteLocalModified ).ConfigureAwait( false );

				return this.BuildDownloadResult( res, "Get Latest did not complete cleanly." );
			},
			ct );
	}

	public Task<PdmResult<CheckoutPlanDto>> PlanCheckoutAsync(
		PlanCheckoutRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_checkout",
			request,
			token => this.ComputeCheckoutPlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<CheckoutOutcomeDto>> ExecuteCheckoutAsync(
		ExecuteCheckoutCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.execute_checkout",
			lockLabel: "Checkout",
			command,
			call => this.VerifyPlanDigestAsync(
				"pdm.execute_checkout",
				command.ExpectedPlanDigest,
				call,
				async () => {
					PdmResult<CheckoutPlanDto> check = await this.ComputeCheckoutPlanCoreAsync(
						new PlanCheckoutRequest( command.EntryIds, command.DirectoryId, command.Recursive, command.IncludeDependencies ), ct )
						.ConfigureAwait( false );
					return check.IsSuccess
						? PdmResult<string>.Success( check.Value!.PlanDigest )
						: PdmResult<string>.Failure( check.Error! );
				} ),
			async ( rollback, token ) => {
				IReadOnlyList<int> seedIds = await this.ResolveTargetEntryIdsAsync(
					command.EntryIds, command.DirectoryId, command.Recursive, withDeleted: false, token ).ConfigureAwait( false );
				if( seedIds.Count == 0 )
					return PdmResult<CheckoutOutcomeDto>.Success( new CheckoutOutcomeDto( [], 0, 0, 0 ) );

				IReadOnlyList<int>? expanded = null;
				int downloadedCount = 0;
				int downloadSkippedCount = 0;
				if( command.DownloadLatestFirst ) {
					IOperationReporter dlReporter = this.CreateReporter( "pdm.execute_checkout", "Checkout & Get Latest", progress, pause );
					OpRunResult<OpDownloadOutcome> dl = await this.RunDownloadOpWithReporterAsync(
						dlReporter, "Get Latest", DownloadResumeKind.CheckoutLatest, "Checkout & Get Latest",
						seedIds, seedIds, null, flushInitially: true,
						OpDownload.Instance,
						getCheckpoint => new OpDownloadLatestRequest( seedIds, null, "Get Latest", getCheckpoint ),
						pause, rollback, token ).ConfigureAwait( false );
					if( !dl.Completed || dl.Value is not { Succeeded: true } dlOutcome ) {
						IReadOnlyList<PdmItemError>? dlErrors = dl.Value?.ItemErrors is { Count: > 0 } errs ? errs : null;
						return PdmResult<CheckoutOutcomeDto>.Failure(
							new PdmError( PdmErrorCode.PartialFailure, "Pre-checkout download failed.", ItemErrors: dlErrors ) );
					}
					expanded = dlOutcome.ExpandedIds;
					downloadedCount = dlOutcome.DownloadedCount;
					downloadSkippedCount = dlOutcome.SkippedCount;
				}

				IOperationReporter coReporter = this.CreateReporter( "pdm.execute_checkout", "Checkout Files", progress, pause );
				OpRunResult<OpCheckoutOutcome> co = await OpRunner.RunAsync(
					OpCheckout.Instance,
					new OpCheckoutRequest(
						seedIds, command.IncludeDependencies,
						command.IncludeDependencies ? expanded : seedIds, "Checkout Files" ),
					new OpContext( coReporter, coReporter.Log, this._localFiles, operationLock: null, pause ),
					new OpRunOptions( OperationName: null, Caption: "Checkout Files", SuspendWatcher: true, OnRollback: rollback.Mark ),
					token ).ConfigureAwait( false );

				if( !co.Completed || co.Value is null )
					return PdmResult<CheckoutOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Checkout did not complete." );

				OpCheckoutOutcome coOutcome = co.Value;
				IReadOnlyList<PdmItemError>? itemErrors = coOutcome.ItemErrors.Count > 0 ? coOutcome.ItemErrors : null;
				CheckoutOutcomeDto dto = new(
					coOutcome.CheckedOutEntryIds,
					downloadedCount,
					downloadSkippedCount + coOutcome.SkippedCount,
					coOutcome.FailedCount,
					itemErrors );

				if( !coOutcome.Completed )
					return PdmResult<CheckoutOutcomeDto>.Failure( new PdmError( PdmErrorCode.UpstreamError, "Checkout did not complete.", ItemErrors: itemErrors ) );
				if( coOutcome.FailedCount == 0 )
					return PdmResult<CheckoutOutcomeDto>.Success( dto );
				return coOutcome.CheckedOutEntryIds.Count > 0
					? PdmResult<CheckoutOutcomeDto>.Partial( dto, new PdmError( PdmErrorCode.PartialFailure, "Some entries could not be checked out.", ItemErrors: itemErrors ) )
					: PdmResult<CheckoutOutcomeDto>.Failure( new PdmError( PdmErrorCode.Conflict, itemErrors?[ 0 ].Message ?? "Checkout failed.", ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<UnCheckoutPlanDto>> PlanUnCheckoutAsync(
		PlanUnCheckoutRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_uncheckout",
			request,
			token => this.ComputeUnCheckoutPlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<UnCheckoutOutcomeDto>> ExecuteUnCheckoutAsync(
		ExecuteUnCheckoutCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.execute_uncheckout",
			lockLabel: "Undo Checkout",
			command,
			call => this.VerifyPlanDigestAsync(
				"pdm.execute_uncheckout",
				command.ExpectedPlanDigest,
				call,
				async () => {
					PdmResult<UnCheckoutPlanDto> check = await this.ComputeUnCheckoutPlanCoreAsync(
						new PlanUnCheckoutRequest( command.EntryIds, command.IncludeDependencies, command.ForceOtherMachine ), ct )
						.ConfigureAwait( false );
					return check.IsSuccess
						? PdmResult<string>.Success( check.Value!.PlanDigest )
						: PdmResult<string>.Failure( check.Error! );
				} ),
			async ( rollback, token ) => {
				if( command.EntryIds.Count == 0 )
					return PdmResult<UnCheckoutOutcomeDto>.Success( new UnCheckoutOutcomeDto( [], 0, 0 ) );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_uncheckout", "Undo Checkout", progress );
				OpRunResult<OpUnCheckoutOutcome> res = await OpRunner.RunAsync(
					OpUnCheckout.Instance,
					new OpUnCheckoutRequest(
						command.EntryIds, command.IncludeDependencies, command.RevertLocalChanges, command.ForceOtherMachine,
						PreExpandedIds: null, "UnCheckout Files" ),
					new OpContext( opReporter, opReporter.Log, this._localFiles, operationLock: null ),
					new OpRunOptions( OperationName: null, Caption: "UnCheckout Files", SuspendWatcher: true, OnRollback: rollback.Mark ),
					token ).ConfigureAwait( false );

				if( !res.Completed || res.Value is null )
					return PdmResult<UnCheckoutOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Undo checkout did not complete." );

				OpUnCheckoutOutcome unco = res.Value;
				IReadOnlyList<PdmItemError>? itemErrors = unco.ItemErrors.Count > 0 ? unco.ItemErrors : null;
				UnCheckoutOutcomeDto dto = new(
					unco.ReleasedEntryIds,
					unco.RevertedFileCount,
					unco.KeptModifiedCount,
					itemErrors,
					unco.FailedCount );

				if( !unco.Completed )
					return PdmResult<UnCheckoutOutcomeDto>.Failure( new PdmError( PdmErrorCode.UpstreamError, "Undo checkout did not complete.", ItemErrors: itemErrors ) );
				if( unco.FailedCount == 0 )
					return PdmResult<UnCheckoutOutcomeDto>.Success( dto );
				return unco.ReleasedEntryIds.Count > 0
					? PdmResult<UnCheckoutOutcomeDto>.Partial( dto, new PdmError( PdmErrorCode.PartialFailure, "Some checkouts could not be released.", ItemErrors: itemErrors ) )
					: PdmResult<UnCheckoutOutcomeDto>.Failure( new PdmError( itemErrors?[ 0 ].Code ?? PdmErrorCode.Conflict, itemErrors?[ 0 ].Message ?? "Undo checkout failed.", ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<CommitPlanDto>> PlanCommitAsync(
		PlanCommitRequest request, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		_ = progress;
		return this.RunPlanPipelineAsync(
			"pdm.plan_commit",
			request,
			token => this.ComputeCommitPlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<CommitOutcomeDto>> ExecuteCommitAsync(
		ExecuteCommitCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.execute_commit",
			lockLabel: "Commit",
			command,
			call => this.VerifyPlanDigestAsync(
				"pdm.execute_commit",
				command.ExpectedPlanDigest,
				call,
				async () => {
					PdmResult<CommitPlanDto> check = await this.ComputeCommitPlanCoreAsync(
						new PlanCommitRequest( command.LocalPaths, command.EntryIds, command.DirectoryId, command.Recursive, command.Comment ), ct )
						.ConfigureAwait( false );
					return check.IsSuccess
						? PdmResult<string>.Success( check.Value!.PlanDigest )
						: PdmResult<string>.Failure( check.Error! );
				} ),
			async ( rollback, token ) => {
				(List<HackFile> files, List<BrokenDependency> broken, List<string> _) = await this.ResolveCommitCandidatesAsync(
					command.LocalPaths, command.EntryIds, command.DirectoryId, command.Recursive, token ).ConfigureAwait( false );
				if( broken.Count > 0 && !command.SkipBrokenDependencies ) {
					List<PdmItemError> brokenErrors = [ .. broken.Select( static b =>
						new PdmItemError( b.FullPath ?? "", PdmErrorCode.ValidationFailed, $"Broken dependency: {b.Reason}", b.FullPath ) ) ];
					return PdmResult<CommitOutcomeDto>.Failure( new PdmError(
						PdmErrorCode.ValidationFailed,
						"Commit aborted because one or more SolidWorks dependencies could not be resolved.",
						ItemErrors: brokenErrors ) );
				}
				if( files.Count == 0 )
					return PdmResult<CommitOutcomeDto>.Success( new CommitOutcomeDto( 0, 0, 0, 0, 0, [] ) );

				string[] resolvedPaths = [ .. files
					.Select( static f => f.FullPath ?? "" )
					.Where( static s => s.Length > 0 )
					.Distinct( PwaPaths.PathComparer ) ];
				if( resolvedPaths.Length == 0 )
					return PdmResult<CommitOutcomeDto>.Success( new CommitOutcomeDto( 0, 0, 0, 0, 0, [] ) );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_commit", "Commit Files", progress, pause );
				TaskCompletionSource commitDone = new( TaskCreationOptions.RunContinuationsAsynchronously );
				lock( this._stateGate ) {
					this._activeCommitCount++;
					this._activeCommitTask = commitDone.Task;
				}

				OpRunResult<OpCommitOutcome> res = await OpRunner.RunAsync(
					OpCommit.Instance,
					new OpCommitRequest(
						resolvedPaths,
						SkipBrokenDependencies: command.SkipBrokenDependencies,
						IgnoreReadErrors: false,
						Comment: command.Comment,
						DocumentParsers: this._documentParsers ),
					new OpContext( opReporter, opReporter.Log, this._localFiles, operationLock: null, pause ),
					new OpRunOptions(
						OperationName: null, Caption: "Commit Files", CanPause: true, SuspendWatcher: true,
						OnPauseChanged: this.MakePauseHandler(
							"Commit paused at a safe stopping point. Click Resume to continue (commits do not persist across app restarts).",
							"Resuming commit...",
							targetReporter: opReporter ),
						OnCancelledAsync: ext => ext.IsCancellationRequested ? Task.CompletedTask : opReporter.NotifyAsync( "Cancelled Commit" ),
						FinallyAction: () =>
						{
							commitDone.TrySetResult();
							lock( this._stateGate ) {
								this._activeCommitCount--;
								if( ReferenceEquals( this._activeCommitTask, commitDone.Task ) )
									this._activeCommitTask = null;
							}
						},
						OnRollback: rollback.Mark ),
					token ).ConfigureAwait( false );

				if( !res.Completed || res.Value is null )
					return PdmResult<CommitOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Commit did not succeed." );

				OpCommitOutcome commitOutcome = res.Value;
				int committedCount = commitOutcome.CommittedEntryIds.Count > 0
					? commitOutcome.CommittedEntryIds.Count
					: commitOutcome.CreatedVersionIds.Count;
				int skippedCount = Math.Max( 0, resolvedPaths.Length - committedCount - commitOutcome.FailedCount );
				long uploadedBytes = committedCount > 0 ? files.Sum( static f => f.FileSize ?? 0L ) : 0L;
				IReadOnlyList<PdmItemError>? itemErrors = commitOutcome.ItemErrors.Count > 0 ? commitOutcome.ItemErrors : null;
				CommitOutcomeDto dto = new(
					CommitId: 0,
					CommittedCount: committedCount,
					SkippedCount: skippedCount,
					FailedCount: commitOutcome.FailedCount,
					BytesUploaded: uploadedBytes,
					CommittedPaths: committedCount > 0 ? resolvedPaths : [],
					ItemErrors: itemErrors );

				if( commitOutcome.CompletedWithoutErrors && commitOutcome.FailedCount == 0 )
					return PdmResult<CommitOutcomeDto>.Success( dto );
				return committedCount > 0
					? PdmResult<CommitOutcomeDto>.Partial( dto, new PdmError( PdmErrorCode.PartialFailure, "Commit completed with errors.", ItemErrors: itemErrors ) )
					: PdmResult<CommitOutcomeDto>.Failure( new PdmError(
						itemErrors?[ 0 ].Code ?? PdmErrorCode.UpstreamError,
						itemErrors?[ 0 ].Message ?? "Commit did not succeed.",
						ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<DeletePlanDto>> PlanLogicalDeleteAsync(
		PlanLogicalDeleteRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_logical_delete",
			request,
			token => ComputeLogicalDeletePlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<DeleteOutcomeDto>> ExecuteLogicalDeleteAsync(
		ExecuteLogicalDeleteCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.execute_logical_delete",
			lockLabel: "Delete",
			command,
			call => this.VerifyPlanDigestAsync(
				"pdm.execute_logical_delete",
				command.ExpectedPlanDigest,
				call,
				async () => {
					PdmResult<DeletePlanDto> check = await ComputeLogicalDeletePlanCoreAsync(
						new PlanLogicalDeleteRequest( command.EntryIds, command.DeleteUnmodifiedLocalFiles ), ct )
						.ConfigureAwait( false );
					return check.IsSuccess
						? PdmResult<string>.Success( check.Value!.PlanDigest )
						: PdmResult<string>.Failure( check.Error! );
				} ),
			async ( rollback, token ) => {
				int[] targets = [ .. command.EntryIds.Where( static id => id > 0 ).Distinct() ];
				if( targets.Length == 0 )
					return PdmResult<DeleteOutcomeDto>.Success( new DeleteOutcomeDto( [], 0, IsPermanent: false ) );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_logical_delete", "Logically Delete Files", progress );
				OpRunResult<OpDeleteOutcome> res = await OpRunner.RunAsync(
					OpDelete.Instance,
					new OpLogicalDeleteRequest( targets, Deleted: true, command.DeleteUnmodifiedLocalFiles ),
					new OpContext( opReporter, opReporter.Log, this._localFiles, operationLock: null ),
					new OpRunOptions( OperationName: null, Caption: "Logically Delete Files", SuspendWatcher: command.DeleteUnmodifiedLocalFiles, OnRollback: rollback.Mark ),
					token ).ConfigureAwait( false );

				if( !res.Completed || res.Value is null )
					return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Logical delete did not complete." );

				OpDeleteOutcome del = res.Value;
				IReadOnlyList<PdmItemError>? itemErrors = del.ItemErrors.Count > 0 ? del.ItemErrors : null;
				DeleteOutcomeDto dto = new( del.SucceededEntryIds, del.FailedCount, IsPermanent: false, itemErrors );
				if( del.FailedCount == 0 )
					return PdmResult<DeleteOutcomeDto>.Success( dto );
				return del.SucceededEntryIds.Count > 0
					? PdmResult<DeleteOutcomeDto>.Partial( dto, new PdmError( PdmErrorCode.PartialFailure, "Some entries could not be deleted.", ItemErrors: itemErrors ) )
					: PdmResult<DeleteOutcomeDto>.Failure( new PdmError( PdmErrorCode.UpstreamError, itemErrors?[ 0 ].Message ?? "Logical delete failed.", ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<RestorePlanDto>> PlanRestoreDeletedAsync(
		PlanRestoreRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_restore_deleted",
			request,
			token => this.ComputeRestorePlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<RestoreOutcomeDto>> ExecuteRestoreDeletedAsync(
		ExecuteRestoreCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.execute_restore_deleted",
			lockLabel: "Restore",
			command,
			call => this.VerifyPlanDigestAsync(
				"pdm.execute_restore_deleted",
				command.ExpectedPlanDigest,
				call,
				async () => {
					PdmResult<RestorePlanDto> check = await this.ComputeRestorePlanCoreAsync(
						new PlanRestoreRequest( command.EntryIds, command.DirectoryId, command.Recursive, command.DirectoryIds ), ct )
						.ConfigureAwait( false );
					return check.IsSuccess
						? PdmResult<string>.Success( check.Value!.PlanDigest )
						: PdmResult<string>.Failure( check.Error! );
				} ),
			async ( rollback, token ) => {
				int[] dirIds = NormalizeDirectoryIds( command.DirectoryId, command.DirectoryIds );
				int[] entryIds = [ .. ( command.EntryIds ?? [] ).Where( static id => id > 0 ).Distinct() ];
				if( dirIds.Length == 0 && entryIds.Length == 0 )
					return PdmResult<RestoreOutcomeDto>.Success( new RestoreOutcomeDto( [], 0, null, [], 0 ) );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_restore_deleted", "Restore Deleted Files", progress );
				OpRunResult<OpRestoreOutcome> res = await OpRunner.RunAsync(
					OpRestore.Instance,
					new OpRestoreRequest( dirIds, entryIds, command.Recursive ),
					new OpContext( opReporter, opReporter.Log, this._localFiles, operationLock: null ),
					new OpRunOptions( OperationName: null, Caption: "Logically UnDelete Files", OnRollback: rollback.Mark ),
					token ).ConfigureAwait( false );

				if( !res.Completed || res.Value is null )
					return PdmResult<RestoreOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Restore failed." );

				OpRestoreOutcome outcome = res.Value;
				IReadOnlyList<PdmItemError>? itemErrors = outcome.ItemErrors.Count > 0 ? outcome.ItemErrors : null;
				RestoreOutcomeDto dto = new(
					outcome.RestoredEntryIds,
					outcome.FailedCount,
					itemErrors,
					outcome.RestoredDirectoryIds,
					outcome.RestoredDirectoryIds.Count );

				if( outcome.FailedCount == 0 )
					return PdmResult<RestoreOutcomeDto>.Success( dto );
				return ( outcome.RestoredEntryIds.Count > 0 || outcome.RestoredDirectoryIds.Count > 0 )
					? PdmResult<RestoreOutcomeDto>.Partial( dto, new PdmError( PdmErrorCode.PartialFailure, "Some items could not be restored.", ItemErrors: itemErrors ) )
					: PdmResult<RestoreOutcomeDto>.Failure( new PdmError( PdmErrorCode.UpstreamError, itemErrors?[ 0 ].Message ?? "Restore failed.", ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<PermanentDeletePlanDto>> PlanPermanentDeleteAsync(
		PlanPermanentDeleteRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_permanent_delete",
			request,
			token => ComputePermanentDeletePlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<DeleteOutcomeDto>> ExecutePermanentDeleteAsync(
		ExecutePermanentDeleteCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		int[] targets = [ .. command.EntryIds.Where( static id => id > 0 ).Distinct() ];
		return this.RunExecutePipelineAsync(
			"pdm.execute_permanent_delete",
			lockLabel: "Permanent Delete",
			command,
			call => !command.ConfirmPermanentDeletion || targets.Length == 0
				? Task.FromResult<PdmError?>( null )
				: this.VerifyPlanDigestAsync(
					"pdm.execute_permanent_delete",
					command.ExpectedPlanDigest,
					call,
					() => Task.FromResult( PdmResult<string>.Success( PdmPlanDigest.Compute( "permanent_delete", targets ) ) ) ),
			async ( rollback, token ) => {
				if( !command.ConfirmPermanentDeletion )
					return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.ValidationFailed, "Permanent deletion requires explicit confirmation." );
				if( targets.Length == 0 )
					return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "At least one positive entry ID is required." );

				if( !await IsCurrentUserPdmAdminInternalAsync( token ).ConfigureAwait( false ) )
					return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.Forbidden, "Permanent deletion requires PDM admin privileges." );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_permanent_delete", "Permanently Delete Files", progress );
				OpRunResult<OpDeleteOutcome> res = await OpRunner.RunAsync(
					OpPermanentDelete.Instance,
					new OpPermanentDeleteRequest( targets ),
					new OpContext( opReporter, opReporter.Log, this._localFiles, operationLock: null ),
					new OpRunOptions( OperationName: null, Caption: "Permanently Delete Files", OnRollback: rollback.Mark ),
					token ).ConfigureAwait( false );

				if( !res.Completed || res.Value is null )
					return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Permanent delete refused or failed." );

				OpDeleteOutcome del = res.Value;
				IReadOnlyList<PdmItemError>? itemErrors = del.ItemErrors.Count > 0 ? del.ItemErrors : null;
				return del.FailedCount == 0 && del.SucceededEntryIds.Count > 0
					? PdmResult<DeleteOutcomeDto>.Success( new DeleteOutcomeDto( del.SucceededEntryIds, 0, IsPermanent: true ) )
					: PdmResult<DeleteOutcomeDto>.Failure( new PdmError( PdmErrorCode.UpstreamError, itemErrors?[ 0 ].Message ?? "Permanent delete refused or failed.", ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<VersionDownloadPlanDto>> PlanVersionDownloadAsync(
		PlanVersionDownloadRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_version_download",
			request,
			token => ComputeVersionDownloadPlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<DownloadOutcomeDto>> ExecuteDownloadVersionsAsync(
		ExecuteDownloadVersionsCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		int[] requestedIds = DownloadCheckpointTracker.PositiveIds( command.VersionIds );
		return this.RunExecutePipelineAsync(
			"pdm.execute_download_versions",
			lockLabel: "Download Versions",
			command,
			call => requestedIds.Length == 0
				? Task.FromResult<PdmError?>( null )
				: this.VerifyPlanDigestAsync(
					"pdm.execute_download_versions",
					command.ExpectedPlanDigest,
					call,
					async () => {
						PdmResult<VersionDownloadPlanDto> check = await ComputeVersionDownloadPlanCoreAsync(
							new PlanVersionDownloadRequest( requestedIds, command.Target ), ct ).ConfigureAwait( false );
						return check.IsSuccess
							? PdmResult<string>.Success( check.Value!.PlanDigest )
							: PdmResult<string>.Failure( check.Error! );
					} ),
			async ( rollback, token ) => {
				if( requestedIds.Length == 0 )
					return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "At least one version ID is required." );

				Result<IReadOnlyList<int>> deps = await OdooDependencyQueries.GetVersionListAsync( requestedIds, token ).ConfigureAwait( false );
				int[] resolvedIds = [ .. deps.ValueOr( [] ).Concat( requestedIds ).Distinct() ];

				if( command.Target == DownloadTargetKind.TempFolder ) {
					return await DownloadVersionsToTempAsync( resolvedIds, command.ConflictResolution, pause, token )
						.ConfigureAwait( false );
				}

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_download_versions", "Download Versions", progress, pause );
				OpRunResult<OpDownloadOutcome> res = await this.RunDownloadOpWithReporterAsync(
					opReporter, "Download Versions", DownloadResumeKind.DownloadVersions, "Download Versions",
					null, null,
					new DownloadResumeState { TotalCount = resolvedIds.Length, RemainingVersionIds = resolvedIds },
					flushInitially: true,
					OpDownloadVersions.Instance,
					getCheckpoint => new OpDownloadVersionsRequest( resolvedIds, getCheckpoint, command.ConflictResolution ),
					pause, rollback, token ).ConfigureAwait( false );

				if( command.ConflictResolution == FileConflictResolution.Fail
					&& res.Value?.ItemErrors.Any( static e => e.Code == PdmErrorCode.Conflict ) is true ) {
					IReadOnlyList<PdmItemError> conflictErrors = res.Value.ItemErrors;
					return PdmResult<DownloadOutcomeDto>.Failure( new PdmError(
						PdmErrorCode.Conflict,
						conflictErrors[ 0 ].Message,
						ItemErrors: conflictErrors ) );
				}

				return this.BuildDownloadResult( res, "Some versions failed to download." );
			},
			ct );
	}

	public Task<PdmResult<PreviewUploadOutcomeDto>> UploadPreviewImageAsync(
		UploadPreviewImageCommand command, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		return this.RunExecutePipelineAsync(
			"pdm.upload_preview",
			lockLabel: "Upload Preview Image",
			command,
			verifyDigestUnderLockAsync: null,
			async ( _, token ) => {
				if( command.VersionId <= 0 ) {
					return PdmResult<PreviewUploadOutcomeDto>.Failure(
						PdmErrorCode.InvalidInput, "Select a committed file version before uploading a preview image." );
				}

				byte[]? bytes = command.ImageBytes;
				if( bytes is null or { Length: 0 } && !string.IsNullOrWhiteSpace( command.LocalImagePath ) ) {
					if( !File.Exists( command.LocalImagePath ) )
						return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.NotFound, $"Preview image file not found: {command.LocalImagePath}" );
					bytes = await File.ReadAllBytesAsync( command.LocalImagePath, token ).ConfigureAwait( false );
				}
				if( bytes is null )
					return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "Preview image bytes or file path must be supplied." );

				string? validationError = await Task.Run( () =>
				{
					token.ThrowIfCancellationRequested();
					return this._previewValidators.Validate( bytes );
				}, token ).ConfigureAwait( false );
				if( validationError is not null )
					return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.ValidationFailed, validationError );

				string base64 = Convert.ToBase64String( bytes );
				Dictionary<string, object?> values = new() { [ nameof( HpVersion.preview_image ) ] = base64 };
				Result<bool> writeRes = await OdooRpc.WriteAsync( HpVersion.ModelName, [ command.VersionId ], values, token: token ).ConfigureAwait( false );
				return writeRes.Ok && writeRes.Value
					? PdmResult<PreviewUploadOutcomeDto>.Success( new PreviewUploadOutcomeDto( command.VersionId, Uploaded: true, ByteLength: bytes.Length ) )
					: PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.UpstreamError, writeRes.Error ?? "Could not upload preview image." );
			},
			ct );
	}

	public Task<PdmResult<LocalDeletePlanDto>> PlanLocalDeleteAsync(
		PlanLocalDeleteRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		return this.RunPlanPipelineAsync(
			"pdm.plan_local_delete",
			request,
			token => ComputeLocalDeletePlanCoreAsync( request, token ),
			ct );
	}

	public Task<PdmResult<LocalDeleteOutcomeDto>> ExecuteLocalDeleteAsync(
		ExecuteLocalDeleteCommand command, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		LocalDeletePlanDto? computedPlan = null;
		return this.RunExecutePipelineAsync(
			"pdm.execute_local_delete",
			lockLabel: "Local Delete",
			command,
			async call => {
				PdmResult<LocalDeletePlanDto> planRes = await ComputeLocalDeletePlanCoreAsync(
					new PlanLocalDeleteRequest( command.LocalPaths ), ct ).ConfigureAwait( false );
				if( !planRes.IsSuccess )
					return planRes.Error!;
				computedPlan = planRes.Value!;
				return await this.VerifyPlanDigestAsync(
					"pdm.execute_local_delete",
					command.ExpectedPlanDigest,
					call,
					() => Task.FromResult( PdmResult<string>.Success( computedPlan.PlanDigest ) ) ).ConfigureAwait( false );
			},
			async ( _, token ) => {
				LocalDeletePlanDto plan = computedPlan
					?? ( await ComputeLocalDeletePlanCoreAsync( new PlanLocalDeleteRequest( command.LocalPaths ), token ).ConfigureAwait( false ) ).Value!;

				if( plan.RejectedPaths.Count > 0 && plan.ValidVaultPaths.Count == 0 )
					return PdmResult<LocalDeleteOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "Refused to delete paths outside the local vault root." );

				using IDisposable? watcherPause = this._localFiles?.Suspend();
				List<string> deleted = [];
				List<PdmItemError> itemErrors = [];
				await Task.Run( () => {
					foreach( string path in plan.ValidVaultPaths ) {
						token.ThrowIfCancellationRequested();
						try {
							if( File.Exists( path ) ) {
								FileOps.ClearReadOnlyIfPresent( path );
								File.Delete( path );
								deleted.Add( path );
							} else if( Directory.Exists( path ) ) {
								FileOps.ClearReadOnlyRecursive( path );
								Directory.Delete( path, recursive: true );
								deleted.Add( path );
							}
						} catch( Exception ex ) {
							itemErrors.Add( new PdmItemError( path, PdmErrorCode.IoError, ex.Message, Path.GetFileName( path ) ) );
						}
					}
				}, token ).ConfigureAwait( false );

				LocalDeleteOutcomeDto outcome = new( deleted, itemErrors.Count, itemErrors.Count > 0 ? itemErrors : null );
				return itemErrors.Count == 0
					? PdmResult<LocalDeleteOutcomeDto>.Success( outcome )
					: PdmResult<LocalDeleteOutcomeDto>.Partial( outcome, new PdmError( PdmErrorCode.PartialFailure, "Some local files could not be deleted.", ItemErrors: itemErrors ) );
			},
			ct );
	}

	public Task<PdmResult<DownloadOutcomeDto>> ExecuteResumeDownloadAsync(
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		return this.RunExecutePipelineAsync(
			"pdm.execute_resume_download",
			lockLabel: "Resume Download",
			requestOrCommand: "pdm.execute_resume_download",
			verifyDigestUnderLockAsync: null,
			async ( rollback, token ) => {
				if( this.GetResumableDownload() is not { HasRemainingWork: true } saved )
					return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.PreconditionFailed, "No resumable download state is stored." );

				IOperationReporter opReporter = this.CreateReporter( "pdm.execute_resume_download", "Resume Download", progress, pause );
				OpRunResult<OpDownloadOutcome> res = await this.RunResumeCoreAsync( saved, opReporter, pause, rollback, token ).ConfigureAwait( false );
				return this.BuildDownloadResult( res, "Resume download did not complete." );
			},
			ct );
	}

	public Task<PdmResult> ClearResumableDownloadAsync( CancellationToken ct = default )
	{
		return this.RunExecuteVoidPipelineAsync(
			"pdm.clear_resumable_download",
			lockLabel: "Clear Saved Download",
			requestOrCommand: "pdm.clear_resumable_download",
			( _, token ) => {
				token.ThrowIfCancellationRequested();
				this.ClearResumableDownloadCore();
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

		// 1. OnBeforeExecuteAsync BEFORE acquiring IPdmOperationLock
		try {
			PdmResult veto = await RunBeforeExecuteInterceptorsAsync( interceptors, interceptionCtx, ct ).ConfigureAwait( false );
			if( !veto.IsSuccess )
				return PdmResult<TOutcome>.Failure( veto.Error! );
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			return PdmResult<TOutcome>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		} catch( Exception ex ) {
			return PdmResult<TOutcome>.Failure( ClassifyWorkflowException( ex, ct ) );
		}

		// 2. CoreSafetyPolicyEvaluator + plugin IPdmPolicyEvaluator chain (BEFORE acquiring lock)
		PdmResult auth = this.AuthorizeOperation( operationName, call, requestOrCommand );
		if( !auth.IsSuccess )
			return PdmResult<TOutcome>.Failure( auth.Error! );

		// 3. Acquire IPdmOperationLock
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
			// 4. VerifyPlanDigestAsync UNDER lock
			if( verifyDigestUnderLockAsync is not null ) {
				PdmError? digestError = await verifyDigestUnderLockAsync( call ).ConfigureAwait( false );
				if( digestError is not null ) {
					digestFailed = true;
					result = PdmResult<TOutcome>.Failure( digestError );
				} else {
					// 5. Execute typed IOp UNDER lock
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
			// 6. Release IPdmOperationLock BEFORE post-hooks
			operationLease?.Dispose();
		}

		// 7. Publish OperationCompleted
		this._eventStream?.Publish(
			PdmDomainEventKind.OperationCompleted,
			callId: call.CallId,
			operationId: operationId,
			operationName: operationName,
			callerId: call.CallerPrincipal,
			message: result.IsSuccess ? null : result.Error?.Message );

		// 8. Observe-only OnAfterExecuteAsync / OnRollbackAsync AFTER lock release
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

	// =========================================================================
	// Pure Plan Computation Helpers (shared by Plan* & under-lock Digest Checks)
	// =========================================================================

	private async Task<PdmResult<GetLatestPlanDto>> ComputeGetLatestPlanCoreAsync(
		PlanGetLatestRequest request, CancellationToken ct )
	{
		IReadOnlyList<int> seedIds = await this.ResolveTargetEntryIdsAsync(
			request.EntryIds, request.DirectoryId, request.Recursive, withDeleted: false, ct ).ConfigureAwait( false );
		IReadOnlyList<int> expanded = seedIds.Count == 0
			? []
			: await OdooVersionQueries.ExpandWithDependenciesAsync( seedIds, static ( _, _ ) => { }, ct ).ConfigureAwait( false );
		HpVersion[] versions = expanded.Count == 0
			? []
			: await OpDownload.GetLatestVersionsAsync(
				expanded, excludedFields: null, token: ct,
				includedFields: OpDownload.LatestVersionIncludedFields ).ConfigureAwait( false ) ?? [];

		List<int> versionIds = new( versions.Length );
		List<string> modifiedLocalPaths = [];
		List<string> blockedPaths = [];
		long estimatedBytes = 0;
		foreach( HpVersion v in versions ) {
			if( v.id is int vid and > 0 )
				versionIds.Add( vid );
			if( v.file_size is > 0 and int sz )
				estimatedBytes += sz;
			string? localPath = VersionFileService.ResolveVersionLocalPath( v );
			if( localPath is null ) {
				if( v.windows_complete_name is { Length: > 0 } wcn )
					blockedPaths.Add( wcn );
			} else if( !request.OverwriteLocalModified && File.Exists( localPath ) ) {
				string? expected = VersionFileService.ExpectedChecksum( v );
				if( expected is not null && !Checksums.Matches( localPath, expected ) )
					modifiedLocalPaths.Add( localPath );
			}
		}

		string digest = PdmPlanDigest.Compute(
			"get_latest", seedIds, expanded,
			request.OverwriteLocalModified ? [ "overwrite=1" ] : null );
		return PdmResult<GetLatestPlanDto>.Success( new GetLatestPlanDto(
			PlanDigest: digest,
			DirectoryId: request.DirectoryId,
			Recursive: request.Recursive,
			TargetEntryIds: seedIds,
			ResolvedVersionIds: versionIds,
			ModifiedLocalPaths: modifiedLocalPaths,
			BlockedPaths: blockedPaths,
			EstimatedBytes: estimatedBytes ) );
	}

	private async Task<PdmResult<CheckoutPlanDto>> ComputeCheckoutPlanCoreAsync(
		PlanCheckoutRequest request, CancellationToken ct )
	{
		IReadOnlyList<int> seedIds = await this.ResolveTargetEntryIdsAsync(
			request.EntryIds, request.DirectoryId, request.Recursive, withDeleted: false, ct ).ConfigureAwait( false );
		if( seedIds.Count == 0 )
			return PdmResult<CheckoutPlanDto>.Success( new CheckoutPlanDto( PdmPlanDigest.Compute( "checkout" ), [], [], [], [], [] ) );

		ResolvedCheckoutPlan legacy = await this.ComputeCheckoutPlanAsync(
			seedIds, checkout: true, request.IncludeDependencies, forceOtherMachine: false, ct ).ConfigureAwait( false );
		int me = OdooDefaults.Instance.OdooId;
		int? myNodeId = OdooDefaults.Instance.Lookups.MyNode?.id;
		int[] combined = [ .. legacy.SelectedEntryIds, .. legacy.DependencyEntryIds ];
		Result<List<HpEntry>> entriesResult = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
			combined, null, new( Excluded: OpCheckout.HeavyEntryFields ), ct ).ConfigureAwait( false );
		int[] checkedOutOther = entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries
			? [ .. entries
				.Where( e => e.id is int && ( ( e.checkout_user?.id is int uid and > 0 && uid != me )
					|| e.IsCheckedOutByUserOnOtherNode( me, myNodeId ) ) )
				.Select( static e => e.id!.Value ) ]
			: [];

		string digest = PdmPlanDigest.Compute( "checkout", legacy.SelectedEntryIds, legacy.DependencyEntryIds );
		return PdmResult<CheckoutPlanDto>.Success( new CheckoutPlanDto(
			digest,
			legacy.SelectedEntryIds,
			combined,
			legacy.DependencyEntryIds,
			checkedOutOther,
			legacy.ModifiedLocalPaths ) );
	}

	private async Task<PdmResult<UnCheckoutPlanDto>> ComputeUnCheckoutPlanCoreAsync(
		PlanUnCheckoutRequest request, CancellationToken ct )
	{
		ResolvedCheckoutPlan legacy = await this.ComputeCheckoutPlanAsync(
			request.EntryIds, checkout: false, request.IncludeDependencies, request.ForceOtherMachine, ct ).ConfigureAwait( false );
		string[] digestMarkers = [ .. legacy.ModifiedLocalPaths, request.ForceOtherMachine ? "force_other_machine=1" : "force_other_machine=0" ];
		string digest = PdmPlanDigest.Compute( "uncheckout", legacy.SelectedEntryIds, legacy.DependencyEntryIds, digestMarkers );
		return PdmResult<UnCheckoutPlanDto>.Success( new UnCheckoutPlanDto(
			digest, legacy.SelectedEntryIds, legacy.DependencyEntryIds, legacy.ModifiedLocalPaths ) );
	}

	private async Task<PdmResult<CommitPlanDto>> ComputeCommitPlanCoreAsync(
		PlanCommitRequest request, CancellationToken ct )
	{
		(List<HackFile> files, List<BrokenDependency> broken, List<string> rejected) = await this.ResolveCommitCandidatesAsync(
			request.LocalPaths, request.EntryIds, request.DirectoryId, request.Recursive, ct ).ConfigureAwait( false );
		string[] localPaths = [ .. files.Select( static f => f.FullPath ?? f.Name ?? "" ).Where( static s => s.Length > 0 ) ];
		int[] entryIds = [ .. files.Where( static f => f.HpEntryId is > 0 ).Select( static f => f.HpEntryId!.Value ) ];
		string[] brokenPaths = [ .. broken.Select( static b => b.FullPath ?? "" ).Where( static s => s.Length > 0 ) ];
		long estimatedBytes = files.Sum( static f => f.FileSize ?? 0L );
		string digest = PdmPlanDigest.Compute( "commit", entryIds, null, localPaths );
		return PdmResult<CommitPlanDto>.Success( new CommitPlanDto(
			digest, localPaths, entryIds, brokenPaths, rejected, estimatedBytes ) );
	}

	private static Task<PdmResult<DeletePlanDto>> ComputeLogicalDeletePlanCoreAsync(
		PlanLogicalDeleteRequest request, CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		int[] targets = [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ];
		string digest = PdmPlanDigest.Compute(
			"logical_delete", targets,
			pathsOrStates: request.DeleteUnmodifiedLocalFiles ? [ "delete_local=1" ] : null );
		return Task.FromResult( PdmResult<DeletePlanDto>.Success( new DeletePlanDto( digest, targets, [], IsPermanent: false ) ) );
	}

	private async Task<PdmResult<RestorePlanDto>> ComputeRestorePlanCoreAsync(
		PlanRestoreRequest request, CancellationToken ct )
	{
		int[] dirIds = NormalizeDirectoryIds( request.DirectoryId, request.DirectoryIds );
		HashSet<int> targetSet = [];
		if( request.EntryIds is { Count: > 0 } ) {
			foreach( int id in request.EntryIds ) {
				if( id > 0 )
					targetSet.Add( id );
			}
		}
		foreach( int dirId in dirIds ) {
			IReadOnlyList<int> dirEntries = await this.GetDirectoryEntryIdsInternalAsync( dirId, request.Recursive, withDeleted: true, ct )
				.ConfigureAwait( false );
			targetSet.UnionWith( dirEntries );
		}

		int[] targets = [ .. targetSet.Order() ];
		string digest = PdmPlanDigest.Compute(
			"restore_deleted", targets, dirIds,
			request.Recursive ? [ "recursive=1" ] : null );
		int? primaryDirId = request.DirectoryId ?? ( dirIds.Length > 0 ? dirIds[ 0 ] : null );
		return PdmResult<RestorePlanDto>.Success( new RestorePlanDto( digest, targets, primaryDirId, request.Recursive ) );
	}

	private static async Task<PdmResult<PermanentDeletePlanDto>> ComputePermanentDeletePlanCoreAsync(
		PlanPermanentDeleteRequest request, CancellationToken ct )
	{
		int[] targets = [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ];
		bool isAdmin = await IsCurrentUserPdmAdminInternalAsync( ct ).ConfigureAwait( false );
		string digest = PdmPlanDigest.Compute( "permanent_delete", targets );
		return PdmResult<PermanentDeletePlanDto>.Success( new PermanentDeletePlanDto(
			digest, targets, RequiresAdmin: true, CurrentUserIsAdmin: isAdmin ) );
	}

	private static async Task<PdmResult<VersionDownloadPlanDto>> ComputeVersionDownloadPlanCoreAsync(
		PlanVersionDownloadRequest request, CancellationToken ct )
	{
		int[] positiveIds = [ .. request.VersionIds.Where( static id => id > 0 ).Distinct() ];
		if( positiveIds.Length == 0 )
			return PdmResult<VersionDownloadPlanDto>.Failure( PdmErrorCode.InvalidInput, "At least one version ID is required." );

		Result<IReadOnlyList<int>> deps = await OdooDependencyQueries.GetVersionListAsync( positiveIds, ct ).ConfigureAwait( false );
		int[] resolvedIds = [ .. deps.ValueOr( [] ).Concat( positiveIds ).Distinct() ];
		HpVersion[] versions = await OdooVersionQueries.FetchVersionsChunkedAsync(
			resolvedIds, OpDownload.LatestVersionIncludedFields, token: ct ).ConfigureAwait( false );

		List<string> targetPaths = new( versions.Length );
		List<string> conflicts = [];
		long estimatedBytes = 0;
		foreach( HpVersion v in versions ) {
			if( v.file_size is > 0 and int sz )
				estimatedBytes += sz;
			string? dest = request.Target == DownloadTargetKind.TempFolder
				? PdmPathHelpers.VersionTempFilePath( v )
				: PwaPaths.ToAbsolute( v.windows_complete_name );
			if( dest is not null ) {
				targetPaths.Add( dest );
				if( File.Exists( dest ) )
					conflicts.Add( dest );
			}
		}

		string digest = PdmPlanDigest.Compute( "version_download", positiveIds, resolvedIds, targetPaths );
		return PdmResult<VersionDownloadPlanDto>.Success( new VersionDownloadPlanDto(
			digest, resolvedIds, request.Target, targetPaths, conflicts, estimatedBytes ) );
	}

	private static Task<PdmResult<LocalDeletePlanDto>> ComputeLocalDeletePlanCoreAsync(
		PlanLocalDeleteRequest request, CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		List<string> valid = [];
		List<string> rejected = [];
		foreach( string raw in request.LocalPaths ) {
			if( !string.IsNullOrWhiteSpace( raw ) && PwaPaths.IsInside( raw ) )
				valid.Add( PwaPaths.TryFullPath( raw ) );
			else if( !string.IsNullOrWhiteSpace( raw ) )
				rejected.Add( raw );
		}
		string digest = PdmPlanDigest.Compute( "local_delete", pathsOrStates: valid );
		return Task.FromResult( PdmResult<LocalDeletePlanDto>.Success( new LocalDeletePlanDto( digest, valid, rejected ) ) );
	}

	// =========================================================================
	// Helpers
	// =========================================================================

	private static async Task<PdmResult<DownloadOutcomeDto>> DownloadVersionsToTempAsync(
		int[] resolvedIds,
		FileConflictResolution conflictResolution,
		OperationPauseController? pause,
		CancellationToken ct )
	{
		HpVersion[] versions = await OdooVersionQueries.FetchVersionsChunkedAsync(
			resolvedIds, OpDownload.LatestVersionIncludedFields, pause: pause, token: ct ).ConfigureAwait( false );
		int downloaded = 0;
		int skipped = 0;
		long totalBytes = 0;
		List<int> failedIds = [];
		List<PdmItemError> itemErrors = [];
		foreach( HpVersion v in versions ) {
			ct.ThrowIfCancellationRequested();
			if( v.id is not int vid || PdmPathHelpers.VersionTempFilePath( v ) is not { } destPath ) {
				if( v.id is int fid ) {
					failedIds.Add( fid );
					itemErrors.Add( new PdmItemError(
						fid.ToString( CultureInfo.InvariantCulture ),
						PdmErrorCode.InvalidInput, "Invalid version metadata or unsafe file name.", v.name ) );
				}
				continue;
			}
			string destDir = Path.GetDirectoryName( destPath ) ?? PdmPathHelpers.VersionTempDirectory( v );
			if( File.Exists( destPath ) ) {
				if( conflictResolution == FileConflictResolution.Skip ) {
					skipped++;
					continue;
				}
				if( conflictResolution == FileConflictResolution.Fail ) {
					return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.Conflict, $"Target file already exists: {destPath}" );
				}
			}
			Directory.CreateDirectory( destDir );
			bool ok = await v.DownloadFileAsync( destDir, ct ).ConfigureAwait( false );
			if( ok ) {
				downloaded++;
				totalBytes += v.file_size ?? 0;
			} else {
				failedIds.Add( vid );
				itemErrors.Add( new PdmItemError(
					vid.ToString( CultureInfo.InvariantCulture ),
					PdmErrorCode.UpstreamError, "Failed to download version into temp folder.", v.name ) );
			}
		}
		IReadOnlyList<PdmItemError>? errors = itemErrors.Count > 0 ? itemErrors : null;
		DownloadOutcomeDto outcome = new( downloaded, skipped, failedIds.Count, totalBytes, false, failedIds, errors );
		return failedIds.Count == 0
			? PdmResult<DownloadOutcomeDto>.Success( outcome )
			: PdmResult<DownloadOutcomeDto>.Partial( outcome, new PdmError( PdmErrorCode.PartialFailure, "Some versions failed to download.", ItemErrors: errors ) );
	}

	private DownloadResumeState? GetResumableDownload()
	{
		return OpDownloadResume.GetStoredForCurrentAccount( this._resumeStore );
	}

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

	private async Task<IReadOnlyList<int>> GetDirectoryEntryIdsInternalAsync(
		int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		Result<IReadOnlyList<int>> ids = await HpDirectory
			.GetDirectoryEntryIDsAsync( directoryId, withSubdirectories, withDeleted, token ).ConfigureAwait( false );
		if( !ids.Ok )
			this._reporter.Log( StatusMessage.ERROR, $"Could not list the directory's entries: {ids.Error}" );
		return ids.ValueOr( [] );
	}

	private static async Task<bool> IsCurrentUserPdmAdminInternalAsync( CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		Result<bool> res = await OdooRpc.ExecuteAsync<bool>(
			"res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: token ).ConfigureAwait( false );
		return res.ValueOr( false );
	}

	private async Task<ResolvedCheckoutPlan> ComputeCheckoutPlanAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies, bool forceOtherMachine,
		CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: 0 } )
			return new ResolvedCheckoutPlan( [], [], [] );

		int[] selected = [ .. entryIds.Distinct() ];
		HashSet<int> selectedSet = [ .. selected ];
		IReadOnlyList<int> dependencyIds = includeDependencies
			? [ .. ( await OdooVersionQueries.ExpandWithDependenciesAsync( selected, this._reporter.Log, token )
				.ConfigureAwait( false ) ).Where( id => !selectedSet.Contains( id ) ) ]
			: [];
		if( checkout )
			return new ResolvedCheckoutPlan( selected, dependencyIds, [] );

		int me = OdooDefaults.Instance.OdooId;
		int? myNodeId = OdooDefaults.Instance.Lookups.MyNode?.id;
		Result<List<HpEntry>> entriesResult = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
			[ .. selected, .. dependencyIds ],
			OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, me ),
			new( Excluded: OpCheckout.HeavyEntryFields ), token ).ConfigureAwait( false );
		List<HpEntry> eligible = entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries
			? OpCheckout.FilterUnCheckoutEntries( entries, me, myNodeId, forceOtherMachine )
			: [];
		List<string> modifiedPaths = eligible.Count > 0
			? await OpCheckout.FindModifiedLocalPathsAsync( eligible, token ).ConfigureAwait( false )
			: [];
		return new ResolvedCheckoutPlan( selected, dependencyIds, modifiedPaths );
	}

	private async Task<PdmError?> VerifyPlanDigestAsync(
		string operationName,
		string? expectedPlanDigest,
		PdmCallContext call,
		Func<Task<PdmResult<string>>> computeCurrentDigestAsync )
	{
		PdmExecutionPolicy effective = CoreSafetyPolicyEvaluator.NarrowPolicy( this._sessionContext.Policy, call.NarrowedPolicy );
		if( string.IsNullOrWhiteSpace( expectedPlanDigest ) ) {
			return effective.RequirePlanConfirmationToken
				? new PdmError( PdmErrorCode.PreconditionFailed, $"Policy requires ExpectedPlanDigest before executing {operationName}." )
				: null;
		}

		PdmResult<string> current = await computeCurrentDigestAsync().ConfigureAwait( false );
		if( !current.IsSuccess )
			return current.Error ?? new PdmError( PdmErrorCode.UpstreamError, $"Could not verify plan digest for {operationName}." );
		if( !string.Equals( current.Value, expectedPlanDigest, StringComparison.Ordinal ) )
			return new PdmError( PdmErrorCode.Conflict, $"Workspace or remote state changed since planning {operationName}." );
		return null;
	}

	private PdmResult<DownloadOutcomeDto> BuildDownloadResult( OpRunResult<OpDownloadOutcome> res, string failureMessage )
	{
		bool hasResume = this.GetResumableDownload() is not null;
		if( !res.Completed || res.Value is null )
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.PartialFailure, failureMessage );

		OpDownloadOutcome o = res.Value;
		IReadOnlyList<PdmItemError>? itemErrors = o.ItemErrors.Count > 0 ? o.ItemErrors : null;
		DownloadOutcomeDto dto = new(
			o.DownloadedCount,
			o.SkippedCount,
			o.FailedCount,
			o.BytesDownloaded,
			hasResume,
			o.FailedVersionIds,
			itemErrors );

		if( o.Succeeded && o.FailedCount == 0 )
			return PdmResult<DownloadOutcomeDto>.Success( dto );
		return o.DownloadedCount > 0
			? PdmResult<DownloadOutcomeDto>.Partial( dto, new PdmError( PdmErrorCode.PartialFailure, failureMessage, ItemErrors: itemErrors ) )
			: PdmResult<DownloadOutcomeDto>.Failure( new PdmError( PdmErrorCode.PartialFailure, failureMessage, ItemErrors: itemErrors ) );
	}

	private async Task<OpRunResult<OpDownloadOutcome>> RunResumeCoreAsync(
		DownloadResumeState saved,
		IOperationReporter sinkReporter,
		OperationPauseController? pause,
		RollbackTracker rollback,
		CancellationToken ct )
	{
		if( string.Equals( saved.OperationKind, DownloadResumeKind.DownloadVersions, StringComparison.Ordinal ) ) {
			return await this.RunDownloadOpWithReporterAsync(
				sinkReporter, "Resume Download", DownloadResumeKind.DownloadVersions, saved.Label,
				pendingEntryIds: null, checkoutEntryIds: null, saved, flushInitially: false,
				OpDownloadVersions.Instance,
				getCheckpoint => new OpDownloadVersionsRequest( saved.RemainingVersionIds, getCheckpoint ),
				pause, rollback, ct ).ConfigureAwait( false );
		}

		bool hasCheckout = saved.CheckoutEntryIds.Length > 0;
		OpRunResult<OpDownloadOutcome> res = await this.RunDownloadOpWithReporterAsync(
			sinkReporter, "Resume Download", saved.OperationKind, saved.Label,
			saved.PendingEntryIds, saved.CheckoutEntryIds, saved, flushInitially: false,
			OpDownload.Instance,
			getCheckpoint => new OpDownloadLatestRequest( null, saved, saved.Label, getCheckpoint, saved.OverwriteLocalModified ),
			pause, rollback, ct, overwriteLocalModified: saved.OverwriteLocalModified ).ConfigureAwait( false );

		if( res.Completed && res.Value is { Succeeded: true } && hasCheckout ) {
			_ = await OpRunner.RunAsync(
				OpCheckout.Instance,
				new OpCheckoutRequest( saved.CheckoutEntryIds, IncludeDependencies: true, PreExpandedIds: null, "Checkout Files" ),
				new OpContext( sinkReporter, sinkReporter.Log, this._localFiles, operationLock: null, pause ),
				new OpRunOptions( OperationName: null, Caption: "Checkout Files", SuspendWatcher: true, OnRollback: rollback.Mark ),
				ct ).ConfigureAwait( false );
		}
		return res;
	}

	private static int[] NormalizeDirectoryIds( int? directoryId, IReadOnlyList<int>? directoryIds )
	{
		HashSet<int> ids = [];
		if( directoryId is int single and > 0 )
			ids.Add( single );
		if( directoryIds is { Count: > 0 } ) {
			foreach( int id in directoryIds ) {
				if( id > 0 )
					ids.Add( id );
			}
		}
		return [ .. ids.Order() ];
	}

	private async Task<IReadOnlyList<int>> ResolveTargetEntryIdsAsync(
		IReadOnlyList<int>? entryIds, int? directoryId, bool recursive, bool withDeleted, CancellationToken ct )
	{
		if( entryIds is { Count: > 0 } )
			return [ .. entryIds.Where( static id => id > 0 ).Distinct() ];
		if( directoryId is int dirId && dirId > 0 )
			return await this.GetDirectoryEntryIdsInternalAsync( dirId, recursive, withDeleted, ct ).ConfigureAwait( false );
		return [];
	}

	private async Task<(List<HackFile> Files, List<BrokenDependency> Broken, List<string> Rejected)> ResolveCommitCandidatesAsync(
		IReadOnlyList<string>? localPaths,
		IReadOnlyList<int>? entryIds,
		int? directoryId,
		bool recursive,
		CancellationToken ct )
	{
		HashSet<HackFile> collected = [];
		List<BrokenDependency> broken = [];
		List<string> rejected = [];

		async Task ScanLocalFileAsync( string filePath )
		{
			if( HackFile.GetFromPath( filePath ) is not { Exists: true } hf )
				return;
			(bool ok, List<HackFile> depFiles, List<BrokenDependency> depBroken) = await DependencyScanner
				.GetFileWithDependenciesAsync( hf, ct, this._documentParsers ).ConfigureAwait( false );
			if( !ok ) {
				broken.AddRange( depBroken );
			} else {
				foreach( HackFile f in depFiles )
					collected.Add( f );
			}
		}

		if( localPaths is { Count: > 0 } ) {
			foreach( string path in localPaths ) {
				ct.ThrowIfCancellationRequested();
				if( string.IsNullOrWhiteSpace( path ) || !PwaPaths.IsInside( path ) ) {
					if( !string.IsNullOrWhiteSpace( path ) )
						rejected.Add( path );
					continue;
				}
				if( Directory.Exists( path ) ) {
					(List<HackFile> folderFiles, List<BrokenDependency> folderBroken) = await DependencyScanner
						.GetFolderWithDependenciesAsync( path, ct, this._documentParsers ).ConfigureAwait( false );
					foreach( HackFile f in folderFiles )
						collected.Add( f );
					broken.AddRange( folderBroken );
				} else {
					await ScanLocalFileAsync( path ).ConfigureAwait( false );
				}
			}
		}

		HashSet<int> entryIdSet = [];
		if( entryIds is { Count: > 0 } ) {
			foreach( int id in entryIds ) {
				if( id > 0 )
					entryIdSet.Add( id );
			}
		}

		if( directoryId is int dirId && dirId > 0 ) {
			IReadOnlyList<int> dirEntries = await this.GetDirectoryEntryIdsInternalAsync( dirId, recursive, withDeleted: false, ct )
				.ConfigureAwait( false );
			entryIdSet.UnionWith( dirEntries );

			Result<IReadOnlyList<OdooRow>> dirRead = await OdooRpc.ReadAsync(
				HpDirectory.ModelName, [ dirId ],
				[ nameof( HpDirectory.id ), nameof( HpDirectory.name ), "complete_name", nameof( HpDirectory.parent_id ) ],
				token: ct ).ConfigureAwait( false );
			OdooRow? dirRow = dirRead.Ok ? dirRead.Value?.FirstOrDefault() : null;
			string? dirName = dirRow?.Text( nameof( HpDirectory.name ) );
			string? dirParent = OdooValues.ReadMany2One( dirRow?.GetValueOrDefault( nameof( HpDirectory.parent_id ) ) )?.name;
			string? dirServerPath = dirRow?.Text( "complete_name" )
				?? ( !string.IsNullOrEmpty( dirParent ) && !string.IsNullOrEmpty( dirName )
					? $"{dirParent} / {dirName}"
					: dirName );
			if( dirServerPath is { Length: > 0 }
				&& PwaPaths.ToAbsolute( dirServerPath ) is { } localDir
				&& Directory.Exists( localDir ) ) {
				if( recursive ) {
					(List<HackFile> folderFiles, List<BrokenDependency> folderBroken) = await DependencyScanner
						.GetFolderWithDependenciesAsync( localDir, ct, this._documentParsers ).ConfigureAwait( false );
					foreach( HackFile f in folderFiles )
						collected.Add( f );
					broken.AddRange( folderBroken );
				} else {
					foreach( string file in Directory.EnumerateFiles( localDir, "*", SearchOption.TopDirectoryOnly ) ) {
						ct.ThrowIfCancellationRequested();
						await ScanLocalFileAsync( file ).ConfigureAwait( false );
					}
				}
			}
		}

		if( entryIdSet.Count > 0 ) {
			Result<List<HpEntry>> entries = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
				[ .. entryIdSet ], null, FieldSelection.Only( nameof( HpEntry.id ), nameof( HpEntry.windows_complete_name ) ), ct )
				.ConfigureAwait( false );
			if( entries.Ok && entries.Value is { Count: > 0 } rows ) {
				foreach( HpEntry e in rows ) {
					string? local = PwaPaths.ToAbsolute( e.windows_complete_name );
					if( local is not null )
						await ScanLocalFileAsync( local ).ConfigureAwait( false );
				}
			}
		}

		return ([ .. collected ], broken, rejected);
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