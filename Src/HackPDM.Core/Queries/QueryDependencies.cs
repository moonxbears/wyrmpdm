using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Queries;

/// <summary>Chunked dependency, entry, version, and ownership RPC queries (LoadAsync -> Shape).</summary>
internal static class QueryDependencies
{
	public static OdooDomain BuildILikeOrDomain( string field, IReadOnlyList<string> values )
		=> OdooVersionQueries.BuildILikeOrDomain( field, values );

	public static Task<HpVersion[]> FetchVersionsChunkedAsync(
		IReadOnlyList<int> versionIds, string[] includedFields, int chunkSize = 2000,
		OperationPauseController? pause = null, int? maxParallelism = null, string? throwErrorPrefix = null,
		CancellationToken token = default )
		=> OdooVersionQueries.FetchVersionsChunkedAsync(
			versionIds, includedFields, chunkSize, pause, maxParallelism, throwErrorPrefix, token );

	public static Task<Dictionary<int, HpVersion>> FetchVersionsMapAsync(
		IReadOnlyList<int> versionIds, string[] includedFields, int chunkSize,
		OperationPauseController? pause, int? maxParallelism, string? throwErrorPrefix, CancellationToken token )
		=> OdooVersionQueries.FetchVersionsMapAsync(
			versionIds, includedFields, chunkSize, pause, maxParallelism, throwErrorPrefix, token );

	public static Task<IReadOnlyList<int>> ExpandWithDependenciesAsync(
		IReadOnlyList<int> entryIds, Action<StatusMessage, string> log,
		CancellationToken token = default, OperationPauseController? pause = null )
		=> OdooVersionQueries.ExpandWithDependenciesAsync( entryIds, log, token, pause );

	public static Task PopulateEntryCheckoutOwnershipAsync( IReadOnlyList<HpVersion> versions, CancellationToken token )
		=> OdooVersionQueries.PopulateEntryCheckoutOwnershipAsync( versions, token );

	public static Task<Result<List<HpEntry>>> SearchEntriesByIdChunksAsync(
		IReadOnlyList<int> entryIds, OdooDomain? extraFilter, FieldSelection fields, CancellationToken token )
		=> OdooVersionQueries.SearchEntriesByIdChunksAsync( entryIds, extraFilter, fields, token );

	internal static void ShapeCheckoutOwnership(
		IReadOnlyList<HpVersion> versions, IReadOnlyList<HpEntry> entries, int currentUserId )
		=> OdooVersionQueries.ShapeCheckoutOwnership( versions, entries, currentUserId );
}
