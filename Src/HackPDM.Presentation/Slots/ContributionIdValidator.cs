using System;

namespace HackPDM.Presentation.Slots;

/// <summary>Validates stable hierarchical identifiers used across slots, commands, shortcuts, and pipelines.</summary>
public static class ContributionIdValidator
{
	public static string Validate( string id, string paramName )
	{
		if( string.IsNullOrWhiteSpace( id ) ) {
			throw new ArgumentException( "Contribution identifier must not be null or whitespace.", paramName );
		}

		string trimmed = id.Trim();
		if( trimmed.Length != id.Length ) {
			throw new ArgumentException( $"Contribution identifier '{id}' must not contain leading or trailing whitespace.", paramName );
		}

		if( id[ 0 ] == '.' || id[ ^1 ] == '.' ) {
			throw new ArgumentException( $"Contribution identifier '{id}' must not start or end with a dot.", paramName );
		}

		bool prevDot = false;
		for( int i = 0; i < id.Length; i++ ) {
			char c = id[ i ];
			if( c == '.' ) {
				if( prevDot ) {
					throw new ArgumentException( $"Contribution identifier '{id}' must not contain consecutive dots.", paramName );
				}
				prevDot = true;
				continue;
			}

			prevDot = false;
			if( !IsAllowedChar( c ) ) {
				throw new ArgumentException(
					$"Contribution identifier '{id}' contains invalid character '{c}'. Use ASCII letters, digits, '.', '-', or '_'.",
					paramName );
			}
		}

		return id;
	}

	private static bool IsAllowedChar( char c )
	{
		return char.IsAsciiLetterOrDigit( c ) || c is '-' or '_';
	}
}