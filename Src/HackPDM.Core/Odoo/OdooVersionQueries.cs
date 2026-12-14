using System.Collections.Concurrent;
using System.Text.Json;

using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

/// <summary>Internal chunked dependency, entry, version, and ownership RPC queries shared by Pdm, Ops, and Queries.</summary>
internal static class OdooVersionQueries
{
	private const int RpcIdChunkSize = 10_000;
	private const int VersionReadChunkSize = 2000;

	private static readonly ConcurrentDictionary<string, byte> NoDirectDependencyServerUrls =
		new( StringComparer.OrdinalIgnoreCase );
	private static readonly string[] LatestVersionIdFields = [ nameof( HpEntry.latest_version_id ) ];
	private static readonly string[] EntryOwnershipFields =
		[ nameof( HpEntry.id ), nameof( HpEntry.checkout_user ), nameof( HpEntry.checkout_node ) ];
	private static readonly string[] MissingMethodHints =
		[ "AttributeError", "has no attribute", "doesn't exist", "does not exist", "not found" ];

	public static OdooDomain BuildILikeOrDomain( string field, IReadOnlyList<string> values )
	{
		OdooDomain filter = OdooDomain.Where( field, Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( values[ 0 ] ) );
		for( int i = 1; i < values.Count; i++ )
			filter |= OdooDomain.Where( field, Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( values[ i ] ) );
		return filter;
	}

	public static Task<HpVersion[]> FetchVersionsChunkedAsync(
		IReadOnlyList<int> versionIds, string[] includedFields, int chunkSize = VersionReadChunkSize,
		OperationPauseController? pause = null, int? maxParallelism = null, string? throwErrorPrefix = null,
		CancellationToken token = default )
		=> OdooRpc.FetchFlatChunksAsync(
			versionIds, chunkSize, pause,
			async ( chunk, ct ) =>
			{
				int timeout = throwErrorPrefix is null ? 90_000 : OdooRpc.LongTimeout;
				Result<HpVersion[]> res = await Repository<HpVersion>.ReadAsync(
					chunk, FieldSelection.Only( includedFields ), timeout, ct ).ConfigureAwait( false );
				if( !res.Ok && throwErrorPrefix is not null )
					throw new OdooException( $"{throwErrorPrefix}: {res.Error}" );
				return res.Value;
			}, token, maxParallelism );

	public static async Task<Dictionary<int, HpVersion>> FetchVersionsMapAsync(
		IReadOnlyList<int> versionIds, string[] includedFields, int chunkSize,
		OperationPauseController? pause, int? maxParallelism, string? throwErrorPrefix, CancellationToken token )
	{
		HpVersion[] versions = await FetchVersionsChunkedAsync(
			versionIds, includedFields, chunkSize, pause, maxParallelism, throwErrorPrefix, token ).ConfigureAwait( false );
		Dictionary<int, HpVersion> map = new( versions.Length );
		foreach( HpVersion v in versions )
		{
			if( v.id is int vid and > 0 )
				map[ vid ] = v;
		}
		return map;
	}

	public static async Task<IReadOnlyList<int>> ExpandWithDependenciesAsync(
		IReadOnlyList<int> entryIds, Action<StatusMessage, string> log,
		CancellationToken token = default, OperationPauseController? pause = null )
	{
		if( entryIds.Count == 0 )
			return [];
		HashSet<int> allIds = [ .. entryIds ];
		string serverKey = OdooDefaults.Instance?.Connection.OdooUrl ?? "";

		if( string.IsNullOrEmpty( serverKey ) || !NoDirectDependencyServerUrls.ContainsKey( serverKey ) )
		{
			IReadOnlyList<int> firstChunk = entryIds.Count <= RpcIdChunkSize
				? entryIds : OdooRpc.SliceChunk( entryIds, 0, RpcIdChunkSize );
			Result<IReadOnlyList<int>> firstDirect = await OperationPauseController.RunScopedAsync( pause,
				() => OdooDependencyQueries.GetAllEntriesAndDependenciesByEntriesAsync( firstChunk, token ),
				token ).ConfigureAwait( false );

			if( firstDirect.Ok )
			{
				if( firstDirect.Value is { Count: > 0 } depIds )
					allIds.UnionWith( depIds );
				if( entryIds.Count > RpcIdChunkSize )
				{
					int checkedEntries = firstChunk.Count;
					await FetchAndUnionDepsAsync(
						"get_recursive_dependency_entries_by_entries",
						OdooRpc.SliceChunk( entryIds, RpcIdChunkSize, entryIds.Count - RpcIdChunkSize ),
						allIds, pause,
						count => log( StatusMessage.PROCESSING,
							$"Checked dependencies for {Interlocked.Add( ref checkedEntries, count )}/{entryIds.Count} entries..." ),
						null, token ).ConfigureAwait( false );
				}
				return [ .. allIds ];
			}
			if( IsMissingMethodError( firstDirect.Error ) && !string.IsNullOrEmpty( serverKey ) )
				NoDirectDependencyServerUrls.TryAdd( serverKey, 0 );
		}

		int[] versionIds = await OdooRpc.FetchFlatChunksAsync(
			entryIds, RpcIdChunkSize, pause, ReadLatestVersionIdsAsync, token ).ConfigureAwait( false );
		if( versionIds.Length > 0 )
		{
			await FetchAndUnionDepsAsync(
				"get_recursive_dependency_entries", versionIds, allIds, pause, null,
				err => log( StatusMessage.WARNING, $"Dependencies could not be listed: {err}" ), token )
				.ConfigureAwait( false );
		}
		return [ .. allIds ];
	}

