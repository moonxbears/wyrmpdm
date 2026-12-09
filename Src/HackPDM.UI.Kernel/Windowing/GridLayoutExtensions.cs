using System;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Windowing;

/// <summary>Grid row/column placement and track-definition extensions.</summary>
public static class GridLayoutExtensions
{
	public static void SetGrid(
		this FrameworkElement element,
		int row,
		int column,
		int rowspan = 1,
		int columnspan = 1 )
	{
		Grid.SetRow( element, row );
		Grid.SetColumn( element, column );
		Grid.SetRowSpan( element, rowspan );
		Grid.SetColumnSpan( element, columnspan );
	}

	public static void SetGridTracks( this Grid grid, ReadOnlySpan<GridLength> rows, ReadOnlySpan<GridLength> cols )
	{
		grid.RowDefinitions.Clear();
		grid.ColumnDefinitions.Clear();
		foreach( GridLength h in rows )
			grid.RowDefinitions.Add( new RowDefinition { Height = h } );
		foreach( GridLength w in cols )
			grid.ColumnDefinitions.Add( new ColumnDefinition { Width = w } );
	}
}
