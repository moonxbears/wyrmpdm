using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HackPDM.Core.Primitives;

/// <summary>
/// Zero-reflection JSON converter for enums that validates <see cref="Enum.IsDefined{TEnum}(TEnum)"/>
/// on both names and numeric values, falling back cleanly when a saved value is out of range or unknown.
/// </summary>
public class SafeEnumJsonConverter<TEnum>( TEnum fallback = default ) : JsonConverter<TEnum>
	where TEnum : struct, Enum
{
	public SafeEnumJsonConverter() : this( default ) { }

	internal static bool TryRead( ref Utf8JsonReader reader, out TEnum value )
	{
		value = default;
		if( reader.TokenType == JsonTokenType.String )
			return EnumPresets.TryParseName( reader.GetString(), ignoreCase: true, out value );
		if( reader.TokenType == JsonTokenType.Number )
			return reader.TryGetInt64( out long num )
				&& Enum.TryParse( num.ToString( CultureInfo.InvariantCulture ), out value )
				&& Enum.IsDefined( value );
		reader.Skip();
		return false;
	}

	public override TEnum Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		=> TryRead( ref reader, out TEnum parsed ) ? parsed : fallback;

	public override void Write( Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options )
		=> writer.WriteStringValue( Enum.GetName( value ) ?? Enum.GetName( fallback ) );
}

public sealed class NullableSafeEnumJsonConverter<TEnum> : JsonConverter<TEnum?>
	where TEnum : struct, Enum
{
	public override TEnum? Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		=> reader.TokenType != JsonTokenType.Null && SafeEnumJsonConverter<TEnum>.TryRead( ref reader, out TEnum parsed ) ? parsed : null;

	public override void Write( Utf8JsonWriter writer, TEnum? value, JsonSerializerOptions options )
	{
		if( value is { } defined && Enum.IsDefined( defined ) )
			writer.WriteStringValue( Enum.GetName( defined ) );
		else
			writer.WriteNullValue();
	}
}

/// <summary>Contract for presets keyed by an enum value so lookup and parsing share one zero-reflection generic helper.</summary>
public interface INamedPreset<out TEnum> where TEnum : struct, Enum
{
	TEnum Name { get; }
}

/// <summary>Shared O(1) enum-indexed preset lookup and strict enum name parsing.</summary>
public static class EnumPresets
{
	/// <summary>Looks up a preset by its enum key in O(1) when ordered by enum value, falling back to a linear scan.</summary>
	public static TItem Find<TEnum, TItem>( IReadOnlyList<TItem> items, TEnum key, string kind )
		where TEnum : struct, Enum
		where TItem : INamedPreset<TEnum>
	{
		int idx = Unsafe.SizeOf<TEnum>() == sizeof( int ) ? Unsafe.As<TEnum, int>( ref key ) : -1;
		if( (uint)idx < (uint)items.Count && EqualityComparer<TEnum>.Default.Equals( items[ idx ].Name, key ) )
			return items[ idx ];
		for( int i = 0; i < items.Count; i++ )
		{
			if( EqualityComparer<TEnum>.Default.Equals( items[ i ].Name, key ) )
				return items[ i ];
		}
		throw new InvalidOperationException( $"Unknown {kind} '{key}'." );
	}

	/// <summary>Looks up a preset by its enum key, falling back to <paramref name="fallback"/> when undefined.</summary>
	public static TItem FindOrDefault<TEnum, TItem>( IReadOnlyList<TItem> items, TEnum key, TEnum fallback, string kind )
		where TEnum : struct, Enum
		where TItem : INamedPreset<TEnum>
		=> Find( items, ValidOr( key, fallback ), kind );

	/// <summary>Returns <paramref name="value"/> when defined in <typeparamref name="TEnum"/>, else <paramref name="fallback"/>.</summary>
	public static TEnum ValidOr<TEnum>( TEnum value, TEnum fallback ) where TEnum : struct, Enum
		=> Enum.IsDefined( value ) ? value : fallback;

	/// <summary>Parses a non-numeric enum name into a defined value.</summary>
	internal static bool TryParseName<TEnum>( string? text, bool ignoreCase, out TEnum value ) where TEnum : struct, Enum
	{
		value = default;
		return !string.IsNullOrWhiteSpace( text )
			&& !long.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _ )
			&& Enum.TryParse( text, ignoreCase, out value )
			&& Enum.IsDefined( value );
	}

	/// <summary>Parses a saved enum name strictly (rejecting numeric values); unknown or missing names give <paramref name="fallback"/>.</summary>
	public static TEnum Parse<TEnum>( string? text, TEnum fallback ) where TEnum : struct, Enum
		=> TryParseName( text, ignoreCase: false, out TEnum value ) ? value : fallback;
}