	/// <summary>Resolves parent <see cref="HpEntry.checkout_user"/> for historical versions whose own checkout_user is empty.</summary>
	public static async Task PopulateEntryCheckoutOwnershipAsync( IReadOnlyList<HpVersion> versions, CancellationToken token )
	{
		int me = OdooDefaults.Instance?.OdooId ?? 0;
		if( versions.Count == 0 || me <= 0 )
			return;
		int[] entryIds = [ .. versions
			.Where( static v => v.checkout_user?.id is null && v.entry_id?.id is > 0 )
			.Select( static v => v.entry_id!.id!.Value )
			.Distinct() ];
		if( entryIds.Length == 0 )
			return;

		Result<List<HpEntry>> entriesResult = await SearchEntriesByIdChunksAsync(
			entryIds, extraFilter: null, FieldSelection.Only( EntryOwnershipFields ), token ).ConfigureAwait( false );
		if( entriesResult.Ok && entriesResult.Value is { Count: > 0 } entries )
			ShapeCheckoutOwnership( versions, entries, me, OdooDefaults.Instance?.Lookups.MyNode?.id );
	}

	/// <summary>Batch-reads <c>checkout_node</c> ownership (ID + display name) for a set of <c>hp.entry</c> IDs.</summary>
	public static async Task<Dictionary<int, (int? NodeId, string? NodeName)>> FetchCheckoutNodesByEntryIdsAsync(
		IReadOnlyList<int> entryIds, CancellationToken token )
	{
		Dictionary<int, (int? NodeId, string? NodeName)> map = [];
		if( entryIds.Count == 0 )
			return map;

		Result<List<HpEntry>> entriesResult = await SearchEntriesByIdChunksAsync(
			entryIds, extraFilter: null, FieldSelection.Only( EntryOwnershipFields ), token ).ConfigureAwait( false );
		if( !entriesResult.Ok || entriesResult.Value is not { Count: > 0 } entries )
			return map;

		Dictionary<int, HpNode>? nodesById = OdooDefaults.Instance?.Lookups.IdToNode;
		foreach( HpEntry e in entries ) {
			if( e.id is not int eid || eid <= 0 || e.checkout_node?.id is not int nodeId || nodeId <= 0 ) {
				continue;
			}
			string? nodeName = !string.IsNullOrWhiteSpace( e.checkout_node.name )
				? e.checkout_node.name
				: nodesById is not null && nodesById.TryGetValue( nodeId, out HpNode? cachedNode )
					? cachedNode.name
					: null;
			map[ eid ] = (nodeId, string.IsNullOrWhiteSpace( nodeName ) ? null : nodeName);
		}
		return map;
	}

	public static async Task<Result<List<HpEntry>>> SearchEntriesByIdChunksAsync(
		IReadOnlyList<int> entryIds, OdooDomain? extraFilter, FieldSelection fields, CancellationToken token )
	{
		if( entryIds.Count == 0 )
			return Result<List<HpEntry>>.Success( [] );

		Result<HpEntry[]>[] pages = await OdooRpc.FetchChunksAsync(
			entryIds, RpcIdChunkSize, pause: null,
			( chunk, ct ) => Repository<HpEntry>.SearchReadAsync(
				extraFilter is null ? OdooDomain.IdIn( chunk ) : extraFilter.And( nameof( HpEntry.id ), Operators.In, chunk ),
				fields, token: ct ),
			token ).ConfigureAwait( false );

		List<HpEntry> entries = new( entryIds.Count );
		foreach( Result<HpEntry[]> batch in pages )
		{
			if( !batch.Ok )
				return Result<List<HpEntry>>.Fail( batch.Error );
			if( batch.Value is { Length: > 0 } rows )
				entries.AddRange( rows );
		}
		return Result<List<HpEntry>>.Success( entries );
	}

