using System;
using System.Collections.Generic;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>Shared scaled column widths for the grouped entry list so rows do not attach per-row <c>Loaded</c> handlers.</summary>
[Bindable]
public sealed partial class GroupedEntryColumnWidths : ObservableObject
{
	private double _scale = UIStorage.GlobalData.Accessibility.ColumnScale;

	public GroupedEntryColumnWidths() => RowSizing.RegisterGroupedColumns( this );

	public GridLength Icon => Scale( 36 );
	public GridLength Type => Scale( 75 );
	public GridLength Size => Scale( 75 );
	public GridLength Status => Scale( 105 );
	public GridLength Checkout => Scale( 95 );
	public GridLength LocalDate => Scale( 140 );
	public GridLength RemoteDate => Scale( 140 );

	private GridLength Scale( double baseWidth ) => new( Math.Round( baseWidth * _scale ) );

	internal void UpdateScale( double scale )
	{
		if( Math.Abs( _scale - scale ) < 1e-6 )
			return;
		_scale = scale;
		OnPropertyChanged( string.Empty );
	}
}

/// <summary>
/// Scales row heights, tree heights, font sizes, cell padding, tracking, icons, and fixed-width columns
/// for Settings → Accessibility.
/// </summary>
public static class RowSizing
{
	private const double TableMinGap = 4;
	private const double MinFontSize = 9;
	private const double IconBaseRatio = 28.0 / 22.0;
	private const int PruneInterval = 256;

	private static readonly List<WeakReference<FrameworkElement>> Rows = [];
	private static readonly List<WeakReference<GroupedEntryColumnWidths>> GroupedColumnSets = [];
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

	private static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;
	private static double ColumnScale => Settings.ColumnScale;

	/// <summary>Sets a column to <paramref name="normalWidth"/> (its width at Medium text), scaled to the text size.</summary>
	public static void SetColumnWidth( TableViewColumn column, double normalWidth )
	{
		column.SetValue( BaseWidthProperty, normalWidth );
		double width = Math.Round( normalWidth * ColumnScale );
		column.SetValue( AppliedWidthProperty, width );
		column.Width = new GridLength( width );
	}

	/// <summary>A width shown on screen, converted back to its size at Medium text (for saving).</summary>
	public static double NormalWidth( double shownWidth ) => shownWidth / ColumnScale;

	/// <summary>Scales a table's fixed-width columns to the text size; a column the user resized keeps its new size.</summary>
	public static void ScaleColumns( TableView table )
	{
		foreach( TableViewColumn column in table.Columns )
		{
			if( !column.Width.IsAbsolute )
				continue;
			double shown = column.Width.Value;
			double baseWidth = (double)column.GetValue( BaseWidthProperty );
			double applied = (double)column.GetValue( AppliedWidthProperty );
			if( double.IsNaN( baseWidth ) )
				baseWidth = shown;
			else if( !double.IsNaN( applied ) && Math.Abs( applied - shown ) > 0.5 )
				baseWidth = shown / ( applied / baseWidth );
			SetColumnWidth( column, baseWidth );
		}
	}

	internal static void RegisterGroupedColumns( GroupedEntryColumnWidths widths )
	{
		GroupedColumnSets.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		GroupedColumnSets.Add( new( widths ) );
	}

