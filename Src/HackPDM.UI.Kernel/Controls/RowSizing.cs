using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using CommunityToolkit.Mvvm.ComponentModel;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

using BindableAttribute = Microsoft.UI.Xaml.Data.BindableAttribute;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>Shared scaled column widths, headers, and ordering for the grouped entry list so rows stay synced with saved column settings.</summary>
[Bindable]
public sealed partial class GroupedEntryColumnWidths : ObservableObject
{
	private readonly Dictionary<string, GroupedColumnLayoutItem> _byProperty = new( StringComparer.Ordinal );
	private IReadOnlyList<GroupedColumnLayoutItem> _layout;
	private double _scale;
	private double _padX;
	private double _tracking;
	private double _iconWidth;

	public GroupedEntryColumnWidths()
	{
		ITypographyController typography = RowSizing.Typography;
		_scale = typography.ColumnScale;
		_padX = typography.EffectiveCellPadX;
		_tracking = typography.EffectiveTracking;
		_iconWidth = RowSizing.ComputeGroupedIconColumnWidth( typography );
		_layout = ColumnRules.ResolveGroupedColumns( savedColumns: null );
		IndexLayout( _layout );
		RowSizing.RegisterGroupedColumns( this );
	}

	public event Action? LayoutChanged;

	public IReadOnlyList<GroupedColumnLayoutItem> Layout => _layout;
	public GridLength Icon => new( _iconWidth );
	public GridLength Name => GetWidthForProperty( "Name" );
	public double NameMinWidth => GetMinWidthForProperty( "Name" );
	public GridLength Type => GetWidthForProperty( "Type" );
	public GridLength Size => GetWidthForProperty( "Size" );
	public GridLength Status => GetWidthForProperty( "Status" );
	public GridLength Checkout => GetWidthForProperty( "Checkout" );
	public GridLength LocalDate => GetWidthForProperty( "LocalDate" );
	public GridLength RemoteDate => GetWidthForProperty( "RemoteDate" );

	public GridLength GetWidthForProperty( string property )
	{
		if( _byProperty.TryGetValue( property, out GroupedColumnLayoutItem item ) )
			return item.AutoSize ? new GridLength( 1, GridUnitType.Star ) : Scale( item.Width );
		return property switch
		{
			"Name" => new GridLength( 1, GridUnitType.Star ),
			"Type" => Scale( 74 ),
			"Size" => Scale( 90 ),
			"Status" => Scale( 70 ),
			"Checkout" => Scale( 106 ),
			"LocalDate" or "RemoteDate" => Scale( 180 ),
			_ => Scale( 100 ),
		};
	}

	public double GetMinWidthForProperty( string property )
		=> _byProperty.TryGetValue( property, out GroupedColumnLayoutItem item ) && item.AutoSize
			? Math.Max( 160, item.MinWidth )
			: 0;

	public int GetGridColumnForProperty( string property )
		=> _byProperty.TryGetValue( property, out GroupedColumnLayoutItem item ) ? item.GridColumnIndex : -1;

	public string GetHeaderForProperty( string property )
		=> _byProperty.TryGetValue( property, out GroupedColumnLayoutItem item ) ? item.Header : property;

	public void ApplyColumns( OdooEntryColumns columnsSettings )
	{
		ArgumentNullException.ThrowIfNull( columnsSettings );
		ApplyColumns( ColumnRules.ResolveGroupedColumns( columnsSettings.Columns ) );
	}

	public void ApplyColumns( IReadOnlyList<GroupedColumnLayoutItem> layout )
	{
		ArgumentNullException.ThrowIfNull( layout );
		_layout = layout;
		IndexLayout( layout );
		OnPropertyChanged( string.Empty );
		LayoutChanged?.Invoke();
	}

	private GridLength Scale( double baseWidth ) => new( RowSizing.ScaledColumnWidth( baseWidth ) );

	private void IndexLayout( IReadOnlyList<GroupedColumnLayoutItem> layout )
	{
		_byProperty.Clear();
		for( int i = 0; i < layout.Count; i++ )
			_byProperty[ layout[ i ].Property ] = layout[ i ];
	}

