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
using HackPDM.Core.Odoo;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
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
				bool commitRegistered = false;
				void CleanupCommit()
				{
					lock( this._stateGate ) {
						if( commitRegistered ) {
							commitRegistered = false;
							this._activeCommitCount--;
						}
						if( ReferenceEquals( this._activeCommitTask, commitDone.Task ) )
							this._activeCommitTask = null;
					}
					commitDone.TrySetResult();
				}

				OpRunResult<OpCommitOutcome> res;
				try {
					res = await OpRunner.RunAsync(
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
							BeforeRun: _ => {
								lock( this._stateGate ) {
									commitRegistered = true;
									this._activeCommitCount++;
									this._activeCommitTask = commitDone.Task;
								}
							},
							FinallyAction: CleanupCommit,
							OnRollback: rollback.Mark ),
						token ).ConfigureAwait( false );
				} finally {
					CleanupCommit();
				}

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

				int[] resolvedIds = await ResolveVersionIdsWithDependenciesAsync( requestedIds, token ).ConfigureAwait( false );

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

				token.ThrowIfCancellationRequested();
				string? validationError = this._previewValidators.Validate( bytes );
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
}