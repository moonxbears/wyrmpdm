using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Primitives;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Pipelines;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

#if WINDOWS
using Windows.Storage.Streams;
#else
using SkiaSharp;

using Svg.Skia;
#endif

namespace HackPDM.Infrastructure;

/// <summary>Maps bundled and user-overridden image keys to ms-appx/file URIs.</summary>
public static partial class Assets
{
	private const string Prefix = "ms-appx:///Assets/";

	private static readonly (string Key, string Path)[] ExtraImages =
	[
		// Multi-CAD & CAM aliases
		( "catpart", "Icons/prt.svg" ),
		( "catproduct", "Icons/asm.svg" ),
		( "catdrawing", "Icons/drw.svg" ),
		( "fcstd", "Icons/prt.svg" ),
		( "3dm", "Icons/obj.svg" ),
		( "skp", "Icons/obj.svg" ),
		( "amf", "Icons/3mf.svg" ),
		( "mtl", "Icons/obj.svg" ),
		( "dae", "Icons/fbx.svg" ),
		( "usd", "Icons/fbx.svg" ),
		( "usdz", "Icons/fbx.svg" ),
		( "tap", "Icons/gcode.svg" ),
		( "ctb", "Icons/sla.svg" ),
		( "gbr", "Icons/cnc.svg" ),
		( "slx", "Icons/m.svg" ),
		// Odoo, Salesforce & HubSpot aliases
		( "qweb", "Icons/xml.svg" ),
		( "vf", "Icons/page.svg" ),
		( "app", "Icons/page.svg" ),
		( "meta", "Icons/xml.svg" ),
		// Office & document aliases
		( "dotx", "Icons/dot.svg" ),
		( "xlsm", "Icons/xlsx.svg" ),
		( "xlsb", "Icons/xlsx.svg" ),
		( "xlt", "Icons/xls.svg" ),
		( "xltx", "Icons/xlsx.svg" ),
		( "pps", "Icons/ppt.svg" ),
		( "ppsx", "Icons/pptx.svg" ),
		( "vsdx", "Icons/vsd.svg" ),
		( "tsv", "Icons/csv.svg" ),
		// General dev, data, media, archive & system aliases
		( "slnx", "Icons/sln.svg" ),
		( "xslt", "Icons/xsl.svg" ),
		( "sqlite3", "Icons/sqlite.svg" ),
		( "psm1", "Icons/ps1.svg" ),
		( "psd1", "Icons/ps1.svg" ),
		( "bash", "Icons/sh.svg" ),
		( "mjs", "Icons/js.svg" ),
		( "cjs", "Icons/js.svg" ),
		( "m4v", "Icons/mp4.svg" ),
		( "webm", "Icons/mp4.svg" ),
		( "ogg", "Icons/mp3.svg" ),
		( "aac", "Icons/mp3.svg" ),
		( "m4a", "Icons/mp3.svg" ),
		( "tgz", "Icons/gz.svg" ),
		( "bz2", "Icons/gz.svg" ),
		( "xz", "Icons/gz.svg" ),
		( "cer", "Icons/crt.svg" ),
		( "pem", "Icons/crt.svg" ),
		( "pfx", "Icons/crt.svg" ),
		( "key", "Icons/env.svg" ),
		( "msix", "Icons/msi.svg" ),
		( "appx", "Icons/msi.svg" ),
		( "url", "Icons/lnk.svg" ),
	];

	private static readonly Dictionary<string, string> BundledAssetMap;
	private static Dictionary<string, string>? _localOverrides;
	private static int _localOverridesStarted;

	private static string LocalImagesFolder => Path.Combine( AppDataPaths.Data, "Assets", "Images" );

	static Assets()
	{
		HashSet<string> bundledPaths = new( BundledImages.Length, StringComparer.OrdinalIgnoreCase );
		BundledAssetMap = new( BundledImages.Length + ExtraImages.Length, StringComparer.OrdinalIgnoreCase );
		foreach( var (key, path) in BundledImages ) {
			bundledPaths.Add( path );
			BundledAssetMap[ key ] = $"{Prefix}{path}";
		}
		foreach( var (key, path) in ExtraImages ) {
			if( bundledPaths.Contains( path ) )
				BundledAssetMap[ key ] = $"{Prefix}{path}";
		}
	}

