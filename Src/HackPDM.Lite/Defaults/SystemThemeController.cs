using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Color = Windows.UI.Color;

namespace HackPDM.Lite.Defaults;

/// <summary>
/// Lite theme controller following the operating system's Light/Dark theme with optional high-contrast text.
/// Zero Material 3 override machinery or Full theme presets.
/// </summary>
public sealed class SystemThemeController( IUiConfigStore configStore ) : IThemeController
{
	private readonly ConditionalWeakTable<FrameworkElement, FrameworkElement> _attachedRoots = new();
	private readonly List<WeakReference<FrameworkElement>> _roots = [];
	private bool _highContrastText = configStore.GlobalData.Display.HighContrastText;

	public bool IsDarkActive { get; private set; }
	public bool HighContrastText => _highContrastText;

	public ArgbColor AlternateRowColor => IsDarkActive
		? new ArgbColor( 0x0B, 0xE2, 0xE2, 0xE9 )
		: new ArgbColor( 0x09, 0x1A, 0x1B, 0x21 );

	public event Action? ThemeChanged;

	public void ApplyStartupResources( ResourceDictionary resources, ApplicationTheme requestedTheme, AppUiConfig config )
	{
		IsDarkActive = requestedTheme == ApplicationTheme.Dark;
		_highContrastText = config.Display.HighContrastText;
		ApplyHighContrastPalette( resources );
	}

	public void Attach( Window window )
	{
		if( window.Content is not FrameworkElement root )
			return;
		if( !_attachedRoots.TryGetValue( root, out _ ) )
		{
			_attachedRoots.Add( root, root );
			_roots.Add( new( root ) );
			root.ActualThemeChanged += OnRootActualThemeChanged;
		}
		SyncFromElement( root );
	}

	public void SetHighContrastText( bool enabled )
	{
		if( _highContrastText == enabled )
			return;
		_highContrastText = enabled;
		configStore.GlobalData.Display.HighContrastText = enabled;
		configStore.SaveSafe();
		if( Application.Current?.Resources is { } resources )
			ApplyHighContrastPalette( resources );
		ThemeChanged?.Invoke();
	}

	private void OnRootActualThemeChanged( FrameworkElement sender, object args )
		=> SyncFromElement( sender );

	private void SyncFromElement( FrameworkElement root )
	{
		bool dark = root.ActualTheme == ElementTheme.Dark;
		if( dark == IsDarkActive )
			return;
		IsDarkActive = dark;
		if( Application.Current?.Resources is { } resources )
			ApplyHighContrastPalette( resources );
		ThemeChanged?.Invoke();
	}

	private void ApplyHighContrastPalette( ResourceDictionary resources )
	{
		if( !_highContrastText )
			return;
		Color textColor = IsDarkActive ? Color.FromArgb( 0xFF, 0xFF, 0xFF, 0xFF ) : Color.FromArgb( 0xFF, 0x00, 0x00, 0x00 );
		if( resources.TryGetValue( "OnSurfaceBrush", out object? b ) && b is SolidColorBrush sb )
			sb.Color = textColor;
	}
}
