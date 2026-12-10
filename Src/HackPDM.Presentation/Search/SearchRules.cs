using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Presentation.Pipelines;

namespace HackPDM.Presentation.Search;

/// <summary>Pure WinUI-free query building, operator filtering, property filter validation, and status formatting rules.</summary>
public static class SearchRules
{
	public const string UnsetOperatorLabel = "is unset";

	private static readonly Operators[] FileNameOperators =
	[
		Operators.ILike,
		Operators.Equal,
		Operators.NotEqual,
		Operators.Like,
		Operators.LikeEqual,
		Operators.ILikeEqual,
		Operators.NotLike,
		Operators.NotILike,
	];

	private static readonly Operators[] TextPropertyOperators =
	[
		Operators.Equal,
		Operators.NotEqual,
		Operators.ILike,
		Operators.ILikeEqual,
		Operators.Like,
		Operators.LikeEqual,
		Operators.NotILike,
		Operators.NotLike,
		Operators.In,
		Operators.NotIn,
		Operators.Unset,
	];

	private static readonly Operators[] NumberPropertyOperators =
	[
		Operators.Equal,
		Operators.NotEqual,
		Operators.GreaterThan,
		Operators.GreaterThanOrEqual,
		Operators.LessThan,
		Operators.LessThanOrEqual,
		Operators.In,
		Operators.NotIn,
		Operators.Unset,
	];

	private static readonly Operators[] DatePropertyOperators =
	[
		Operators.Equal,
		Operators.NotEqual,
		Operators.GreaterThan,
		Operators.GreaterThanOrEqual,
		Operators.LessThan,
		Operators.LessThanOrEqual,
		Operators.In,
		Operators.NotIn,
		Operators.Unset,
	];

	private static readonly Operators[] YesNoPropertyOperators =
	[
		Operators.Equal,
		Operators.NotEqual,
		Operators.Unset,
	];

	private static readonly OperatorsRow[] FileNameOperatorRows = BuildOperatorRows( FileNameOperators );
	private static readonly OperatorsRow[] TextPropertyOperatorRows = BuildOperatorRows( TextPropertyOperators );
	private static readonly OperatorsRow[] NumberPropertyOperatorRows = BuildOperatorRows( NumberPropertyOperators );
	private static readonly OperatorsRow[] DatePropertyOperatorRows = BuildOperatorRows( DatePropertyOperators );
	private static readonly OperatorsRow[] YesNoPropertyOperatorRows = BuildOperatorRows( YesNoPropertyOperators );

	public static string FormatOperatorLabel( Operators op )
		=> op == Operators.Unset ? UnsetOperatorLabel : OperatorNames.ToOdoo( op );

	public static OperatorsRow CreateOperatorRow( Operators op )
	{
		string label = FormatOperatorLabel( op );
		return new OperatorsRow {
			Operator = op,
			Name = label,
			Text = label,
		};
	}

	public static bool OperatorRequiresValue( Operators op ) => op != Operators.Unset;

	public static bool IsListOperator( Operators op ) => op is Operators.In or Operators.NotIn;

	public static IReadOnlyList<Operators> GetFileNameOperators() => FileNameOperators;

	public static IReadOnlyList<OperatorsRow> GetFileNameOperatorRows() => FileNameOperatorRows;

	public static IReadOnlyList<Operators> GetPropertyOperators( string? propType, ISearchFilterRegistry? contributors = null )
	{
		IReadOnlyList<Operators> baseOps = NormalizePropType( propType ) switch
		{
			"number" => NumberPropertyOperators,
			"date" => DatePropertyOperators,
			"yesno" => YesNoPropertyOperators,
			_ => TextPropertyOperators,
		};

		if( contributors is null ) {
			return baseOps;
		}

		IReadOnlyList<ISearchFilterContributor> list = contributors.GetContributors();
		if( list.Count == 0 ) {
			return baseOps;
		}

		List<Operators> merged = [ .. baseOps ];
		for( int i = 0; i < list.Count; i++ ) {
			if( list[ i ].GetAdditionalOperators( propType ) is not { Count: > 0 } extra ) {
				continue;
			}
			for( int j = 0; j < extra.Count; j++ ) {
				if( !merged.Contains( extra[ j ] ) ) {
					merged.Add( extra[ j ] );
				}
			}
		}
		return merged;
	}

