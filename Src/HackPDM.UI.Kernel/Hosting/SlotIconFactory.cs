using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Resolves declarative icon keys (Segoe glyph characters or registered/bundled asset keys)
/// into WinUI/Uno <see cref="IconElement"/>, <see cref="IconSource"/>, or inline <see cref="UIElement"/> instances.
/// </summary>
internal static class SlotIconFactory
{
	public static bool IsGlyph( string? iconKey )
	{
		if( string.IsNullOrEmpty( iconKey ) ) {
			return false;
		}
		return iconKey.Length <= 2 && iconKey[ 0 ] >= '\uE000';
	}

	public static IconElement? CreateIconElement( string? iconKey, double fontSize = 14 )
	{
		if( string.IsNullOrWhiteSpace( iconKey ) ) {
			return null;
		}
		if( IsGlyph( iconKey ) ) {
			return new FontIcon { Glyph = iconKey, FontSize = fontSize };
		}
		if( EntryIcons.Asset( iconKey ) is { } imageSource ) {
			return new ImageIcon { Source = imageSource, Width = fontSize, Height = fontSize };
		}
		return null;
	}

	public static IconSource? CreateIconSource( string? iconKey, double fontSize = 14 )
	{
		if( string.IsNullOrWhiteSpace( iconKey ) ) {
			return null;
		}
		if( IsGlyph( iconKey ) ) {
			return new FontIconSource { Glyph = iconKey, FontSize = fontSize };
		}
		if( EntryIcons.Asset( iconKey ) is { } imageSource ) {
			return new ImageIconSource { ImageSource = imageSource };
		}
		return null;
	}

	public static UIElement? CreateInlineElement( string? iconKey, double size = 14, Brush? foreground = null )
	{
		if( string.IsNullOrWhiteSpace( iconKey ) ) {
			return null;
		}
		if( IsGlyph( iconKey ) ) {
			FontIcon fontIcon = new() { Glyph = iconKey, FontSize = size };
			if( foreground is not null ) {
				fontIcon.Foreground = foreground;
			}
			return fontIcon;
		}
		if( EntryIcons.Asset( iconKey ) is { } imageSource ) {
			return new Image {
				Source = imageSource,
				Width = size,
				Height = size,
				Stretch = Stretch.Uniform,
			};
		}
		return null;
	}
}