	internal void UpdateScale( double scale, double iconWidth )
	{
		ITypographyController typography = RowSizing.Typography;
		if( Math.Abs( _scale - scale ) < 1e-6
			&& Math.Abs( _iconWidth - iconWidth ) < 1e-6
			&& Math.Abs( _padX - typography.EffectiveCellPadX ) < 1e-6
			&& Math.Abs( _tracking - typography.EffectiveTracking ) < 1e-6 )
			return;
		_scale = scale;
		_padX = typography.EffectiveCellPadX;
		_tracking = typography.EffectiveTracking;
		_iconWidth = iconWidth;
		OnPropertyChanged( string.Empty );
		LayoutChanged?.Invoke();
	}
}

/// <summary>
/// Scales row heights, tree heights, font sizes, cell padding, tracking, icons, and fixed-width columns
/// using <see cref="ITypographyController"/>.
/// </summary>
public static class RowSizing
{
	private const double TableMinGap = 4;
	private const double IconVerticalPadTotal = 4.0;
	private const double FolderIconVerticalPadTotal = 10.0;
	private const double GroupedEntryBaseHeight = 26.0;
	private const double IconBaseRatio = 29.0 / 24.0;
	private const double ColumnChromeOverhead = 16.0;
	private const double DefaultNonTextWidth = ColumnChromeOverhead + 12.0;
	private const int PruneInterval = 256;

	private sealed class AppliedStyleState
	{
		public int Revision;
		public double RowHeight = double.NaN;
		public int CellCount = -1;
	}

	private static readonly DefaultKernelTypographyController FallbackTypography = new();
	private static readonly List<WeakReference<FrameworkElement>> Rows = [];
	private static readonly List<WeakReference<GroupedEntryColumnWidths>> GroupedColumnSets = [];
	private static readonly ConditionalWeakTable<DependencyObject, AppliedStyleState> StyledContainers = new();
	private static int _settingsRevision = 1;
	private static int _registrationsSincePrune;

	public static readonly DependencyProperty BaseHeightProperty = DependencyProperty.RegisterAttached(
		"BaseHeight", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.RegisterAttached(
		"BaseFontSize", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN, OnBaseChanged ) );

