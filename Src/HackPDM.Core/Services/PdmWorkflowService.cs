using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

public sealed record VersionDownloadPlan( HpVersion Version, bool IsLatest, IReadOnlyList<int> VersionIds );

public sealed record CheckoutPlan(
	IReadOnlyList<int> SelectedEntryIds,
	IReadOnlyList<int> DependencyEntryIds,
	IReadOnlyList<string> ModifiedLocalPaths );

/// <summary>
/// Canonical sealed implementation of <see cref="HackPDM.Core.Application.IPdmWorkflowService"/>
/// plus legacy workflow helpers retained during Phase-1 test migration.
/// </summary>
public sealed class PdmWorkflowService(
	IOperationReporter? reporter = null,
	ILocalFileWatcher? localFiles = null,
	OpDownloadResume? resumeStore = null,
	IPdmOperationLock? operationLock = null,
	IPdmSessionContext? sessionContext = null,
	PdmEventStream? eventStream = null ) : IPdmWorkflowService
{
	private readonly IOperationReporter _reporter = reporter ?? NullOperationReporter.Instance;
	private readonly OpDownloadResume _resumeStore = resumeStore ?? OpDownloadResume.Default;
	private readonly IPdmOperationLock _operationLock = operationLock ?? sessionContext?.OperationLock ?? new PdmOperationLock();
	private readonly Lock _stateGate = new();
	private DownloadCheckpointTracker? _activeDownloadCheckpoint;
	private bool _shutdownPreservingDownload;
	private int _activeCommitCount;
	private Task? _activeCommitTask;

	public event Action? ResumableDownloadChanged;

	public IPdmOperationLock OperationLock => _operationLock;
	public bool HasActiveCommit => Volatile.Read( ref _activeCommitCount ) > 0;

	public static DownloadResumeState? GetStoredResumableDownload( OpDownloadResume? store = null )
		=> OpDownloadResume.GetStoredForCurrentAccount( store );

	public DownloadResumeState? GetResumableDownload() => GetStoredResumableDownload( _resumeStore );

	public void ClearResumableDownload()
	{
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Clear Saved Download" );
		DownloadCheckpointTracker? active;
		lock( _stateGate )
			active = _activeDownloadCheckpoint;
		active?.Clear();
		_resumeStore.Clear();
		ResumableDownloadChanged?.Invoke();
		eventStream?.Publish( PdmDomainEventKind.ResumableDownloadChanged );
	}

	public bool PrepareForShutdown()
	{
		bool persist = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? active;
		lock( _stateGate )
		{
			active = _activeDownloadCheckpoint;
			if( active is not null && persist )
				_shutdownPreservingDownload = true;
		}
		if( active is not null )
		{
			if( persist )
				active.FlushSync();
			else
				active.Clear();
		}
		return HasActiveCommit;
	}

	public async Task WaitActiveCommitCleanupAsync( TimeSpan timeout )
	{
		Task? task;
		lock( _stateGate )
			task = _activeCommitTask;
		if( task is null || task.IsCompleted )
			return;
		try
		{
			await task.WaitAsync( timeout ).ConfigureAwait( false );
		}
		catch
		{
		}
	}

	// =========================================================================
	// Canonical Sealed Two-Phase IPdmWorkflowService Port
	// =========================================================================

	public async Task<PdmResult<SessionStatusDto>> SignInAsync(
		SignInCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();

		try
		{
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

			string operationId = Guid.NewGuid().ToString( "N" );
			IProgress<string>? stringProgress = progress is null
				? null
				: new Progress<string>( msg => progress.Report( new PdmProgressEvent(
					operationId, "pdm.sign_in", PdmProgressKind.Log, Message: msg, TimestampUtc: DateTimeOffset.UtcNow ) ) );

			odoo.OdooId = 0;
			await odoo.InitializeAsync( stringProgress, ct ).ConfigureAwait( false );

			string? mismatch = null;
			if( command.VerifyClientVersion )
			{
				string? req = odoo.Lookups.HpSettings?.FirstOrDefault( s => s.name == PdmConstants.ClientVersionKey )?.char_value;
				VersionCheckResult verCheck = ClientUpdate.CheckVersion( ClientUpdate.Current, req );
				if( !verCheck.IsAllowed )
					mismatch = verCheck.Reason;
			}

			bool isAdmin = await IsCurrentUserPdmAdminAsync( ct ).ConfigureAwait( false );
			( sessionContext as DefaultPdmSessionContext )?.NotifyChanged();
			eventStream?.Publish( PdmDomainEventKind.SessionStateChanged, message: odoo.OdooUser );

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
				IsPdmAdmin: isAdmin ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<SessionStatusDto>.Failure( PdmErrorCode.Cancelled, "Sign-in cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<SessionStatusDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public Task<PdmResult> SignOutAsync( CancellationToken ct = default )
	{
		ct.ThrowIfCancellationRequested();
		OdooDefaults odoo = OdooDefaults.Instance;
		odoo.OdooId = 0;
		odoo.Lookups = OdooLookupCache.Empty;
		( sessionContext as DefaultPdmSessionContext )?.NotifyChanged();
		eventStream?.Publish( PdmDomainEventKind.SessionStateChanged );
		return Task.FromResult( PdmResult.Success() );
	}

	public async Task<PdmResult<GetLatestPlanDto>> PlanGetLatestAsync(
		PlanGetLatestRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		try
		{
			IReadOnlyList<int> seedIds = await ResolveTargetEntryIdsAsync(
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
			long estimatedBytes = 0;
			foreach( HpVersion v in versions )
			{
				if( v.id is int vid and > 0 )
					versionIds.Add( vid );
				if( v.file_size is > 0 and int sz )
					estimatedBytes += sz;
			}

			string digest = PdmPlanDigest.Compute( "get_latest", seedIds, expanded );
			return PdmResult<GetLatestPlanDto>.Success( new GetLatestPlanDto(
				PlanDigest: digest,
				DirectoryId: request.DirectoryId,
				Recursive: request.Recursive,
				TargetEntryIds: seedIds,
				ResolvedVersionIds: versionIds,
				ModifiedLocalPaths: [],
				BlockedPaths: [],
				EstimatedBytes: estimatedBytes ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<GetLatestPlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<GetLatestPlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<DownloadOutcomeDto>> ExecuteGetLatestAsync(
		ExecuteGetLatestCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			IReadOnlyList<int> seedIds = await ResolveTargetEntryIdsAsync(
				command.EntryIds, command.DirectoryId, command.Recursive, withDeleted: false, ct ).ConfigureAwait( false );
			if( seedIds.Count == 0 )
				return PdmResult<DownloadOutcomeDto>.Success( new DownloadOutcomeDto( 0, 0, 0, 0, false, [] ) );

			if( command.ExpectedPlanDigest is { Length: > 0 } expected )
			{
				PdmResult<GetLatestPlanDto> check = await PlanGetLatestAsync(
					new PlanGetLatestRequest( command.DirectoryId, command.EntryIds, command.Recursive, command.OverwriteLocalModified ), ct )
					.ConfigureAwait( false );
				if( !check.IsSuccess )
					return PdmResult<DownloadOutcomeDto>.Failure( check.Error! );
				if( !string.Equals( check.Value!.PlanDigest, expected, StringComparison.Ordinal ) )
					return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.Conflict, "Workspace or remote state changed since planning." );
			}

			IOperationReporter opReporter = CreateReporter( "pdm.execute_get_latest", "Get Latest", progress, pause );
			OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> res = await RunDownloadOpWithReporterAsync(
				opReporter, "Get Latest", "Get Latest", DownloadResumeKind.GetLatest, "Get Latest",
				seedIds, null, null, true,
				( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( seedIds, null, "Get Latest", getCheckpoint, ctx ),
				pause, ct ).ConfigureAwait( false );

			bool hasResume = GetResumableDownload() is not null;
			return res.Completed && res.Value.Succeeded
				? PdmResult<DownloadOutcomeDto>.Success( new DownloadOutcomeDto( res.Value.ExpandedIds?.Count ?? seedIds.Count, 0, 0, 0, hasResume, [] ) )
				: PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.PartialFailure, "Get Latest did not complete cleanly." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<CheckoutPlanDto>> PlanCheckoutAsync(
		PlanCheckoutRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		try
		{
			IReadOnlyList<int> seedIds = await ResolveTargetEntryIdsAsync(
				request.EntryIds, request.DirectoryId, request.Recursive, withDeleted: false, ct ).ConfigureAwait( false );
			if( seedIds.Count == 0 )
				return PdmResult<CheckoutPlanDto>.Success( new CheckoutPlanDto( PdmPlanDigest.Compute( "checkout" ), [], [], [], [], [] ) );

			CheckoutPlan legacy = await PlanCheckoutAsync( seedIds, checkout: true, request.IncludeDependencies, ct ).ConfigureAwait( false );
			int me = OdooDefaults.Instance.OdooId;
			int[] combined = [ .. legacy.SelectedEntryIds, .. legacy.DependencyEntryIds ];
			Result<List<HpEntry>> entriesResult = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
				combined, null, new( Excluded: OpCheckout.HeavyEntryFields ), ct ).ConfigureAwait( false );
			int[] checkedOutOther = entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries
				? [ .. entries.Where( e => e.checkout_user?.id is int uid and > 0 && uid != me && e.id is int ).Select( e => e.id!.Value ) ]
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
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<CheckoutPlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<CheckoutPlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<CheckoutOutcomeDto>> ExecuteCheckoutAsync(
		ExecuteCheckoutCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			IReadOnlyList<int> seedIds = await ResolveTargetEntryIdsAsync(
				command.EntryIds, command.DirectoryId, command.Recursive, withDeleted: false, ct ).ConfigureAwait( false );
			if( seedIds.Count == 0 )
				return PdmResult<CheckoutOutcomeDto>.Success( new CheckoutOutcomeDto( [], 0, 0, 0 ) );

			using IDisposable operationLease = _operationLock.AcquireOrThrow( "Checkout" );
			IReadOnlyList<int>? expanded = null;
			if( command.DownloadLatestFirst )
			{
				IOperationReporter dlReporter = CreateReporter( "pdm.execute_checkout", "Checkout & Get Latest", progress, pause );
				OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> dl = await RunDownloadOpWithReporterAsync(
					dlReporter, "Checkout", "Get Latest", DownloadResumeKind.CheckoutLatest, "Checkout & Get Latest",
					seedIds, seedIds, null, true,
					( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( seedIds, null, "Get Latest", getCheckpoint, ctx ),
					pause, ct ).ConfigureAwait( false );
				expanded = dl.Completed && dl.Value.Succeeded ? dl.Value.ExpandedIds : null;
				if( expanded is null )
					return PdmResult<CheckoutOutcomeDto>.Failure( PdmErrorCode.PartialFailure, "Pre-checkout download failed." );
			}

			IOperationReporter coReporter = CreateReporter( "pdm.execute_checkout", "Checkout Files", progress, pause );
			OpRunResult<UnCheckoutSummary> co = await OpRunner.RunFuncAsync(
				ctx => OpCheckout.RunWorkflowAsync(
					seedIds, checkout: true, command.IncludeDependencies, revertLocalChanges: false,
					command.IncludeDependencies ? expanded : seedIds, "Checkout Files", ctx ),
				new OpContext( coReporter, coReporter.Log, localFiles, _operationLock, pause ),
				new OpRunOptions( "Checkout", "Checkout Files", SuspendWatcher: true ),
				ct ).ConfigureAwait( false );

			IReadOnlyList<int> targetIds = command.IncludeDependencies && expanded is { Count: > 0 } ? expanded : seedIds;
			return co.Completed
				? PdmResult<CheckoutOutcomeDto>.Success( new CheckoutOutcomeDto( targetIds, expanded?.Count ?? 0, 0, 0 ) )
				: PdmResult<CheckoutOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Checkout did not complete." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<CheckoutOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<CheckoutOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<CheckoutOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<UnCheckoutPlanDto>> PlanUnCheckoutAsync(
		PlanUnCheckoutRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		try
		{
			CheckoutPlan legacy = await PlanCheckoutAsync(
				request.EntryIds, checkout: false, request.IncludeDependencies, ct ).ConfigureAwait( false );
			string digest = PdmPlanDigest.Compute( "uncheckout", legacy.SelectedEntryIds, legacy.DependencyEntryIds, legacy.ModifiedLocalPaths );
			return PdmResult<UnCheckoutPlanDto>.Success( new UnCheckoutPlanDto(
				digest, legacy.SelectedEntryIds, legacy.DependencyEntryIds, legacy.ModifiedLocalPaths ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<UnCheckoutPlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<UnCheckoutPlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<UnCheckoutOutcomeDto>> ExecuteUnCheckoutAsync(
		ExecuteUnCheckoutCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			if( command.EntryIds.Count == 0 )
				return PdmResult<UnCheckoutOutcomeDto>.Success( new UnCheckoutOutcomeDto( [], 0, 0 ) );

			IOperationReporter opReporter = CreateReporter( "pdm.execute_uncheckout", "Undo Checkout", progress );
			OpRunResult<UnCheckoutSummary> res = await OpRunner.RunFuncAsync(
				ctx => OpCheckout.RunWorkflowAsync(
					command.EntryIds, checkout: false, command.IncludeDependencies, command.RevertLocalChanges,
					preExpandedIds: null, "UnCheckout Files", ctx ),
				new OpContext( opReporter, opReporter.Log, localFiles, _operationLock ),
				new OpRunOptions( "Undo Checkout", "UnCheckout Files", SuspendWatcher: true ),
				ct ).ConfigureAwait( false );

			return res.Completed
				? PdmResult<UnCheckoutOutcomeDto>.Success( new UnCheckoutOutcomeDto(
					command.EntryIds,
					command.RevertLocalChanges ? res.Value.ReleasedCount : 0,
					res.Value.KeptModifiedCount ) )
				: PdmResult<UnCheckoutOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Undo checkout did not complete." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<UnCheckoutOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<UnCheckoutOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<UnCheckoutOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<CommitPlanDto>> PlanCommitAsync(
		PlanCommitRequest request, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		_ = progress;
		try
		{
			var (files, broken, rejected) = await ResolveCommitCandidatesAsync(
				request.LocalPaths, request.EntryIds, ct ).ConfigureAwait( false );
			string[] localPaths = [ .. files.Select( f => f.FullPath ?? f.Name ?? "" ).Where( static s => s.Length > 0 ) ];
			int[] entryIds = [ .. files.Where( static f => f.HpEntryId is > 0 ).Select( static f => f.HpEntryId!.Value ) ];
			string[] brokenPaths = [ .. broken.Select( static b => b.FullPath ?? "" ).Where( static s => s.Length > 0 ) ];
			long estimatedBytes = files.Sum( static f => f.FileSize ?? 0L );
			string digest = PdmPlanDigest.Compute( "commit", entryIds, null, localPaths );
			return PdmResult<CommitPlanDto>.Success( new CommitPlanDto(
				digest, localPaths, entryIds, brokenPaths, rejected, estimatedBytes ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<CommitPlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<CommitPlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<CommitOutcomeDto>> ExecuteCommitAsync(
		ExecuteCommitCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			var (files, broken, _) = await ResolveCommitCandidatesAsync(
				command.LocalPaths, command.EntryIds, ct ).ConfigureAwait( false );
			if( broken.Count > 0 && !command.SkipBrokenDependencies )
			{
				List<PdmItemError> itemErrors = [ .. broken.Select( static b =>
					new PdmItemError( b.FullPath ?? "", PdmErrorCode.ValidationFailed, $"Broken dependency: {b.Reason}", b.FullPath ) ) ];
				return PdmResult<CommitOutcomeDto>.Failure( new PdmError(
					PdmErrorCode.ValidationFailed,
					"Commit aborted because one or more SolidWorks dependencies could not be resolved.",
					ItemErrors: itemErrors ) );
			}
			if( files.Count == 0 )
				return PdmResult<CommitOutcomeDto>.Success( new CommitOutcomeDto( 0, 0, 0, 0, 0, [] ) );

			IOperationReporter opReporter = CreateReporter( "pdm.execute_commit", "Commit Files", progress, pause );
			TaskCompletionSource commitDone = new( TaskCreationOptions.RunContinuationsAsynchronously );
			lock( _stateGate )
			{
				_activeCommitCount++;
				_activeCommitTask = commitDone.Task;
			}

			OpRunResult<bool> res = await OpRunner.RunFuncAsync(
				ctx => OpCommit.RunWorkflowAsync( files, ctx ),
				new OpContext( opReporter, opReporter.Log, localFiles, _operationLock, pause ),
				new OpRunOptions(
					OperationName: "Commit", Caption: "Commit Files", CanPause: true, SuspendWatcher: true,
					FinallyAction: () =>
					{
						commitDone.TrySetResult();
						lock( _stateGate )
						{
							_activeCommitCount--;
							if( ReferenceEquals( _activeCommitTask, commitDone.Task ) )
								_activeCommitTask = null;
						}
					} ),
				ct ).ConfigureAwait( false );

			string[] paths = [ .. files.Select( static f => f.FullPath ?? f.Name ?? "" ).Where( static s => s.Length > 0 ) ];
			return res.Completed && res.Value
				? PdmResult<CommitOutcomeDto>.Success( new CommitOutcomeDto( 0, files.Count, 0, 0, files.Sum( static f => f.FileSize ?? 0 ), paths ) )
				: PdmResult<CommitOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Commit did not succeed." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<CommitOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<CommitOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<CommitOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public Task<PdmResult<DeletePlanDto>> PlanLogicalDeleteAsync(
		PlanLogicalDeleteRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		int[] targets = [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ];
		string digest = PdmPlanDigest.Compute( "logical_delete", targets );
		return Task.FromResult( PdmResult<DeletePlanDto>.Success( new DeletePlanDto( digest, targets, [], IsPermanent: false ) ) );
	}

	public async Task<PdmResult<DeleteOutcomeDto>> ExecuteLogicalDeleteAsync(
		ExecuteLogicalDeleteCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			int[] targets = [ .. command.EntryIds.Where( static id => id > 0 ).Distinct() ];
			if( targets.Length == 0 )
				return PdmResult<DeleteOutcomeDto>.Success( new DeleteOutcomeDto( [], 0, IsPermanent: false ) );

			IOperationReporter opReporter = CreateReporter( "pdm.execute_logical_delete", "Logically Delete Files", progress );
			OpRunResult<bool> res = await OpRunner.RunFuncAsync(
				ctx => OpDelete.SetDeletedByIdsAsync( targets, deleted: true, ctx ),
				new OpContext( opReporter, opReporter.Log, localFiles, _operationLock ),
				new OpRunOptions( "Delete", "Logically Delete Files" ),
				ct ).ConfigureAwait( false );

			return res.Completed
				? PdmResult<DeleteOutcomeDto>.Success( new DeleteOutcomeDto( targets, 0, IsPermanent: false ) )
				: PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Logical delete did not complete." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<RestorePlanDto>> PlanRestoreDeletedAsync(
		PlanRestoreRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		try
		{
			IReadOnlyList<int> targets = request.EntryIds is { Count: > 0 }
				? [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ]
				: request.DirectoryId is int dirId && dirId > 0
					? await GetDirectoryEntryIdsAsync( dirId, request.Recursive, withDeleted: true, ct ).ConfigureAwait( false )
					: [];
			string digest = PdmPlanDigest.Compute( "restore_deleted", targets );
			return PdmResult<RestorePlanDto>.Success( new RestorePlanDto( digest, targets, request.DirectoryId, request.Recursive ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<RestorePlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<RestorePlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<RestoreOutcomeDto>> ExecuteRestoreDeletedAsync(
		ExecuteRestoreCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			IOperationReporter opReporter = CreateReporter( "pdm.execute_restore_deleted", "Restore Deleted Files", progress );
			OpRunResult<bool> res;
			if( command.DirectoryId is int dirId && dirId > 0 )
			{
				res = await OpRunner.RunFuncAsync(
					ctx => OpDelete.RestoreDirectoryAsync( dirId, command.Recursive, ctx ),
					new OpContext( opReporter, opReporter.Log, localFiles, _operationLock ),
					new OpRunOptions( "Restore", "Logically UnDelete Files" ),
					ct ).ConfigureAwait( false );
				return res.Completed
					? PdmResult<RestoreOutcomeDto>.Success( new RestoreOutcomeDto( command.EntryIds ?? [], 0 ) )
					: PdmResult<RestoreOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Restore failed." );
			}

			int[] targets = [ .. ( command.EntryIds ?? [] ).Where( static id => id > 0 ).Distinct() ];
			if( targets.Length == 0 )
				return PdmResult<RestoreOutcomeDto>.Success( new RestoreOutcomeDto( [], 0 ) );
			res = await OpRunner.RunFuncAsync(
				ctx => OpDelete.SetDeletedByIdsAsync( targets, deleted: false, ctx ),
				new OpContext( opReporter, opReporter.Log, localFiles, _operationLock ),
				new OpRunOptions( "Restore", "Logically UnDelete Files" ),
				ct ).ConfigureAwait( false );
			return res.Completed
				? PdmResult<RestoreOutcomeDto>.Success( new RestoreOutcomeDto( targets, 0 ) )
				: PdmResult<RestoreOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Restore failed." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<RestoreOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<RestoreOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<RestoreOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<PermanentDeletePlanDto>> PlanPermanentDeleteAsync(
		PlanPermanentDeleteRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		try
		{
			int[] targets = [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ];
			bool isAdmin = await IsCurrentUserPdmAdminAsync( ct ).ConfigureAwait( false );
			string digest = PdmPlanDigest.Compute( "permanent_delete", targets );
			return PdmResult<PermanentDeletePlanDto>.Success( new PermanentDeletePlanDto(
				digest, targets, RequiresAdmin: true, CurrentUserIsAdmin: isAdmin ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<PermanentDeletePlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<PermanentDeletePlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<DeleteOutcomeDto>> ExecutePermanentDeleteAsync(
		ExecutePermanentDeleteCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		if( !command.ConfirmPermanentDeletion )
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.ValidationFailed, "Permanent deletion requires explicit confirmation." );

		int[] targets = [ .. command.EntryIds.Where( static id => id > 0 ).Distinct() ];
		if( targets.Length == 0 )
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "At least one positive entry ID is required." );

		string expectedDigest = PdmPlanDigest.Compute( "permanent_delete", targets );
		bool requireToken = sessionContext?.Policy.RequirePlanConfirmationToken ?? false;
		if( requireToken && string.IsNullOrWhiteSpace( command.ExpectedPlanDigest ) )
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.PreconditionFailed, "Policy requires ExpectedPlanDigest from PlanPermanentDeleteAsync." );
		if( !string.IsNullOrWhiteSpace( command.ExpectedPlanDigest )
			&& !string.Equals( command.ExpectedPlanDigest, expectedDigest, StringComparison.Ordinal ) )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.Conflict, "ExpectedPlanDigest does not match current deletion targets." );
		}

		try
		{
			if( !await IsCurrentUserPdmAdminAsync( ct ).ConfigureAwait( false ) )
				return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.Forbidden, "Permanent deletion requires PDM admin privileges." );

			IOperationReporter opReporter = CreateReporter( "pdm.execute_permanent_delete", "Permanently Delete Files", progress );
			OpRunResult<bool> res = await OpRunner.RunFuncAsync(
				ctx => OpDelete.PermanentDeleteEntry( targets, ctx.Log, ctx.Token ),
				new OpContext( opReporter, opReporter.Log, localFiles, _operationLock ),
				new OpRunOptions( "Permanent Delete", "Permanently Delete Files" ),
				ct ).ConfigureAwait( false );

			return res.Completed && res.Value
				? PdmResult<DeleteOutcomeDto>.Success( new DeleteOutcomeDto( targets, 0, IsPermanent: true ) )
				: PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.UpstreamError, "Permanent delete refused or failed." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<DeleteOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<VersionDownloadPlanDto>> PlanVersionDownloadAsync(
		PlanVersionDownloadRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		try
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
			foreach( HpVersion v in versions )
			{
				if( v.file_size is > 0 and int sz )
					estimatedBytes += sz;
				string? dest = request.Target == DownloadTargetKind.TempFolder
					? ( v.name is { Length: > 0 } vn && PwaPaths.IsSingleSafeFileName( vn )
						? Path.Combine( PdmConstants.TemporaryPath, v.id?.ToString() ?? "0", vn ) : null )
					: PwaPaths.ToAbsolute( v.windows_complete_name );
				if( dest is not null )
				{
					targetPaths.Add( dest );
					if( File.Exists( dest ) )
						conflicts.Add( dest );
				}
			}

			string digest = PdmPlanDigest.Compute( "version_download", positiveIds, resolvedIds, targetPaths );
			return PdmResult<VersionDownloadPlanDto>.Success( new VersionDownloadPlanDto(
				digest, resolvedIds, request.Target, targetPaths, conflicts, estimatedBytes ) );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<VersionDownloadPlanDto>.Failure( PdmErrorCode.Cancelled, "Planning cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<VersionDownloadPlanDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<DownloadOutcomeDto>> ExecuteDownloadVersionsAsync(
		ExecuteDownloadVersionsCommand command,
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		int[] requestedIds = DownloadCheckpointTracker.PositiveIds( command.VersionIds );
		if( requestedIds.Length == 0 )
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "At least one version ID is required." );

		try
		{
			if( command.Target == DownloadTargetKind.TempFolder )
			{
				using IDisposable operationLease = _operationLock.AcquireOrThrow( "Download Versions" );
				HpVersion[] versions = await OdooVersionQueries.FetchVersionsChunkedAsync(
					requestedIds, OpDownload.LatestVersionIncludedFields, pause: pause, token: ct ).ConfigureAwait( false );
				int downloaded = 0;
				int skipped = 0;
				long totalBytes = 0;
				List<int> failedIds = [];
				foreach( HpVersion v in versions )
				{
					ct.ThrowIfCancellationRequested();
					if( v.id is not int vid || !PwaPaths.IsSingleSafeFileName( v.name ) )
					{
						if( v.id is int fid )
							failedIds.Add( fid );
						continue;
					}
					string destDir = Path.Combine( PdmConstants.TemporaryPath, vid.ToString() );
					string destPath = Path.Combine( destDir, v.name );
					if( File.Exists( destPath ) )
					{
						if( command.ConflictResolution == FileConflictResolution.Skip )
						{
							skipped++;
							continue;
						}
						if( command.ConflictResolution == FileConflictResolution.Fail )
						{
							return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.Conflict, $"Target file already exists: {destPath}" );
						}
					}
					Directory.CreateDirectory( destDir );
					v.WinPathway = destDir;
					bool ok = await v.DownloadFileAsync( destDir, ct ).ConfigureAwait( false );
					if( ok )
					{
						downloaded++;
						totalBytes += v.file_size ?? 0;
					}
					else
					{
						failedIds.Add( vid );
					}
				}
				DownloadOutcomeDto outcome = new( downloaded, skipped, failedIds.Count, totalBytes, false, failedIds );
				return failedIds.Count == 0
					? PdmResult<DownloadOutcomeDto>.Success( outcome )
					: PdmResult<DownloadOutcomeDto>.Partial( outcome, new PdmError( PdmErrorCode.PartialFailure, "Some versions failed to download." ) );
			}

			IOperationReporter opReporter = CreateReporter( "pdm.execute_download_versions", "Download Versions", progress, pause );
			OpRunResult<IReadOnlyList<int>> res = await RunDownloadOpWithReporterAsync(
				opReporter, "Download Versions", "Download Versions", DownloadResumeKind.DownloadVersions, "Download Versions",
				null, null,
				new DownloadResumeState { TotalCount = requestedIds.Length, RemainingVersionIds = requestedIds },
				true,
				( ctx, getCheckpoint ) => OpDownload.RunVersionsAsync( requestedIds, getCheckpoint, ctx ),
				pause, ct ).ConfigureAwait( false );

			int[] failed = [ .. ( res.Value ?? [] ) ];
			DownloadOutcomeDto workingOutcome = new( Math.Max( 0, requestedIds.Length - failed.Length ), 0, failed.Length, 0, GetResumableDownload() is not null, failed );
			return res.Completed && failed.Length == 0
				? PdmResult<DownloadOutcomeDto>.Success( workingOutcome )
				: PdmResult<DownloadOutcomeDto>.Partial( workingOutcome, new PdmError( PdmErrorCode.PartialFailure, "Some versions failed to download." ) );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<PreviewUploadOutcomeDto>> UploadPreviewImageAsync(
		UploadPreviewImageCommand command, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		if( command.VersionId <= 0 )
		{
			_operationLock.ThrowIfLockedByOther( "Upload Preview Image" );
			return PdmResult<PreviewUploadOutcomeDto>.Failure(
				PdmErrorCode.InvalidInput, "Select a committed file version before uploading a preview image." );
		}
		ct.ThrowIfCancellationRequested();

		try
		{
			using IDisposable operationLease = _operationLock.AcquireOrThrow( "Upload Preview Image" );
			byte[]? bytes = command.ImageBytes;
			if( bytes is null or { Length: 0 } && !string.IsNullOrWhiteSpace( command.LocalImagePath ) )
			{
				if( !File.Exists( command.LocalImagePath ) )
					return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.NotFound, $"Preview image file not found: {command.LocalImagePath}" );
				bytes = await File.ReadAllBytesAsync( command.LocalImagePath, ct ).ConfigureAwait( false );
			}
			if( bytes is null )
				return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "Preview image bytes or file path must be supplied." );

			string? validationError = await Task.Run( () =>
			{
				ct.ThrowIfCancellationRequested();
				return PreviewImageValidator.Validate( bytes );
			}, ct ).ConfigureAwait( false );
			if( validationError is not null )
				return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.ValidationFailed, validationError );

			string base64 = Convert.ToBase64String( bytes );
			Dictionary<string, object?> values = new() { [ nameof( HpVersion.preview_image ) ] = base64 };
			Result<bool> writeRes = await OdooRpc.WriteAsync( HpVersion.ModelName, [ command.VersionId ], values, token: ct ).ConfigureAwait( false );
			return writeRes.Ok && writeRes.Value
				? PdmResult<PreviewUploadOutcomeDto>.Success( new PreviewUploadOutcomeDto( command.VersionId, Uploaded: true, ByteLength: bytes.Length ) )
				: PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.UpstreamError, writeRes.Error ?? "Could not upload preview image." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<PreviewUploadOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<PreviewUploadOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public Task<PdmResult<LocalDeletePlanDto>> PlanLocalDeleteAsync(
		PlanLocalDeleteRequest request, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ct.ThrowIfCancellationRequested();
		List<string> valid = [];
		List<string> rejected = [];
		foreach( string raw in request.LocalPaths )
		{
			if( !string.IsNullOrWhiteSpace( raw ) && PwaPaths.IsInside( raw ) )
				valid.Add( PwaPaths.TryFullPath( raw ) );
			else if( !string.IsNullOrWhiteSpace( raw ) )
				rejected.Add( raw );
		}
		string digest = PdmPlanDigest.Compute( "local_delete", pathsOrStates: valid );
		return Task.FromResult( PdmResult<LocalDeletePlanDto>.Success( new LocalDeletePlanDto( digest, valid, rejected ) ) );
	}

	public async Task<PdmResult<LocalDeleteOutcomeDto>> ExecuteLocalDeleteAsync(
		ExecuteLocalDeleteCommand command, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( command );
		ct.ThrowIfCancellationRequested();
		try
		{
			PdmResult<LocalDeletePlanDto> planRes = await PlanLocalDeleteAsync( new PlanLocalDeleteRequest( command.LocalPaths ), ct ).ConfigureAwait( false );
			if( !planRes.IsSuccess )
				return PdmResult<LocalDeleteOutcomeDto>.Failure( planRes.Error! );
			LocalDeletePlanDto plan = planRes.Value!;
			if( plan.RejectedPaths.Count > 0 && plan.ValidVaultPaths.Count == 0 )
				return PdmResult<LocalDeleteOutcomeDto>.Failure( PdmErrorCode.InvalidInput, "Refused to delete paths outside the local vault root." );

			using IDisposable operationLease = _operationLock.AcquireOrThrow( "Local Delete" );
			using IDisposable? watcherPause = localFiles?.Suspend();
			List<string> deleted = [];
			List<PdmItemError> itemErrors = [];
			await Task.Run( () =>
			{
				foreach( string path in plan.ValidVaultPaths )
				{
					ct.ThrowIfCancellationRequested();
					try
					{
						if( File.Exists( path ) )
						{
							FileOps.ClearReadOnlyIfPresent( path );
							File.Delete( path );
							deleted.Add( path );
						}
						else if( Directory.Exists( path ) )
						{
							FileOps.ClearReadOnlyRecursive( path );
							Directory.Delete( path, recursive: true );
							deleted.Add( path );
						}
					}
					catch( Exception ex )
					{
						itemErrors.Add( new PdmItemError( path, PdmErrorCode.IoError, ex.Message, Path.GetFileName( path ) ) );
					}
				}
			}, ct ).ConfigureAwait( false );

			LocalDeleteOutcomeDto outcome = new( deleted, itemErrors.Count, itemErrors.Count > 0 ? itemErrors : null );
			return itemErrors.Count == 0
				? PdmResult<LocalDeleteOutcomeDto>.Success( outcome )
				: PdmResult<LocalDeleteOutcomeDto>.Partial( outcome, new PdmError( PdmErrorCode.PartialFailure, "Some local files could not be deleted.", ItemErrors: itemErrors ) );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<LocalDeleteOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<LocalDeleteOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<LocalDeleteOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public async Task<PdmResult<DownloadOutcomeDto>> ExecuteResumeDownloadAsync(
		IProgress<PdmProgressEvent>? progress = null,
		OperationPauseController? pause = null,
		CancellationToken ct = default )
	{
		ct.ThrowIfCancellationRequested();
		if( GetResumableDownload() is not { HasRemainingWork: true } saved )
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.PreconditionFailed, "No resumable download state is stored." );

		try
		{
			IOperationReporter opReporter = CreateReporter( "pdm.execute_resume_download", "Resume Download", progress, pause );
			OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> res = await RunDownloadOpWithReporterAsync(
				opReporter, "Resume Download", saved.Label, saved.OperationKind, saved.Label,
				saved.PendingEntryIds, saved.CheckoutEntryIds, saved, false,
				( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( null, saved, saved.Label, getCheckpoint, ctx ),
				pause, ct ).ConfigureAwait( false );

			if( res.Completed && res.Value.Succeeded && saved.CheckoutEntryIds.Length > 0 )
			{
				OpRunResult<UnCheckoutSummary> co = await OpRunner.RunFuncAsync(
					ctx => OpCheckout.RunWorkflowAsync( saved.CheckoutEntryIds, true, true, false, null, "Checkout Files", ctx ),
					new OpContext( opReporter, opReporter.Log, localFiles, _operationLock, pause ),
					new OpRunOptions( "Checkout", "Checkout Files", SuspendWatcher: true ),
					ct ).ConfigureAwait( false );
				_ = co;
			}

			return res.Completed && res.Value.Succeeded
				? PdmResult<DownloadOutcomeDto>.Success( new DownloadOutcomeDto( saved.RemainingVersionIds.Length, saved.SkippedCount, 0, saved.DownloadedBytes, GetResumableDownload() is not null, [] ) )
				: PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.PartialFailure, "Resume download did not complete." );
		}
		catch( PdmOperationInProgressException ex )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.OperationInProgress, ex.Message );
		}
		catch( OperationCanceledException ) when( ct.IsCancellationRequested )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( PdmErrorCode.Cancelled, "Operation cancelled." );
		}
		catch( Exception ex )
		{
			return PdmResult<DownloadOutcomeDto>.Failure( ClassifyWorkflowException( ex, ct ) );
		}
	}

	public Task<PdmResult> ClearResumableDownloadAsync( CancellationToken ct = default )
	{
		ct.ThrowIfCancellationRequested();
		try
		{
			ClearResumableDownload();
			return Task.FromResult( PdmResult.Success() );
		}
		catch( PdmOperationInProgressException ex )
		{
			return Task.FromResult( PdmResult.Failure( PdmErrorCode.OperationInProgress, ex.Message ) );
		}
	}

	// =========================================================================
	// Legacy Methods Preserved During Phase-1 Migration
	// =========================================================================

	public async Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync(
		int directoryId, bool withSubdirectories, bool withDeleted = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		Result<IReadOnlyList<int>> ids = await HpDirectory
			.GetDirectoryEntryIDsAsync( directoryId, withSubdirectories, withDeleted, token ).ConfigureAwait( false );
		if( !ids.Ok )
			_reporter.Log( StatusMessage.ERROR, $"Could not list the directory's entries: {ids.Error}" );
		return ids.ValueOr( [] );
	}

	public async Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		Result<bool> res = await OdooRpc.ExecuteAsync<bool>(
			"res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: token ).ConfigureAwait( false );
		return res.ValueOr( false );
	}

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => LogicalDeleteAsync( entryIds, CancellationToken.None );

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		return HasItemsOrThrowIfLocked( entryIds, "Delete" )
			? OpRunner.RunFuncAsync( ctx => OpDelete.SetDeletedByIdsAsync( entryIds, deleted: true, ctx ),
				CreateOpContext(), new OpRunOptions( "Delete", "Logically Delete Files" ), externalToken )
			: Task.CompletedTask;
	}

	public Task RestoreDeletedInDirectoryAsync(
		int directoryId, bool withSubdirectories = false, CancellationToken externalToken = default )
		=> OpRunner.RunFuncAsync( ctx => OpDelete.RestoreDirectoryAsync( directoryId, withSubdirectories, ctx ),
			CreateOpContext(), new OpRunOptions( "Restore", "Logically UnDelete Files" ), externalToken );

	public async Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( !HasItemsOrThrowIfLocked( entryIds, "Permanent Delete" ) )
			return false;
		OpRunResult<bool> result = await OpRunner.RunFuncAsync(
			ctx => OpDelete.PermanentDeleteEntry( entryIds, ctx.Log, ctx.Token ),
			CreateOpContext(), new OpRunOptions( "Permanent Delete", "Permanently Delete Files" ), externalToken )
			.ConfigureAwait( false );
		if( result.Completed && result.Value )
			_reporter.Log( StatusMessage.SUCCESS, "Completed permanent delete" );
		return result.Completed && result.Value;
	}

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => CheckoutAsync( entryIds, false, token );

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies = false, CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, true, includeDependencies, false, null, token );

	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds )
		=> CheckoutLatestAsync( entryIds, false, CancellationToken.None );
	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutLatestAsync( entryIds, false, token );

	public async Task CheckoutLatestAsync(
		IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( !HasItemsOrThrowIfLocked( entryIds, "Checkout" ) )
			return;
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Checkout" );
		IReadOnlyList<int>? expanded = await GetLatestCoreAsync(
			entryIds, DownloadResumeKind.CheckoutLatest, entryIds, token ).ConfigureAwait( false );
		if( expanded is { Count: > 0 } )
			await ChangeCheckoutAsync(
				entryIds, true, includeDependencies, false, includeDependencies ? expanded : entryIds, token )
				.ConfigureAwait( false );
	}

	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds )
		=> UnCheckoutAsync( entryIds, false, false, CancellationToken.None );
	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> UnCheckoutAsync( entryIds, false, false, token );

	public Task UnCheckoutAsync(
		IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false,
		CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, false, includeDependencies, revertLocalChanges, null, token );

	public async Task<CheckoutPlan> PlanCheckoutAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: 0 } )
			return new CheckoutPlan( [], [], [] );

		int[] selected = [ .. entryIds.Distinct() ];
		HashSet<int> selectedSet = [ .. selected ];
		IReadOnlyList<int> dependencyIds = includeDependencies
			? [ .. ( await OdooVersionQueries.ExpandWithDependenciesAsync( selected, _reporter.Log, token )
				.ConfigureAwait( false ) ).Where( id => !selectedSet.Contains( id ) ) ]
			: [];
		if( checkout )
			return new CheckoutPlan( selected, dependencyIds, [] );

		Result<List<HpEntry>> entriesResult = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
			[ .. selected, .. dependencyIds ],
			OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, OdooDefaults.Instance.OdooId ),
			new( Excluded: OpCheckout.HeavyEntryFields ), token ).ConfigureAwait( false );
		List<string> modifiedPaths = entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries
			? await OpCheckout.FindModifiedLocalPathsAsync( entries, token ).ConfigureAwait( false )
			: [];
		return new CheckoutPlan( selected, dependencyIds, modifiedPaths );
	}

	public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		List<HackFile> files = [ .. hackFiles ];
		if( !HasItemsOrThrowIfLocked( files, "Commit" ) )
			return Task.CompletedTask;

		TaskCompletionSource commitDone = new( TaskCreationOptions.RunContinuationsAsynchronously );
		lock( _stateGate )
		{
			_activeCommitCount++;
			_activeCommitTask = commitDone.Task;
		}

		return OpRunner.RunFuncAsync(
			ctx => OpCommit.RunWorkflowAsync( files, ctx ),
			CreateOpContext(),
			new OpRunOptions(
				OperationName: "Commit", Caption: "Commit Files", CanPause: true, SuspendWatcher: true,
				OnPauseChanged: MakePauseHandler(
					"Commit paused at a safe stopping point. Click Resume to continue (commits do not persist across app restarts).",
					"Resuming commit..." ),
				OnCancelledAsync: ext => NotifyIfUserCancelledAsync( ext, "Cancelled Commit" ),
				FinallyAction: () =>
				{
					commitDone.TrySetResult();
					lock( _stateGate )
					{
						_activeCommitCount--;
						if( ReferenceEquals( _activeCommitTask, commitDone.Task ) )
							_activeCommitTask = null;
					}
				} ),
			externalToken );
	}

	public async Task<HashSet<HackFile>> CollectCommitFilesAsync(
		IEnumerable<EntryRow> entries, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		EntryRow[] snapshot = [ .. entries ];
		bool restrictTypes = OdooDefaults.Instance?.Lookups.RestrictTypes is true;
		var (collected, broken) = await DependencyScanner.CollectEntryFilesAsync( snapshot, restrictTypes, token )
			.ConfigureAwait( false );
		if( broken is not { Count: > 0 } )
			return collected;
		LogBrokenDependencies( broken, StatusMessage.ERROR, "Commit Terminated" );
		return [];
	}

	public async Task<List<HackFile>> CollectFolderCommitFilesAsync(
		string folderPath, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		var (files, broken) = await DependencyScanner.GetFolderWithDependenciesAsync( folderPath, token )
			.ConfigureAwait( false );
		if( broken.Count > 0 )
			LogBrokenDependencies( broken, StatusMessage.WARNING,
				$"Skipped folder files with broken dependencies ({broken.Count} missing/invalid reference(s))." );
		return files;
	}

	public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => GetLatestAsync( entryIds, CancellationToken.None );

	public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken )
		=> GetLatestCoreAsync( entryIds, DownloadResumeKind.GetLatest, null, externalToken );

	public async Task<bool> ResumeDownloadAsync( CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		if( GetResumableDownload() is not { HasRemainingWork: true } saved )
		{
			_operationLock.ThrowIfLockedByOther( "Resume Download" );
			return false;
		}
		if( string.Equals( saved.OperationKind, DownloadResumeKind.DownloadVersions, StringComparison.Ordinal ) )
		{
			OpRunResult<IReadOnlyList<int>> verResult = await RunDownloadOpAsync(
				"Resume Download", "Resume Download", DownloadResumeKind.DownloadVersions, saved.Label,
				pendingEntryIds: null, checkoutEntryIds: null, saved, flushInitially: false,
				( ctx, getCheckpoint ) => OpDownload.RunVersionsAsync( saved.RemainingVersionIds, getCheckpoint, ctx ),
				externalToken ).ConfigureAwait( false );
			return verResult.Completed && verResult.Value is { Count: 0 };
		}

		bool hasCheckout = saved.CheckoutEntryIds.Length > 0;
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Resume Download" );
		OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> res = await RunDownloadOpAsync(
			operationName: null, "Resume Download", saved.OperationKind, saved.Label,
			saved.PendingEntryIds, saved.CheckoutEntryIds, saved, flushInitially: false,
			( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( null, saved, saved.Label, getCheckpoint, ctx ),
			externalToken ).ConfigureAwait( false );
		if( !res.Completed || !res.Value.Succeeded )
			return false;
		if( hasCheckout )
		{
			await ChangeCheckoutAsync(
				saved.CheckoutEntryIds, checkout: true, includeDependencies: true, revertLocalChanges: false,
				preExpandedIds: null, externalToken ).ConfigureAwait( false );
		}
		return true;
	}

	public async Task<VersionDownloadPlan?> PlanVersionDownloadAsync(
		int versionId, CancellationToken token = default )
	{
		if( versionId == 0 )
			return null;
		HpVersion? version = await HpVersion.GetRecordByIdAsync( versionId, HpVersion.UsualExcludedFields, token: token )
			.ConfigureAwait( false );
		if( version is null )
			return null;
		HpEntry? entry = version.entry_id?.id is int entryId
			? await HpEntry.GetRecordByIdAsync( entryId, token: token ).ConfigureAwait( false )
			: null;
		if( entry is not null && version.checkout_user?.id is null )
			version.IsEntryCheckedOutToCurrentUser =
				entry.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId;
		Result<IReadOnlyList<int>> deps = await OdooDependencyQueries.GetVersionListAsync( [ versionId ], token )
			.ConfigureAwait( false );
		if( !deps.Ok )
			_reporter.Log( StatusMessage.WARNING, $"Dependencies of version {versionId} could not be listed: {deps.Error}" );
		return new VersionDownloadPlan(
			version, entry?.latest_version_id == versionId, [ .. deps.ValueOr( [] ).Append( versionId ).Distinct() ] );
	}

	public async Task<IReadOnlyList<int>> DownloadVersionsAsync(
		IReadOnlyList<int> versionIds, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		int[] requestedIds = DownloadCheckpointTracker.PositiveIds( versionIds );
		if( !HasItemsOrThrowIfLocked( requestedIds, "Download Versions" ) )
			return [];

		OpRunResult<IReadOnlyList<int>> result = await RunDownloadOpAsync(
			"Download Versions", "Download Versions", DownloadResumeKind.DownloadVersions, "Download Versions",
			pendingEntryIds: null, checkoutEntryIds: null,
			new DownloadResumeState { TotalCount = requestedIds.Length, RemainingVersionIds = requestedIds },
			flushInitially: true,
			( ctx, getCheckpoint ) => OpDownload.RunVersionsAsync( requestedIds, getCheckpoint, ctx ),
			externalToken ).ConfigureAwait( false );
		return result.Completed ? result.Value ?? [] : [];
	}

	// =========================================================================
	// Helpers
	// =========================================================================

	private async Task<IReadOnlyList<int>> ResolveTargetEntryIdsAsync(
		IReadOnlyList<int>? entryIds, int? directoryId, bool recursive, bool withDeleted, CancellationToken ct )
	{
		if( entryIds is { Count: > 0 } )
			return [ .. entryIds.Where( static id => id > 0 ).Distinct() ];
		if( directoryId is int dirId && dirId > 0 )
			return await GetDirectoryEntryIdsAsync( dirId, recursive, withDeleted, ct ).ConfigureAwait( false );
		return [];
	}

	private async Task<(List<HackFile> Files, List<BrokenDependency> Broken, List<string> Rejected)> ResolveCommitCandidatesAsync(
		IReadOnlyList<string>? localPaths, IReadOnlyList<int>? entryIds, CancellationToken ct )
	{
		HashSet<HackFile> collected = [];
		List<BrokenDependency> broken = [];
		List<string> rejected = [];

		if( localPaths is { Count: > 0 } )
		{
			foreach( string path in localPaths )
			{
				ct.ThrowIfCancellationRequested();
				if( string.IsNullOrWhiteSpace( path ) || !PwaPaths.IsInside( path ) )
				{
					if( !string.IsNullOrWhiteSpace( path ) )
						rejected.Add( path );
					continue;
				}
				if( Directory.Exists( path ) )
				{
					var (folderFiles, folderBroken) = await DependencyScanner.GetFolderWithDependenciesAsync( path, ct ).ConfigureAwait( false );
					foreach( HackFile f in folderFiles )
						collected.Add( f );
					broken.AddRange( folderBroken );
				}
				else if( HackFile.GetFromPath( path ) is { Exists: true } hf )
				{
					var (ok, depFiles, depBroken) = await DependencyScanner.GetFileWithDependenciesAsync( hf, ct ).ConfigureAwait( false );
					if( !ok )
						broken.AddRange( depBroken );
					else
					{
						foreach( HackFile f in depFiles )
							collected.Add( f );
					}
				}
			}
		}

		if( entryIds is { Count: > 0 } )
		{
			Result<List<HpEntry>> entries = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
				entryIds, null, FieldSelection.Only( nameof( HpEntry.id ), nameof( HpEntry.windows_complete_name ) ), ct )
				.ConfigureAwait( false );
			if( entries.Ok && entries.Value is { Count: > 0 } rows )
			{
				foreach( HpEntry e in rows )
				{
					string? local = PwaPaths.ToAbsolute( e.windows_complete_name );
					if( local is not null && HackFile.GetFromPath( local ) is { Exists: true } hf )
					{
						var (ok, depFiles, depBroken) = await DependencyScanner.GetFileWithDependenciesAsync( hf, ct ).ConfigureAwait( false );
						if( !ok )
							broken.AddRange( depBroken );
						else
						{
							foreach( HackFile f in depFiles )
								collected.Add( f );
						}
					}
				}
			}
		}

		return ( [ .. collected ], broken, rejected );
	}

	private IOperationReporter CreateReporter(
		string operationName, string caption, IProgress<PdmProgressEvent>? progress, OperationPauseController? pause = null )
	{
		_ = caption;
		return progress is not null
			? new ProgressOperationReporter( Guid.NewGuid().ToString( "N" ), operationName, progress, pause )
			: _reporter;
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

	private OpContext CreateOpContext( IPdmOperationLock? opLock = null )
		=> new( _reporter, _reporter.Log, localFiles, opLock ?? _operationLock );

	private bool HasItemsOrThrowIfLocked<T>( IReadOnlyList<T>? items, string operationName )
	{
		if( items is { Count: > 0 } )
			return true;
		_operationLock.ThrowIfLockedByOther( operationName );
		return false;
	}

	private Task NotifyIfUserCancelledAsync( CancellationToken externalToken, string message )
		=> externalToken.IsCancellationRequested ? Task.CompletedTask : _reporter.NotifyAsync( message );

	private Action<OperationPauseState> MakePauseHandler(
		string pausedMessage, string resumingMessage, Action? onPaused = null, IOperationReporter? targetReporter = null )
	{
		IOperationReporter sink = targetReporter ?? _reporter;
		return state =>
		{
			if( state == OperationPauseState.Paused )
			{
				onPaused?.Invoke();
				sink.Log( StatusMessage.INFO, pausedMessage );
			}
			else if( state == OperationPauseState.Running )
			{
				sink.Log( StatusMessage.INFO, resumingMessage );
			}
		};
	}

	private void LogBrokenDependencies(
		IReadOnlyList<BrokenDependency> broken, StatusMessage summaryLevel, string summaryMessage )
	{
		foreach( BrokenDependency b in broken )
			_reporter.Log( StatusMessage.ERROR, $"({b.Reason}) file: {b.FullPath}" );
		_reporter.Log( summaryLevel, summaryMessage );
	}

	private Task ChangeCheckoutAsync(
		IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies,
		bool revertLocalChanges, IReadOnlyList<int>? preExpandedIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		string opName = checkout ? "Checkout" : "Undo Checkout";
		if( !HasItemsOrThrowIfLocked( entryIds, opName ) )
			return Task.CompletedTask;

		string opTitle = checkout ? "Checkout Files" : "UnCheckout Files";
		return OpRunner.RunFuncAsync(
			ctx => OpCheckout.RunWorkflowAsync(
				entryIds, checkout, includeDependencies, revertLocalChanges, preExpandedIds, opTitle, ctx ),
			CreateOpContext(),
			new OpRunOptions( opName, opTitle, SuspendWatcher: true,
				OnCancelledAsync: ext => NotifyIfUserCancelledAsync(
					ext, checkout ? "Cancelled Checkout" : "Cancelled UnCheckout" ) ),
			externalToken );
	}

	private async Task<IReadOnlyList<int>?> GetLatestCoreAsync(
		IReadOnlyList<int> entryIds, string resumeKind, IReadOnlyList<int>? checkoutEntryIds,
		CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		bool isCheckoutLatest = resumeKind == DownloadResumeKind.CheckoutLatest;
		string lockName = isCheckoutLatest ? "Checkout" : "Get Latest";
		if( !HasItemsOrThrowIfLocked( entryIds, lockName ) )
			return null;

		string label = isCheckoutLatest ? "Checkout & Get Latest" : "Get Latest";
		OpRunResult<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> result = await RunDownloadOpAsync(
			lockName, "Get Latest", resumeKind, label, entryIds, checkoutEntryIds,
			existingState: null, flushInitially: true,
			( ctx, getCheckpoint ) => OpDownload.RunLatestAsync( entryIds, null, "Get Latest", getCheckpoint, ctx ),
			externalToken ).ConfigureAwait( false );
		return result.Completed && result.Value.Succeeded ? result.Value.ExpandedIds : null;
	}

	private Task<OpRunResult<TRes>> RunDownloadOpAsync<TRes>(
		string? operationName, string caption, string resumeKind, string label,
		IEnumerable<int>? pendingEntryIds, IEnumerable<int>? checkoutEntryIds,
		DownloadResumeState? existingState, bool flushInitially,
		Func<OpContext, Func<DownloadCheckpointTracker?>, Task<TRes>> body, CancellationToken externalToken )
		=> RunDownloadOpWithReporterAsync(
			_reporter, operationName, caption, resumeKind, label, pendingEntryIds, checkoutEntryIds,
			existingState, flushInitially, body, pause: null, externalToken );

	private Task<OpRunResult<TRes>> RunDownloadOpWithReporterAsync<TRes>(
		IOperationReporter sinkReporter,
		string? operationName, string caption, string resumeKind, string label,
		IEnumerable<int>? pendingEntryIds, IEnumerable<int>? checkoutEntryIds,
		DownloadResumeState? existingState, bool flushInitially,
		Func<OpContext, Func<DownloadCheckpointTracker?>, Task<TRes>> body,
		OperationPauseController? pause,
		CancellationToken externalToken )
	{
		bool persistEnabled = HackDefaults.Instance?.PersistDownloadResume ?? true;
		DownloadCheckpointTracker? checkpoint = null;
		string pausedMsg = persistEnabled
			? "Download paused at a safe stopping point. Click Resume to continue (or close the app to resume later)."
			: "Download paused at a safe stopping point. Click Resume to continue.";

		return OpRunner.RunFuncAsync(
			ctx => body( ctx, () => checkpoint ),
			new OpContext( sinkReporter, sinkReporter.Log, localFiles, operationName is null ? null : _operationLock, pause ),
			new OpRunOptions(
				OperationName: operationName, Caption: caption, CanPause: true, SuspendWatcher: true,
				OnPauseChanged: MakePauseHandler( pausedMsg, "Resuming download...", () => checkpoint?.FlushSync(), sinkReporter ),
				OnCancelledAsync: ext => HandleDownloadCancellationAsync( checkpoint, sinkReporter, ext ),
				BeforeRun: _ =>
				{
					if( persistEnabled )
					{
						checkpoint = new DownloadCheckpointTracker(
							_resumeStore, OpDownloadResume.CurrentAccountKey(),
							HackDefaults.Instance?.PwaPathAbsolute ?? string.Empty, resumeKind, label,
							pendingEntryIds, checkoutEntryIds, existingState );
						if( flushInitially )
							checkpoint.FlushSync();
					}
					lock( _stateGate )
					{
						_shutdownPreservingDownload = false;
						_activeDownloadCheckpoint = checkpoint;
					}
				},
				FinallyAction: () =>
				{
					lock( _stateGate )
					{
						if( ReferenceEquals( _activeDownloadCheckpoint, checkpoint ) )
							_activeDownloadCheckpoint = null;
						_shutdownPreservingDownload = false;
					}
					ResumableDownloadChanged?.Invoke();
					eventStream?.Publish( PdmDomainEventKind.ResumableDownloadChanged );
				} ),
			externalToken );
	}

	private Task HandleDownloadCancellationAsync(
		DownloadCheckpointTracker? checkpoint, IOperationReporter sinkReporter, CancellationToken externalToken )
	{
		bool preserve;
		lock( _stateGate )
			preserve = _shutdownPreservingDownload;
		if( preserve && checkpoint is not null && checkpoint.HasWork() )
		{
			checkpoint.FlushSync();
			return Task.CompletedTask;
		}
		checkpoint?.Clear();
		return externalToken.IsCancellationRequested ? Task.CompletedTask : sinkReporter.NotifyAsync( "Cancelled Download" );
	}
}
