using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Services;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.FileManager;

public readonly record struct ResolvedColumnSpec(
	string Header,
	int DisplayIndex,
	bool AutoSize,
	double Width,
	double MinWidth );

public readonly record struct GroupedColumnLayoutItem(
	string Property,
	string Header,
	int GridColumnIndex,
	bool AutoSize,
	double Width,
	double MinWidth );

/// <summary>Pure-C# column width, order, and persistence rules integrating both saved column state and <see cref="EntryColumnContribution"/> slots.</summary>
public static class ColumnRules
{
	private const double MinSavedWidth = 48;
	private const double MinMeasuredWidth = 40;
	private const double DefaultAutoMinWidth = 180;
	private const double DefaultFixedWidth = 100;
	private const double DefaultDateWidth = 180;

	public static IReadOnlyList<string> DefaultGroupedColumnOrder { get; } =
	[
		nameof( EntryRow.Name ),
		nameof( EntryRow.Type ),
		nameof( EntryRow.Size ),
		nameof( EntryRow.Status ),
		nameof( EntryRow.Checkout ),
		nameof( EntryRow.LocalDate ),
		nameof( EntryRow.RemoteDate ),
	];

	public static double MinVisibleWidth( string property )
	{
		return property switch {
			nameof( EntryRow.Type ) => 74,
			nameof( EntryRow.Size ) => 90,
			nameof( EntryRow.Status ) => 70,
			nameof( EntryRow.Checkout ) => 106,
			nameof( EntryRow.LocalDate ) or nameof( EntryRow.RemoteDate ) => DefaultDateWidth,
			_ => 0,
		};
	}

	public static bool MigrateLegacyColumns( Dictionary<string, OdooEntryColumnID?> savedColumns )
	{
		ArgumentNullException.ThrowIfNull( savedColumns );
		if( !savedColumns.Remove( nameof( EntryRow.FullName ) ) ) {
			return false;
		}

		bool anyAutoSize = false;
		List<OdooEntryColumn> remaining = [];
		foreach( OdooEntryColumnID? entry in savedColumns.Values ) {
			if( entry?.Column is not { } col ) {
				continue;
			}
			if( col.AutoSize ) {
				anyAutoSize = true;
			}
			remaining.Add( col );
		}

		if( !anyAutoSize
			&& savedColumns.TryGetValue( nameof( EntryRow.Name ), out OdooEntryColumnID? nameEntry )
			&& nameEntry?.Column is { } nameCol ) {
			nameCol.AutoSize = true;
		}

		remaining.Sort( static ( a, b ) => a.DisplayIndex.CompareTo( b.DisplayIndex ) );
		int nextIndex = 0;
		for( int i = 0; i < remaining.Count; i++ ) {
			OdooEntryColumn col = remaining[ i ];
			if( col.DisplayIndex >= 0 ) {
				col.DisplayIndex = nextIndex++;
			}
		}

		return true;
	}

	public static ResolvedColumnSpec ResolveColumn( string property, OdooEntryColumnID? savedEntry, OdooEntryColumnID? defaultEntry )
	{
		OdooEntryColumn? cfg = ( savedEntry ?? defaultEntry )?.Column;
		string header = cfg?.Header is { Length: > 0 } h ? h : property;
		int displayIndex = cfg?.DisplayIndex ?? -1;

		if( cfg is { AutoSize: true } ) {
			double minWidth = cfg.Width >= MinSavedWidth ? cfg.Width : DefaultAutoMinWidth;
			return new ResolvedColumnSpec( header, displayIndex, AutoSize: true, Width: minWidth, MinWidth: minWidth );
		}

		double width = cfg is { Width: >= MinSavedWidth } ? cfg.Width : DefaultFixedWidth;
		double minVisible = MinVisibleWidth( property );
		if( width < minVisible ) {
			width = minVisible;
		}
		return new ResolvedColumnSpec( header, displayIndex, AutoSize: false, Width: width, MinWidth: 0 );
	}

