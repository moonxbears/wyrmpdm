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
	private sealed class OriginalColorBox( Color color )
	{
		public Color Color { get; } = color;
	}

	private readonly ConditionalWeakTable<Window, FrameworkElement> _attachedWindows = new();
	private readonly ConditionalWeakTable<SolidColorBrush, OriginalColorBox> _mutatedBrushes = new();
	private readonly IUiConfigStore _configStore = configStore ?? throw new ArgumentNullException( nameof( configStore ) );
	private bool _highContrastText = configStore.GlobalData.Display.HighContrastText;
	private Color? _baselineLightOnSurface;
	private Color? _baselineDarkOnSurface;
	private SolidColorBrush? _mutatedLightBrush;
	private SolidColorBrush? _mutatedDarkBrush;
	private bool _hasMutatedOnSurface;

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
		this.CaptureBaselineThemeColors( resources );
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
		if( !resources.TryGetValue( "OnSurfaceBrush", out object? b ) || b is not SolidColorBrush sb ) {
			return;
		}

		if( this._highContrastText ) {
			this.EnsureBaselineCaptured( resources, sb );
			if( this.IsDarkActive ) {
				this._mutatedDarkBrush = sb;
			} else {
				this._mutatedLightBrush = sb;
			}
			sb.Color = this.IsDarkActive
				? Color.FromArgb( 0xFF, 0xFF, 0xFF, 0xFF )
				: Color.FromArgb( 0xFF, 0x00, 0x00, 0x00 );
			this._hasMutatedOnSurface = true;
			return;
		}

		if( !this._hasMutatedOnSurface ) {
			return;
		}

		Color? activeBaseline = this.ResolveBaselineColor( sb, this.IsDarkActive );
		if( activeBaseline is { } activeColor ) {
			sb.Color = activeColor;
		}

		bool sameBrush = ReferenceEquals( this._mutatedLightBrush, this._mutatedDarkBrush );
		if( !sameBrush ) {
			if( this._mutatedLightBrush is { } lightBrush && this._baselineLightOnSurface is { } lightColor ) {
				lightBrush.Color = lightColor;
			}
			if( this._mutatedDarkBrush is { } darkBrush && this._baselineDarkOnSurface is { } darkColor ) {
				darkBrush.Color = darkColor;
			}
			this._hasMutatedOnSurface = false;
		}
	}

	private void CaptureBaselineThemeColors( ResourceDictionary resources )
	{
		if( this._baselineLightOnSurface is null && TryFindThemeColor( resources, "Light", out Color lightColor ) ) {
			this._baselineLightOnSurface = lightColor;
		}
		if( this._baselineDarkOnSurface is null && TryFindThemeColor( resources, "Dark", out Color darkColor ) ) {
			this._baselineDarkOnSurface = darkColor;
		}
	}

	private void EnsureBaselineCaptured( ResourceDictionary resources, SolidColorBrush sb )
	{
		this.CaptureBaselineThemeColors( resources );
		if( !this._mutatedBrushes.TryGetValue( sb, out _ ) ) {
			this._mutatedBrushes.AddOrUpdate( sb, new OriginalColorBox( sb.Color ) );
			if( this.IsDarkActive && this._baselineDarkOnSurface is null ) {
				this._baselineDarkOnSurface = sb.Color;
			} else if( !this.IsDarkActive && this._baselineLightOnSurface is null ) {
				this._baselineLightOnSurface = sb.Color;
			}
		}
	}

	private Color? ResolveBaselineColor( SolidColorBrush sb, bool isDark )
	{
		Color? cached = isDark ? this._baselineDarkOnSurface : this._baselineLightOnSurface;
		if( cached is not null ) {
			return cached;
		}
		return this._mutatedBrushes.TryGetValue( sb, out OriginalColorBox? original ) ? original.Color : null;
	}

	private static bool TryFindThemeColor( ResourceDictionary dictionary, string themeKey, out Color color )
	{
		if( dictionary.ThemeDictionaries.TryGetValue( themeKey, out object? themeObj )
			&& themeObj is ResourceDictionary themeDict ) {
			if( themeDict.TryGetValue( "OnSurfaceBrush", out object? brushObj ) && brushObj is SolidColorBrush sb ) {
				color = sb.Color;
				return true;
			}
			if( themeDict.TryGetValue( "OnSurfaceColor", out object? colorObj ) && colorObj is Color c ) {
				color = c;
				return true;
			}
		}

		for( int i = 0; i < dictionary.MergedDictionaries.Count; i++ ) {
			if( TryFindThemeColor( dictionary.MergedDictionaries[ i ], themeKey, out color ) ) {
				return true;
			}
		}

		color = default;
		return false;
	}
}