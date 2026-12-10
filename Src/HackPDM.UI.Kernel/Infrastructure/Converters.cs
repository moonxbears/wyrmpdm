using System;
using System.Collections.Generic;

using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.UI;

namespace HackPDM.Infrastructure;

/// <summary>Resolves brushes from active Light/Dark/Default <see cref="ResourceDictionary.ThemeDictionaries"/>.</summary>
internal static class KernelThemeBrushes
{
	public static bool IsDarkActive( FrameworkElement? fallback = null )
	{
		if( HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.GetOptional<IThemeController>() is { } theme ) {
			return theme.IsDarkActive;
		}
		if( fallback is not null )
			return fallback.ActualTheme == ElementTheme.Dark;
		return Application.Current?.RequestedTheme == ApplicationTheme.Dark;
	}

	public static SolidColorBrush? TryGetSolid( string key, bool? isDark = null, FrameworkElement? fallback = null )
	{
		if( Application.Current?.Resources is not { } resources )
			return null;
		bool dark = isDark ?? IsDarkActive( fallback );
		string dictKey = dark ? "Dark" : "Light";
		if( TryGetFromThemeDict( resources, dictKey, key ) is { } themed )
			return themed;
		if( TryGetFromThemeDict( resources, "Default", key ) is { } def )
			return def;
		return ThemeResources.TryGetBrush<SolidColorBrush>( key );
	}

	public static SolidColorBrush GetSolidOrFallback(
		string key,
		Color fallbackColor,
		bool? isDark = null,
		FrameworkElement? fallback = null )
		=> TryGetSolid( key, isDark, fallback ) ?? new SolidColorBrush( fallbackColor );

	private static SolidColorBrush? TryGetFromThemeDict( ResourceDictionary root, string themeKey, string key )
	{
		if( root.ThemeDictionaries.TryGetValue( themeKey, out object? tdObj )
			&& tdObj is ResourceDictionary td
			&& td.TryGetValue( key, out object? val )
			&& val is SolidColorBrush brush ) {
			return brush;
		}
		foreach( ResourceDictionary merged in root.MergedDictionaries ) {
			if( TryGetFromThemeDict( merged, themeKey, key ) is { } nested )
				return nested;
		}
		return null;
	}
}

public abstract class OneWayConverter : IValueConverter
{
	public abstract object? Convert( object? value, Type targetType, object? parameter, string language );

	public object ConvertBack( object? value, Type targetType, object? parameter, string language )
		=> throw new NotSupportedException();
}

public sealed partial class ValueTextConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value?.ToString() ?? string.Empty;
}

public sealed partial class FileSizeConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language ) => value switch {
		long bytes => ByteSize.Format( bytes, " " ),
		int bytes => ByteSize.Format( bytes, " " ),
		null => string.Empty,
		_ => value,
	};
}

public sealed partial class LocalDateTimeConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
	{
		if( value is not DateTime dt || dt.Year <= 1 )
			return string.Empty;
		DateTime local = dt.Kind switch
		{
			DateTimeKind.Local => dt,
			DateTimeKind.Utc => dt.ToLocalTime(),
			_ => DateTime.SpecifyKind( dt, DateTimeKind.Utc ).ToLocalTime(),
		};
		return local.ToString( "g", System.Globalization.CultureInfo.CurrentCulture );
	}
}

public sealed partial class OperatorConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is Operators op ? OperatorNames.ToOdoo( op ) : string.Empty;
}

/// <summary>"#AARRGGBB" or "#RRGGBB" to a cached SolidColorBrush.</summary>
public sealed partial class HexToBrushConverter : OneWayConverter
{
	private const int MaxCacheEntries = 256;
	private static readonly Dictionary<uint, SolidColorBrush> BrushCache = new();

	public override object? Convert( object? value, Type targetType, object? parameter, string language )
	{
		Color c = ToColor( value as string );
		uint key = ( (uint)c.A << 24 ) | ( (uint)c.R << 16 ) | ( (uint)c.G << 8 ) | c.B;
		if( BrushCache.TryGetValue( key, out SolidColorBrush? cached ) )
			return cached;
		SolidColorBrush brush = new( c );
		if( BrushCache.Count < MaxCacheEntries )
			BrushCache[ key ] = brush;
		return brush;
	}

