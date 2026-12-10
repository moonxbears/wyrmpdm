using HackPDM.Core.Services;
using HackPDM.Presentation.Configuration;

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

/// <summary>Pure-C# column width, order, and persistence rules for the entry table.</summary>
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

	public static double MinVisibleWidth( string property ) => property switch
	{
		nameof( EntryRow.Type ) => 74,
		nameof( EntryRow.Size ) => 90,
		nameof( EntryRow.Status ) => 70,
		nameof( EntryRow.Checkout ) => 106,
		nameof( EntryRow.LocalDate ) or nameof( EntryRow.RemoteDate ) => DefaultDateWidth,
		_ => 0,
	};

	public static bool MigrateLegacyColumns( Dictionary<string, OdooEntryColumnID?> savedColumns )
	{
		ArgumentNullException.ThrowIfNull( savedColumns );
		if( !savedColumns.Remove( nameof( EntryRow.FullName ) ) )
			return false;

		bool anyAutoSize = false;
		List<OdooEntryColumn> remaining = [];
		foreach( OdooEntryColumnID? entry in savedColumns.Values )
		{
			if( entry?.Column is not { } col )
				continue;
			if( col.AutoSize )
				anyAutoSize = true;
			remaining.Add( col );
		}

		if( !anyAutoSize
			&& savedColumns.TryGetValue( nameof( EntryRow.Name ), out OdooEntryColumnID? nameEntry )
			&& nameEntry?.Column is { } nameCol )
		{
			nameCol.AutoSize = true;
		}

		remaining.Sort( static ( a, b ) => a.DisplayIndex.CompareTo( b.DisplayIndex ) );
		int nextIndex = 0;
		foreach( OdooEntryColumn col in remaining )
		{
			if( col.DisplayIndex >= 0 )
				col.DisplayIndex = nextIndex++;
		}

		return true;
	}

	public static ResolvedColumnSpec ResolveColumn( string property, OdooEntryColumnID? savedEntry, OdooEntryColumnID? defaultEntry )
	{
		OdooEntryColumn? cfg = ( savedEntry ?? defaultEntry )?.Column;
		string header = cfg?.Header is { Length: > 0 } h ? h : property;
		int displayIndex = cfg?.DisplayIndex ?? -1;

		if( cfg is { AutoSize: true } )
		{
			double minWidth = cfg.Width >= MinSavedWidth ? cfg.Width : DefaultAutoMinWidth;
			return new ResolvedColumnSpec( header, displayIndex, AutoSize: true, Width: minWidth, MinWidth: minWidth );
		}

		double width = cfg is { Width: >= MinSavedWidth } ? cfg.Width : DefaultFixedWidth;
		double minVisible = MinVisibleWidth( property );
		if( width < minVisible )
			width = minVisible;
		return new ResolvedColumnSpec( header, displayIndex, AutoSize: false, Width: width, MinWidth: 0 );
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
		if( string.IsNullOrEmpty( property ) )
			return;

		if( !map.TryGetValue( property, out OdooEntryColumnID? entry ) || entry is null )
		{
			entry = new OdooEntryColumnID
			{
				BindingPath = property,
				Column = new OdooEntryColumn { Header = !string.IsNullOrEmpty( header ) ? header : property },
			};
			map[ property ] = entry;
		}

		OdooEntryColumn colCfg = entry.Column;
		colCfg.DisplayIndex = order is >= 0 ? order.Value : fallbackIndex;

		double measuredWidth = isAbsolute && widthValue >= MinMeasuredWidth ? widthValue : actualWidth;
		if( !isStar && measuredWidth >= MinMeasuredWidth )
		{
			colCfg.AutoSize = false;
			colCfg.Width = Math.Round( isAbsolute ? toNormalWidth( measuredWidth ) : measuredWidth );
		}
		else if( isStar )
		{
			colCfg.AutoSize = true;
			if( colCfg.Width < MinSavedWidth )
				colCfg.Width = Math.Max( DefaultAutoMinWidth, minWidth ?? DefaultAutoMinWidth );
		}
	}

	public static string ResolveColumnHeader(
		string property,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? savedColumns,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? defaultColumns = null )
	{
		if( string.IsNullOrEmpty( property ) )
			return string.Empty;
		IReadOnlyDictionary<string, OdooEntryColumnID?> defaults = defaultColumns ?? new OdooEntryColumns().Columns;
		OdooEntryColumnID? saved = savedColumns is not null && savedColumns.TryGetValue( property, out OdooEntryColumnID? s ) ? s : null;
		OdooEntryColumnID? def = defaults.TryGetValue( property, out OdooEntryColumnID? d ) ? d : null;
		return ResolveColumn( property, saved, def ).Header;
	}

	public static IReadOnlyList<GroupedColumnLayoutItem> ResolveGroupedColumns(
		IReadOnlyDictionary<string, OdooEntryColumnID?>? savedColumns,
		IReadOnlyDictionary<string, OdooEntryColumnID?>? defaultColumns = null )
	{
		IReadOnlyDictionary<string, OdooEntryColumnID?> defaults = defaultColumns ?? new OdooEntryColumns().Columns;
		bool anyAuto = savedColumns is not null && savedColumns.Values.Any( static c => c?.Column.AutoSize == true );

		List<(string Property, ResolvedColumnSpec Spec, bool AutoSize, int DefaultSlot)> resolved = new( DefaultGroupedColumnOrder.Count );
		for( int i = 0; i < DefaultGroupedColumnOrder.Count; i++ )
		{
			string property = DefaultGroupedColumnOrder[ i ];
			OdooEntryColumnID? saved = savedColumns is not null && savedColumns.TryGetValue( property, out OdooEntryColumnID? s ) ? s : null;
			OdooEntryColumnID? def = defaults.TryGetValue( property, out OdooEntryColumnID? d ) ? d : null;
			ResolvedColumnSpec spec = ResolveColumn( property, saved, def );
			bool autoSize = spec.AutoSize || ( !anyAuto && string.Equals( property, nameof( EntryRow.Name ), StringComparison.Ordinal ) );
			resolved.Add( ( property, spec, autoSize, i ) );
		}

		resolved.Sort( static ( a, b ) =>
		{
			int aOrder = a.Spec.DisplayIndex >= 0 ? a.Spec.DisplayIndex : int.MaxValue;
			int bOrder = b.Spec.DisplayIndex >= 0 ? b.Spec.DisplayIndex : int.MaxValue;
			int cmp = aOrder.CompareTo( bOrder );
			return cmp != 0 ? cmp : a.DefaultSlot.CompareTo( b.DefaultSlot );
		} );

		GroupedColumnLayoutItem[] items = new GroupedColumnLayoutItem[ resolved.Count ];
		for( int i = 0; i < resolved.Count; i++ )
		{
			(string property, ResolvedColumnSpec spec, bool autoSize, int _) = resolved[ i ];
			double minWidth = autoSize ? Math.Max( DefaultAutoMinWidth, spec.MinWidth ) : 0;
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
