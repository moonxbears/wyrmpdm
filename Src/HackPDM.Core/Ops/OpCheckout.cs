using System.Globalization;

using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Ops;

/// <summary>Typed request executed by <see cref="OpCheckout"/>.</summary>
internal sealed record OpCheckoutRequest(
	IReadOnlyList<int> EntryIds,
	bool IncludeDependencies,
	IReadOnlyList<int>? PreExpandedIds,
	string Title );

/// <summary>Prepared checkout entries loaded in Prep phase.</summary>
internal sealed record OpCheckoutPlan(
	string Title,
	List<HpEntry> Entries,
	OpCheckoutOutcome? ShortCircuitOutcome = null );

/// <summary>Typed request executed by <see cref="OpUnCheckout"/>.</summary>
internal sealed record OpUnCheckoutRequest(
	IReadOnlyList<int> EntryIds,
	bool IncludeDependencies,
	bool RevertLocalChanges,
	bool ForceOtherMachine,
	IReadOnlyList<int>? PreExpandedIds,
	string Title );

/// <summary>Prepared undo-checkout entries loaded in Prep phase.</summary>
internal sealed record OpUnCheckoutPlan(
	int UserId,
	int? NodeId,
	bool RevertLocalChanges,
	bool ForceOtherMachine,
	List<HpEntry> Entries,
	OpUnCheckoutOutcome? ShortCircuitOutcome = null );

/// <summary>Structured outcome of checking out entries.</summary>
internal sealed record OpCheckoutOutcome(
	IReadOnlyList<int> CheckedOutEntryIds,
	int SkippedCount,
	int FailedCount,
	IReadOnlyList<PdmItemError> ItemErrors,
	bool Completed );

/// <summary>Structured outcome of releasing checkouts on entries.</summary>
internal sealed record OpUnCheckoutOutcome(
	IReadOnlyList<int> ReleasedEntryIds,
	int RevertedFileCount,
	int KeptModifiedCount,
	int FailedCount,
	IReadOnlyList<PdmItemError> ItemErrors,
	bool Completed );

/// <summary>Checks entries out to this user/node and releases checkouts, toggling local read-only state.</summary>
internal sealed class OpCheckout : IOp<OpCheckoutRequest, OpCheckoutPlan, OpCheckoutOutcome, OpCheckoutOutcome>
{
	public static OpCheckout Instance { get; } = new();

	private const int CheckoutBatchSize = 500;
	internal static readonly string[] HeavyEntryFields = [ nameof( HpEntry.type_id ), nameof( HpEntry.cat_id ) ];

	public async ValueTask<OpCheckoutPlan> PrepAsync( OpCheckoutRequest request, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( request );
		ArgumentNullException.ThrowIfNull( context );

		IReadOnlyList<int> ids = request.PreExpandedIds
			?? ( request.IncludeDependencies
				? await OdooVersionQueries.ExpandWithDependenciesAsync( request.EntryIds, context.Log, context.Token )
					.ConfigureAwait( false )
				: request.EntryIds );

		Result<List<HpEntry>> entriesResult = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
			ids, null, new( Excluded: HeavyEntryFields ), context.Token ).ConfigureAwait( false );
		if( !entriesResult.Ok ) {
			string error = $"Could not fetch entries to check out: {entriesResult.Error}";
			await FailWorkflowAsync( error, request.Title, context ).ConfigureAwait( false );
			OpCheckoutOutcome failed = new(
				[], 0, Math.Max( 1, ids.Count ),
				[ new PdmItemError( "checkout", PdmErrorCode.UpstreamError, error ) ],
				Completed: false );
			return new OpCheckoutPlan( request.Title, [], failed );
		}

		List<HpEntry> entries = entriesResult.Value ?? [];
		if( entries.Count == 0 ) {
			return new OpCheckoutPlan( request.Title, [], new OpCheckoutOutcome( [], 0, 0, [], Completed: true ) );
		}