	internal static bool TryGetUri( string key, [NotNullWhen( true )] out string? uri )
	{
		if( Interlocked.CompareExchange( ref _localOverridesStarted, 1, 0 ) == 0 )
			_ = Task.Run( LoadLocalOverridesCore );
		if( Volatile.Read( ref _localOverrides ) is { } overrides && overrides.TryGetValue( key, out uri ) )
			return true;
		return BundledAssetMap.TryGetValue( key, out uri );
	}

	private static void LoadLocalOverridesCore()
	{
		try {
			string folder = LocalImagesFolder;
			if( !Directory.Exists( folder ) )
				return;

			Dictionary<string, string>? overrides = null;
			foreach( string file in Directory.EnumerateFiles( folder ) ) {
				overrides ??= new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
				overrides[ Path.GetFileNameWithoutExtension( file ) ] = new Uri( file ).AbsoluteUri;
			}

			if( overrides is { Count: > 0 } ) {
				Volatile.Write( ref _localOverrides, overrides );
				UiDispatcher.RunOrPost( EntryIcons.InvalidateAllCache );
			}
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			HackLogger.Warn( nameof( Assets ), $"Local image assets not loaded: {e.Message}", e );
		}
	}
}

/// <summary>Caches and resolves file-type and status icons for the UI thread.</summary>
public static class EntryIcons
{
	private const string GenericFile = "def_fi";
	private const string ServerKeyPrefix = "type:";
	private const string StatusKeyPrefix = "status:";
	private const int StatusCount = (int)FileStatus.Unknown + 1;
	private const double IconVerticalPadTotal = 4.0;
	private const double StatusToTypeRatio = 14.0 / 24.0;
	private const int DefaultTypeIconDipSize = 32;
	private const int MinIconDipSize = 12;
	private const int MaxIconDipSize = 64;
	private const int MinRasterPixels = 16;
	private const int MaxRasterPixels = 256;

	private static readonly Dictionary<string, ImageSource?> Cache = new( StringComparer.OrdinalIgnoreCase );
	private static readonly Dictionary<string, ImageSource?> TypeCache = new( StringComparer.OrdinalIgnoreCase );
	private static readonly ImageSource?[] StatusCache = new ImageSource?[ StatusCount ];
	private static readonly bool[] StatusCached = new bool[ StatusCount ];

	private static IAssetRegistry? s_assetRegistry;
	private static int _targetTypeDipSize = ResolveInitialTypeDipSize();

	private static int TargetStatusDipSize => Math.Max( MinIconDipSize, ( int )Math.Ceiling( _targetTypeDipSize * StatusToTypeRatio ) );

	internal static void AttachAssetRegistry( IAssetRegistry? registry )
	{
		IAssetRegistry? previous = Interlocked.Exchange( ref s_assetRegistry, registry );
		if( previous is not null ) {
			previous.AssetsChanged -= OnRuntimeAssetChanged;
		}
		if( registry is not null ) {
			registry.AssetsChanged += OnRuntimeAssetChanged;
		}
		UiDispatcher.RunOrPost( InvalidateAllCache );
	}

	private static void OnRuntimeAssetChanged( string key )
	{
		UiDispatcher.RunOrPost( () => {
			Cache.Remove( key );
			Cache.Remove( $"{StatusKeyPrefix}{key}" );
			TypeCache.Clear();
			Array.Clear( StatusCache );
			Array.Clear( StatusCached );
		} );
	}

	public static ImageSource? Asset( string key ) => Asset( key, isStatus: false );

	private static ImageSource? Asset( string key, bool isStatus )
	{
		string cacheKey = isStatus ? $"{StatusKeyPrefix}{key}" : key;
		if( Cache.TryGetValue( cacheKey, out ImageSource? cached ) ) {
			return cached;
		}

		int dipSize = isStatus ? TargetStatusDipSize : _targetTypeDipSize;
		double scale = GetDisplayScale();

		ImageSource? image = null;
		if( Volatile.Read( ref s_assetRegistry ) is { } runtimeAssets
			&& runtimeAssets.TryGetBytes( key, out ReadOnlyMemory<byte> bytes, out bool isSvg ) ) {
			image = isSvg
				? CreateSvgSourceFromBytes( bytes, ComputeRasterPixels( dipSize, scale ), key )
				: CreateRasterSourceFromBytes( bytes, ComputeDecodePixels( dipSize, scale ) );
		} else if( Assets.TryGetUri( key, out string? uri ) ) {
			image = uri.EndsWith( ".svg", StringComparison.OrdinalIgnoreCase )
				? CreateSvgSource( uri, ComputeRasterPixels( dipSize, scale ) )
				: CreateRasterSource( uri, ComputeDecodePixels( dipSize, scale ) );
		}

		return Cache[ cacheKey ] = image;
	}

#if WINDOWS
	private static SvgImageSource CreateSvgSource( string uri, int rasterPixels ) => new( new Uri( uri ) ) {
		RasterizePixelWidth = rasterPixels,
		RasterizePixelHeight = rasterPixels,
	};