	public static Color ToColor( string? hex )
		=> ArgbColor.TryParse( hex, out ArgbColor c ) ? c.ToUiColor() : default;
}

/// <summary>true -> Visible; pass "Invert" as ConverterParameter for the opposite.</summary>
public sealed partial class BoolToVisibilityConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> ( ( value is true ) ^ ( parameter as string == "Invert" ) ).ToVisibility();
}

/// <summary>Cached status row tint and foreground brushes adapting to active theme tokens and high-contrast text.</summary>
public static class StatusBrushes
{
	private const int StatusCount = (int)FileStatus.Unknown + 1;

	private static readonly Brush?[] TableRowCache = new Brush?[ StatusCount ];
	private static readonly Brush?[] GroupedRowCache = new Brush?[ StatusCount ];
	private static readonly SolidColorBrush?[] TextCache = new SolidColorBrush?[ StatusCount ];
	private static bool _cachedDark;
	private static bool _cachedHighContrast;
	private static long _cachedBrushGeneration;

	public static void InvalidateCache()
	{
		Array.Clear( TableRowCache );
		Array.Clear( GroupedRowCache );
		Array.Clear( TextCache );
	}

	public static Brush? ForTableRow( FileStatus status ) => GetRowGradient( status, doublePainted: true );
	public static Brush? ForGroupedRow( FileStatus status ) => GetRowGradient( status, doublePainted: false );

	public static SolidColorBrush? TextBrush( FileStatus status )
	{
		if( !TryStatusIndex( status, out int idx ) )
			return null;
		if( TextCache[ idx ] is { } cached )
			return cached;

		(string Key, uint DarkFallback, uint LightFallback)? spec = status switch
		{
			FileStatus.Lo => _cachedHighContrast
				? ( "HackStatusLoTextHighContrastBrush", 0xFFFFD699u, 0xFF8A4200u )
				: ( "HackStatusLoTextBrush", 0xFFF5B971u, 0xFFB85D00u ),
			FileStatus.Ro => _cachedHighContrast
				? ( "HackStatusRoTextHighContrastBrush", 0xFFA6E3FFu, 0xFF004C80u )
				: ( "HackStatusRoTextBrush", 0xFF79C8E8u, 0xFF0B67A3u ),
			FileStatus.Dt => _cachedHighContrast
				? ( "HackStatusDtTextHighContrastBrush", 0xFFFFA3A3u, 0xFF940000u )
				: ( "HackStatusDtTextBrush", 0xFFF47B7Bu, 0xFFB81D1Du ),
			FileStatus.Cm => _cachedHighContrast
				? ( "HackStatusCmTextHighContrastBrush", 0xFFA6F4A6u, 0xFF0F5A0Fu )
				: ( "HackStatusCmTextBrush", 0xFF7CD67Cu, 0xFF247424u ),
			FileStatus.Co => _cachedHighContrast
				? ( "HackStatusCoTextHighContrastBrush", 0xFFCCF096u, 0xFF2E4F00u )
				: ( "HackStatusCoTextBrush", 0xFFA4D16Fu, 0xFF4A6B1Bu ),
			FileStatus.Lm => _cachedHighContrast
				? ( "HackStatusLmTextHighContrastBrush", 0xFFFFE480u, 0xFF735000u )
				: ( "HackStatusLmTextBrush", 0xFFE8C85Au, 0xFF996D00u ),
			FileStatus.Nv => _cachedHighContrast
				? ( "HackStatusNvTextHighContrastBrush", 0xFFD3C2FFu, 0xFF3F1FA0u )
				: ( "HackStatusNvTextBrush", 0xFFB49AF7u, 0xFF5B3DB8u ),
			_ => null,
		};
		if( spec is not (string key, uint darkFallback, uint lightFallback ) )
			return null;

		SolidColorBrush brush = KernelThemeBrushes.GetSolidOrFallback(
			key,
			UiColors.ToUiColor( _cachedDark ? darkFallback : lightFallback ),
			_cachedDark );
		return TextCache[ idx ] = brush;
	}