		context.Reporter.SetTotal( entries.Count );
		return new OpCheckoutPlan( request.Title, entries );
	}

	public async Task<OpCheckoutOutcome> ExecuteAsync( OpCheckoutPlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		ArgumentNullException.ThrowIfNull( context );

		if( plan.ShortCircuitOutcome is { } shortCircuit )
			return shortCircuit;

		return await CheckOutEntriesDetailedAsync(
			[ .. plan.Entries ], context.Log, ( p, _ ) => context.Reporter.SetProcessed( p ), context.Token )
			.ConfigureAwait( false );
	}

	public async ValueTask<OpCheckoutOutcome> FinishAsync( OpCheckoutOutcome outcome, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( outcome );
		ArgumentNullException.ThrowIfNull( context );

		if( outcome.Completed && ( outcome.CheckedOutEntryIds.Count > 0 || outcome.SkippedCount > 0 || outcome.FailedCount > 0 ) ) {
			context.Reporter.Complete();
			await context.Reporter.NotifyAsync( "Completed!" ).ConfigureAwait( false );
		}
		return outcome;
	}

	public static Task CheckOutEntriesAsync(
		HpEntry[] entries, Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null, CancellationToken token = default )
		=> CheckOutEntriesDetailedAsync( entries, log, progress, token );

	internal static async Task<OpCheckoutOutcome> CheckOutEntriesDetailedAsync(
		HpEntry[] entries, Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null, CancellationToken token = default )
	{
		int me = OdooDefaults.Instance.OdooId;
		int? myNodeId = OdooDefaults.Instance.Lookups.MyNode?.id;
		List<HpEntry> eligible = new( entries.Length );
		List<int> checkedOutIds = new( entries.Length );
		List<PdmItemError> itemErrors = [];
		int skippedCount = 0;

		foreach( HpEntry entry in entries ) {
			if( entry.CanCheckOut() ) {
				eligible.Add( entry );
			} else if( entry.IsCheckedOutByUserOnOtherNode( me, myNodeId ) ) {
				string otherNode = entry.checkout_node?.name ?? $"workstation #{entry.checkout_node?.id}";
				string reason = $"already checked out by you on another workstation ({otherNode})";
				entry.LastError = reason;
				log?.Invoke( StatusMessage.ERROR, $"Cannot check out {entry.name}: {reason}" );
				itemErrors.Add( new PdmItemError(
					( entry.id ?? 0 ).ToString( CultureInfo.InvariantCulture ),
					PdmErrorCode.Conflict, reason, entry.name ) );
			} else if( entry.IsCheckedOutByUser( me ) ) {
				skippedCount++;
			} else if( CheckOutBlockedReason( entry, me, includeSelf: false ) is { } reason ) {
				entry.LastError = reason;
				log?.Invoke( StatusMessage.ERROR, $"Cannot check out {entry.name}: {reason}" );
				PdmErrorCode code = entry.deleted is true ? PdmErrorCode.PreconditionFailed : PdmErrorCode.Conflict;
				itemErrors.Add( new PdmItemError(
					( entry.id ?? 0 ).ToString( CultureInfo.InvariantCulture ),
					code, reason, entry.name ) );
			}
		}

		log?.Invoke( StatusMessage.INFO, $"{eligible.Count} check outs" );
		if( eligible.Count == 0 )
			return new OpCheckoutOutcome( [], skippedCount, itemErrors.Count, itemErrors, Completed: true );

		(List<HpEntry> remaining, int processed) = eligible.Count > 1
			&& myNodeId is int nodeId and > 0
			? await TryBatchCheckOutAsync( eligible, me, nodeId, checkedOutIds, log, progress, token ).ConfigureAwait( false )
			: (eligible, 0);

		if( remaining.Count > 0 ) {
			Lock gate = new();
			long lastProgressTick = 0;
			long lastLogTick = 0;
			ParallelOptions opts = AsyncHelper.ParallelOptions( OdooRpc.ChunkParallelism, token );
			await Parallel.ForEachAsync( remaining, opts, async ( entry, ct ) => {
				ct.ThrowIfCancellationRequested();
				if( VersionFileService.TryThrottleTick( ref lastLogTick, 100 ) )
					log?.Invoke( StatusMessage.PROCESSING, $"Checking out {entry.name} ({entry.id})" );
				if( await CheckOutEntryAsync( entry, ct ).ConfigureAwait( false ) ) {
					if( entry.id is int eid and > 0 ) {
						lock( gate )
							checkedOutIds.Add( eid );
					}
				} else {
					string reason = entry.LastError ?? "refused by the server";
					log?.Invoke( StatusMessage.ERROR, $"Could not check out {entry.name}: {reason}" );
					lock( gate ) {
						itemErrors.Add( new PdmItemError(
							( entry.id ?? 0 ).ToString( CultureInfo.InvariantCulture ),
							PdmErrorCode.UpstreamError, reason, entry.name ) );
					}
				}
				int current = Interlocked.Increment( ref processed );
				if( current == eligible.Count || current % 16 == 0
					|| VersionFileService.TryThrottleTick( ref lastProgressTick, 80 ) )
					progress?.Invoke( current, eligible.Count );
			} ).ConfigureAwait( false );
		}
		progress?.Invoke( processed, eligible.Count );
		return new OpCheckoutOutcome( checkedOutIds, skippedCount, itemErrors.Count, itemErrors, Completed: true );
	}

	private static async Task<(List<HpEntry> Remaining, int Processed)> TryBatchCheckOutAsync(
		List<HpEntry> eligible, int userId, int nodeId, List<int> checkedOutIds,
		Action<StatusMessage, string>? log, Action<int, int>? progress, CancellationToken token )
	{
		List<HpEntry> remaining = [];
		int processed = 0;
		for( int offset = 0; offset < eligible.Count; offset += CheckoutBatchSize ) {
			token.ThrowIfCancellationRequested();
			HpEntry[] chunk = OdooRpc.SliceChunk( eligible, offset, CheckoutBatchSize );
			List<HpEntry> withVersion = new( chunk.Length );
			foreach( HpEntry entry in chunk )
				( entry.latest_version_id?.id is > 0 ? withVersion : remaining ).Add( entry );

			if( withVersion.Count > 1 ) {
				int[] versionIds = [ .. withVersion.Select( static e => e.latest_version_id!.id!.Value ) ];
				log?.Invoke( StatusMessage.PROCESSING, $"Checking out {versionIds.Length} entry(ies)..." );
				Result<bool> batch = await OdooRpc.ExecuteAsync<bool>(
					HpVersion.ModelName, "checkout_entry", [ versionIds, nodeId ], OdooRpc.BulkTimeout, token )
					.ConfigureAwait( false );
				if( batch.ValueOr( false ) ) {
					foreach( HpEntry entry in withVersion ) {
						entry.LastError = null;
						ApplyLocalCheckOutState( entry, userId, nodeId );
						if( entry.id is int eid and > 0 )
							checkedOutIds.Add( eid );
					}
					processed += withVersion.Count;
					progress?.Invoke( processed, eligible.Count );
					continue;
				}
			}
			remaining.AddRange( withVersion );
		}
		return (remaining, processed);
	}

	public static Task UnCheckOutEntriesAsync(
		HpEntry[] entries, int currentUserId, Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null, CancellationToken token = default )
		=> VersionFileService.ReleaseCheckoutsAsync(
			entries, currentUserId, log, progress, verifyLocalChanges: true, revertLocalChanges: false, token );

	internal static async Task<List<string>> FindModifiedLocalPathsAsync(
		IReadOnlyList<HpEntry> entries, CancellationToken token = default )
	{
		Dictionary<int, HpVersion> byVid = await VersionFileService
			.FetchLatestVersionsForExistingLocalsAsync( entries, token ).ConfigureAwait( false );
		if( byVid.Count == 0 )
			return [];
		string?[] hits = new string?[ entries.Count ];
		Parallel.For( 0, entries.Count, AsyncHelper.ParallelOptions( FileOps.DiskParallelism, token ), i => {
			if( VersionFileService.IsLocalFileModified( entries[ i ], byVid, out string? localPath, out _ ) )
				hits[ i ] = localPath;
		} );
		return [ .. hits.OfType<string>() ];
	}

	public static List<HpEntry> FilterUnCheckoutEntries( IEnumerable<HpEntry> entries, int currentUserId )
		=> FilterUnCheckoutEntries( entries, currentUserId, currentNodeId: null, forceOtherMachine: false );

	public static List<HpEntry> FilterUnCheckoutEntries(
		IEnumerable<HpEntry> entries, int currentUserId, int? currentNodeId, bool forceOtherMachine = false )
		=> [ .. entries.Where( entry => entry.CanUnCheckOut( currentUserId, currentNodeId, forceOtherMachine ) ) ];

	public static async Task<bool> CheckOutEntryAsync( HpEntry? entry, CancellationToken token = default )
	{
		if( entry is null )
			return false;
		if( !entry.CanCheckOut() ) {
			entry.LastError = CheckOutBlockedReason( entry, currentUserId: 0, includeSelf: true )
				?? "entry cannot be checked out";
			return false;
		}
		if( entry.latest_version_id?.id is not int versionId || versionId == 0 ) {
			entry.LastError = "entry has no committed version to check out";
			return false;
		}
		if( OdooDefaults.Instance.Lookups.MyNode?.id is not int nodeId || nodeId == 0 ) {
			entry.LastError = "workstation node (hp.node) is not registered";
			return false;
		}

		Result<bool> checkedOut = await OdooRpc.ExecuteAsync<bool>(
			HpVersion.ModelName, "checkout_entry", [ versionId, nodeId ], OdooRpc.LongTimeout, token )
			.ConfigureAwait( false );
		entry.LastError = checkedOut.Error;
		if( !checkedOut.ValueOr( false ) )
			return false;

		ApplyLocalCheckOutState( entry, OdooDefaults.Instance.OdooId, nodeId );
		return true;
	}

	private static void ApplyLocalCheckOutState( HpEntry entry, int userId, int nodeId )
	{
		entry.checkout_user = userId;
		entry.checkout_date = DateTime.UtcNow;
		entry.checkout_node = nodeId;
		entry.is_checked_out = true;
		FileOps.SetReadOnly( VersionFileService.ResolveEntryLocalPath( entry ), false );
	}

	private static string? CheckOutBlockedReason( HpEntry entry, int currentUserId, bool includeSelf )
		=> entry.deleted is true
			? ( includeSelf ? "entry is deleted" : "it is deleted" )
			: entry.checkout_user?.id is int holder and not 0 && ( includeSelf || holder != currentUserId )
				? $"{( includeSelf ? "" : "it is " )}checked out to {entry.checkout_user.name ?? $"user {holder}"}"
				: null;

	internal static async Task FailWorkflowAsync( string error, string title, OpContext context )
	{
		context.Log( StatusMessage.ERROR, error );
		await context.Reporter.NotifyAsync( error, title ).ConfigureAwait( false );
	}
}

