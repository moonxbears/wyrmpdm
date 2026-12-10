using System.Collections.Concurrent;
using System.Globalization;

using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Ops;

/// <summary>Structured outcome of a latest or historical download workflow.</summary>
internal sealed record OpDownloadOutcome(
	bool Succeeded,
	IReadOnlyList<int>? ExpandedIds,
	int DownloadedCount,
	int SkippedCount,
	int KeptLocalChangesCount,
	int FailedCount,
	long BytesDownloaded,
	IReadOnlyList<int> FailedVersionIds,
	IReadOnlyList<PdmItemError> ItemErrors );

/// <summary>Dependency resolution, RAM-aware batching, checksum guards, and parallel version downloads.</summary>
internal static class OpDownload
{
	private const int MetadataChunkSize = 2000;

	internal static readonly string[] LatestVersionIncludedFields =
	[
		nameof( HpVersion.id ), nameof( HpVersion.name ), nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ), nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.entry_id ), nameof( HpVersion.checkout_user ),
		nameof( HpVersion.file_modify_stamp ),
	];

	public static long MaxBatchBytes { get; set; } = TransferThrottle.MaxAdaptiveBatchBytes;
	public static long MinThroughputBytesPerSecond
	{
		get => ContentTransfer.MinThroughputBytesPerSecond;
		set => ContentTransfer.MinThroughputBytesPerSecond = value;
	}
	public static int MaxAttempts { get; set; } = 3;

	public sealed class DownloadSummary
	{
		private int _downloaded;
		private int _skipped;
		private long _bytesDownloaded;

		public int Downloaded => Volatile.Read( ref _downloaded );
		public int Skipped => Volatile.Read( ref _skipped );
		public long BytesDownloaded => Volatile.Read( ref _bytesDownloaded );
		public ConcurrentQueue<string> Failed { get; } = new();
		public ConcurrentQueue<string> KeptLocalChanges { get; } = new();
		internal ConcurrentBag<int> FailedIds { get; } = [];
		internal ConcurrentQueue<PdmItemError> ItemErrors { get; } = new();

		internal void AddDownloaded() => Interlocked.Increment( ref _downloaded );
		internal void AddSkipped() => Interlocked.Increment( ref _skipped );
		internal void AddBytesDownloaded( long bytes )
		{
			if( bytes > 0 )
				Interlocked.Add( ref _bytesDownloaded, bytes );
		}
	}

	internal static async Task<(bool Succeeded, IReadOnlyList<int>? ExpandedIds)> RunLatestAsync(
		IReadOnlyList<int>? entryIds, DownloadResumeState? resumeState, string caption,
		Func<DownloadCheckpointTracker?> getCheckpoint, OpContext context, bool overwriteLocalModified = false )
	{
		OpDownloadOutcome outcome = await RunLatestDetailedAsync(
			entryIds, resumeState, caption, getCheckpoint, context, overwriteLocalModified ).ConfigureAwait( false );
		return ( outcome.Succeeded, outcome.ExpandedIds );
	}

	internal static async Task<OpDownloadOutcome> RunLatestDetailedAsync(
		IReadOnlyList<int>? entryIds, DownloadResumeState? resumeState, string caption,
		Func<DownloadCheckpointTracker?> getCheckpoint, OpContext context, bool overwriteLocalModified = false )
	{
		bool isResume = resumeState is not null;
		bool effectiveOverwrite = overwriteLocalModified || ( resumeState?.OverwriteLocalModified ?? false );
		if( resumeState is { } resume )
		{
			int initialProcessed = Math.Max( 0, resume.CompletedCount - resume.SkippedCount );
			context.Reporter.RestoreProgress(
				Math.Max( resume.TotalCount, resume.RemainingCount ),
				initialProcessed, resume.SkippedCount, resume.DownloadedBytes );
			context.Log( StatusMessage.INFO, resume.RemainingVersionIds.Length > 0
				? $"Resuming saved download ({resume.RemainingVersionIds.Length} remaining version(s))..."
				: $"Resuming saved download ({resume.PendingEntryIds.Length} pending entry(s))..." );
		}

		await context.WaitIfPausedAsync().ConfigureAwait( false );
		DownloadSummary summary = new();
		IReadOnlyList<int>? expandedIds = null;
		HpVersion[]? versions;
		int totalCount;

		if( resumeState is { } saved )
		{
			if( saved.RemainingVersionIds.Length == 0 && saved.PendingEntryIds.Length > 0 )
			{
				context.Log( StatusMessage.INFO, $"Resolving pending entries ({saved.PendingEntryIds.Length})..." );
				expandedIds = await OdooVersionQueries.ExpandWithDependenciesAsync(
					saved.PendingEntryIds, context.Log, context.Token, context.Pause ).ConfigureAwait( false );
				await context.WaitIfPausedAsync().ConfigureAwait( false );
				versions = await GetLatestVersionsAsync(
					expandedIds, excludedFields: null, token: context.Token,
					includedFields: LatestVersionIncludedFields, log: context.Log, pause: context.Pause )
					.ConfigureAwait( false );
				totalCount = Math.Max( saved.TotalCount, versions?.Length ?? 0 );
				context.Reporter.SetTotal( totalCount );
			}
			else
			{
				versions = await OdooVersionQueries.FetchVersionsChunkedAsync(
					saved.RemainingVersionIds, LatestVersionIncludedFields, pause: context.Pause, token: context.Token )
					.ConfigureAwait( false );
				if( versions.Length > 0 )
				{
					if( string.Equals( saved.OperationKind, DownloadResumeKind.DownloadVersions, StringComparison.Ordinal ) )
					{
						await OdooVersionQueries.PopulateEntryCheckoutOwnershipAsync( versions, context.Token )
							.ConfigureAwait( false );
					}
					else if( string.Equals( saved.OperationKind, DownloadResumeKind.GetLatest, StringComparison.Ordinal )
						|| string.Equals( saved.OperationKind, DownloadResumeKind.CheckoutLatest, StringComparison.Ordinal ) )
					{
						versions = await ReResolveLatestForResumeAsync( versions, context ).ConfigureAwait( false );
					}
				}
				totalCount = Math.Max( saved.TotalCount, versions.Length );
			}
		}
		else
		{
			IReadOnlyList<int> requested = entryIds ?? [];
			context.Log( StatusMessage.INFO, $"Finding Entry Dependencies for {requested.Count} entries..." );
			expandedIds = await OdooVersionQueries.ExpandWithDependenciesAsync(
				requested, context.Log, context.Token, context.Pause ).ConfigureAwait( false );
			await context.WaitIfPausedAsync().ConfigureAwait( false );
			context.Log( StatusMessage.FOUND, $"{expandedIds.Count} entries" );
			context.Log( StatusMessage.PROCESSING, "Retrieving all latest versions associated with entries..." );
			versions = await GetLatestVersionsAsync(
				expandedIds, excludedFields: null, token: context.Token,
				includedFields: LatestVersionIncludedFields, log: context.Log, pause: context.Pause )
				.ConfigureAwait( false );
			totalCount = versions?.Length ?? 0;
			context.Reporter.SetTotal( totalCount );
		}

		DownloadCheckpointTracker? checkpoint = getCheckpoint();
		if( versions is not { Length: > 0 } )
		{
			checkpoint?.Clear();
			context.Reporter.Complete();
			await context.Reporter.NotifyAsync( isResume
				? "Completed! All remaining files were already up to date."
				: "Cancelled Download... No Versions to Process" ).ConfigureAwait( false );
			return new OpDownloadOutcome( isResume, expandedIds, 0, 0, 0, 0, 0, [], [] );
		}

		if( !isResume )
			context.Log( StatusMessage.INFO, $"Retrieved {versions.Length} version(s); checking local files..." );

		List<HpVersion> toDownload;
		try
		{
			toDownload = await FilterVersionsToDownloadAsync(
				versions, context.Token, summary, context.Log,
				( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
				overwriteLocalModified: effectiveOverwrite ).ConfigureAwait( false );
		}
		catch( Exception ex ) when( ex is not OperationCanceledException )
		{
			context.Log( StatusMessage.ERROR, $"Failed to check local files before download: {ex.Message}" );
			await context.Reporter.NotifyAsync( $"Download failed: {ex.Message}", caption ).ConfigureAwait( false );
			summary.ItemErrors.Enqueue( new PdmItemError( "filter", PdmErrorCode.UpstreamError, ex.Message ) );
			return new OpDownloadOutcome(
				false, expandedIds, summary.Downloaded, summary.Skipped, summary.KeptLocalChanges.Count,
				Math.Max( 1, summary.Failed.Count ), summary.BytesDownloaded,
				[ .. summary.FailedIds.Distinct() ], [ .. summary.ItemErrors ] );
		}

		if( toDownload.Count > 0 )
		{
			try
			{
				await TransferResolvedAsync( toDownload, totalCount, summary, !isResume, context, checkpoint )
					.ConfigureAwait( false );
			}
			catch( Exception ex ) when( ex is not OperationCanceledException )
			{
				context.Log( StatusMessage.ERROR, $"download failed: {ex}" );
				await context.Reporter.NotifyAsync( $"Download failed: {ex.Message}", caption ).ConfigureAwait( false );
				summary.ItemErrors.Enqueue( new PdmItemError( "transfer", PdmErrorCode.UpstreamError, ex.Message ) );
				return new OpDownloadOutcome(
					false, expandedIds, summary.Downloaded, summary.Skipped, summary.KeptLocalChanges.Count,
					Math.Max( 1, summary.Failed.Count ), summary.BytesDownloaded,
					[ .. summary.FailedIds.Distinct() ], [ .. summary.ItemErrors ] );
			}
		}

		bool ok = await ReportDownloadAsync( summary, checkpoint, context, caption, listKeptOnFailure: !isResume )
			.ConfigureAwait( false );
		int[] failedIds = [ .. summary.FailedIds.Distinct() ];
		return new OpDownloadOutcome(
			ok, expandedIds, summary.Downloaded, summary.Skipped, summary.KeptLocalChanges.Count,
			Math.Max( summary.Failed.Count, failedIds.Length ), summary.BytesDownloaded,
			failedIds, [ .. summary.ItemErrors ] );
	}

	internal static async Task<IReadOnlyList<int>> RunVersionsAsync(
		int[] requestedIds, Func<DownloadCheckpointTracker?> getCheckpoint, OpContext context,
		FileConflictResolution conflictResolution = FileConflictResolution.Skip )
	{
		OpDownloadOutcome outcome = await RunVersionsDetailedAsync(
			requestedIds, getCheckpoint, context, conflictResolution ).ConfigureAwait( false );
		return outcome.FailedVersionIds;
	}

	internal static async Task<OpDownloadOutcome> RunVersionsDetailedAsync(
		int[] requestedIds, Func<DownloadCheckpointTracker?> getCheckpoint, OpContext context,
		FileConflictResolution conflictResolution = FileConflictResolution.Skip )
	{
		await context.WaitIfPausedAsync().ConfigureAwait( false );
		HpVersion[] versions = await OdooVersionQueries.FetchVersionsChunkedAsync(
			requestedIds, LatestVersionIncludedFields, pause: context.Pause, token: context.Token )
			.ConfigureAwait( false );
		context.Reporter.SetTotal( versions.Length );

		DownloadCheckpointTracker? checkpoint = getCheckpoint();
		if( versions.Length == 0 )
		{
			checkpoint?.Clear();
			return new OpDownloadOutcome( true, null, 0, 0, 0, 0, 0, [], [] );
		}

		await OdooVersionQueries.PopulateEntryCheckoutOwnershipAsync( versions, context.Token ).ConfigureAwait( false );
		checkpoint?.SetResolvedVersions( versions, versions.Length, skippedDelta: 0 );
		using DisposeAction _ = context.TrackTransfer( upload: false );
		VersionBatchDownloadOutcome batch = await VersionFileService.DownloadAllDetailedAsync(
			versions,
			overwriteLocalModified: conflictResolution == FileConflictResolution.Overwrite,
			conflictResolution: conflictResolution,
			token: context.Token,
			pause: context.Pause,
			onVersionCompleted: ( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ),
			onProgress: ( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
			onBytesDownloaded: bytes => context.Reporter.AddDownloadedBytes( bytes ),
			log: context.Log ).ConfigureAwait( false );

		int[] failedIds = batch.Failed.Ids();
		if( failedIds.Length > 0 && conflictResolution != FileConflictResolution.Fail )
			checkpoint?.SaveFailedOnly( failedIds );
		else
			checkpoint?.Clear();

		return new OpDownloadOutcome(
			failedIds.Length == 0 && batch.ItemErrors.Count == 0,
			null,
			batch.DownloadedCount,
			batch.SkippedCount,
			batch.KeptLocalChangesCount,
			Math.Max( failedIds.Length, batch.ItemErrors.Count ),
			batch.BytesDownloaded,
			failedIds,
			batch.ItemErrors );
	}

	internal static Task<Result<IReadOnlyList<int>>> QueryRecursiveDependenciesAsync(
		string method, IReadOnlyList<int> ids, CancellationToken token = default )
		=> OdooDependencyQueries.QueryRecursiveDependenciesAsync( method, ids, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesListAsync(
		IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> OdooDependencyQueries.GetAllEntriesAndDependenciesListAsync( versionIds, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesByEntriesAsync(
		IReadOnlyList<int> entryIds, CancellationToken token = default )
		=> OdooDependencyQueries.GetAllEntriesAndDependenciesByEntriesAsync( entryIds, token );

	public static Task<Result<IReadOnlyList<int>>> GetVersionListAsync(
		IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> OdooDependencyQueries.GetVersionListAsync( versionIds, token );

	public static int ContentsTimeoutMs( long fileBytes, int attempt = 1 )
		=> ContentTransfer.TimeoutMs( fileBytes, attempt );

	public static async Task<HpVersion[]?> GetLatestVersionsAsync(
		IReadOnlyList<int> entryIDs, string[]? excludedFields = null, CancellationToken token = default,
		string[]? includedFields = null, Action<StatusMessage, string>? log = null, OperationPauseController? pause = null )
	{
		excludedFields ??= HpVersion.UsualExcludedFields;
		int fetchedEntries = 0;
		HpVersion[] all = await OdooRpc.FetchFlatChunksAsync(
			entryIDs, MetadataChunkSize, pause,
			async ( chunk, ct ) =>
			{
				HpVersion[]? page = await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
					chunk, nameof( HpEntry.latest_version_id ),
					includedFields is null ? excludedFields : null,
					includedFields: includedFields, token: ct ).ConfigureAwait( false );
				if( entryIDs.Count > MetadataChunkSize )
					log?.Invoke( StatusMessage.PROCESSING,
						$"Retrieved version metadata for {Interlocked.Add( ref fetchedEntries, chunk.Count )}/{entryIDs.Count} entries..." );
				return page;
			}, token ).ConfigureAwait( false );
		return all.Length == 0 ? null : all;
	}

	public static Task DownloadAdaptiveAsync(
		IReadOnlyList<HpVersion> versions, CancellationToken cToken, DownloadSummary summary,
		int maxBatchCount = TransferThrottle.MaxAdaptiveBatchCount, int maxConcurrency = 2,
		Action<StatusMessage, string>? log = null, Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null, TransferThrottle? controller = null,
		OperationPauseController? pause = null, Action<int, long>? onVersionCompleted = null )
		=> VersionFileService.DownloadAdaptiveCoreAsync(
			versions, cToken,
			onSucceeded: ( version, bytes ) =>
			{
				summary.AddDownloaded();
				summary.AddBytesDownloaded( bytes );
				if( version.id is int id and > 0 )
					onVersionCompleted?.Invoke( id, bytes );
			},
			onFailed: ( version, reason ) =>
			{
				if( version.id is int id and > 0 )
					summary.FailedIds.Add( id );
				string shown = VersionFileService.DisplayPath( version );
				summary.Failed.Enqueue( $"{shown}: {reason}" );
				summary.ItemErrors.Enqueue( new PdmItemError(
					( version.id ?? 0 ).ToString( CultureInfo.InvariantCulture ),
					PdmErrorCode.UpstreamError, reason, shown ) );
			},
			maxBatchCount, maxConcurrency, MaxAttempts, log, onProgress, onBytesDownloaded, controller, pause );

	public static async Task<List<HpVersion>> FilterVersionsToDownloadAsync(
		IReadOnlyList<HpVersion> versions, CancellationToken cToken, DownloadSummary summary,
		Action<StatusMessage, string>? log = null, Action<int, int>? onProgress = null,
		bool overwriteLocalModified = false )
	{
		if( versions.Count == 0 )
			return [];

		DeltaProgressCoalescer progress = new( onProgress );
		VersionFilterResult filtered = await VersionFileService.FilterVersionsForDownloadAsync(
			versions, strictLatest: true,
			onSkip: ( reason, v, _ ) =>
			{
				string itemId = ( v.id ?? 0 ).ToString( CultureInfo.InvariantCulture );
				switch( reason )
				{
					case VersionSkipReason.MissingChecksum:
						log?.Invoke( StatusMessage.ERROR, $"Checksum not found for version: {v.name}" );
						summary.AddSkipped();
						progress.Report( 0, 1 );
						break;
					case VersionSkipReason.BadPath:
					{
						string shown = VersionFileService.DisplayPath( v );
						log?.Invoke( StatusMessage.ERROR, $"Refused invalid or unsafe local path for version: {v.name}" );
						if( v.id is int badId and > 0 )
							summary.FailedIds.Add( badId );
						summary.Failed.Enqueue( $"{shown}: invalid or unsafe local path" );
						summary.ItemErrors.Enqueue( new PdmItemError(
							itemId, PdmErrorCode.InvalidInput, "invalid or unsafe local path", shown ) );
						progress.Report( 1, 0 );
						break;
					}
					case VersionSkipReason.ConflictRpcFailed:
					{
						string shown = VersionFileService.DisplayPath( v );
						const string msg = "could not verify vault version history for modified local file";
						log?.Invoke( StatusMessage.ERROR, $"Failed to verify local changes for {shown}: {msg}" );
						if( v.id is int conflictId and > 0 )
							summary.FailedIds.Add( conflictId );
						summary.Failed.Enqueue( $"{shown}: {msg}" );
						summary.ItemErrors.Enqueue( new PdmItemError(
							itemId, PdmErrorCode.UpstreamError, msg, shown ) );
						progress.Report( 1, 0 );
						break;
					}
					case VersionSkipReason.LocalModified:
					{
						string shown = VersionFileService.DisplayPath( v );
						log?.Invoke( StatusMessage.WARNING,
							$"Kept local changes to {shown}: the local file is not a version from the vault, so it was not overwritten (commit it, or force Get Latest to overwrite)" );
						summary.KeptLocalChanges.Enqueue( shown );
						summary.AddSkipped();
						progress.Report( 0, 1 );
						break;
					}
					default:
						summary.AddSkipped();
						progress.Report( 0, 1 );
						break;
				}
			}, cToken, pause: null, log, overwriteLocalModified ).ConfigureAwait( false );

		progress.Flush();
		int upToDate = summary.Skipped - summary.KeptLocalChanges.Count;
		if( upToDate > 0 )
			log?.Invoke( StatusMessage.FOUND, $"Skipped {upToDate} up-to-date file(s)." );
		return filtered.Ready;
	}

	private static async Task<HpVersion[]> ReResolveLatestForResumeAsync( HpVersion[] savedVersions, OpContext context )
	{
		HashSet<int> remainingEntryIds = [];
		foreach( HpVersion v in savedVersions )
		{
			if( v.entry_id?.id is int eid and > 0 )
				remainingEntryIds.Add( eid );
		}
		if( remainingEntryIds.Count == 0 )
			return savedVersions;

		try
		{
			HpVersion[]? latest = await GetLatestVersionsAsync(
				[ .. remainingEntryIds ], excludedFields: null, token: context.Token,
				includedFields: LatestVersionIncludedFields, log: context.Log, pause: context.Pause )
				.ConfigureAwait( false );
			if( latest is not { Length: > 0 } )
				return savedVersions;

			Dictionary<int, HpVersion> latestByEntryId = new( remainingEntryIds.Count );
			foreach( HpVersion lv in latest )
			{
				if( lv.entry_id?.id is int eid && remainingEntryIds.Contains( eid ) )
					latestByEntryId[ eid ] = lv;
			}
			if( latestByEntryId.Count == 0 )
				return savedVersions;

			List<HpVersion> merged = new( savedVersions.Length );
			HashSet<int> seenVersionIds = [];
			foreach( HpVersion oldVer in savedVersions )
			{
				HpVersion chosen = oldVer.entry_id?.id is int eid && latestByEntryId.TryGetValue( eid, out HpVersion? fresh )
					? fresh
					: oldVer;
				if( chosen.id is int vid and > 0 && !seenVersionIds.Add( vid ) )
					continue;
				merged.Add( chosen );
			}
			return [ .. merged ];
		}
		catch( Exception ex ) when( ex is not OperationCanceledException )
		{
			context.Log( StatusMessage.WARNING,
				$"Could not refresh latest version IDs while resuming; continuing with checkpointed versions: {ex.Message}" );
			return savedVersions;
		}
	}

	private static async Task TransferResolvedAsync(
		List<HpVersion> toDownload, int totalCount, DownloadSummary summary,
		bool logStart, OpContext context, DownloadCheckpointTracker? checkpoint )
	{
		checkpoint?.SetResolvedVersions( toDownload, totalCount, summary.Skipped );
		await context.WaitIfPausedAsync().ConfigureAwait( false );

		int maxBatchCount = VersionFileService.ClampedBatchSize();
		TransferThrottle controller = new( maxBatchCount );
		if( logStart )
		{
			long totalBytes = toDownload.Sum( static v => Math.Max( 0, (long)( v.file_size ?? 0 ) ) );
			context.Log( StatusMessage.INFO,
				$"Downloading {toDownload.Count} file(s) ({ByteSize.Format( totalBytes )}, {summary.Skipped} skipped; adaptive ≤{maxBatchCount} files / {ByteSize.Format( controller.CurrentBatchBytes )} targeting {TransferThrottle.TargetRpcSeconds:F0}s/RPC)..." );
		}

		using DisposeAction _ = context.TrackTransfer( upload: false );
		await DownloadAdaptiveAsync(
			toDownload, context.Token, summary, maxBatchCount, OdooDefaults.Instance.Lookups.ConcurrencySize, context.Log,
			( processed, skipped ) => context.Reporter.Advance( processed, skipped ),
			bytes => context.Reporter.AddDownloadedBytes( bytes ),
			controller, context.Pause,
			( vid, bytes ) => checkpoint?.MarkVersionCompleted( vid, bytes ) ).ConfigureAwait( false );
	}

	private static async Task<bool> ReportDownloadAsync(
		DownloadSummary summary, DownloadCheckpointTracker? checkpoint, OpContext context, string caption,
		bool listKeptOnFailure )
	{
		if( summary.FailedIds.Count > 0 && checkpoint is not null )
		{
			checkpoint.SaveFailedOnly( summary.FailedIds );
			context.Log( StatusMessage.INFO, $"{summary.FailedIds.Count} unfinished file(s) saved for resume." );
		}
		else
		{
			checkpoint?.Clear();
		}

		context.Reporter.Complete();
		string kept = summary.KeptLocalChanges.IsEmpty
			? ""
			: $"\n{summary.KeptLocalChanges.Count} file(s) with local changes were kept, not overwritten:\n"
				+ string.Join( "\n", summary.KeptLocalChanges.Take( 15 ) );
		if( summary.Failed.IsEmpty )
		{
			int upToDate = summary.Skipped - summary.KeptLocalChanges.Count;
			await context.Reporter
				.NotifyAsync( $"Completed! {summary.Downloaded} downloaded, {upToDate} already up to date.{kept}" )
				.ConfigureAwait( false );
			return true;
		}

		string[] failed = [ .. summary.Failed ];
		string overflow = failed.Length > 15 ? $"\n...and {failed.Length - 15} more (see the status log)" : "";
		await context.Reporter.NotifyAsync(
			$"Completed with {failed.Length} file(s) NOT downloaded ({summary.Downloaded} downloaded, {summary.Skipped} skipped):\n"
				+ string.Join( "\n", failed.Take( 15 ) ) + overflow + ( listKeptOnFailure ? kept : "" ),
			caption ).ConfigureAwait( false );
		return false;
	}
}
