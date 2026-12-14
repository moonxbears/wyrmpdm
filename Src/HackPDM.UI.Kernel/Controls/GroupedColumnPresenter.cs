using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>
/// Dynamic <see cref="TableViewColumn"/> rendering plugin-contributed <see cref="EntryColumnContribution"/>
/// values or custom <see cref="IComponentFactory{TContext}"/> cells without reflection or XAML edits.
/// </summary>
internal sealed partial class DynamicEntryTableColumn : TableViewColumn
{
	private readonly EntryColumnContribution _contribution;
	private readonly IUiComponentRegistry? _components;

	public DynamicEntryTableColumn( EntryColumnContribution contribution, IUiComponentRegistry? components )
	{
		ArgumentNullException.ThrowIfNull( contribution );
		this._contribution = contribution;
		this._components = components;
		this.Header = contribution.Header;
		this.SortMemberPath = contribution.ColumnKey;
		this.CanSort = contribution.SortKeySelector is not null || contribution.FormatText is not null;
		this.CanReorder = true;
		this.CanResize = true;
		this.IsReadOnly = true;
	}

	public override FrameworkElement GenerateElement( TableViewCell cell, object? dataItem )
	{
		if( dataItem is EntryRow row ) {
			return this.CreateElementForRow( row );
		}
		return this.CreateTextCell( string.Empty );
	}

	public override FrameworkElement GenerateEditingElement( TableViewCell cell, object? dataItem )
	{
		return this.GenerateElement( cell, dataItem );
	}

	public override void RefreshElement( TableViewCell cell, object? dataItem )
	{
		if( dataItem is not EntryRow row ) {
			return;
		}
		if( !string.IsNullOrWhiteSpace( this._contribution.CellComponentFactoryKey ) && this._components is not null ) {
			cell.Content = this.CreateElementForRow( row );
			return;
		}
		if( cell.Content is TextBlock tb ) {
			tb.Text = this._contribution.FormatText( row );
		} else {
			cell.Content = this.CreateTextCell( this._contribution.FormatText( row ) );
		}
	}

	public override object? GetCellContent( object? dataItem )
	{
		return dataItem is EntryRow row ? this._contribution.FormatText( row ) : null;
	}

	private FrameworkElement CreateElementForRow( EntryRow row )
	{
		if( !string.IsNullOrWhiteSpace( this._contribution.CellComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( this._contribution.CellComponentFactoryKey, row, out UIElement? custom )
			&& custom is not null ) {
			UIElement decorated = this._components.ApplyDecorators( this._contribution.ContributionId, custom, row );
			if( decorated is FrameworkElement fe ) {
				return fe;
			}
			return new ContentPresenter { Content = decorated };
		}

		return this.CreateTextCell( this._contribution.FormatText( row ) );
	}

	private TextBlock CreateTextCell( string text )
	{
		TextBlock tb = new()
		{
			Text = text,
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
		};
		if( ResolveStyle( "EntryCellTextBlockStyle" ) is { } style ) {
			tb.Style = style;
		}
		if( this._contribution.IsRightAligned ) {
			tb.HorizontalAlignment = HorizontalAlignment.Right;
			tb.TextAlignment = TextAlignment.Right;
		}
		return tb;
	}

	private static Style? ResolveStyle( string key )
	{
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( key, out object? val )
			&& val is Style style ) {
			return style;
		}
		return null;
	}
}

/// <summary>
/// Unified dual-renderer column builder driving BOTH <see cref="EntryTableView"/> columns
/// AND Skia <c>GroupedEntryContainer</c> headers/rows from <see cref="EntryColumnContribution"/> snapshots.
/// </summary>
internal static class GroupedColumnPresenter
{
	public const string GroupedRowTag = "GroupedEntryRow";

	private static readonly Dictionary<string, string> s_builtInCellTemplates = new( StringComparer.OrdinalIgnoreCase )
	{
		[ nameof( EntryRow.Name ) ] = "EntryNameCellTemplate",
		[ nameof( EntryRow.Type ) ] = "EntryTypeCellTemplate",
		[ nameof( EntryRow.Size ) ] = "SizeCellTemplate",
		[ nameof( EntryRow.Status ) ] = "StatusCellTemplate",
		[ nameof( EntryRow.Checkout ) ] = "EntryCheckoutCellTemplate",
		[ nameof( EntryRow.LocalDate ) ] = "EntryLocalDateCellTemplate",
		[ nameof( EntryRow.RemoteDate ) ] = "EntryRemoteDateCellTemplate",
	};