/// <summary>Typed <see cref="IOp{TReq, TPlan, TOutcome, TRes}"/> releasing checkouts on entries.</summary>
internal sealed class OpUnCheckout : IOp<OpUnCheckoutRequest, OpUnCheckoutPlan, OpUnCheckoutOutcome, OpUnCheckoutOutcome>
{
	public static OpUnCheckout Instance { get; } = new();

	public async ValueTask<OpUnCheckoutPlan> PrepAsync( OpUnCheckoutRequest request, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( request );
		ArgumentNullException.ThrowIfNull( context );

		int me = OdooDefaults.Instance.OdooId;
		int? myNodeId = OdooDefaults.Instance.Lookups.MyNode?.id;
		IReadOnlyList<int> ids = request.PreExpandedIds
			?? ( request.IncludeDependencies
				? await OdooVersionQueries.ExpandWithDependenciesAsync( request.EntryIds, context.Log, context.Token )
					.ConfigureAwait( false )
				: request.EntryIds );

		Result<List<HpEntry>> entriesResult = await OdooVersionQueries.SearchEntriesByIdChunksAsync(
			ids, OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.NotEqual, false ),
			new( Excluded: OpCheckout.HeavyEntryFields ), context.Token ).ConfigureAwait( false );
		if( !entriesResult.Ok ) {
			string error = $"Could not fetch entries to undo check out of: {entriesResult.Error}";
			await OpCheckout.FailWorkflowAsync( error, request.Title, context ).ConfigureAwait( false );
			OpUnCheckoutOutcome failed = new(
				[], 0, 0, Math.Max( 1, ids.Count ),
				[ new PdmItemError( "uncheckout", PdmErrorCode.UpstreamError, error ) ],
				Completed: false );
			return new OpUnCheckoutPlan( me, myNodeId, request.RevertLocalChanges, request.ForceOtherMachine, [], failed );
		}

