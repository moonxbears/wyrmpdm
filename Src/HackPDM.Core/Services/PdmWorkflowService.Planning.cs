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

		int[] resolvedIds = await ResolveVersionIdsWithDependenciesAsync( positiveIds, ct ).ConfigureAwait( false );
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

	private static async Task<int[]> ResolveVersionIdsWithDependenciesAsync(
		IReadOnlyList<int> versionIds, CancellationToken ct )
	{
		Result<IReadOnlyList<int>> deps = await OdooDependencyQueries.GetVersionListAsync( versionIds, ct ).ConfigureAwait( false );
		return [ .. deps.ValueOr( [] ).Concat( versionIds ).Distinct() ];
	}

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

	private async Task<IReadOnlyList<int>> GetDirectoryEntryIdsInternalAsync(
		int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		Result<IReadOnlyList<int>> ids = await HpDirectory
			.GetDirectoryEntryIDsAsync( directoryId, withSubdirectories, withDeleted, token ).ConfigureAwait( false );
		if( !ids.Ok ) {
			string message = $"Could not list the directory's entries: {ids.Error}";
			this._reporter.Log( StatusMessage.ERROR, message );
			throw new OdooException( message );
		}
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
			if( !dirRead.Ok )
				throw new OdooException( $"Could not read directory {dirId}: {dirRead.Error}" );
			OdooRow? dirRow = dirRead.Value?.FirstOrDefault();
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
			if( !entries.Ok )
				throw new OdooException( $"Could not resolve commit candidate entries: {entries.Error}" );
			if( entries.Value is { Count: > 0 } rows ) {
				foreach( HpEntry e in rows ) {
					string? local = PwaPaths.ToAbsolute( e.windows_complete_name );
					if( local is not null )
						await ScanLocalFileAsync( local ).ConfigureAwait( false );
				}
			}
		}

		return ([ .. collected ], broken, rejected);
	}
}