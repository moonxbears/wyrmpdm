using System.Globalization;

using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Ops;

/// <summary>Typed request executed by <see cref="OpDelete"/> for logical delete/undelete.</summary>
internal sealed record OpLogicalDeleteRequest(
	IReadOnlyList<int> EntryIds,
	bool Deleted,
	bool DeleteUnmodifiedLocalFiles = false );

/// <summary>Prepared logical delete entries loaded in Prep phase.</summary>
internal sealed record OpLogicalDeletePlan(
	HpEntry[]? Entries,
	bool Deleted,
	bool DeleteUnmodifiedLocalFiles );

/// <summary>Typed request executed by <see cref="OpRestore"/>.</summary>
internal sealed record OpRestoreRequest(
	IReadOnlyList<int> DirectoryIds,
	IReadOnlyList<int> EntryIds,
	bool Recursive );

/// <summary>Prepared restore targets normalized in Prep phase.</summary>
internal sealed record OpRestorePlan(
	int[] DirectoryIds,
	int[] EntryIds,
	bool Recursive );

/// <summary>Typed request executed by <see cref="OpPermanentDelete"/>.</summary>
internal sealed record OpPermanentDeleteRequest( IReadOnlyList<int> EntryIds );

/// <summary>Prepared permanent delete entry IDs normalized in Prep phase.</summary>
internal sealed record OpPermanentDeletePlan( int[] EntryIds );

/// <summary>Structured outcome of a logical or permanent delete operation.</summary>
internal sealed record OpDeleteOutcome(
	IReadOnlyList<int> SucceededEntryIds,
	int FailedCount,
	IReadOnlyList<PdmItemError> ItemErrors,
	int DeletedLocalFileCount = 0 );

/// <summary>Structured outcome of restoring logically deleted entries and/or directories.</summary>
internal sealed record OpRestoreOutcome(
	IReadOnlyList<int> RestoredEntryIds,
	IReadOnlyList<int> RestoredDirectoryIds,
	int FailedCount,
	IReadOnlyList<PdmItemError> ItemErrors );

/// <summary>Logical delete/restore and permanent deletion operations.</summary>
internal sealed class OpDelete : IOp<OpLogicalDeleteRequest, OpLogicalDeletePlan, OpDeleteOutcome, OpDeleteOutcome>
{
	public static OpDelete Instance { get; } = new();