		List<HpEntry> entries = entriesResult.Value ?? [];
		if( entries.Count == 0 ) {
			return new OpUnCheckoutPlan(
				me, myNodeId, request.RevertLocalChanges, request.ForceOtherMachine, [],
				new OpUnCheckoutOutcome( [], 0, 0, 0, [], Completed: true ) );
		}

		context.Reporter.SetTotal( entries.Count );
		return new OpUnCheckoutPlan( me, myNodeId, request.RevertLocalChanges, request.ForceOtherMachine, entries );
	}

	public async Task<OpUnCheckoutOutcome> ExecuteAsync( OpUnCheckoutPlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		ArgumentNullException.ThrowIfNull( context );

		if( plan.ShortCircuitOutcome is { } shortCircuit )
			return shortCircuit;

		ReleaseCheckoutsOutcome released = await VersionFileService.ReleaseCheckoutsDetailedAsync(
			[ .. plan.Entries ], plan.UserId, plan.NodeId, plan.ForceOtherMachine, context.Log,
			( p, _ ) => context.Reporter.SetProcessed( p ),
			verifyLocalChanges: true, plan.RevertLocalChanges, context.Token ).ConfigureAwait( false );

		return new OpUnCheckoutOutcome(
			released.ReleasedEntryIds,
			released.RevertedFileCount,
			released.KeptModifiedCount,
			released.FailedCount,
			released.ItemErrors,
			Completed: true );
	}

	public async ValueTask<OpUnCheckoutOutcome> FinishAsync( OpUnCheckoutOutcome outcome, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( outcome );
		ArgumentNullException.ThrowIfNull( context );

		if( outcome.Completed && ( outcome.ReleasedEntryIds.Count > 0 || outcome.KeptModifiedCount > 0 || outcome.FailedCount > 0 ) ) {
			context.Reporter.Complete();
			await context.Reporter.NotifyAsync( outcome.KeptModifiedCount > 0
				? $"Completed! ({outcome.KeptModifiedCount} file(s) with local edits kept writable.)"
				: "Completed!" ).ConfigureAwait( false );
		}
		return outcome;
	}
}