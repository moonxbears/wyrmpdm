using System;

using HackPDM.Lite.Defaults;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Lite.Features;

/// <summary>Lite appearance settings: OS Light/Dark follower note, high-contrast text, and row spacing.</summary>
public sealed partial class LiteDisplaySettingsView : Page
{
	private readonly IThemeController? _theme;
	private readonly SystemTypographyController? _typography;
	private readonly IUiConfigStore _configStore;
	private bool _syncing;

	public LiteDisplaySettingsView(
		IThemeController? theme,
		SystemTypographyController? typography,
		IUiConfigStore configStore )
	{
		ArgumentNullException.ThrowIfNull( configStore );
		this.InitializeComponent();
		this._theme = theme;
		this._typography = typography;
		this._configStore = configStore;

		this._syncing = true;
		this.HighContrastToggle.IsOn = this._configStore.GlobalData.Display.HighContrastText;
		this.RowSpacingToggle.IsOn = this._configStore.GlobalData.Display.ComfortableRowSpacing;
		this._syncing = false;
	}

	private void HighContrastToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( this._syncing ) {
			return;
		}
		this._theme?.SetHighContrastText( this.HighContrastToggle.IsOn );
	}

	private void RowSpacingToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( this._syncing ) {
			return;
		}
		if( this._typography is not null ) {
			this._typography.SetComfortableRowSpacing( this.RowSpacingToggle.IsOn );
		} else {
			this._configStore.GlobalData.Display.ComfortableRowSpacing = this.RowSpacingToggle.IsOn;
			this._configStore.SaveSafe();
		}
	}
}