using System.Collections.Frozen;
using System.Text.Json;

using HackPDM.Core.Application;
using HackPDM.Core.Contracts;

namespace HackPDM.Core.Odoo;

/// <summary>
/// Allowlisted read-only RPC gateway permitting Full-only read projections without exposing write/mutation methods.
/// </summary>
internal sealed class OdooReadOnlyGateway : IOdooReadOnlyGateway
{
	internal static readonly FrozenSet<string> AllowedReadMethods = new HashSet<string>( StringComparer.Ordinal )
	{
		"search",
		"search_read",
		"read",
		"search_count",
		"smart_read",
		"related_browse",
		"fields_get",
		"get_entries",
		"get_all_entry_ids",
		"get_children_directories_by_id",
		"get_recursive_dependency_versions",
		"get_recursive_dependency_entries",
		"get_recursive_dependency_entries_by_entries",
		"dependency_graph",
		"read_contents",
		"has_group",
	}.ToFrozenSet( StringComparer.Ordinal );

	public Task<PdmResult<JsonElement>> ExecuteReadOnlyAsync(
		string model,
		string method,
		IReadOnlyList<object?> args,
		int? timeoutMs = null,
		CancellationToken ct = default )
	{
		if( string.IsNullOrWhiteSpace( model ) || string.IsNullOrWhiteSpace( method ) )
			return Task.FromResult( PdmResult<JsonElement>.Failure( PdmErrorCode.InvalidInput, "Model and method are required." ) );

		if( !AllowedReadMethods.Contains( method ) )
		{
			return Task.FromResult( PdmResult<JsonElement>.Failure(
				PdmErrorCode.PolicyDenied,
				$"Method '{method}' on model '{model}' is not allowlisted for read-only gateway execution." ) );
		}

		return OdooRpc.ExecuteReadOnlyJsonAsync( model, method, args, timeoutMs, ct );
	}
}
