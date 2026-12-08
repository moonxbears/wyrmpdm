using System;
using System.Globalization;
using System.Linq;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace HackPDM.Settings;

/// <summary>Settings → Accessibility: typeface, size presets, fine-tune sliders, high-contrast, and row spacing.</summary>
public sealed partial class AccessibilitySettingsView : Page
{
	private bool _syncing;

	public AccessibilitySettingsView()
	{
		InitializeComponent();
		FontFamilyCombo.ItemsSource = AccessibilitySettings.FontChoices.Select( static f => f.DisplayName ).ToArray();
		SyncFromSettings();
	}

	private void SyncFromSettings()
	{
		_syncing = true;
		AccessibilitySettings s = AccessibilityService.Settings;
		FontFamilyCombo.SelectedIndex = Array.FindIndex( AccessibilitySettings.FontChoices, f => f.Value == s.FontFamily );
		TextSizeChoices.SelectedIndex = s.HasCustomOverrides ? -1 : (int)s.TextSize;
		HighContrastToggle.IsOn = s.HighContrastText;
		RowSpacingToggle.IsOn = s.ComfortableRowSpacing;

		ListFontSlider.Value = s.EffectiveListFontSize;
		ChromeSlider.Value = s.EffectiveChromeFontSize;
		RowHeightSlider.Value = s.EffectiveRowHeight;
		TreeRowSlider.Value = s.EffectiveTreeRowHeight;
		CellPadXSlider.Value = s.EffectiveCellPadX;
		TrackingSlider.Value = s.EffectiveTracking;
		UpdateHeaders( s );
		_syncing = false;
	}

	private void UpdateHeaders( AccessibilitySettings s )
	{
		ListFontSlider.Header = FormatPx( "List font", s.EffectiveListFontSize );
		ChromeSlider.Header = FormatPx( "Chrome", s.EffectiveChromeFontSize );
		RowHeightSlider.Header = FormatPx( "Row height", s.EffectiveRowHeight );
		TreeRowSlider.Header = FormatPx( "Tree row", s.EffectiveTreeRowHeight );
		CellPadXSlider.Header = FormatPx( "Cell pad X", s.EffectiveCellPadX );
		double tr = Math.Round( s.EffectiveTracking, 3 );
		TrackingSlider.Header = tr == 0 ? "Tracking · 0em" : string.Create( CultureInfo.InvariantCulture, $"Tracking · {( tr > 0 ? "+" : "" )}{tr:0.###}em" );
	}

	private static string FormatPx( string label, double v )
		=> string.Create( CultureInfo.InvariantCulture, $"{label} · {Math.Round( v, 1 ):0.#}px" );

	private void FontFamilyCombo_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		int idx = FontFamilyCombo.SelectedIndex;
		if( _syncing || idx < 0 || idx >= AccessibilitySettings.FontChoices.Length )
			return;
		AccessibilityService.SetFontFamily( AccessibilitySettings.FontChoices[ idx ].Value );
	}

	private void TextSizeChoices_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( _syncing || TextSizeChoices.SelectedItem is not RadioButton { Tag: string tag }
			|| !Enum.TryParse( tag, out TextSize size ) )
			return;
		AccessibilityService.SetTextSize( size );
		SyncFromSettings();
	}

	private void Slider_ValueChanged( object sender, RangeBaseValueChangedEventArgs e )
	{
		if( _syncing )
			return;
		double val = e.NewValue;
		AccessibilityService.UpdateTuning( s =>
		{
			if( ReferenceEquals( sender, ListFontSlider ) )
				s.ListFontSize = Math.Round( val * 2 ) / 2;
			else if( ReferenceEquals( sender, ChromeSlider ) )
				s.ChromeFontSize = Math.Round( val * 2 ) / 2;
			else if( ReferenceEquals( sender, RowHeightSlider ) )
				s.RowHeightOverride = Math.Round( val );
			else if( ReferenceEquals( sender, TreeRowSlider ) )
				s.TreeRowHeight = Math.Round( val );
			else if( ReferenceEquals( sender, CellPadXSlider ) )
				s.CellPadX = Math.Round( val );
			else if( ReferenceEquals( sender, TrackingSlider ) )
				s.Tracking = Math.Round( val, 3 );
		} );
		_syncing = true;
		TextSizeChoices.SelectedIndex = -1;
		UpdateHeaders( AccessibilityService.Settings );
		_syncing = false;
	}

	private void HighContrastToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( !_syncing )
			AccessibilityService.SetHighContrastText( HighContrastToggle.IsOn );
	}

	private void RowSpacingToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( !_syncing )
			AccessibilityService.SetComfortableRowSpacing( RowSpacingToggle.IsOn );
	}
}