	private const int DeleteTimeoutMs = 100_000;
	private static readonly string[] DeleteExcludedFields =
		[ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ), nameof( HpEntry.checkout_node ) ];

	public async ValueTask<OpLogicalDeletePlan> PrepAsync( OpLogicalDeleteRequest request, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( request );
		ArgumentNullException.ThrowIfNull( context );

		HpEntry[]? entries = await HpEntry.GetRecordsByIdsAsync(
			request.EntryIds, excludedFields: DeleteExcludedFields, token: context.Token ).ConfigureAwait( false );
		return new OpLogicalDeletePlan( entries, request.Deleted, request.DeleteUnmodifiedLocalFiles );
	}

	public Task<OpDeleteOutcome> ExecuteAsync( OpLogicalDeletePlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		ArgumentNullException.ThrowIfNull( context );

		return SetDeletedDetailedAsync(
			plan.Entries, plan.Deleted, context.Log, plan.DeleteUnmodifiedLocalFiles, context.Token );
	}

	public ValueTask<OpDeleteOutcome> FinishAsync( OpDeleteOutcome outcome, OpContext context )
	{
		_ = context;
		return ValueTask.FromResult( outcome );
	}

	/// <summary>Permanently deletes entries with their versions, properties, stored files and links in one server transaction.</summary>
	public static async Task<bool> PermanentDeleteEntry(
		IReadOnlyList<int>? entryIds, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		OpDeleteOutcome outcome = await PermanentDeleteEntryDetailedAsync( entryIds, log, token ).ConfigureAwait( false );
		return outcome.SucceededEntryIds.Count > 0 && outcome.FailedCount == 0;
	}

	internal static async Task<OpDeleteOutcome> PermanentDeleteEntryDetailedAsync(
		IReadOnlyList<int>? entryIds, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		if( entryIds is not { Count: > 0 } )
			return new OpDeleteOutcome( [], 0, [] );
		int[] ids = [ .. entryIds.Where( static id => id > 0 ).Distinct() ];
		if( ids.Length == 0 )
			return new OpDeleteOutcome( [], 0, [] );

		string idList = string.Join( ", ", ids );
		log?.Invoke( StatusMessage.PROCESSING, $"Permanently deleting entries: {idList}..." );
		Result<bool> deleted = await OdooRpc.ExecuteAsync<bool>(
			HpEntry.ModelName, "permanent_delete", [ ids ], DeleteTimeoutMs, token ).ConfigureAwait( false );
		if( deleted.ValueOr( false ) ) {
			log?.Invoke( StatusMessage.SUCCESS, $"Deleted entries: {idList}" );
			return new OpDeleteOutcome( ids, 0, [] );
		}
		string reason = deleted.Error ?? "refused";
		log?.Invoke( StatusMessage.ERROR, $"Unable to delete entries: {reason}" );
		List<PdmItemError> errors = [ .. ids.Select( id =>
			new PdmItemError( id.ToString( CultureInfo.InvariantCulture ), PdmErrorCode.UpstreamError, reason ) ) ];
		return new OpDeleteOutcome( [], errors.Count, errors );
	}

	public static async Task<bool> SetDeletedAsync(
		HpEntry[]? entries, bool deleted, Action<StatusMessage, string>? log = null, CancellationToken token = default )
	{
		if( entries is not { Length: > 0 } )
			return false;
		OpDeleteOutcome outcome = await SetDeletedDetailedAsync(
			entries, deleted, log, deleteUnmodifiedLocalFiles: false, token ).ConfigureAwait( false );
		return outcome.FailedCount == 0;
	}

	internal static async Task<OpDeleteOutcome> SetDeletedDetailedAsync(
		HpEntry[]? entries, bool deleted, Action<StatusMessage, string>? log = null,
		bool deleteUnmodifiedLocalFiles = false, CancellationToken token = default )
	{
		if( entries is not { Length: > 0 } )
			return new OpDeleteOutcome( [], 0, [] );
		int[] ids = entries.Ids();
		if( ids.Length == 0 )
			return new OpDeleteOutcome( [], 0, [] );

		log?.Invoke( StatusMessage.PROCESSING, $"Setting {ids.Length} entry(ies) {( deleted ? "InActive" : "Active" )}..." );
		Dictionary<string, object?> values = new() { [ nameof( HpEntry.deleted ) ] = OdooValues.OutBool( deleted ) };
		Result<bool> written = await OdooRpc.WriteAsync(
			HpEntry.ModelName, ids, values, DeleteTimeoutMs, token ).ConfigureAwait( false );

		List<HpEntry> succeededEntries = new( entries.Length );
		List<int> succeededIds = new( ids.Length );
		List<PdmItemError> itemErrors = [];

		if( written.ValueOr( false ) || ids.Length == 1 ) {
			bool ok = written.ValueOr( false );
			foreach( HpEntry entry in entries ) {
				ApplyDeleteResult( entry, deleted, ok, ok ? null : written.Error, log );
				if( entry.id is not int entryId || entryId <= 0 )
					continue;
				if( ok ) {
					succeededEntries.Add( entry );
					succeededIds.Add( entryId );
				} else {
					itemErrors.Add( new PdmItemError(
						entryId.ToString( CultureInfo.InvariantCulture ),
						PdmErrorCode.UpstreamError, written.Error ?? "refused by the server", entry.name ) );
				}
			}
		} else {
			foreach( HpEntry entry in entries ) {
				if( entry.id is not int entryId || entryId <= 0 )
					continue;
				token.ThrowIfCancellationRequested();
				Result<bool> single = await OdooRpc.WriteAsync(
					HpEntry.ModelName, [ entryId ], values, DeleteTimeoutMs, token ).ConfigureAwait( false );
				bool ok = single.ValueOr( false );
				ApplyDeleteResult( entry, deleted, ok, single.Error, log );
				if( ok ) {
					succeededEntries.Add( entry );
					succeededIds.Add( entryId );
				} else {
					itemErrors.Add( new PdmItemError(
						entryId.ToString( CultureInfo.InvariantCulture ),
						PdmErrorCode.UpstreamError, single.Error ?? "refused by the server", entry.name ) );
				}
			}
		}

		int deletedLocalCount = 0;
		if( deleted && deleteUnmodifiedLocalFiles && succeededEntries.Count > 0 ) {
			deletedLocalCount = await DeleteUnmodifiedLocalFilesAsync( succeededEntries, log, token )
				.ConfigureAwait( false );
		}

		return new OpDeleteOutcome( succeededIds, itemErrors.Count, itemErrors, deletedLocalCount );
	}

	internal static async Task<OpDeleteOutcome> SetDeletedByIdsDetailedAsync(
		IReadOnlyList<int> entryIds, bool deleted, OpContext context, bool deleteUnmodifiedLocalFiles = false )
	{
		HpEntry[]? entries = await HpEntry.GetRecordsByIdsAsync(
			entryIds, excludedFields: DeleteExcludedFields, token: context.Token ).ConfigureAwait( false );
		return await SetDeletedDetailedAsync(
			entries, deleted, context.Log, deleteUnmodifiedLocalFiles, context.Token ).ConfigureAwait( false );
	}

	internal static async Task<OpRestoreOutcome> RestoreDirectoriesDetailedAsync(
		IReadOnlyList<int> directoryIds, bool recursive, OpContext context )
	{
		int[] validDirIds = [ .. directoryIds.Where( static id => id > 0 ).Distinct() ];
		if( validDirIds.Length == 0 )
			return new OpRestoreOutcome( [], [], 0, [] );

		context.Log( StatusMessage.PROCESSING, $"Restoring {validDirIds.Length} directory(ies)..." );
		Result<IReadOnlyList<int>> dirRestore = await HpDirectory.RestoreAsync(
			validDirIds, recursive, context.Token ).ConfigureAwait( false );
		if( !dirRestore.Ok ) {
			string reason = dirRestore.Error ?? "directory restore refused by the server";
			context.Log( StatusMessage.ERROR, $"Could not restore directories: {reason}" );
			List<PdmItemError> dirErrors = [ .. validDirIds.Select( id =>
				new PdmItemError( id.ToString( CultureInfo.InvariantCulture ), PdmErrorCode.UpstreamError, reason ) ) ];
			return new OpRestoreOutcome( [], [], dirErrors.Count, dirErrors );
		}

		IReadOnlyList<int> restoredDirIds = dirRestore.ValueOr( [] );
		HashSet<int> deletedEntryIds = [];
		List<PdmItemError> itemErrors = [];

		foreach( int dirId in validDirIds ) {
			context.Token.ThrowIfCancellationRequested();
			if( recursive ) {
				Result<IReadOnlyList<int>> idsResult = await HpDirectory.GetDirectoryEntryIDsAsync(
					dirId, withSubEntries: true, withDeleted: true, token: context.Token ).ConfigureAwait( false );
				if( idsResult.Ok && idsResult.Value is { Count: > 0 } dirEntryIds )
					deletedEntryIds.UnionWith( dirEntryIds );
			} else {
				OdooDomain filter = OdooDomain.Where( nameof( HpEntry.deleted ), true )
					.And( nameof( HpEntry.dir_id ), dirId );
				HpEntry[]? directEntries = await HpEntry.GetRecordsByIdsAsync(
					null, searchFilters: filter, excludedFields: DeleteExcludedFields, token: context.Token )
					.ConfigureAwait( false );
				if( directEntries is { Length: > 0 } ) {
					foreach( HpEntry e in directEntries ) {
						if( e.id is int eid and > 0 )
							deletedEntryIds.Add( eid );
					}
				}
			}
		}

		if( deletedEntryIds.Count == 0 )
			return new OpRestoreOutcome( [], restoredDirIds, itemErrors.Count, itemErrors );

		HpEntry[]? toRestore = await HpEntry.GetRecordsByIdsAsync(
			[ .. deletedEntryIds ], searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ),
			excludedFields: DeleteExcludedFields, token: context.Token ).ConfigureAwait( false );
		if( toRestore is not { Length: > 0 } )
			return new OpRestoreOutcome( [], restoredDirIds, itemErrors.Count, itemErrors );

		OpDeleteOutcome entryOutcome = await SetDeletedDetailedAsync(
			toRestore, deleted: false, context.Log, deleteUnmodifiedLocalFiles: false, context.Token )
			.ConfigureAwait( false );
		itemErrors.AddRange( entryOutcome.ItemErrors );
		return new OpRestoreOutcome( entryOutcome.SucceededEntryIds, restoredDirIds, itemErrors.Count, itemErrors );
	}

	private static async Task<int> DeleteUnmodifiedLocalFilesAsync(
		IReadOnlyList<HpEntry> entries, Action<StatusMessage, string>? log, CancellationToken token )
	{
		// Only consider entries that are NOT checked out (never touch Cm or locally modified Lm files).
		List<HpEntry> candidates = [ .. entries.Where( static e =>
			( e.checkout_user?.id is null or 0 )
			&& VersionFileService.ResolveEntryLocalPath( e ) is { } path
			&& File.Exists( path ) ) ];
		if( candidates.Count == 0 )
			return 0;

		Dictionary<int, HpVersion> latestByVid = await VersionFileService
			.FetchLatestVersionsForExistingLocalsAsync( candidates, token ).ConfigureAwait( false );
		if( latestByVid.Count == 0 )
			return 0;

		int deletedCount = 0;
		foreach( HpEntry entry in candidates ) {
			token.ThrowIfCancellationRequested();
			if( VersionFileService.IsLocalFileModified( entry, latestByVid, out string? localPath, out HpVersion? latestVer ) ) {
				log?.Invoke( StatusMessage.WARNING,
					$"Kept locally modified file '{entry.name}' on disk after logical delete." );
				continue;
			}
			if( latestVer is null || localPath is null
				|| !PwaPaths.IsInside( localPath )
				|| PwaPaths.IsReparsePointOrSymlink( localPath ) )
				continue;

			try {
				FileOps.ClearReadOnlyIfPresent( localPath );
				File.Delete( localPath );
				deletedCount++;
			} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
				HackLogger.Warn( nameof( OpDelete ),
					$"Could not delete unmodified local file '{localPath}' after logical delete: {ex.Message}", ex );
			}
		}
		return deletedCount;
	}

	private static void ApplyDeleteResult(
		HpEntry entry, bool deleted, bool succeeded, string? error, Action<StatusMessage, string>? log )
	{
		if( succeeded ) {
			entry.LastError = null;
			entry.deleted = deleted;
		} else {
			entry.LastError = error;
			log?.Invoke( StatusMessage.ERROR,
				$"Could not mark {entry.name} {( deleted ? "deleted" : "restored" )}: {error ?? "refused by the server"}" );
		}
	}
}

