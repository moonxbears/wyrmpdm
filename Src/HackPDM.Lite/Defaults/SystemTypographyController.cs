using System;

using HackPDM.Controls;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Lite.Defaults;

/// <summary>
/// Lite typography controller using native OS fonts (zero bundled TTF bloat) and optional comfortable row spacing.
/// </summary>
public sealed class SystemTypographyController( IUiConfigStore configStore ) : ITypographyController
{
	private static readonly FontFamily SystemFont = new( "XamlAutoFontFamily" );

	public FontFamily CurrentFontFamily => SystemFont;
	public double EffectiveListFontSize => DisplaySettings.DefaultListFont;
	public double EffectiveChromeFontSize => DisplaySettings.DefaultChromeFont;
	public double EffectiveCellPadX => 8;
	public int CharacterSpacing => 0;
	public double ColumnScale => 1.0;
	public double EffectiveTracking => 0.0;

	public bool ComfortableRowSpacing => configStore.GlobalData.Display.ComfortableRowSpacing;

	public event Action? TypographyChanged;

	public double ComputeRowHeight( double baseHeight )
	{
		double extra = ComfortableRowSpacing ? DisplaySettings.ComfortableRowExtra : 0;
		return Math.Clamp( Math.Round( baseHeight ) + extra, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight + DisplaySettings.ComfortableRowExtra );
	}

	public double ComputeTreeRowHeight()
		=> DisplaySettings.DefaultTreeHeight + ( ComfortableRowSpacing ? DisplaySettings.ComfortableRowExtra : 0 );

	public void ApplyStartupResources( ResourceDictionary resources, AppUiConfig config )
	{
		resources[ "TreeViewItemMinHeight" ] = DisplaySettings.DefaultTreeHeight
			+ ( config.Display.ComfortableRowSpacing ? DisplaySettings.ComfortableRowExtra : 0 );
	}

	public void Attach( Window window ) { }

	public void ApplyToElement( FrameworkElement? element ) { }

	public void SetComfortableRowSpacing( bool enabled )
	{
		if( configStore.GlobalData.Display.ComfortableRowSpacing == enabled )
			return;
		configStore.GlobalData.Display.ComfortableRowSpacing = enabled;
		configStore.SaveSafe();
		if( Application.Current?.Resources is { } resources )
			resources[ "TreeViewItemMinHeight" ] = ComputeTreeRowHeight();
		TypographyChanged?.Invoke();
		RowSizing.RefreshAll();
	}
}