	internal static void ShapeCheckoutOwnership(
		IReadOnlyList<HpVersion> versions, IReadOnlyList<HpEntry> entries, int currentUserId )
		=> ShapeCheckoutOwnership( versions, entries, currentUserId, currentNodeId: null );

	internal static void ShapeCheckoutOwnership(
		IReadOnlyList<HpVersion> versions, IReadOnlyList<HpEntry> entries, int currentUserId, int? currentNodeId )
	{
		Dictionary<int, (int? UserId, int? NodeId)> checkoutHolderByEntryId = new( entries.Count );
		foreach( HpEntry e in entries )
		{
			if( e.id is int eid and > 0 )
				checkoutHolderByEntryId[ eid ] = ( e.checkout_user?.id, e.checkout_node?.id );
		}
		foreach( HpVersion v in versions )
		{
			if( v.checkout_user?.id is null && v.entry_id?.id is int eid
				&& checkoutHolderByEntryId.TryGetValue( eid, out (int? UserId, int? NodeId) holder ) )
			{
				bool ownedByUser = holder.UserId == currentUserId;
				bool blockedByOtherNode = ownedByUser
					&& currentNodeId is > 0
					&& holder.NodeId is > 0
					&& holder.NodeId != currentNodeId;
				v.IsEntryCheckedOutToCurrentUser = ownedByUser && !blockedByOtherNode;
			}
		}
	}

	private static async Task FetchAndUnionDepsAsync(
		string method, IReadOnlyList<int> ids, HashSet<int> target, OperationPauseController? pause,
		Action<int>? onChunkDone, Action<string?>? onError, CancellationToken token )
	{
		IReadOnlyList<int>?[] pages = await OdooRpc.FetchChunksAsync(
			ids, RpcIdChunkSize, pause,
			async ( chunk, ct ) =>
			{
				Result<IReadOnlyList<int>> res = await OdooDependencyQueries
					.QueryRecursiveDependenciesAsync( method, chunk, ct ).ConfigureAwait( false );
				onChunkDone?.Invoke( chunk.Count );
				if( res.Ok )
					return res.Value;
				onError?.Invoke( res.Error );
				return null;
			}, token ).ConfigureAwait( false );

		foreach( IReadOnlyList<int>? page in pages )
		{
			if( page is { Count: > 0 } )
				target.UnionWith( page );
		}
	}

	private static async Task<int[]?> ReadLatestVersionIdsAsync( IReadOnlyList<int> entryIds, CancellationToken token )
	{
		Result<int[]?> res = await OdooRpc.ExecuteAndParseAsync(
			HpEntry.ModelName, "read", [ entryIds, LatestVersionIdFields ],
			json => Result<int[]?>.Success( ParseLatestVersionIds( json, entryIds.Count ) ),
			90_000, token ).ConfigureAwait( false );
		return res.Ok ? res.Value : null;
	}

	private static int[]? ParseLatestVersionIds( JsonElement rows, int capacity )
	{
		if( rows.ValueKind != JsonValueKind.Array )
			return null;

		List<int> pageIds = new( capacity );
		foreach( JsonElement row in rows.EnumerateArray() )
		{
			if( row.ValueKind != JsonValueKind.Object
				|| !row.TryGetProperty( nameof( HpEntry.latest_version_id ), out JsonElement lv ) )
				continue;
			int vid = lv.ValueKind switch
			{
				JsonValueKind.Array when lv.GetArrayLength() > 0
					&& lv[ 0 ].ValueKind == JsonValueKind.Number && lv[ 0 ].TryGetInt32( out int a ) => a,
				JsonValueKind.Number when lv.TryGetInt32( out int n ) => n,
				_ => 0,
			};
			if( vid > 0 )
				pageIds.Add( vid );
		}
		return [ .. pageIds ];
	}

	private static bool IsMissingMethodError( string? error )
		=> error is { Length: > 0 }
			&& Array.Exists( MissingMethodHints, h => error.Contains( h, StringComparison.OrdinalIgnoreCase ) );
}