/// <summary>Typed <see cref="IOp{TReq, TPlan, TOutcome, TRes}"/> restoring logically deleted directories and entries.</summary>
internal sealed class OpRestore : IOp<OpRestoreRequest, OpRestorePlan, OpRestoreOutcome, OpRestoreOutcome>
{
	public static OpRestore Instance { get; } = new();

	public ValueTask<OpRestorePlan> PrepAsync( OpRestoreRequest request, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( request );
		_ = context;

		int[] dirIds = [ .. request.DirectoryIds.Where( static id => id > 0 ).Distinct() ];
		int[] entryIds = [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ];
		return ValueTask.FromResult( new OpRestorePlan( dirIds, entryIds, request.Recursive ) );
	}

	public async Task<OpRestoreOutcome> ExecuteAsync( OpRestorePlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		ArgumentNullException.ThrowIfNull( context );

		HashSet<int> restoredEntries = [];
		List<int> restoredDirs = [];
		List<PdmItemError> errors = [];

		if( plan.DirectoryIds.Length > 0 ) {
			OpRestoreOutcome dirOutcome = await OpDelete.RestoreDirectoriesDetailedAsync(
				plan.DirectoryIds, plan.Recursive, context ).ConfigureAwait( false );
			restoredEntries.UnionWith( dirOutcome.RestoredEntryIds );
			restoredDirs.AddRange( dirOutcome.RestoredDirectoryIds );
			errors.AddRange( dirOutcome.ItemErrors );
		}

		int[] remainingEntries = [ .. plan.EntryIds.Where( id => !restoredEntries.Contains( id ) ) ];
		if( remainingEntries.Length > 0 ) {
			OpDeleteOutcome entryOutcome = await OpDelete.SetDeletedByIdsDetailedAsync(
				remainingEntries, deleted: false, context ).ConfigureAwait( false );
			restoredEntries.UnionWith( entryOutcome.SucceededEntryIds );
			errors.AddRange( entryOutcome.ItemErrors );
		}

		return new OpRestoreOutcome( [ .. restoredEntries ], restoredDirs, errors.Count, errors );
	}