	/// <summary>Resizes every list, tree, icon, and table row on screen to the current settings.</summary>
	public static void RefreshAll()
	{
		double scale = ColumnScale;
		ForEachAlive( GroupedColumnSets, widths => widths.UpdateScale( scale ) );
		ForEachAlive( Rows, Apply );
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
				table.Loaded += static ( sender, _ ) => { ScaleColumns( (TableView)sender ); ApplySubtreeVisuals( (TableView)sender, Settings, includeHeaders: true ); };
				table.ContainerContentChanging += static ( _, args ) =>
				{
					if( !args.InRecycleQueue && args.ItemContainer is FrameworkElement container )
						ApplySubtreeVisuals( container, Settings, includeHeaders: false );
				};
			}
			else if( element is TreeViewItem item )
				item.Loaded += static ( sender, _ ) => ApplyTreeItemVisuals( (TreeViewItem)sender, Settings );
			else if( element is Grid grid )
				grid.Loaded += static ( sender, _ ) => { if( GetScalesColumns( (Grid)sender ) ) ScaleGridColumns( (Grid)sender ); };
		}
		Apply( element );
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

	private static void Apply( FrameworkElement element )
	{
		AccessibilitySettings settings = Settings;
		if( GetScalesIcon( element ) )
		{
			ApplyIconScale( element, settings );
			return;
		}
		if( element is Grid grid && GetScalesColumns( grid ) )
			ScaleGridColumns( grid );

		double baseFont = GetBaseFontSize( element );
		if( !double.IsNaN( baseFont ) && element is Control control )
		{
			control.FontSize = Math.Max( MinFontSize, baseFont + settings.ListFontDelta );
			control.FontFamily = AccessibilityService.CurrentFontFamily;
#if WINDOWS
			control.CharacterSpacing = settings.CharacterSpacing;
#endif
		}

		double baseHeight = GetBaseHeight( element );
		if( double.IsNaN( baseHeight ) )
			return;

		if( element is TableView table )
		{
			double height = settings.RowHeight( baseHeight );
			table.RowMinHeight = Math.Max( 0, height - TableMinGap );
			table.RowHeight = height;
			double headerH = Math.Clamp( Math.Round( settings.EffectiveChromeFontSize + 14 ), 22, 46 );
			table.HeaderRowHeight = headerH;
			table.HeaderRowMinHeight = Math.Max( 0, headerH - TableMinGap );
			if( table.IsLoaded )
			{
				ScaleColumns( table );
				ApplySubtreeVisuals( table, settings, includeHeaders: true );
			}
		}
		else if( element is TreeViewItem treeItem )
		{
			treeItem.MinHeight = settings.EffectiveTreeHeight();
			if( treeItem.IsLoaded )
				ApplyTreeItemVisuals( treeItem, settings );
		}
		else
		{
			element.MinHeight = Math.Max( AccessibilitySettings.MinRowHeight, settings.RowHeight( baseHeight ) );
			if( element.IsLoaded )
				ApplySubtreeVisuals( element, settings, includeHeaders: false );
		}
	}

	private static void ApplyIconScale( FrameworkElement element, AccessibilitySettings settings )
	{
		double h = Math.Clamp( Math.Round( settings.RowHeight( AccessibilitySettings.DefaultRowHeight ) * 0.62 ), 12, 22 );
		element.Height = h;
		element.Width = Math.Round( h * IconBaseRatio );
	}

	private static void ApplySubtreeVisuals( DependencyObject root, AccessibilitySettings settings, bool includeHeaders )
	{
		FontFamily font = AccessibilityService.CurrentFontFamily;
		int spacing = settings.CharacterSpacing;
		double listFont = settings.EffectiveListFontSize;
		double headerFont = Math.Max( MinFontSize, settings.EffectiveChromeFontSize - 1.5 );
		Thickness cellPad = new( settings.EffectiveCellPadX, 0, settings.EffectiveCellPadX, 0 );

		AccessibilityService.WalkVisualTree( root, node =>
		{
			switch( node )
			{
				case TableViewColumnHeader header when includeHeaders:
					header.FontFamily = font;
					header.FontSize = headerFont;
#if WINDOWS
					header.CharacterSpacing = spacing;
#endif
					header.Padding = cellPad;
					return true;
				case TableViewCell cell:
					cell.Padding = cellPad;
					return true;
				case TextBlock tb when !AccessibilityService.IsIconFont( tb.FontFamily ):
					tb.FontFamily = font;
					tb.CharacterSpacing = spacing;
					tb.FontSize = includeHeaders && tb.FindAncestor<TableViewColumnHeader>() is not null ? headerFont : listFont;
					return true;
				case FrameworkElement fe when GetScalesIcon( fe ):
					ApplyIconScale( fe, settings );
					return false;
				default:
					return true;
			}
		} );
	}

	private static void ApplyTreeItemVisuals( TreeViewItem item, AccessibilitySettings settings )
	{
		double treeH = settings.EffectiveTreeHeight();
		double listFont = settings.EffectiveListFontSize;
		double badgeFont = Math.Max( 8.5, listFont - 2.5 );
		double iconSize = Math.Clamp( Math.Round( treeH * 0.56 ), 12, 20 );
		FontFamily font = AccessibilityService.CurrentFontFamily;
		int spacing = settings.CharacterSpacing;

		AccessibilityService.WalkVisualTree( item, node =>
		{
			if( !ReferenceEquals( node, item ) && node is TreeViewItem )
				return false;
			switch( node )
			{
				case FrameworkElement fe when fe is ListViewItemPresenter || fe.Name is "ContentPresenterGrid" or "ContentPresenter":
					fe.MinHeight = treeH;
					return true;
				case FolderIcon icon:
					icon.IconSize = iconSize;
					return false;
				case TextBlock tb when !AccessibilityService.IsIconFont( tb.FontFamily ):
					tb.FontFamily = font;
					tb.CharacterSpacing = spacing;
					tb.FontSize = tb.Parent is Border ? badgeFont : listFont;
					return true;
				default:
					return true;
			}
		} );
		if( item.FindAncestor<TreeView>() is { } tree )
			TreeBranchGuides.RefreshTree( tree );
	}
}
