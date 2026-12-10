#if WINDOWS
using System;

using HackPDM.Core.Configuration;
#endif
using HackPDM.Windowing;

#if WINDOWS
using Microsoft.UI.Composition.SystemBackdrops;
#endif
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
#if WINDOWS
using Microsoft.UI.Xaml.Media;
#endif

namespace HackPDM;

public sealed partial class MainWindow : Window
{
	public MainWindow()
	{
		InitializeComponent();
#if WINDOWS
		try
		{
			if( MicaController.IsSupported() )
				SystemBackdrop = new MicaBackdrop();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( MainWindow ), $"MicaBackdrop unavailable: {ex.Message}", ex );
		}
#endif
		WindowHelper.ApplyAppIcon( this );
	}

	internal Frame ContentFrame => RootFrame;
}