	public static readonly DependencyProperty ScalesColumnsProperty = DependencyProperty.RegisterAttached(
		"ScalesColumns", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false, OnBaseChanged ) );

	public static readonly DependencyProperty ScalesIconProperty = DependencyProperty.RegisterAttached(
		"ScalesIcon", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false, OnBaseChanged ) );

	private static readonly DependencyProperty BaseWidthProperty = DependencyProperty.RegisterAttached(
		"BaseWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty AppliedWidthProperty = DependencyProperty.RegisterAttached(
		"AppliedWidth", typeof( double ), typeof( RowSizing ), new PropertyMetadata( double.NaN ) );

	private static readonly DependencyProperty RegisteredProperty = DependencyProperty.RegisterAttached(
		"Registered", typeof( bool ), typeof( RowSizing ), new PropertyMetadata( false ) );

	public static double GetBaseHeight( DependencyObject element ) => (double)element.GetValue( BaseHeightProperty );
	public static void SetBaseHeight( DependencyObject element, double value ) => element.SetValue( BaseHeightProperty, value );

	public static double GetBaseFontSize( DependencyObject element ) => (double)element.GetValue( BaseFontSizeProperty );
	public static void SetBaseFontSize( DependencyObject element, double value ) => element.SetValue( BaseFontSizeProperty, value );

	public static bool GetScalesColumns( DependencyObject element ) => (bool)element.GetValue( ScalesColumnsProperty );
	public static void SetScalesColumns( DependencyObject element, bool value ) => element.SetValue( ScalesColumnsProperty, value );

	public static bool GetScalesIcon( DependencyObject element ) => (bool)element.GetValue( ScalesIconProperty );
	public static void SetScalesIcon( DependencyObject element, bool value ) => element.SetValue( ScalesIconProperty, value );

	internal static ITypographyController Typography
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			? sp?.GetOptional<ITypographyController>() ?? FallbackTypography
			: FallbackTypography;

	private static double ColumnScale => Typography.ColumnScale;

	private static double FontTrackScale
	{
		get
		{
			ITypographyController typography = Typography;
			return ( typography.EffectiveListFontSize / DisplaySettings.DefaultListFont )
				* ( 1.0 + Math.Max( 0, typography.EffectiveTracking * 2.5 ) );
		}
	}

	internal static double ScaledColumnWidth( double normalWidth )
	{
		double textPart = Math.Max( 10, normalWidth - DefaultNonTextWidth );
		return Math.Max( 26, Math.Round( textPart * FontTrackScale + ColumnChromeOverhead + 2 * Typography.EffectiveCellPadX ) );
	}

	/// <summary>Sets a column to <paramref name="normalWidth"/> (its width at Medium text), scaled to font, tracking, and cell padding.</summary>
	public static void SetColumnWidth( TableViewColumn column, double normalWidth )
	{
		column.SetValue( BaseWidthProperty, normalWidth );
		double width = ScaledColumnWidth( normalWidth );
		column.SetValue( AppliedWidthProperty, width );
		column.Width = new GridLength( width );
	}

	/// <summary>A width shown on screen, converted back to its size at Medium text (for saving).</summary>
	public static double NormalWidth( double shownWidth )
		=> Math.Max( 26, ( shownWidth - ColumnChromeOverhead - 2 * Typography.EffectiveCellPadX ) / FontTrackScale + DefaultNonTextWidth );

	/// <summary>Scales a table's fixed-width columns to the text size; a column the user resized keeps its new size.</summary>
	public static void ScaleColumns( TableView table )
	{
		ITypographyController typography = Typography;
		foreach( TableViewColumn column in table.Columns )
		{
			if( !column.Width.IsAbsolute )
				continue;
			if( column is TableViewTemplateColumn && column.SortMemberPath is null && !column.CanSort )
			{
				double rowH = table.RowHeight > 0 ? table.RowHeight : typography.ComputeRowHeight( DisplaySettings.DefaultRowHeight );
				double iconH = ComputeIconHeight( rowH );
				double iconColW = Math.Ceiling( Math.Round( iconH * IconBaseRatio ) + 2 + typography.EffectiveCellPadX * 2 );
				column.SetValue( BaseWidthProperty, iconColW / typography.ColumnScale );
				column.SetValue( AppliedWidthProperty, iconColW );
				column.Width = new GridLength( iconColW );
				continue;
			}
			double shown = column.Width.Value;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			double applied = (double)column.GetValue( AppliedWidthProperty );
			if( double.IsNaN( baseWidth ) )
				baseWidth = shown;
			else if( !double.IsNaN( applied ) && Math.Abs( applied - shown ) > 0.5 )
				baseWidth = NormalWidth( shown );
			SetColumnWidth( column, baseWidth );
		}
	}

	internal static double ComputeIconHeight( double containerRowHeight )
		=> Math.Max( 12, Math.Round( containerRowHeight - IconVerticalPadTotal ) );

	internal static double ComputeGroupedIconColumnWidth( ITypographyController typography )
	{
		double rowH = Math.Max( DisplaySettings.MinRowHeight, typography.ComputeRowHeight( GroupedEntryBaseHeight ) );
		double iconH = ComputeIconHeight( rowH );
		return Math.Ceiling( Math.Round( iconH * IconBaseRatio ) + 6 );
	}

	private static IReadOnlyList<GroupedColumnLayoutItem>? _lastGroupedLayout;

	public static event Action? GroupedColumnsChanged;

	internal static void RegisterGroupedColumns( GroupedEntryColumnWidths widths )
	{
		GroupedColumnSets.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		GroupedColumnSets.Add( new( widths ) );
		if( _lastGroupedLayout is { } latest )
			widths.ApplyColumns( latest );
	}

	/// <summary>Applies resolved grouped column widths, headers, and ordering to every live grouped column set.</summary>
	public static void ApplyGroupedColumns( IReadOnlyList<GroupedColumnLayoutItem> layout )
	{
		ArgumentNullException.ThrowIfNull( layout );
		_lastGroupedLayout = layout;
		ForEachAlive( GroupedColumnSets, widths => widths.ApplyColumns( layout ) );
		GroupedColumnsChanged?.Invoke();
	}

	/// <summary>Resizes every list, tree, icon, and table row on screen to the current typography settings.</summary>
	public static void RefreshAll()
	{
		_settingsRevision++;
		ITypographyController typography = Typography;
		double scale = typography.ColumnScale;
		double groupedIconWidth = ComputeGroupedIconColumnWidth( typography );

		double storedRowHeight = HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.GetOptional<IUiConfigStore>() is { } store
			? store.GlobalData.ColumnsSettings.RowHeight
			: DisplaySettings.DefaultRowHeight;
		double entryRowH = typography.ComputeRowHeight(
			Math.Clamp( storedRowHeight, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight ) );
		EntryIcons.UpdateTargetDipSize( ComputeIconHeight( entryRowH ) );
		ForEachAlive( GroupedColumnSets, widths => widths.UpdateScale( scale, groupedIconWidth ) );
		GroupedColumnsChanged?.Invoke();

		HashSet<TreeView> treesToRefresh = [];
		ForEachAlive( Rows, element => Apply( element, treesToRefresh ) );

		IFolderTreeDecorator? treeDecorator = sp?.GetOptional<IFolderTreeDecorator>();
		if( treeDecorator is not null )
		{
			foreach( TreeView tree in treesToRefresh )
				treeDecorator.OnThemeOrLayoutChanged( tree, tree.SelectedNode, refreshBrushes: false );
		}
	}

	private static void ForEachAlive<T>( List<WeakReference<T>> list, Action<T> action ) where T : class
	{
		list.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		foreach( WeakReference<T> entry in list )
		{
			if( entry.TryGetTarget( out T? target ) )
				action( target );
		}
	}

	private static void OnBaseChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement element )
			return;
		if( !(bool)element.GetValue( RegisteredProperty ) )
		{
			element.SetValue( RegisteredProperty, true );
			Rows.Add( new( element ) );
			if( ++_registrationsSincePrune >= PruneInterval )
			{
				_registrationsSincePrune = 0;
				Rows.RemoveAll( static r => !r.TryGetTarget( out _ ) );
			}

			if( element is TableView table )
			{
				table.Loaded += static ( sender, _ ) =>
				{
					TableView tv = (TableView)sender;
					ScaleColumns( tv );
					ITypographyController typography = Typography;
					double? rowH = tv.RowHeight > 0 ? tv.RowHeight : null;
					ApplySubtreeVisuals( tv, typography, includeHeaders: true, rowH );
					tv.DispatcherQueue?.TryEnqueue( () => ApplySubtreeVisuals( tv, Typography, includeHeaders: true, tv.RowHeight > 0 ? tv.RowHeight : null ) );
				};
				table.ContainerContentChanging += static ( sender, args ) =>
				{
					if( args.InRecycleQueue || args.ItemContainer is not FrameworkElement container )
						return;
					TableView? tv = sender as TableView;
					if( !(bool)container.GetValue( RegisteredProperty ) )
					{
						container.SetValue( RegisteredProperty, true );
						container.Loaded += ( s, _ ) => ApplyTableRowIfStale( (FrameworkElement)s, tv );
					}
					if( container.IsLoaded )
						ApplyTableRowIfStale( container, tv );
				};
			}
			else if( element is TreeViewItem item )
				item.Loaded += static ( sender, _ ) => ApplyTreeItemVisualsIfStale( (TreeViewItem)sender, Typography );
			else if( element is Grid grid )
				grid.Loaded += static ( sender, _ ) => { if( GetScalesColumns( (Grid)sender ) ) ScaleGridColumns( (Grid)sender ); };
		}
		Apply( element, treesToRefresh: null );
	}

	private static void ScaleGridColumns( Grid grid )
	{
		double scale = ColumnScale;
		foreach( ColumnDefinition column in grid.ColumnDefinitions )
		{
			if( !column.Width.IsAbsolute )
				continue;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			if( double.IsNaN( baseWidth ) )
				column.SetValue( BaseWidthProperty, baseWidth = column.Width.Value );
			column.Width = new GridLength( Math.Round( baseWidth * scale ) );
		}
	}

	private static void Apply( FrameworkElement element, HashSet<TreeView>? treesToRefresh )
	{
		ITypographyController typography = Typography;
		if( GetScalesIcon( element ) )
		{
			ApplyIconScale( element, typography );
			return;
		}
		if( element is Grid grid && GetScalesColumns( grid ) )
			ScaleGridColumns( grid );

		double baseFont = GetBaseFontSize( element );
		if( !double.IsNaN( baseFont ) && element is Control control )
		{
			double targetFont = Math.Max( DisplaySettings.MinListFont, typography.EffectiveListFontSize );
			FontFamily targetFamily = typography.CurrentFontFamily;
			if( Math.Abs( control.FontSize - targetFont ) > 0.05 )
				control.FontSize = targetFont;
			if( !ReferenceEquals( control.FontFamily, targetFamily ) )
				control.FontFamily = targetFamily;
#if WINDOWS
			int spacing = typography.CharacterSpacing;
			if( control.CharacterSpacing != spacing )
				control.CharacterSpacing = spacing;
#endif
		}

		double baseHeight = GetBaseHeight( element );
		if( double.IsNaN( baseHeight ) )
			return;

		if( element is TableView table )
		{
			double height = typography.ComputeRowHeight( baseHeight );
			double minHeight = Math.Max( 0, height - TableMinGap );
			if( Math.Abs( table.RowMinHeight - minHeight ) > 0.05 )
				table.RowMinHeight = minHeight;
			if( Math.Abs( table.RowHeight - height ) > 0.05 )
				table.RowHeight = height;
			EntryIcons.UpdateTargetDipSize( ComputeIconHeight( height ) );
			double headerH = Math.Clamp( Math.Round( typography.EffectiveChromeFontSize + 14 ), 22, 46 );
			double headerMinH = Math.Max( 0, headerH - TableMinGap );
			if( Math.Abs( table.HeaderRowHeight - headerH ) > 0.05 )
				table.HeaderRowHeight = headerH;
			if( Math.Abs( table.HeaderRowMinHeight - headerMinH ) > 0.05 )
				table.HeaderRowMinHeight = headerMinH;
			if( table.IsLoaded )
			{
				ScaleColumns( table );
				ApplySubtreeVisuals( table, typography, includeHeaders: true, height );
			}
		}
		else if( element is TreeViewItem treeItem )
		{
			double treeH = typography.ComputeTreeRowHeight();
			if( Math.Abs( treeItem.MinHeight - treeH ) > 0.05 )
				treeItem.MinHeight = treeH;
			if( treeItem.IsLoaded )
			{
				ApplyTreeItemVisualsIfStale( treeItem, typography );
				if( treesToRefresh is not null && treeItem.FindAncestor<TreeView>() is { } tree )
					treesToRefresh.Add( tree );
			}
		}
		else
		{
			double height = Math.Max( DisplaySettings.MinRowHeight, typography.ComputeRowHeight( baseHeight ) );
			if( Math.Abs( element.MinHeight - height ) > 0.05 )
				element.MinHeight = height;
			if( element.IsLoaded )
			{
				AppliedStyleState state = StyledContainers.GetOrCreateValue( element );
				if( state.Revision != _settingsRevision || Math.Abs( state.RowHeight - height ) > 0.05 )
				{
					ApplySubtreeVisuals( element, typography, includeHeaders: false, height );
					state.Revision = _settingsRevision;
					state.RowHeight = height;
				}
			}
		}
	}

	private static void ApplyIconScale( FrameworkElement element, ITypographyController typography, double? containerRowHeight = null )
	{
		double rowH = containerRowHeight ?? ResolveIconContainerRowHeight( element, typography );
		double h = ComputeIconHeight( rowH );
		double w = Math.Round( h * IconBaseRatio );
		if( Math.Abs( element.Height - h ) > 0.05 )
			element.Height = h;
		if( Math.Abs( element.Width - w ) > 0.05 )
			element.Width = w;
	}

	private static double ResolveIconContainerRowHeight( FrameworkElement element, ITypographyController typography )
	{
		if( element.FindAncestor<TableView>() is { } table )
		{
			if( table.RowHeight > 0 )
				return table.RowHeight;
			double bh = GetBaseHeight( table );
			return typography.ComputeRowHeight( double.IsNaN( bh ) ? DisplaySettings.DefaultRowHeight : bh );
		}
		if( element.FindAncestor<ListViewItem>() is { } item )
		{
			double bh = GetBaseHeight( item );
			if( !double.IsNaN( bh ) )
				return Math.Max( DisplaySettings.MinRowHeight, typography.ComputeRowHeight( bh ) );
		}
		return typography.ComputeRowHeight( DisplaySettings.DefaultRowHeight );
	}

	private static void ApplyTableRowIfStale( FrameworkElement row, TableView? table )
	{
		ITypographyController typography = Typography;
		double rowH = table is { RowHeight: > 0 }
			? table.RowHeight
			: typography.ComputeRowHeight( DisplaySettings.DefaultRowHeight );
		int cellCount = row is TableViewRow tableRow ? tableRow.Cells.Count : -1;

		AppliedStyleState state = StyledContainers.GetOrCreateValue( row );
		if( state.Revision == _settingsRevision
			&& Math.Abs( state.RowHeight - rowH ) < 0.05
			&& ( cellCount < 0 || ( cellCount > 0 && state.CellCount == cellCount ) ) )
		{
			return;
		}

		ApplySubtreeVisuals( row, typography, includeHeaders: false, rowH );
		state.Revision = _settingsRevision;
		state.RowHeight = rowH;
		state.CellCount = cellCount;

		if( cellCount == 0 )
			row.DispatcherQueue?.TryEnqueue( () => ApplyTableRowIfStale( row, table ) );
	}

	private static void ApplySubtreeVisuals(
		DependencyObject root,
		ITypographyController typography,
		bool includeHeaders,
		double? containerRowHeight = null )
	{
		FontFamily font = typography.CurrentFontFamily;
		int spacing = typography.CharacterSpacing;
		double listFont = typography.EffectiveListFontSize;
		double headerFont = Math.Max( DisplaySettings.MinListFont, typography.EffectiveChromeFontSize - 1.5 );
		Thickness cellPad = new( typography.EffectiveCellPadX, 0, typography.EffectiveCellPadX, 0 );

		VisualTreeWalker.Walk( root, node =>
		{
			switch( node )
			{
				case TableViewColumnHeader header when includeHeaders:
					if( !ReferenceEquals( header.FontFamily, font ) )
						header.FontFamily = font;
					if( Math.Abs( header.FontSize - headerFont ) > 0.05 )
						header.FontSize = headerFont;
#if WINDOWS
					if( header.CharacterSpacing != spacing )
						header.CharacterSpacing = spacing;
#endif
					if( header.Padding != cellPad )
						header.Padding = cellPad;
					return true;
				case TableViewRow row:
					if( !ReferenceEquals( row.FontFamily, font ) )
						row.FontFamily = font;
					if( Math.Abs( row.FontSize - listFont ) > 0.05 )
						row.FontSize = listFont;
					return true;
				case TableViewCell cell:
					if( cell.Padding != cellPad )
						cell.Padding = cellPad;
					if( Math.Abs( cell.FontSize - listFont ) > 0.05 )
						cell.FontSize = listFont;
					return true;
				case TextBlock tb when !VisualTreeWalker.IsIconFont( tb.FontFamily ):
					if( !ReferenceEquals( tb.FontFamily, font ) )
						tb.FontFamily = font;
					if( tb.CharacterSpacing != spacing )
						tb.CharacterSpacing = spacing;
					double targetSize = includeHeaders && tb.FindAncestor<TableViewColumnHeader>() is not null ? headerFont : listFont;
					if( Math.Abs( tb.FontSize - targetSize ) > 0.05 )
						tb.FontSize = targetSize;
					return true;
				case FrameworkElement fe when GetScalesIcon( fe ):
					ApplyIconScale( fe, typography, containerRowHeight );
					return false;
				default:
					return true;
			}
		} );
	}

	private static void ApplyTreeItemVisualsIfStale( TreeViewItem item, ITypographyController typography )
	{
		double treeH = typography.ComputeTreeRowHeight();
		AppliedStyleState state = StyledContainers.GetOrCreateValue( item );
		if( state.Revision == _settingsRevision && Math.Abs( state.RowHeight - treeH ) < 0.05 )
			return;

		double listFont = typography.EffectiveListFontSize;
		double badgeFont = Math.Max( 8.5, listFont - 2.5 );
		double iconSize = Math.Clamp( Math.Round( treeH - FolderIconVerticalPadTotal ), 14, 28 );
		FontFamily font = typography.CurrentFontFamily;
		int spacing = typography.CharacterSpacing;

		if( Math.Abs( item.MinHeight - treeH ) > 0.05 )
			item.MinHeight = treeH;

		VisualTreeWalker.Walk( item, node =>
		{
			if( !ReferenceEquals( node, item ) && node is TreeViewItem )
				return false;
			switch( node )
			{
				case FrameworkElement fe when fe is ListViewItemPresenter || fe.Name is "ContentPresenterGrid" or "ContentPresenter":
					if( Math.Abs( fe.MinHeight - treeH ) > 0.05 )
						fe.MinHeight = treeH;
					return true;
				case FolderIcon icon:
					if( Math.Abs( icon.IconSize - iconSize ) > 0.05 )
						icon.IconSize = iconSize;
					return false;
				case TextBlock tb when !VisualTreeWalker.IsIconFont( tb.FontFamily ):
					if( !ReferenceEquals( tb.FontFamily, font ) )
						tb.FontFamily = font;
					if( tb.CharacterSpacing != spacing )
						tb.CharacterSpacing = spacing;
					double targetFont = tb.Parent is Border ? badgeFont : listFont;
					if( Math.Abs( tb.FontSize - targetFont ) > 0.05 )
						tb.FontSize = targetFont;
					return true;
				default:
					return true;
			}
		} );

		state.Revision = _settingsRevision;
		state.RowHeight = treeH;
	}
}