	private sealed class PooledGroupedRowState
	{
		public long LayoutVersion = -1;
		public int TypographyRevision = -1;
		public bool ShowIconColumn;
		public FileStatus? AppliedStatus;
		public ContentPresenter? IconPresenter;
		public readonly List<(string ColumnKey, FrameworkElement Cell, TextBlock? TextBlock, ContentPresenter? CustomHost)> Cells = [];
	}

	private static readonly ConditionalWeakTable<Control, ContentPresenter> s_containerPresenters = new();
	private static readonly ConditionalWeakTable<Grid, PooledGroupedRowState> s_rowStates = new();

	/// <summary>Populates <see cref="EntryTableView.Columns"/> from active <see cref="EntryColumnContribution"/>s.</summary>
	public static void BuildEntryTableColumns(
		EntryTableView table,
		IReadOnlyList<EntryColumnContribution> columns,
		ResourceDictionary? pageResources,
		IUiComponentRegistry? components,
		bool showIconColumn )
	{
		ArgumentNullException.ThrowIfNull( table );
		ArgumentNullException.ThrowIfNull( columns );

		table.Columns.Clear();

		if( showIconColumn && TryResolveTemplate( pageResources, "IconCellTemplate" ) is { } iconTemplate ) {
			table.Columns.Add( new TableViewTemplateColumn {
				Width = new GridLength( RowSizing.ComputeTableIconColumnWidth( table, RowSizing.Typography ) ),
				CanReorder = true,
				CanResize = true,
				CanSort = false,
				CellTemplate = iconTemplate,
			} );
		}

		for( int i = 0; i < columns.Count; i++ ) {
			EntryColumnContribution col = columns[ i ];
			if( !col.VisibleByDefault || string.Equals( col.ColumnKey, "Icon", StringComparison.OrdinalIgnoreCase ) ) {
				continue;
			}

			TableViewColumn tableCol = CreateEntryTableColumn( col, pageResources, components );
			table.Columns.Add( tableCol );
		}
	}