	public ValueTask<OpRestoreOutcome> FinishAsync( OpRestoreOutcome outcome, OpContext context )
	{
		_ = context;
		return ValueTask.FromResult( outcome );
	}
}

/// <summary>Typed <see cref="IOp{TReq, TPlan, TOutcome, TRes}"/> permanently deleting entries.</summary>
internal sealed class OpPermanentDelete : IOp<OpPermanentDeleteRequest, OpPermanentDeletePlan, OpDeleteOutcome, OpDeleteOutcome>
{
	public static OpPermanentDelete Instance { get; } = new();

	public ValueTask<OpPermanentDeletePlan> PrepAsync( OpPermanentDeleteRequest request, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( request );
		_ = context;

		int[] ids = [ .. request.EntryIds.Where( static id => id > 0 ).Distinct() ];
		return ValueTask.FromResult( new OpPermanentDeletePlan( ids ) );
	}

	public Task<OpDeleteOutcome> ExecuteAsync( OpPermanentDeletePlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		ArgumentNullException.ThrowIfNull( context );

		return OpDelete.PermanentDeleteEntryDetailedAsync( plan.EntryIds, context.Log, context.Token );
	}

	public ValueTask<OpDeleteOutcome> FinishAsync( OpDeleteOutcome outcome, OpContext context )
	{
		_ = context;
		return ValueTask.FromResult( outcome );
	}
}