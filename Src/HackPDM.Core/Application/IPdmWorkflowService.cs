using HackPDM.Core.Contracts;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Application;

/// <summary>
/// Sealed canonical PDM mutation and workspace workflow port.
/// Separates side-effect-free <c>Plan*</c> operations from explicit <c>Execute*</c> commands, with zero UI dialogs.
/// </summary>
public interface IPdmWorkflowService
{
	IPdmOperationLock OperationLock { get; }
	bool HasActiveCommit { get; }

	// --- Session Lifecycle ---
	Task<PdmResult<SessionStatusDto>> SignInAsync(
		SignInCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default );
	Task<PdmResult> SignOutAsync( CancellationToken ct = default );

	// --- Get Latest ---
	Task<PdmResult<GetLatestPlanDto>> PlanGetLatestAsync(
		PlanGetLatestRequest request, CancellationToken ct = default );
	Task<PdmResult<DownloadOutcomeDto>> ExecuteGetLatestAsync(
		ExecuteGetLatestCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default );

	// --- Checkout / Checkout Latest ---
	Task<PdmResult<CheckoutPlanDto>> PlanCheckoutAsync(
		PlanCheckoutRequest request, CancellationToken ct = default );
	Task<PdmResult<CheckoutOutcomeDto>> ExecuteCheckoutAsync(
		ExecuteCheckoutCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default );

	// --- Undo Checkout ---
	Task<PdmResult<UnCheckoutPlanDto>> PlanUnCheckoutAsync(
		PlanUnCheckoutRequest request, CancellationToken ct = default );
	Task<PdmResult<UnCheckoutOutcomeDto>> ExecuteUnCheckoutAsync(
		ExecuteUnCheckoutCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default );

	// --- Commit ---
	Task<PdmResult<CommitPlanDto>> PlanCommitAsync(
		PlanCommitRequest request, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default );
	Task<PdmResult<CommitOutcomeDto>> ExecuteCommitAsync(
		ExecuteCommitCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default );

	// --- Logical Delete & Restore ---
	Task<PdmResult<DeletePlanDto>> PlanLogicalDeleteAsync(
		PlanLogicalDeleteRequest request, CancellationToken ct = default );
	Task<PdmResult<DeleteOutcomeDto>> ExecuteLogicalDeleteAsync(
		ExecuteLogicalDeleteCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default );

	Task<PdmResult<RestorePlanDto>> PlanRestoreDeletedAsync(
		PlanRestoreRequest request, CancellationToken ct = default );
	Task<PdmResult<RestoreOutcomeDto>> ExecuteRestoreDeletedAsync(
		ExecuteRestoreCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default );

	// --- Permanent Delete (Admin-Only) ---
	Task<PdmResult<PermanentDeletePlanDto>> PlanPermanentDeleteAsync(
		PlanPermanentDeleteRequest request, CancellationToken ct = default );
	Task<PdmResult<DeleteOutcomeDto>> ExecutePermanentDeleteAsync(
		ExecutePermanentDeleteCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default );

	// --- Historical Version Downloads & Preview Upload ---
	Task<PdmResult<VersionDownloadPlanDto>> PlanVersionDownloadAsync(
		PlanVersionDownloadRequest request, CancellationToken ct = default );
	Task<PdmResult<DownloadOutcomeDto>> ExecuteDownloadVersionsAsync(
		ExecuteDownloadVersionsCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default );
	Task<PdmResult<PreviewUploadOutcomeDto>> UploadPreviewImageAsync(
		UploadPreviewImageCommand command, CancellationToken ct = default );

	// --- Local-Only Workspace Operations ---
	Task<PdmResult<LocalDeletePlanDto>> PlanLocalDeleteAsync(
		PlanLocalDeleteRequest request, CancellationToken ct = default );
	Task<PdmResult<LocalDeleteOutcomeDto>> ExecuteLocalDeleteAsync(
		ExecuteLocalDeleteCommand command, CancellationToken ct = default );

	// --- Download Resume & Shutdown Lifecycle ---
	Task<PdmResult<DownloadOutcomeDto>> ExecuteResumeDownloadAsync(
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default );
	Task<PdmResult> ClearResumableDownloadAsync( CancellationToken ct = default );
	bool PrepareForShutdown();
	Task WaitActiveCommitCleanupAsync( TimeSpan timeout );
}