	private static SvgImageSource CreateSvgSourceFromBytes( ReadOnlyMemory<byte> utf8SvgBytes, int rasterPixels, string key )
	{
		SvgImageSource svg = new()
		{
			RasterizePixelWidth = rasterPixels,
			RasterizePixelHeight = rasterPixels,
		};
		_ = LoadSvgBytesAsync( svg, utf8SvgBytes.ToArray(), key );
		return svg;
	}

	private static ImageSource CreateRasterSource( string uri, int decodePixels )
		=> new BitmapImage( new Uri( uri ) ) { DecodePixelWidth = decodePixels };

	private static ImageSource CreateRasterSourceFromBytes( ReadOnlyMemory<byte> bytes, int decodePixels )
	{
		BitmapImage image = new() { DecodePixelWidth = decodePixels };
		_ = LoadBitmapBytesAsync( image, bytes.ToArray() );
		return image;
	}

	private static async Task LoadSvgBytesAsync( SvgImageSource svg, byte[] bytes, string key )
	{
		try {
			using InMemoryRandomAccessStream stream = new();
			await stream.WriteAsync( bytes.AsBuffer() );
			stream.Seek( 0 );
			_ = await svg.SetSourceAsync( stream );
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( EntryIcons ), $"Runtime SVG icon '{key}' failed to load: {ex.Message}", ex );
		}
	}
