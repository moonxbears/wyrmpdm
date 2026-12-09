namespace HackPDM.Core.Contracts;

/// <summary>
/// Canonical typed error taxonomy (16 non-zero failure codes + <see cref="None"/>).
/// Adapters map these deterministically to HTTP, gRPC, GraphQL, MCP, and Desktop dialogs.
/// </summary>
public enum PdmErrorCode
{
	None = 0,
	InvalidInput,
	ValidationFailed,
	Unauthenticated,
	Forbidden,
	PolicyDenied,
	NotFound,
	Conflict,
	OperationInProgress,
	PreconditionFailed,
	PartialFailure,
	Cancelled,
	Timeout,
	UpstreamUnavailable,
	UpstreamError,
	IoError,
	InternalError,
}

public sealed record PdmItemError(
	string ItemKey,
	PdmErrorCode Code,
	string Message,
	string? DisplayName = null );

public sealed record PdmError(
	PdmErrorCode Code,
	string Message,
	string? Target = null,
	bool IsRetryable = false,
	IReadOnlyDictionary<string, string>? Details = null,
	IReadOnlyList<PdmItemError>? ItemErrors = null );

public readonly record struct PdmResult(
	bool IsSuccess,
	PdmError? Error = null,
	IReadOnlyList<string>? Warnings = null )
{
	public static PdmResult Success( IReadOnlyList<string>? warnings = null ) => new( true, null, warnings );
	public static PdmResult Failure( PdmError error ) => new( false, error );
	public static PdmResult Failure( PdmErrorCode code, string message, bool isRetryable = false )
		=> new( false, new PdmError( code, message, IsRetryable: isRetryable ) );
}

public readonly record struct PdmResult<T>(
	bool IsSuccess,
	T? Value = default,
	PdmError? Error = null,
	IReadOnlyList<string>? Warnings = null )
{
	public static PdmResult<T> Success( T value, IReadOnlyList<string>? warnings = null )
		=> new( true, value, null, warnings );
	public static PdmResult<T> Failure( PdmError error ) => new( false, default, error );
	public static PdmResult<T> Failure( PdmErrorCode code, string message, bool isRetryable = false )
		=> new( false, default, new PdmError( code, message, IsRetryable: isRetryable ) );
	public static PdmResult<T> Partial( T partialValue, PdmError error, IReadOnlyList<string>? warnings = null )
		=> new( false, partialValue, error with { Code = PdmErrorCode.PartialFailure }, warnings );
}

/// <summary>Read-only connection summary safe to surface across presentation/UI boundaries.</summary>
public interface IOdooConnectionSummary
{
	string Address { get; }
	string Port { get; }
	string Database { get; }
	string User { get; }
	string PwaPath { get; }
	bool UseHttps { get; }
	bool HasStoredPassword { get; }
}
