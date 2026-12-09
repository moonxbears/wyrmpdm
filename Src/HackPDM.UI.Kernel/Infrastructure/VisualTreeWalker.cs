using System;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Infrastructure;

/// <summary>Shared visual-tree traversal and icon-font detection helpers.</summary>
public static class VisualTreeWalker
{
	public static bool IsIconFont( FontFamily? ff )
		=> ff?.Source is { Length: > 0 } s
		&& ( s.Contains( "Icon", StringComparison.OrdinalIgnoreCase )
			|| s.Contains( "Symbol", StringComparison.OrdinalIgnoreCase )
			|| s.Contains( "MDL2", StringComparison.OrdinalIgnoreCase )
			|| s.Contains( "fluentui-assets", StringComparison.OrdinalIgnoreCase ) );

	public static void Walk( DependencyObject node, Func<DependencyObject, bool> visit )
	{
		if( !visit( node ) )
			return;
		int count = VisualTreeHelper.GetChildrenCount( node );
		for( int i = 0; i < count; i++ )
			Walk( VisualTreeHelper.GetChild( node, i ), visit );
	}
}