#else
	private static ImageSource? CreateSvgSource( string uri, int rasterPixels )
	{
		string? path = TryResolveLocalAssetPath( uri );
		if( path is null || !File.Exists( path ) ) {
			return null;
		}
		try {
			using FileStream fs = File.OpenRead( path );
			return RasterizeSvgStream( fs, rasterPixels, uri );
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( EntryIcons ), $"SVG icon '{uri}' failed to open: {ex.Message}", ex );
			return null;
		}
	}

	private static ImageSource? CreateSvgSourceFromBytes( ReadOnlyMemory<byte> utf8SvgBytes, int rasterPixels, string key )
	{
		using MemoryStream ms = new( utf8SvgBytes.ToArray(), writable: false );
		return RasterizeSvgStream( ms, rasterPixels, key );
	}

	private static ImageSource? RasterizeSvgStream( Stream stream, int rasterPixels, string label )
	{
		int minDesktopPixels = ComputeRasterPixels( DefaultTypeIconDipSize, GetDisplayScale() );
		int size = Math.Clamp( Math.Max( rasterPixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		try {
			using SKSvg svg = new();
			SKPicture? picture = svg.Load( stream );
			if( picture is null ) {
				return null;
			}

			SKRect bounds = picture.CullRect;
			if( bounds.Width <= 0 || bounds.Height <= 0 ) {
				return null;
			}

			float scale = Math.Min( size / bounds.Width, size / bounds.Height );
			float dx = ( size - bounds.Width * scale ) * 0.5f - bounds.Left * scale;
			float dy = ( size - bounds.Height * scale ) * 0.5f - bounds.Top * scale;
			SKMatrix matrix = SKMatrix.CreateScaleTranslation( scale, scale, dx, dy );

			using SKBitmap skBitmap = new( new SKImageInfo( size, size, SKColorType.Bgra8888, SKAlphaType.Premul ) );
			using( SKCanvas canvas = new( skBitmap ) ) {
				canvas.Clear( SKColors.Transparent );
				canvas.DrawPicture( picture, in matrix, null );
			}

			WriteableBitmap bitmap = new( size, size );
			using( Stream pixels = bitmap.PixelBuffer.AsStream() ) {
				pixels.Write( skBitmap.GetPixelSpan() );
			}
			bitmap.Invalidate();
			return bitmap;
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( EntryIcons ), $"SVG icon '{label}' failed to rasterize: {ex.Message}", ex );
			return null;
		}
	}

	private static ImageSource CreateRasterSource( string uri, int decodePixels )
	{
		if( !uri.EndsWith( ".gif", StringComparison.OrdinalIgnoreCase )
			&& TryResolveLocalAssetPath( uri ) is { } path
			&& File.Exists( path ) )
		{
			int minDesktopPixels = ComputeDecodePixels( DefaultTypeIconDipSize, GetDisplayScale() );
			int targetWidth = Math.Clamp( Math.Max( decodePixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
			if( BitmapImageLoader.TryCreateWriteableBitmapFromFile( path, targetWidth ) is { } wb )
				return wb;
		}
		return new BitmapImage( new Uri( uri ) ) { DecodePixelWidth = decodePixels };
	}

	private static ImageSource? CreateRasterSourceFromBytes( ReadOnlyMemory<byte> bytes, int decodePixels )
	{
		int minDesktopPixels = ComputeDecodePixels( DefaultTypeIconDipSize, GetDisplayScale() );
		int targetWidth = Math.Clamp( Math.Max( decodePixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		return BitmapImageLoader.TryCreateWriteableBitmap( bytes.ToArray(), targetWidth );
	}

	private static string? TryResolveLocalAssetPath( string uri )
	{
		const string appXPrefix = "ms-appx:///";
		if( uri.StartsWith( appXPrefix, StringComparison.OrdinalIgnoreCase ) )
		{
			string relative = Uri.UnescapeDataString( uri[ appXPrefix.Length.. ] )
				.Replace( '/', Path.DirectorySeparatorChar );
			return Path.Combine( AppContext.BaseDirectory, relative );
		}
		if( Uri.TryCreate( uri, UriKind.Absolute, out Uri? parsed ) && parsed.IsFile )
			return parsed.LocalPath;
		return null;
	}
#endif

	private static int ResolveInitialTypeDipSize()
	{
		try {
			if( !HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) || sp is null )
				return DefaultTypeIconDipSize;
			double configured = sp.GetRequired<IUiConfigStore>().GlobalData.ColumnsSettings.RowHeight;
			double clamped = Math.Clamp( configured, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight );
			double rowH = sp.GetOptional<ITypographyController>()?.ComputeRowHeight( clamped ) ?? clamped;
			return Math.Clamp( ( int )Math.Round( rowH - IconVerticalPadTotal ), MinIconDipSize, MaxIconDipSize );
		} catch {
			return DefaultTypeIconDipSize;
		}
	}

	/// <summary>Updates cached SVG rasterization sizes to match the current entry icon container height.</summary>
	internal static void UpdateTargetDipSize( double typeDipSize )
	{
		int clamped = Math.Clamp( (int)Math.Round( typeDipSize ), MinIconDipSize, MaxIconDipSize );
		if( clamped == _targetTypeDipSize )
			return;
		_targetTypeDipSize = clamped;

		double scale = GetDisplayScale();
		int typePixels = ComputeRasterPixels( _targetTypeDipSize, scale );
		int statusPixels = ComputeRasterPixels( TargetStatusDipSize, scale );
		foreach( KeyValuePair<string, ImageSource?> kv in Cache ) {
			if( kv.Value is not SvgImageSource svg )
				continue;
			int px = kv.Key.StartsWith( StatusKeyPrefix, StringComparison.Ordinal ) ? statusPixels : typePixels;
			svg.RasterizePixelWidth = px;
			svg.RasterizePixelHeight = px;
		}
	}

	private static double GetDisplayScale()
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) && sp is not null
			? sp.GetOptional<IDisplayScaleProvider>()?.GetCurrentDpiScale() ?? 1.0
			: 1.0;

	/// <summary>Exact 2x integer supersampling of target physical pixels for crisp bilinear downscaling at any DPI.</summary>
	internal static int ComputeRasterPixels( int dipSize, double scale )
	{
		int physical = Math.Max( dipSize, (int)Math.Round( dipSize * Math.Clamp( scale, 1.0, 4.0 ) ) );
		return Math.Clamp( physical * 2, MinRasterPixels, MaxRasterPixels );
	}

	internal static int ComputeDecodePixels( int dipSize, double scale )
	{
		int physical = Math.Max( dipSize, (int)Math.Round( dipSize * Math.Clamp( scale, 1.0, 4.0 ) ) );
		return Math.Clamp( physical, dipSize, MaxRasterPixels );
	}

	public static ImageSource? ForType( string? extension )
	{
		if( string.IsNullOrWhiteSpace( extension ) )
			return Asset( GenericFile );
		if( TypeCache.TryGetValue( extension, out ImageSource? cached ) )
			return cached;

		string normalized = extension.Trim().TrimStart( '.' );
		if( normalized.Length == 0 )
			return TypeCache[ extension ] = Asset( GenericFile );

		if( ( Asset( normalized ) ?? ServerTypeIcon( normalized ) ) is { } resolved )
			return TypeCache[ extension ] = resolved;

		ImageSource? fallback = Asset( GenericFile );
		if( OdooDefaults.Instance.ExtToType.Count > 0 )
			TypeCache[ extension ] = fallback;
		return fallback;
	}

	public static ImageSource? ForStatus( FileStatus status )
	{
		int idx = (int)status;
		if( ( uint )idx < StatusCount && StatusCached[ idx ] )
			return StatusCache[ idx ];

		ImageSource? icon = Asset( status.ToString().ToLowerInvariant(), isStatus: true );
		if( ( uint )idx < StatusCount ) {
			StatusCache[ idx ] = icon;
			StatusCached[ idx ] = true;
		}
		return icon;
	}

	public static void ClearServerCache()
	{
		TypeCache.Clear();
		foreach( string key in Cache.Keys
			.Where( k => k.StartsWith( ServerKeyPrefix, StringComparison.Ordinal ) )
			.ToArray() )
			Cache.Remove( key );
	}

	internal static void InvalidateAllCache()
	{
		Cache.Clear();
		TypeCache.Clear();
		Array.Clear( StatusCache );
		Array.Clear( StatusCached );
	}

	private static ImageSource? ServerTypeIcon( string extension )
	{
		string key = $"{ServerKeyPrefix}{extension}";
		if( Cache.TryGetValue( key, out ImageSource? cached ) )
			return cached;
		if( OdooDefaults.Instance.ExtToType.Count == 0 )
			return null;
		if( !OdooDefaults.Instance.ExtToType.TryGetValue( $".{extension}", out HpType? type )
			|| type.icon is not { Length: > 0 } bytes )
			return Cache[ key ] = null;

#if WINDOWS
		BitmapImage image = new() { DecodePixelWidth = ComputeDecodePixels( _targetTypeDipSize, GetDisplayScale() ) };
		_ = LoadBitmapBytesAsync( image, bytes );
		return Cache[ key ] = image;
#else
		int decodePixels = ComputeDecodePixels( Math.Max( _targetTypeDipSize, DefaultTypeIconDipSize ), GetDisplayScale() );
		return Cache[ key ] = BitmapImageLoader.TryCreateWriteableBitmap( bytes, decodePixels );
#endif
	}

#if WINDOWS
	private static async Task LoadBitmapBytesAsync( BitmapImage image, byte[] bytes )
	{
		try {
			await BitmapImageLoader.LoadFromBytesAsync( image, bytes );
		} catch( Exception e ) {
			HackLogger.Debug( nameof( EntryIcons ), $"Type icon failed to decode: {e.Message}", e );
		}
	}
#endif
}

public sealed partial class TypeIconConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> EntryIcons.ForType( value as string );
}

public sealed partial class StatusIconConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status ? EntryIcons.ForStatus( status ) : null;
}

public sealed partial class FileStatusDescriptionConverter : OneWayConverter
{
	public static string Describe( FileStatus status )
	{
		if( HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.FileStatuses.GetByStatus( status ) is { } descriptor ) {
			return $"{descriptor.Code} — {descriptor.DisplayName}";
		}
		return status switch {
			FileStatus.Lo => "Lo — Local Only",
			FileStatus.Ro => "Ro — Remote Only",
			FileStatus.Ok => "Ok — Latest (In Sync)",
			FileStatus.Nv => "Nv — Newer on Server",
			FileStatus.Lm => "Lm — Modified Locally",
			FileStatus.Dt => "Dt — Deleted on Server",
			FileStatus.If => "If — Ignored by Filter",
			FileStatus.Ft => "Ft — Unregistered Type",
			FileStatus.Cm => "Cm — Checked Out (Me)",
			FileStatus.Co => "Co — Checked Out (Other)",
			FileStatus.NoVersions => "No Versions",
			_ => status.ToString(),
		};
	}

	public override object? Convert( object? value, Type targetType, object? parameter, string language )
		=> value is FileStatus status ? Describe( status ) : string.Empty;
}