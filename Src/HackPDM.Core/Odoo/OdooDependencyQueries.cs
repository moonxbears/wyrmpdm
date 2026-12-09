using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

/// <summary>Internal recursive dependency RPC helpers shared by Ops and Queries without creating upward edges.</summary>
internal static class OdooDependencyQueries
{
	private const int DependencyTimeoutMs = 1_000_000;

	public static Task<Result<IReadOnlyList<int>>> QueryRecursiveDependenciesAsync(
		string method, IReadOnlyList<int> ids, CancellationToken token = default )
		=> OdooRpc.ExecuteAsync<IReadOnlyList<int>>( HpVersion.ModelName, method, [ ids ], DependencyTimeoutMs, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesListAsync(
		IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> QueryRecursiveDependenciesAsync( "get_recursive_dependency_entries", versionIds, token );

	public static Task<Result<IReadOnlyList<int>>> GetAllEntriesAndDependenciesByEntriesAsync(
		IReadOnlyList<int> entryIds, CancellationToken token = default )
		=> QueryRecursiveDependenciesAsync( "get_recursive_dependency_entries_by_entries", entryIds, token );

	public static Task<Result<IReadOnlyList<int>>> GetVersionListAsync(
		IReadOnlyList<int> versionIds, CancellationToken token = default )
		=> QueryRecursiveDependenciesAsync( "get_recursive_dependency_versions", versionIds, token );
}
