using System.Text.Json;

namespace HackPDM.Core.Primitives;

/// <summary>Zero-reflection <see cref="JsonElement"/> property extraction and deep-cloning helpers.</summary>
public static class JsonObjectCloner
{
	public static Dictionary<string, JsonElement> CloneObjectProperties( JsonElement obj )
	{
		Dictionary<string, JsonElement> dict = new( StringComparer.Ordinal );
		foreach( JsonProperty prop in obj.EnumerateObject() )
			dict[ prop.Name ] = prop.Value.Clone();
		return dict;
	}

	public static bool TryKind( JsonElement obj, string property, JsonValueKind kind, out JsonElement value )
		=> obj.TryGetProperty( property, out value ) && value.ValueKind == kind;

	public static string? OptionalString( JsonElement obj, string property )
		=> TryKind( obj, property, JsonValueKind.String, out JsonElement el ) ? el.GetString() : null;
}
