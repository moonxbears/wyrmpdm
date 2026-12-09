using System.Text.Json;

using HackPDM.Core.Contracts;

namespace HackPDM.Core.Application;

/// <summary>
/// Sealed, compile-time allowlisted read-only RPC gateway enabling Full-only read projections
/// (e.g., dependency graph) without exposing Odoo write/mutation methods.
/// </summary>
public interface IOdooReadOnlyGateway
{
	Task<PdmResult<JsonElement>> ExecuteReadOnlyAsync(
		string model,
		string method,
		IReadOnlyList<object?> args,
		int? timeoutMs = null,
		CancellationToken ct = default );
}
