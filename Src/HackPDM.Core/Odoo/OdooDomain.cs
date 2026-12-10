using System.Collections;

namespace HackPDM.Core.Odoo;

public enum Operators
{
	Equal,
	NotEqual,
	GreaterThan,
	GreaterThanOrEqual,
	LessThan,
	LessThanOrEqual,
	Unset,
	Like,
	LikeEqual,
	NotLike,
	NotILike,
	In,
	NotIn,
	ChildOf,
	ParentOf,
	ILike,
	ILikeEqual,
}

public static class OperatorNames
{
	public static string ToOdoo( this Operators op ) => op switch
	{
		Operators.Equal => "=",
		Operators.NotEqual => "!=",
		Operators.GreaterThan => ">",
		Operators.GreaterThanOrEqual => ">=",
		Operators.LessThan => "<",
		Operators.LessThanOrEqual => "<=",
		Operators.Unset => "=",
		Operators.Like => "like",
		Operators.LikeEqual => "=like",
		Operators.NotLike => "not like",
		Operators.NotILike => "not ilike",
		Operators.In => "in",
		Operators.NotIn => "not in",
		Operators.ChildOf => "child_of",
		Operators.ParentOf => "parent_of",
		Operators.ILike => "ilike",
		Operators.ILikeEqual => "=ilike",
		_ => op.ToString(),
	};

	public static bool TryParseOdooOperator( string? raw, out Operators op )
	{
		switch( raw?.Trim().ToLowerInvariant() )
		{
			case "=":
				op = Operators.Equal;
				return true;
			case "!=":
				op = Operators.NotEqual;
				return true;
			case ">":
				op = Operators.GreaterThan;
				return true;
			case ">=":
				op = Operators.GreaterThanOrEqual;
				return true;
			case "<":
				op = Operators.LessThan;
				return true;
			case "<=":
				op = Operators.LessThanOrEqual;
				return true;
			case "unset" or "is unset":
				op = Operators.Unset;
				return true;
			case "like":
				op = Operators.Like;
				return true;
			case "=like":
				op = Operators.LikeEqual;
				return true;
			case "not like":
				op = Operators.NotLike;
				return true;
			case "not ilike":
				op = Operators.NotILike;
				return true;
			case "in":
				op = Operators.In;
				return true;
			case "not in":
				op = Operators.NotIn;
				return true;
			case "child_of":
				op = Operators.ChildOf;
				return true;
			case "parent_of":
				op = Operators.ParentOf;
				return true;
			case "ilike":
				op = Operators.ILike;
				return true;
			case "=ilike":
				op = Operators.ILikeEqual;
				return true;
			default:
				op = default;
				return false;
		}
	}
}

/// <summary>One condition of an Odoo domain: (field, op, value).</summary>
public sealed record DomainTerm( string Field, string Op, object? Value )
{
	public DomainTerm( string field, Operators op, object? value )
		: this( field, op.ToOdoo(), NormalizeValue( op, value ) ) { }

	internal object?[] ToRpc() => [ Field, Op, OdooValues.ToRpc( Value ) ];

	private static object? NormalizeValue( Operators op, object? value )
	{
		if( op == Operators.Unset )
			return value is null || ( value is string s && string.IsNullOrWhiteSpace( s ) ) ? false : value;

		if( op is Operators.In or Operators.NotIn )
		{
			if( value is null )
				return Array.Empty<object>();
			if( value is string csv )
				return OdooDomain.SplitListValues( csv );
			if( value is IEnumerable )
				return value;
			return new object[] { value };
		}

		return value;
	}
}

/// <summary>Immutable Odoo prefix-notation search domain.</summary>
public sealed class OdooDomain : IReadOnlyList<object>
{
	public const string AndOp = "&";
	public const string OrOp = "|";
	public const string NotOp = "!";

	private readonly object[] _items;
	private OdooDomain( object[] items ) => _items = items;

	public static OdooDomain All { get; } = new( [] );

	public static string[] SplitListValues( string? raw )
		=> string.IsNullOrWhiteSpace( raw )
			? []
			: raw.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );

	public static OdooDomain Where( string field, string op, object? value ) => All.And( field, op, value );
	public static OdooDomain Where( string field, Operators op, object? value ) => All.And( field, op, value );
	public static OdooDomain Where( string field, object? value ) => All.And( field, "=", value );
	public static OdooDomain IdIn( IEnumerable<int> ids )
		=> Where( nameof( HpRecordBase.id ), "in", ids is IReadOnlyList<int> list ? list : ids.ToArray() );

	public OdooDomain And( string field, string op, object? value ) => new( [ .. _items, new DomainTerm( field, op, value ) ] );
	public OdooDomain And( string field, Operators op, object? value ) => new( [ .. _items, new DomainTerm( field, op, value ) ] );
	public OdooDomain And( string field, object? value ) => And( field, "=", value );
	public OdooDomain And( OdooDomain other ) => this & other;

	public static OdooDomain operator &( OdooDomain a, OdooDomain b )
		=> a.IsEmpty ? b : b.IsEmpty ? a : new( [ AndOp, .. a.AsExpression(), .. b.AsExpression() ] );

	public static OdooDomain operator |( OdooDomain a, OdooDomain b )
		=> a.IsEmpty || b.IsEmpty ? All : new( [ OrOp, .. a.AsExpression(), .. b.AsExpression() ] );

	public static OdooDomain operator !( OdooDomain a )
		=> a.IsEmpty ? a : new( [ NotOp, .. a.AsExpression() ] );

	public bool IsEmpty => _items.Length == 0;

	private object[] AsExpression()
	{
		int expressions = CountExpressions();
		return expressions <= 1
			? _items
			: [ .. Enumerable.Repeat<object>( AndOp, expressions - 1 ), .. _items ];
	}

	private int CountExpressions()
	{
		int count = 0, need = 0;
		foreach( object item in _items )
		{
			if( need == 0 )
			{
				count++;
				need = 1;
			}
			need += item switch { AndOp or OrOp => 1, NotOp => 0, _ => -1 };
		}
		return count;
	}

	public List<object?> ToRpc()
		=> [ .. _items.Select( item => item is DomainTerm term ? term.ToRpc() : item ) ];

	public int Count => _items.Length;
	public object this[ int index ] => _items[ index ];
	public IEnumerator<object> GetEnumerator() => ( (IEnumerable<object>)_items ).GetEnumerator();
	System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

	public override string ToString()
		=> "[" + string.Join( ", ", _items.Select( i => i is DomainTerm t ? $"('{t.Field}', '{t.Op}', {t.Value})" : $"'{i}'" ) ) + "]";
}
