using System.Diagnostics.CodeAnalysis;

namespace HackPDM.Core.Primitives;

/// <summary>Outcome of an RPC or transfer operation: either a value or an error message.</summary>
public readonly record struct Result<T>( T? Value, string? Error )
{
	[MemberNotNullWhen( false, nameof( Error ) )]
	public bool Ok => Error is null;

	public static Result<T> Success( T value ) => new( value, null );
	public static Result<T> Fail( string error ) => new( default, string.IsNullOrEmpty( error ) ? "unknown error" : error );

	public T ValueOr( T fallback ) => Ok && Value is not null ? Value : fallback;
	public T Unwrap() => Ok ? Value! : throw new OdooException( Error );
	public Result<TOut> Map<TOut>( Func<T, TOut> map ) => Ok ? Result<TOut>.Success( map( Value! ) ) : Result<TOut>.Fail( Error );

	public override string ToString() => Ok ? $"Ok({Value})" : $"Fail({Error})";
}

public sealed class OdooException( string message ) : Exception( message );
