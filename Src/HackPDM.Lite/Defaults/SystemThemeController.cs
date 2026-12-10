using System;
using System.Runtime.CompilerServices;

using HackPDM.Core.Primitives;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

using Color = Windows.UI.Color;

namespace HackPDM.Lite.Defaults;

/// <summary>
/// Lite theme controller following the operating system's Light/Dark theme with optional high-contrast text.
/// Supports deterministic <see cref="Detach"/> cleanup on window close.
/// </summary>
public sealed class SystemThemeController( IUiConfigStore configStore ) : IThemeController
{
	private readonly ConditionalWeakTable<Window, FrameworkElement> _attachedWindows = new();
	private readonly IUiConfigStore _configStore = configStore ?? throw new ArgumentNullException( nameof( configStore ) );
	private bool _highContrastText = configStore.GlobalData.Display.HighContrastText;

	public bool IsDarkActive { get; private set; }
	public bool HighContrastText => this._highContrastText;

	public ArgbColor AlternateRowColor => this.IsDarkActive
		? new ArgbColor( 0x0B, 0xE2, 0xE2, 0xE9 )
		: new ArgbColor( 0x09, 0x1A, 0x1B, 0x21 );

	public event Action? ThemeChanged;

	public void ApplyStartupResources( ResourceDictionary resources, ApplicationTheme requestedTheme, AppUiConfig config )
	{
		ArgumentNullException.ThrowIfNull( resources );
		ArgumentNullException.ThrowIfNull( config );
		this.IsDarkActive = requestedTheme == ApplicationTheme.Dark;
		this._highContrastText = config.Display.HighContrastText;
		this.ApplyHighContrastPalette( resources );
	}

	public void Attach( Window window )
	{
		ArgumentNullException.ThrowIfNull( window );
		if( window.Content is not FrameworkElement root ) {
			return;
		}
		if( this._attachedWindows.TryGetValue( window, out FrameworkElement? existing ) ) {
			if( ReferenceEquals( existing, root ) ) {
				this.SyncFromElement( root );
				return;
			}
			existing.ActualThemeChanged -= this.OnRootActualThemeChanged;
		}

		this._attachedWindows.AddOrUpdate( window, root );
		root.ActualThemeChanged += this.OnRootActualThemeChanged;
		this.SyncFromElement( root );
	}

	public void Detach( Window window )
	{
		ArgumentNullException.ThrowIfNull( window );
		if( this._attachedWindows.TryGetValue( window, out FrameworkElement? root ) ) {
			root.ActualThemeChanged -= this.OnRootActualThemeChanged;
			this._attachedWindows.Remove( window );
		}
	}

	public void SetHighContrastText( bool enabled )
	{
		if( this._highContrastText == enabled ) {
			return;
		}
		this._highContrastText = enabled;
		this._configStore.GlobalData.Display.HighContrastText = enabled;
		this._configStore.SaveSafe();
		if( Application.Current?.Resources is { } resources ) {
			this.ApplyHighContrastPalette( resources );
		}
		this.ThemeChanged?.Invoke();
	}

	public void NotifyResourcesChanged()
	{
		if( Application.Current?.Resources is { } resources ) {
			this.ApplyHighContrastPalette( resources );
		}
		this.ThemeChanged?.Invoke();
	}

	private void OnRootActualThemeChanged( FrameworkElement sender, object args )
	{
		this.SyncFromElement( sender );
	}

	private void SyncFromElement( FrameworkElement root )
	{
		bool dark = root.ActualTheme == ElementTheme.Dark;
		if( dark == this.IsDarkActive ) {
			return;
		}
		this.IsDarkActive = dark;
		if( Application.Current?.Resources is { } resources ) {
			this.ApplyHighContrastPalette( resources );
		}
		this.ThemeChanged?.Invoke();
	}

	private void ApplyHighContrastPalette( ResourceDictionary resources )
	{
		if( !this._highContrastText ) {
			return;
		}
		Color textColor = this.IsDarkActive ? Color.FromArgb( 0xFF, 0xFF, 0xFF, 0xFF ) : Color.FromArgb( 0xFF, 0x00, 0x00, 0x00 );
		if( resources.TryGetValue( "OnSurfaceBrush", out object? b ) && b is SolidColorBrush sb ) {
			sb.Color = textColor;
		}
	}
}