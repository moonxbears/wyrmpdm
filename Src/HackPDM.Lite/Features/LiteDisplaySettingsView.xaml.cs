using HackPDM.Lite.Defaults;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;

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

	public LiteDisplaySettingsView()
	{
		InitializeComponent();
		IEditionServiceProvider sp = HackAppHost.Services;
		_theme = sp.GetOptional<IThemeController>();
		_typography = sp.GetOptional<ITypographyController>() as SystemTypographyController;
		_configStore = sp.GetRequired<IUiConfigStore>();

		_syncing = true;
		HighContrastToggle.IsOn = _configStore.GlobalData.Display.HighContrastText;
		RowSpacingToggle.IsOn = _configStore.GlobalData.Display.ComfortableRowSpacing;
		_syncing = false;
	}

	private void HighContrastToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( _syncing )
			return;
		_theme?.SetHighContrastText( HighContrastToggle.IsOn );
	}

	private void RowSpacingToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( _syncing )
			return;
		if( _typography is not null )
			_typography.SetComfortableRowSpacing( RowSpacingToggle.IsOn );
		else
		{
			_configStore.GlobalData.Display.ComfortableRowSpacing = RowSpacingToggle.IsOn;
			_configStore.SaveSafe();
		}
	}
}