	private static bool TryStatusIndex( FileStatus status, out int idx )
	{
		ThemeBrushCache? brushCache = ThemeBrushCache.ActiveInstance;
		bool dark;
		bool highContrast;
		long generation;
		if( brushCache is not null ) {
			dark = brushCache.IsDarkActive;
			highContrast = brushCache.HighContrastText;
			generation = brushCache.Generation;
		} else {
			IEditionServiceProvider? sp = HackAppHost.TryGetServices( out IEditionServiceProvider? resolved ) ? resolved : null;
			IThemeController? theme = sp?.GetOptional<IThemeController>();
			dark = theme?.IsDarkActive ?? KernelThemeBrushes.IsDarkActive();
			highContrast = theme?.HighContrastText
				?? sp?.GetOptional<IUiConfigStore>()?.GlobalData.Display.HighContrastText
				?? false;
			generation = _cachedBrushGeneration;
		}
		if( dark != _cachedDark || highContrast != _cachedHighContrast || generation != _cachedBrushGeneration ) {
			_cachedDark = dark;
			_cachedHighContrast = highContrast;
			_cachedBrushGeneration = generation;
			InvalidateCache();
		}
		idx = ( int )status;
		return ( uint )idx < StatusCount;
	}

	private static Brush? GetRowGradient( FileStatus status, bool doublePainted )
	{
		if( !TryStatusIndex( status, out int idx ) )
			return null;
		Brush?[] cache = doublePainted ? TableRowCache : GroupedRowCache;
		if( cache[ idx ] is { } cached )
			return cached;

		(string Key, uint DarkFallback, uint LightFallback, byte Start, byte Mid)? spec = status switch
		{
			FileStatus.Lo => ( "HackStatusLoRowTintBrush", 0xFFFF8C2Au, 0xFFE07010u, Pick( 28, 52 ), Pick( 8, 14 ) ),
			FileStatus.Ro => ( "HackStatusRoRowTintBrush", 0xFF3B9EDBu, 0xFF1B7CC0u, Pick( 28, 52 ), Pick( 8, 14 ) ),
			FileStatus.Dt => ( "HackStatusDtRowTintBrush", 0xFFC9363Bu, 0xFFA81E23u, Pick( 42, 76 ), Pick( 12, 22 ) ),
			FileStatus.Cm or FileStatus.Co => ( "HackStatusCheckedOutRowTintBrush", 0xFF5E8B3Du, 0xFF48702Cu, Pick( 38, 68 ), Pick( 10, 18 ) ),
			FileStatus.Lm => ( "HackStatusLmRowTintBrush", 0xFFC4A52Bu, 0xFF9E8200u, Pick( 26, 46 ), Pick( 7, 12 ) ),
			FileStatus.Nv => ( "HackStatusNvRowTintBrush", 0xFF7A5AD6u, 0xFF6544C2u, Pick( 26, 46 ), Pick( 7, 12 ) ),
			_ => null,
		};
		if( spec is not (string key, uint darkFallback, uint lightFallback, byte startAlpha, byte midAlpha ) )
			return null;

		Color c = KernelThemeBrushes.TryGetSolid( key, _cachedDark )?.Color
			?? UiColors.ToUiColor( _cachedDark ? darkFallback : lightFallback );
		if( _cachedHighContrast ) {
			startAlpha = ( byte )Math.Max( 12, startAlpha * 2 / 3 );
			midAlpha = ( byte )Math.Max( 4, midAlpha * 2 / 3 );
		}

		LinearGradientBrush brush = new() { StartPoint = new Point( 0, 0.5 ), EndPoint = new Point( 1, 0.5 ) };
		foreach( (byte alpha, double offset) in ( (byte, double)[] )[ (startAlpha, 0.0), (midAlpha, 0.55), (0, 1.0) ] )
			brush.GradientStops.Add( new GradientStop { Color = Color.FromArgb( alpha, c.R, c.G, c.B ), Offset = offset } );
		return cache[ idx ] = brush;

		byte Pick( byte tableAlpha, byte groupedAlpha ) => doublePainted ? tableAlpha : groupedAlpha;
	}
}

public sealed partial class StatusRowBackgroundConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status ? StatusBrushes.ForGroupedRow( status ) : null;
}

public sealed partial class StatusTextBrushConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status && StatusBrushes.TextBrush( status ) is { } brush
			? brush
			: DependencyProperty.UnsetValue;
}