	public static ResolvedColumnSpec ResolveColumn( EntryColumnContribution contribution, OdooEntryColumnID? savedEntry )
	{
		ArgumentNullException.ThrowIfNull( contribution );
		OdooEntryColumn? cfg = savedEntry?.Column;
		string header = cfg?.Header is { Length: > 0 } h ? h : contribution.Header;
		int displayIndex = cfg?.DisplayIndex ?? -1;
		bool autoSize = cfg?.AutoSize ?? contribution.AutoSize;
		double minWidth = Math.Max( contribution.MinWidth, MinVisibleWidth( contribution.ColumnKey ) );

		if( autoSize ) {
			double autoMin = cfg is { Width: >= MinSavedWidth } ? Math.Max( cfg.Width, minWidth ) : Math.Max( DefaultAutoMinWidth, minWidth );
			return new ResolvedColumnSpec( header, displayIndex, AutoSize: true, Width: autoMin, MinWidth: autoMin );
		}

		double width = cfg is { Width: >= MinSavedWidth } ? cfg.Width : contribution.DefaultWidth;
		if( width < minWidth ) {
			width = minWidth;
		}
		return new ResolvedColumnSpec( header, displayIndex, AutoSize: false, Width: width, MinWidth: minWidth );
	}

	public static void SaveColumnState(
		Dictionary<string, OdooEntryColumnID?> map,
		string property,
		string? header,
		int fallbackIndex,
		int? order,
		bool isStar,
		bool isAbsolute,
		double widthValue,
		double actualWidth,
		double? minWidth,
		Func<double, double> toNormalWidth )
	{
		ArgumentNullException.ThrowIfNull( map );
		ArgumentNullException.ThrowIfNull( toNormalWidth );
		if( string.IsNullOrEmpty( property ) ) {
			return;
		}

		if( !map.TryGetValue( property, out OdooEntryColumnID? entry ) || entry is null ) {
			entry = new OdooEntryColumnID {
				BindingPath = property,
				Column = new OdooEntryColumn { Header = !string.IsNullOrEmpty( header ) ? header : property },
			};
			map[ property ] = entry;
		}

		OdooEntryColumn colCfg = entry.Column;
		colCfg.DisplayIndex = order is >= 0 ? order.Value : fallbackIndex;

		double measuredWidth = isAbsolute && widthValue >= MinMeasuredWidth ? widthValue : actualWidth;
		if( !isStar && measuredWidth >= MinMeasuredWidth ) {
			colCfg.AutoSize = false;
			colCfg.Width = Math.Round( isAbsolute ? toNormalWidth( measuredWidth ) : measuredWidth );
		} else if( isStar ) {
			colCfg.AutoSize = true;
			if( colCfg.Width < MinSavedWidth ) {
				colCfg.Width = Math.Max( DefaultAutoMinWidth, minWidth ?? DefaultAutoMinWidth );
			}
		}
	}

	public static string ResolveColumnHeader(
		string property,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? savedColumns,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? defaultColumns = null,
		IReadOnlyList<EntryColumnContribution>? contributedColumns = null )
	{
		if( string.IsNullOrEmpty( property ) ) {
			return string.Empty;
		}
		OdooEntryColumnID? saved = savedColumns is not null && savedColumns.TryGetValue( property, out OdooEntryColumnID? s ) ? s : null;
		if( contributedColumns is not null ) {
			for( int i = 0; i < contributedColumns.Count; i++ ) {
				if( string.Equals( contributedColumns[ i ].ColumnKey, property, StringComparison.OrdinalIgnoreCase ) ) {
					return ResolveColumn( contributedColumns[ i ], saved ).Header;
				}
			}
		}

		IReadOnlyDictionary<string, OdooEntryColumnID?> defaults = defaultColumns ?? new OdooEntryColumns().Columns;
		OdooEntryColumnID? def = defaults.TryGetValue( property, out OdooEntryColumnID? d ) ? d : null;
		return ResolveColumn( property, saved, def ).Header;
	}

	public static IReadOnlyList<GroupedColumnLayoutItem> ResolveGroupedColumns(
		IUiSlotReader slots,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? savedColumns = null )
	{
		ArgumentNullException.ThrowIfNull( slots );
		IReadOnlyList<EntryColumnContribution> contributed = slots.Get<EntryColumnContribution>( UiSlotKeys.FileManagerEntryColumns );
		return contributed.Count > 0
			? ResolveGroupedColumns( contributed, savedColumns )
			: ResolveGroupedColumns( savedColumns, defaultColumns: null );
	}