	/// <summary>Builds dynamic sort header columns and clickable buttons for Skia <c>GroupedSortHeaderGrid</c>.</summary>
	public static IDisposable BuildSortHeader(
		Grid headerGrid,
		IReadOnlyList<GroupedColumnLayoutItem> layout,
		IReadOnlyDictionary<string, EntryColumnContribution> columnsByKey,
		bool showIconColumn,
		(string Field, bool Descending)? activeSort,
		Style? sortButtonStyle,
		Action<string> onSortClick )
	{
		ArgumentNullException.ThrowIfNull( headerGrid );
		ArgumentNullException.ThrowIfNull( layout );
		ArgumentNullException.ThrowIfNull( columnsByKey );
		ArgumentNullException.ThrowIfNull( onSortClick );

		UiSubscriptionScope scope = new();
		headerGrid.ColumnDefinitions.Clear();
		headerGrid.Children.Clear();

		double iconWidth = showIconColumn ? RowSizing.ComputeGroupedIconColumnWidth( RowSizing.Typography ) : 0;
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( iconWidth ) } );

		for( int i = 0; i < layout.Count; i++ ) {
			GroupedColumnLayoutItem item = layout[ i ];
			headerGrid.ColumnDefinitions.Add( CreateColumnDefinition( item ) );

			bool rightAligned = columnsByKey.TryGetValue( item.Property, out EntryColumnContribution? col ) && col.IsRightAligned;
			bool isSorted = activeSort is (string activeField, _) && string.Equals( activeField, item.Property, StringComparison.OrdinalIgnoreCase );
			string caption = isSorted
				? $"{item.Header} {( activeSort!.Value.Descending ? "▼" : "▲" )}"
				: item.Header;

			Button button = new()
			{
				Content = caption,
				Tag = item.Property,
				FontWeight = isSorted ? FontWeights.SemiBold : FontWeights.Medium,
				HorizontalAlignment = HorizontalAlignment.Stretch,
				HorizontalContentAlignment = rightAligned ? HorizontalAlignment.Right : HorizontalAlignment.Left,
			};
			if( sortButtonStyle is not null ) {
				button.Style = sortButtonStyle;
			}

			string fieldKey = item.Property;
			RoutedEventHandler clickHandler = ( _, _ ) => onSortClick( fieldKey );
			button.Click += clickHandler;
			scope.Add( () => button.Click -= clickHandler );

			Grid.SetColumn( button, item.GridColumnIndex );
			headerGrid.Children.Add( button );
		}

		return scope;
	}

	/// <summary>Updates sort arrow captions on an already-built <c>GroupedSortHeaderGrid</c>.</summary>
	public static void UpdateSortHeaderArrows(
		Grid headerGrid,
		IReadOnlyList<GroupedColumnLayoutItem> layout,
		(string Field, bool Descending)? activeSort )
	{
		Dictionary<string, string> headersByKey = new( layout.Count, StringComparer.OrdinalIgnoreCase );
		for( int i = 0; i < layout.Count; i++ ) {
			headersByKey[ layout[ i ].Property ] = layout[ i ].Header;
		}

		foreach( UIElement child in headerGrid.Children ) {
			if( child is not Button { Tag: string colField } btn ) {
				continue;
			}
			string label = headersByKey.TryGetValue( colField, out string? h ) ? h : colField;
			bool active = activeSort is (string activeField, _) && string.Equals( activeField, colField, StringComparison.OrdinalIgnoreCase );
			btn.Content = active ? $"{label} {( activeSort!.Value.Descending ? "▼" : "▲" )}" : label;
			btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
		}
	}

	/// <summary>Updates column widths on an already-built <c>GroupedSortHeaderGrid</c> without rebuilding buttons.</summary>
	public static void ApplyHeaderWidths( Grid headerGrid, IReadOnlyList<GroupedColumnLayoutItem> layout, bool showIconColumn )
	{
		if( headerGrid.ColumnDefinitions.Count != layout.Count + 1 ) {
			return;
		}
		headerGrid.ColumnDefinitions[ 0 ].Width = new GridLength( showIconColumn ? RowSizing.ComputeGroupedIconColumnWidth( RowSizing.Typography ) : 0 );
		for( int i = 0; i < layout.Count; i++ ) {
			ApplyColumnDefinitionSizing( headerGrid.ColumnDefinitions[ layout[ i ].GridColumnIndex ], layout[ i ] );
		}
	}

	/// <summary>Binds a realized Skia grouped <see cref="ListViewItem"/> container dynamically for any column count.</summary>
	public static bool ApplyRow(
		Control container,
		EntryRow entryRow,
		IReadOnlyList<GroupedColumnLayoutItem> layout,
		IReadOnlyDictionary<string, EntryColumnContribution> columnsByKey,
		bool showIconColumn,
		long layoutVersion,
		DataTemplate? iconCellTemplate,
		IUiComponentRegistry? components )
	{
		ArgumentNullException.ThrowIfNull( container );
		ArgumentNullException.ThrowIfNull( entryRow );
		ArgumentNullException.ThrowIfNull( layout );
		ArgumentNullException.ThrowIfNull( columnsByKey );

		if( ResolveGroupedRowGrid( container ) is not { } rowGrid ) {
			return false;
		}
		ApplyRowGrid( rowGrid, entryRow, layout, columnsByKey, showIconColumn, layoutVersion, iconCellTemplate, components );
		return true;
	}

	/// <summary>Binds a realized grouped row <see cref="Grid"/> directly when already resolved from its template.</summary>
	public static void ApplyRowGrid(
		Grid rowGrid,
		EntryRow entryRow,
		IReadOnlyList<GroupedColumnLayoutItem> layout,
		IReadOnlyDictionary<string, EntryColumnContribution> columnsByKey,
		bool showIconColumn,
		long layoutVersion,
		DataTemplate? iconCellTemplate,
		IUiComponentRegistry? components )
	{
		ArgumentNullException.ThrowIfNull( rowGrid );
		ArgumentNullException.ThrowIfNull( entryRow );
		ArgumentNullException.ThrowIfNull( layout );
		ArgumentNullException.ThrowIfNull( columnsByKey );

		int typographyRevision = RowSizing.SettingsRevision;
		PooledGroupedRowState state = s_rowStates.GetOrCreateValue( rowGrid );
		if( state.LayoutVersion != layoutVersion || state.ShowIconColumn != showIconColumn || state.Cells.Count != layout.Count ) {
			RebuildRowStructure( rowGrid, state, layout, columnsByKey, showIconColumn, layoutVersion, iconCellTemplate );
			state.TypographyRevision = typographyRevision;
			state.AppliedStatus = null;
		} else if( state.TypographyRevision != typographyRevision ) {
			ApplyHeaderWidths( rowGrid, layout, showIconColumn );
			state.TypographyRevision = typographyRevision;
		}

		Brush? statusBg = StatusBrushes.ForGroupedRow( entryRow.Status );
		if( !ReferenceEquals( rowGrid.Background, statusBg ) ) {
			rowGrid.Background = statusBg;
		}

		if( state.IconPresenter is not null ) {
			state.IconPresenter.Content = entryRow;
		}

		bool statusChanged = state.AppliedStatus != entryRow.Status;
		for( int i = 0; i < state.Cells.Count; i++ ) {
			(string columnKey, FrameworkElement cellElement, TextBlock? textBlock, ContentPresenter? customHost) = state.Cells[ i ];
			if( !columnsByKey.TryGetValue( columnKey, out EntryColumnContribution? col ) ) {
				continue;
			}

			if( customHost is not null && !string.IsNullOrWhiteSpace( col.CellComponentFactoryKey ) && components is not null ) {
				if( components.TryCreateElement( col.CellComponentFactoryKey, entryRow, out UIElement? custom ) && custom is not null ) {
					customHost.Content = components.ApplyDecorators( col.ContributionId, custom, entryRow );
				} else {
					customHost.Content = null;
				}
				continue;
			}

			if( textBlock is not null ) {
				textBlock.Text = col.FormatText( entryRow );
				if( statusChanged && string.Equals( columnKey, nameof( EntryRow.Status ), StringComparison.OrdinalIgnoreCase ) ) {
					textBlock.FontWeight = FontWeights.SemiBold;
					SolidColorBrush? statusBrush = StatusBrushes.TextBrush( entryRow.Status );
					if( statusBrush is not null ) {
						textBlock.Foreground = statusBrush;
					} else {
						textBlock.ClearValue( TextBlock.ForegroundProperty );
					}
					ToolTipService.SetToolTip( cellElement, FileStatusDescriptionConverter.Describe( entryRow.Status ) );
				}
			}
		}

		state.AppliedStatus = entryRow.Status;
	}

	private static Grid? ResolveGroupedRowGrid( Control container )
	{
		if( container is ContentControl contentControl
			&& contentControl.ContentTemplateRoot is Grid directGrid
			&& GroupedRowTag.Equals( directGrid.Tag ) ) {
			return directGrid;
		}
		if( s_containerPresenters.TryGetValue( container, out ContentPresenter? presenter )
			&& VisualTreeHelper.GetParent( presenter ) is not null ) {
			if( VisualTreeHelper.GetChildrenCount( presenter ) > 0
				&& VisualTreeHelper.GetChild( presenter, 0 ) is Grid childGrid
				&& GroupedRowTag.Equals( childGrid.Tag ) ) {
				return childGrid;
			}
			return null;
		}
		Grid? found = FindGroupedRowGrid( container );
		if( found is not null && VisualTreeHelper.GetParent( found ) is ContentPresenter parentPresenter ) {
			s_containerPresenters.AddOrUpdate( container, parentPresenter );
		}
		return found;
	}

	private static void RebuildRowStructure(
		Grid rowGrid,
		PooledGroupedRowState state,
		IReadOnlyList<GroupedColumnLayoutItem> layout,
		IReadOnlyDictionary<string, EntryColumnContribution> columnsByKey,
		bool showIconColumn,
		long layoutVersion,
		DataTemplate? iconCellTemplate )
	{
		rowGrid.ColumnDefinitions.Clear();
		rowGrid.Children.Clear();
		state.Cells.Clear();
		state.IconPresenter = null;
		state.LayoutVersion = layoutVersion;
		state.ShowIconColumn = showIconColumn;

		double iconWidth = showIconColumn ? RowSizing.ComputeGroupedIconColumnWidth( RowSizing.Typography ) : 0;
		rowGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( iconWidth ) } );

		if( showIconColumn && iconCellTemplate is not null ) {
			ContentPresenter iconHost = new() { ContentTemplate = iconCellTemplate };
			Grid.SetColumn( iconHost, 0 );
			rowGrid.Children.Add( iconHost );
			state.IconPresenter = iconHost;
		}

		Style? compactTextStyle = ResolveStyle( "CompactCellTextBlockStyle" );
		Style? detailTextStyle = ResolveStyle( "DetailCellTextBlockStyle" );

		for( int i = 0; i < layout.Count; i++ ) {
			GroupedColumnLayoutItem item = layout[ i ];
			rowGrid.ColumnDefinitions.Add( CreateColumnDefinition( item ) );

			columnsByKey.TryGetValue( item.Property, out EntryColumnContribution? col );
			if( col is not null && !string.IsNullOrWhiteSpace( col.CellComponentFactoryKey ) ) {
				ContentPresenter host = new() { Tag = item.Property };
				Grid.SetColumn( host, item.GridColumnIndex );
				rowGrid.Children.Add( host );
				state.Cells.Add( (item.Property, host, null, host) );
				continue;
			}

			bool rightAligned = col?.IsRightAligned == true;
			TextBlock tb = new()
			{
				Tag = item.Property,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
			};
			Style? style = rightAligned ? detailTextStyle ?? compactTextStyle : compactTextStyle;
			if( style is not null ) {
				tb.Style = style;
			}
			if( rightAligned ) {
				tb.HorizontalAlignment = HorizontalAlignment.Right;
				tb.TextAlignment = TextAlignment.Right;
			}
			Grid.SetColumn( tb, item.GridColumnIndex );
			rowGrid.Children.Add( tb );
			state.Cells.Add( (item.Property, tb, tb, null) );
		}
	}

	private static TableViewColumn CreateEntryTableColumn(
		EntryColumnContribution col,
		ResourceDictionary? pageResources,
		IUiComponentRegistry? components )
	{
		if( string.IsNullOrWhiteSpace( col.CellComponentFactoryKey )
			&& s_builtInCellTemplates.TryGetValue( col.ColumnKey, out string? templateKey )
			&& TryResolveTemplate( pageResources, templateKey ) is { } template ) {
			return new TableViewTemplateColumn {
				Header = col.Header,
				SortMemberPath = col.ColumnKey,
				CellTemplate = template,
				CanSort = true,
				CanReorder = true,
				CanResize = true,
			};
		}

		return new DynamicEntryTableColumn( col, components );
	}

	private static ColumnDefinition CreateColumnDefinition( GroupedColumnLayoutItem item )
	{
		ColumnDefinition colDef = new();
		ApplyColumnDefinitionSizing( colDef, item );
		return colDef;
	}

	private static void ApplyColumnDefinitionSizing( ColumnDefinition colDef, GroupedColumnLayoutItem item )
	{
		if( item.AutoSize ) {
			colDef.MinWidth = Math.Max( 160, item.MinWidth );
			colDef.Width = new GridLength( 1, GridUnitType.Star );
		} else {
			colDef.MinWidth = 0;
			colDef.Width = new GridLength( RowSizing.ScaledColumnWidth( item.Width ) );
		}
	}

	private static Grid? FindGroupedRowGrid( Control container )
	{
		Grid? match = null;
		VisualTreeWalker.Walk( container, node => {
			if( match is not null ) {
				return false;
			}
			if( node is Grid g && GroupedRowTag.Equals( g.Tag ) ) {
				match = g;
				return false;
			}
			return true;
		} );
		return match;
	}

	private static DataTemplate? TryResolveTemplate( ResourceDictionary? pageResources, string key )
	{
		if( pageResources is not null && pageResources.TryGetValue( key, out object? local ) && local is DataTemplate localTpl ) {
			return localTpl;
		}
		if( Application.Current?.Resources is { } appRes && appRes.TryGetValue( key, out object? app ) && app is DataTemplate appTpl ) {
			return appTpl;
		}
		return null;
	}

	private static Style? ResolveStyle( string key )
	{
		if( Application.Current?.Resources is { } appRes && appRes.TryGetValue( key, out object? value ) && value is Style style ) {
			return style;
		}
		return null;
	}
}