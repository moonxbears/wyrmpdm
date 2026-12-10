using System;

using HackPDM.Controls;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Lite.Defaults;

/// <summary>
/// Lite typography controller using native OS fonts (zero bundled TTF bloat) and optional comfortable row spacing.
/// </summary>
public sealed class SystemTypographyController( IUiConfigStore configStore ) : ITypographyController
{
	private static readonly FontFamily s_systemFont = new( "XamlAutoFontFamily" );

	private readonly IUiConfigStore _configStore = configStore ?? throw new ArgumentNullException( nameof( configStore ) );

	public FontFamily CurrentFontFamily => s_systemFont;
	public double EffectiveListFontSize => DisplaySettings.DefaultListFont;
	public double EffectiveChromeFontSize => DisplaySettings.DefaultChromeFont;
	public double EffectiveCellPadX => 8;
	public int CharacterSpacing => 0;
	public double ColumnScale => 1.0;
	public double EffectiveTracking => 0.0;

	public bool ComfortableRowSpacing => this._configStore.GlobalData.Display.ComfortableRowSpacing;

	public event Action? TypographyChanged;

	public double ComputeRowHeight( double baseHeight )
	{
		double extra = this.ComfortableRowSpacing ? DisplaySettings.ComfortableRowExtra : 0;
		return Math.Clamp( Math.Round( baseHeight ) + extra, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight + DisplaySettings.ComfortableRowExtra );
	}

	public double ComputeTreeRowHeight()
	{
		return DisplaySettings.DefaultTreeHeight + ( this.ComfortableRowSpacing ? DisplaySettings.ComfortableRowExtra : 0 );
	}

	public void ApplyStartupResources( ResourceDictionary resources, AppUiConfig config )
	{
		ArgumentNullException.ThrowIfNull( resources );
		ArgumentNullException.ThrowIfNull( config );
		resources[ "TreeViewItemMinHeight" ] = DisplaySettings.DefaultTreeHeight
			+ ( config.Display.ComfortableRowSpacing ? DisplaySettings.ComfortableRowExtra : 0 );
	}

	public void Attach( Window window )
	{
	}

	public void Detach( Window window )
	{
	}

	public void ApplyToElement( FrameworkElement? element )
	{
	}

	public void SetComfortableRowSpacing( bool enabled )
	{
		if( this._configStore.GlobalData.Display.ComfortableRowSpacing == enabled ) {
			return;
		}
		this._configStore.GlobalData.Display.ComfortableRowSpacing = enabled;
		this._configStore.SaveSafe();
		if( Application.Current?.Resources is { } resources ) {
			resources[ "TreeViewItemMinHeight" ] = this.ComputeTreeRowHeight();
		}
		this.TypographyChanged?.Invoke();
		RowSizing.RefreshAll();
	}
}