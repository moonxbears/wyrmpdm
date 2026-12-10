using System;
using System.Collections.Generic;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.Foundation;

namespace HackPDM.Controls;

/// <summary>
/// Lightweight single-row horizontal strip panel packing children tagged <see cref="LeftTag"/> on the left
/// and remaining children on the right, allowing one <c>SlotToolbarHost</c> to drive split toolbars cleanly.
/// </summary>
public sealed partial class SplitBarPanel : Panel
{
	public const string LeftTag = "SplitBar.Left";

	public double Spacing { get; set; } = 4;

	protected override Size MeasureOverride( Size availableSize )
	{
		double leftWidth = 0;
		double rightWidth = 0;
		double maxHeight = 0;
		int leftCount = 0;
		int rightCount = 0;

		Size childConstraint = new( double.PositiveInfinity, availableSize.Height );
		for( int i = 0; i < this.Children.Count; i++ ) {
			UIElement child = this.Children[ i ];
			if( child.Visibility == Visibility.Collapsed ) {
				continue;
			}
			child.Measure( childConstraint );
			Size desired = child.DesiredSize;
			if( desired.Height > maxHeight ) {
				maxHeight = desired.Height;
			}
			if( IsLeftChild( child ) ) {
				if( leftCount > 0 ) {
					leftWidth += this.Spacing;
				}
				leftWidth += desired.Width;
				leftCount++;
			} else {
				if( rightCount > 0 ) {
					rightWidth += this.Spacing;
				}
				rightWidth += desired.Width;
				rightCount++;
			}
		}

		double gap = leftCount > 0 && rightCount > 0 ? this.Spacing * 2 : 0;
		double desiredWidth = leftWidth + gap + rightWidth;
		double width = double.IsInfinity( availableSize.Width )
			? desiredWidth
			: Math.Max( availableSize.Width, 0 );
		return new Size( width, maxHeight );
	}

	protected override Size ArrangeOverride( Size finalSize )
	{
		List<UIElement> left = [];
		List<UIElement> right = [];

		for( int i = 0; i < this.Children.Count; i++ ) {
			UIElement child = this.Children[ i ];
			if( child.Visibility == Visibility.Collapsed ) {
				continue;
			}
			if( IsLeftChild( child ) ) {
				left.Add( child );
			} else {
				right.Add( child );
			}
		}

		double rightTotal = 0;
		for( int i = 0; i < right.Count; i++ ) {
			if( i > 0 ) {
				rightTotal += this.Spacing;
			}
			rightTotal += right[ i ].DesiredSize.Width;
		}

		double rightStart = Math.Max( 0, finalSize.Width - rightTotal );
		double maxLeftRight = right.Count > 0 ? Math.Max( 0, rightStart - this.Spacing ) : finalSize.Width;

		double x = 0;
		for( int i = 0; i < left.Count; i++ ) {
			UIElement child = left[ i ];
			double w = Math.Min( child.DesiredSize.Width, Math.Max( 0, maxLeftRight - x ) );
			double h = child.DesiredSize.Height;
			double y = Math.Max( 0, ( finalSize.Height - h ) / 2.0 );
			child.Arrange( new Rect( x, y, w, h ) );
			x += w + this.Spacing;
		}

		double rx = rightStart;
		for( int i = 0; i < right.Count; i++ ) {
			UIElement child = right[ i ];
			double w = child.DesiredSize.Width;
			double h = child.DesiredSize.Height;
			double y = Math.Max( 0, ( finalSize.Height - h ) / 2.0 );
			child.Arrange( new Rect( rx, y, w, h ) );
			rx += w + this.Spacing;
		}

		return finalSize;
	}

	private static bool IsLeftChild( UIElement element )
	{
		return element is FrameworkElement fe && LeftTag.Equals( fe.Tag );
	}
}