	public static IReadOnlyList<OperatorsRow> GetPropertyOperatorRows( string? propType, ISearchFilterRegistry? contributors = null )
	{
		if( contributors is null || contributors.GetContributors().Count == 0 ) {
			return NormalizePropType( propType ) switch {
				"number" => NumberPropertyOperatorRows,
				"date" => DatePropertyOperatorRows,
				"yesno" => YesNoPropertyOperatorRows,
				_ => TextPropertyOperatorRows,
			};
		}

		IReadOnlyList<Operators> merged = GetPropertyOperators( propType, contributors );
		OperatorsRow[] rows = new OperatorsRow[ merged.Count ];
		for( int i = 0; i < merged.Count; i++ ) {
			rows[ i ] = CreateOperatorRow( merged[ i ] );
		}
		return rows;
	}

	public static bool IsPropertyOperatorAllowed( Operators op, string? propType, ISearchFilterRegistry? contributors = null )
	{
		return GetPropertyOperators( propType, contributors ).Contains( op );
	}

	public static IReadOnlyList<string> SplitListValues( string? rawValue )
	{
		if( string.IsNullOrWhiteSpace( rawValue ) )
			return Array.Empty<string>();
		return rawValue.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
	}

	public static string NormalizePropertyFilterValue( Operators op, string? rawValue )
	{
		if( !OperatorRequiresValue( op ) )
			return string.Empty;
		if( IsListOperator( op ) )
			return string.Join( ", ", SplitListValues( rawValue ) );
		return rawValue ?? string.Empty;
	}

	public static bool AreRemoteFiltersEnabled( bool localOnly ) => !localOnly;

	public static bool IsLocalOnlyEnabled(
		bool checkedOutMe,
		bool deletedRemotely,
		bool allVersions = false,
		bool presentLocally = false )
		=> !checkedOutMe && !deletedRemotely && !allVersions && !presentLocally;