	public static IReadOnlyList<GroupedColumnLayoutItem> ResolveGroupedColumns(
		IReadOnlyList<EntryColumnContribution> contributedColumns,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? savedColumns = null )
	{
		ArgumentNullException.ThrowIfNull( contributedColumns );
		List<EntryColumnContribution> visible = new( contributedColumns.Count );
		for( int i = 0; i < contributedColumns.Count; i++ ) {
			if( contributedColumns[ i ].VisibleByDefault ) {
				visible.Add( contributedColumns[ i ] );
			}
		}

		bool anyAuto = visible.Any( c =>
			( savedColumns is not null && savedColumns.TryGetValue( c.ColumnKey, out OdooEntryColumnID? s ) && s?.Column.AutoSize == true )
			|| c.AutoSize );

		List<(string Property, ResolvedColumnSpec Spec, bool AutoSize, int DefaultSlot)> resolved = new( visible.Count );
		for( int i = 0; i < visible.Count; i++ ) {
			EntryColumnContribution col = visible[ i ];
			OdooEntryColumnID? saved = savedColumns is not null && savedColumns.TryGetValue( col.ColumnKey, out OdooEntryColumnID? s ) ? s : null;
			ResolvedColumnSpec spec = ResolveColumn( col, saved );
			bool autoSize = spec.AutoSize || ( !anyAuto && string.Equals( col.ColumnKey, nameof( EntryRow.Name ), StringComparison.Ordinal ) );
			resolved.Add( (col.ColumnKey, spec, autoSize, i) );
		}

		return FinalizeGroupedColumns( resolved );
	}

	public static IReadOnlyList<GroupedColumnLayoutItem> ResolveGroupedColumns(
		IReadOnlyDictionary<string, OdooEntryColumnID?>? savedColumns,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? defaultColumns = null )
	{
		IReadOnlyDictionary<string, OdooEntryColumnID?> defaults = defaultColumns ?? new OdooEntryColumns().Columns;
		bool anyAuto = savedColumns is not null && savedColumns.Values.Any( static c => c?.Column.AutoSize == true );

		List<(string Property, ResolvedColumnSpec Spec, bool AutoSize, int DefaultSlot)> resolved = new( DefaultGroupedColumnOrder.Count );
		for( int i = 0; i < DefaultGroupedColumnOrder.Count; i++ ) {
			string property = DefaultGroupedColumnOrder[ i ];
			OdooEntryColumnID? saved = savedColumns is not null && savedColumns.TryGetValue( property, out OdooEntryColumnID? s ) ? s : null;
			OdooEntryColumnID? def = defaults.TryGetValue( property, out OdooEntryColumnID? d ) ? d : null;
			ResolvedColumnSpec spec = ResolveColumn( property, saved, def );
			bool autoSize = spec.AutoSize || ( !anyAuto && string.Equals( property, nameof( EntryRow.Name ), StringComparison.Ordinal ) );
			resolved.Add( (property, spec, autoSize, i) );
		}

		return FinalizeGroupedColumns( resolved );
	}

	private static GroupedColumnLayoutItem[] FinalizeGroupedColumns(
		List<(string Property, ResolvedColumnSpec Spec, bool AutoSize, int DefaultSlot)> resolved )
	{
		resolved.Sort( static ( a, b ) => {
			int aOrder = a.Spec.DisplayIndex >= 0 ? a.Spec.DisplayIndex : int.MaxValue;
			int bOrder = b.Spec.DisplayIndex >= 0 ? b.Spec.DisplayIndex : int.MaxValue;
			int cmp = aOrder.CompareTo( bOrder );
			return cmp != 0 ? cmp : a.DefaultSlot.CompareTo( b.DefaultSlot );
		} );

		GroupedColumnLayoutItem[] items = new GroupedColumnLayoutItem[ resolved.Count ];
		for( int i = 0; i < resolved.Count; i++ ) {
			(string property, ResolvedColumnSpec spec, bool autoSize, int _) = resolved[ i ];
			double minWidth = autoSize ? Math.Max( DefaultAutoMinWidth, spec.MinWidth ) : spec.MinWidth;
			items[ i ] = new GroupedColumnLayoutItem(
				property,
				spec.Header,
				GridColumnIndex: i + 1,
				AutoSize: autoSize,
				Width: spec.Width,
				MinWidth: minWidth );
		}
		return items;
	}
}