	public static bool TryParseMaxResults( string? raw, out int maxResults )
		=> int.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxResults ) && maxResults > 0;

	public static (bool IsValid, string? ErrorMessage) ValidatePropertyFilter(
		SearchPropertiesRow? property,
		OperatorsRow? op,
		string? rawValue,
		string? propType,
		ISearchFilterRegistry? contributors = null )
	{
		if( property is null || op is null ) {
			return (false, "Select both a Property and a Comparer before adding a filter.");
		}

		if( contributors is not null ) {
			IReadOnlyList<ISearchFilterContributor> list = contributors.GetContributors();
			for( int i = 0; i < list.Count; i++ ) {
				if( list[ i ].ValidateFilter( property, op.Operator, rawValue, propType ) is { } customResult ) {
					return customResult;
				}
			}
		}

		string propName = !string.IsNullOrWhiteSpace( property.Name ) ? property.Name : $"#{property.ID}";
		string? normalizedType = NormalizePropType( propType );
		if( !IsPropertyOperatorAllowed( op.Operator, normalizedType, contributors ) ) {
			return (false, $"Comparer '{FormatOperatorLabel( op.Operator )}' is not supported for property '{propName}'.");
		}

		if( !OperatorRequiresValue( op.Operator ) ) {
			return (true, null);
		}

		if( IsListOperator( op.Operator ) ) {
			return ValidateListValues( propName, op.Operator, rawValue, normalizedType );
		}

		string trimmed = rawValue?.Trim() ?? string.Empty;
		return ValidateSingleValue( propName, trimmed, normalizedType );
	}

	public static EntrySearchQuery BuildQuery(
		string? fileName,
		string? comparerRepr,
		bool checkedOutMe,
		bool deletedRemotely,
		bool localOnly,
		int maxResults,
		IReadOnlyList<SearchPropertiesRow> activeProperties,
		bool allVersions = false,
		bool presentLocally = false,
		ISearchFilterRegistry? contributors = null )
	{
		List<SearchPropertiesRow> props = localOnly ? [] : new List<SearchPropertiesRow>( activeProperties );
		if( contributors is not null ) {
			IReadOnlyList<ISearchFilterContributor> list = contributors.GetContributors();
			if( list.Count > 0 ) {
				Dictionary<string, object?> extraParams = new( StringComparer.Ordinal );
				SearchQueryContributionContext ctx = new( fileName, localOnly, props, extraParams );
				for( int i = 0; i < list.Count; i++ ) {
					list[ i ].ContributeToQuery( ctx );
				}
			}
		}

		return new EntrySearchQuery(
			fileName ?? string.Empty,
			comparerRepr ?? "=",
			checkedOutMe,
			deletedRemotely,
			localOnly,
			maxResults,
			localOnly ? Array.Empty<SearchPropertiesRow>() : props,
			AllVersions: !localOnly && allVersions,
			PresentLocally: !localOnly && presentLocally );
	}

	public static string FormatSearchStatusText( Result<List<SearchRow>> result )
	{
		if( !result.Ok )
			return $"Search failed: {result.Error ?? "unknown error"}";
		return ( result.Value?.Count ?? 0 ) switch {
			0 => "No matching files found.",
			1 => "1 file found",
			int count => $"{count} files found",
		};
	}

	public static bool HasSessionOrLookupsChanged(
		string? previousAccountKey,
		string currentAccountKey,
		object? previousLookups,
		object currentLookups )
		=> !ReferenceEquals( previousLookups, currentLookups )
			|| ( previousAccountKey is not null && !string.Equals( previousAccountKey, currentAccountKey, StringComparison.OrdinalIgnoreCase ) );

	private static OperatorsRow[] BuildOperatorRows( Operators[] operators )
	{
		OperatorsRow[] rows = new OperatorsRow[ operators.Length ];
		for( int i = 0; i < operators.Length; i++ )
			rows[ i ] = CreateOperatorRow( operators[ i ] );
		return rows;
	}

	private static string? NormalizePropType( string? propType )
		=> string.IsNullOrWhiteSpace( propType ) ? null : propType.Trim().ToLowerInvariant();

	private static (bool IsValid, string? ErrorMessage) ValidateListValues(
		string propName,
		Operators op,
		string? rawValue,
		string? normalizedType )
	{
		IReadOnlyList<string> items = SplitListValues( rawValue );
		if( items.Count == 0 )
			return (false, $"Property '{propName}' requires at least one comma-separated value for '{FormatOperatorLabel( op )}'.");

		foreach( string item in items ) {
			(bool itemValid, string? itemError) = ValidateSingleValue( propName, item, normalizedType );
			if( !itemValid )
				return (false, itemError);
		}
		return (true, null);
	}

	private static (bool IsValid, string? ErrorMessage) ValidateSingleValue(
		string propName,
		string trimmed,
		string? normalizedType )
		=> normalizedType switch {
			"number" when !double.TryParse( trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double num ) || !double.IsFinite( num )
				=> (false, $"Property '{propName}' requires a valid number."),
			"yesno" when !TryParseYesNo( trimmed )
				=> (false, $"Property '{propName}' requires true/false (or yes/no, 1/0)."),
			"date" when trimmed.Length == 0 || !DateTime.TryParse( trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _ )
				=> (false, $"Property '{propName}' requires a valid date."),
			_ => (true, null),
		};

	private static bool TryParseYesNo( string trimmed )
		=> trimmed.ToLowerInvariant() is "true" or "yes" or "1" or "false" or "no" or "0";
}