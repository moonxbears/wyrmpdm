using System;
using System.Collections.Concurrent;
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
		if( Interlocked.CompareExchange( ref _localOverridesStarted, 1, 0 ) == 0 ) {
			EntryIcons.TrackBackgroundTask( Task.Run( LoadLocalOverridesCore ), nameof( LoadLocalOverridesCore ) );
		}
		if( Volatile.Read( ref _localOverrides ) is { } overrides && overrides.TryGetValue( key, out uri ) ) {
			return true;
		}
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
	private static double s_lastAppliedScale = double.NaN;
	private static bool s_serverTypesObserved;
#if !WINDOWS
	private static readonly string[] s_prewarmStatusKeys =
		[ "cm", "co", "dt", "ft", "if", "lm", "lo", "nv", "ro" ];
	private static readonly string[] s_prewarmTypeKeys =
	[
		GenericFile, "sldprt", "sldasm", "slddrw", "prt", "asm", "drw",
		"step", "stp", "iges", "igs", "dxf", "dwg", "pdf", "xlsx", "xls",
		"docx", "doc", "csv", "txt", "xml", "json", "png", "jpg", "zip",
	];
	private static readonly ConcurrentDictionary<(string Path, int Size), byte[]> s_preRasterizedSvgs = new();
	private static int s_prewarmStarted;
#endif
	private static readonly ConcurrentDictionary<Task, byte> s_backgroundTasks = new();
	private static int s_cacheGeneration;

	internal static void TrackBackgroundTask( Task task, string operationName )
	{
		if( task.IsCompleted ) {
			if( task.IsFaulted && task.Exception is { } ex ) {
				HackLogger.Debug( nameof( EntryIcons ), $"{operationName} failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
			}
			return;
		}
		s_backgroundTasks[ task ] = 0;
		_ = task.ContinueWith(
			static ( completed, state ) => {
				s_backgroundTasks.TryRemove( completed, out _ );
				if( completed.IsFaulted && completed.Exception is { } ex ) {
					HackLogger.Debug( nameof( EntryIcons ), $"{( string )state!} failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			},
			operationName,
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default );
	}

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
#if !WINDOWS
		EnsurePrewarmStarted();
#endif
		string cacheKey = isStatus ? $"{StatusKeyPrefix}{key}" : key;
		if( Cache.TryGetValue( cacheKey, out ImageSource? cached ) ) {
			return cached;
		}

		int dipSize = isStatus ? TargetStatusDipSize : _targetTypeDipSize;
		double scale = GetDisplayScale();
		if( double.IsNaN( s_lastAppliedScale ) ) {
			s_lastAppliedScale = scale;
		}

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
		if( path is null ) {
			return null;
		}
		int minDesktopPixels = ComputeRasterPixels( DefaultTypeIconDipSize, GetDisplayScale() );
		int size = Math.Clamp( Math.Max( rasterPixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		if( s_preRasterizedSvgs.TryGetValue( (path, size), out byte[]? cachedPixels ) ) {
			return CreateWriteableBitmapFromBgra( cachedPixels, size );
		}

		WriteableBitmap placeholder = new( size, size );
		int generation = Volatile.Read( ref s_cacheGeneration );
		TrackBackgroundTask( Task.Run( () => {
			try {
				if( !File.Exists( path ) ) {
					return;
				}
				using FileStream fs = File.OpenRead( path );
				byte[]? pixels = TryRasterizeSvgStreamToPixels( fs, size, uri );
				if( pixels is null ) {
					return;
				}
				if( Volatile.Read( ref s_cacheGeneration ) != generation ) {
					return;
				}
				s_preRasterizedSvgs[ (path, size) ] = pixels;
				UiDispatcher.RunOrPost( () => {
					if( Volatile.Read( ref s_cacheGeneration ) == generation ) {
						BitmapImageLoader.CopyBgraPixels( placeholder, pixels );
					}
				} );
			} catch( Exception ex ) {
				HackLogger.Debug( nameof( EntryIcons ), $"SVG icon '{uri}' failed to open: {ex.Message}", ex );
			}
		} ), $"DecodeSvg:{uri}" );
		return placeholder;
	}

	private static ImageSource? CreateSvgSourceFromBytes( ReadOnlyMemory<byte> utf8SvgBytes, int rasterPixels, string key )
	{
		int minDesktopPixels = ComputeRasterPixels( DefaultTypeIconDipSize, GetDisplayScale() );
		int size = Math.Clamp( Math.Max( rasterPixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		byte[] rawBytes = utf8SvgBytes.ToArray();
		WriteableBitmap placeholder = new( size, size );
		int generation = Volatile.Read( ref s_cacheGeneration );
		TrackBackgroundTask( Task.Run( () => {
			using MemoryStream ms = new( rawBytes, writable: false );
			byte[]? pixels = TryRasterizeSvgStreamToPixels( ms, size, key );
			if( pixels is null || Volatile.Read( ref s_cacheGeneration ) != generation ) {
				return;
			}
			UiDispatcher.RunOrPost( () => {
				if( Volatile.Read( ref s_cacheGeneration ) == generation ) {
					BitmapImageLoader.CopyBgraPixels( placeholder, pixels );
				}
			} );
		} ), $"DecodeSvgBytes:{key}" );
		return placeholder;
	}

	private static void EnsurePrewarmStarted()
	{
		if( Interlocked.CompareExchange( ref s_prewarmStarted, 1, 0 ) != 0 ) {
			return;
		}
		double scale = GetDisplayScale();
		int minDesktopPixels = ComputeRasterPixels( DefaultTypeIconDipSize, scale );
		int typePixels = Math.Clamp( Math.Max( ComputeRasterPixels( _targetTypeDipSize, scale ), minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		int statusPixels = Math.Clamp( Math.Max( ComputeRasterPixels( TargetStatusDipSize, scale ), minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		TrackBackgroundTask( Task.Run( () => PrewarmCommonIconsCore( typePixels, statusPixels ) ), nameof( PrewarmCommonIconsCore ) );
	}

	private static void PrewarmCommonIconsCore( int typePixels, int statusPixels )
	{
		PrewarmKeys( s_prewarmStatusKeys, statusPixels );
		PrewarmKeys( s_prewarmTypeKeys, typePixels );
	}

	private static void PrewarmKeys( string[] keys, int size )
	{
		for( int i = 0; i < keys.Length; i++ ) {
			if( !Assets.TryGetUri( keys[ i ], out string? uri )
				|| !uri.EndsWith( ".svg", StringComparison.OrdinalIgnoreCase )
				|| TryResolveLocalAssetPath( uri ) is not { } path
				|| s_preRasterizedSvgs.ContainsKey( (path, size) )
				|| !File.Exists( path ) ) {
				continue;
			}
			try {
				using FileStream fs = File.OpenRead( path );
				if( TryRasterizeSvgStreamToPixels( fs, size, uri ) is { } pixels ) {
					_ = s_preRasterizedSvgs.TryAdd( (path, size), pixels );
				}
			} catch( Exception ex ) {
				HackLogger.Debug( nameof( EntryIcons ), $"Prewarm SVG '{uri}' skipped: {ex.Message}", ex );
			}
		}
	}

	private static WriteableBitmap CreateWriteableBitmapFromBgra( byte[] pixels, int size )
	{
		WriteableBitmap bitmap = new( size, size );
		BitmapImageLoader.CopyBgraPixels( bitmap, pixels );
		return bitmap;
	}

	private static byte[]? TryRasterizeSvgStreamToPixels( Stream stream, int size, string label )
	{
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

			return skBitmap.GetPixelSpan().ToArray();
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( EntryIcons ), $"SVG icon '{label}' failed to rasterize: {ex.Message}", ex );
			return null;
		}
	}

	private static ImageSource CreateRasterSource( string uri, int decodePixels )
	{
		if( !uri.EndsWith( ".gif", StringComparison.OrdinalIgnoreCase )
			&& TryResolveLocalAssetPath( uri ) is { } path ) {
			int minDesktopPixels = ComputeDecodePixels( DefaultTypeIconDipSize, GetDisplayScale() );
			int targetSize = Math.Clamp( Math.Max( decodePixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
			WriteableBitmap placeholder = new( targetSize, targetSize );
			int generation = Volatile.Read( ref s_cacheGeneration );
			TrackBackgroundTask( Task.Run( () => {
				byte[]? pixels = BitmapImageLoader.TryDecodeSquareBgraFromFile( path, targetSize );
				if( pixels is null || Volatile.Read( ref s_cacheGeneration ) != generation ) {
					return;
				}
				UiDispatcher.RunOrPost( () => {
					if( Volatile.Read( ref s_cacheGeneration ) == generation ) {
						BitmapImageLoader.CopyBgraPixels( placeholder, pixels );
					}
				} );
			} ), $"DecodeRaster:{uri}" );
			return placeholder;
		}
		return new BitmapImage( new Uri( uri ) ) { DecodePixelWidth = decodePixels };
	}

	private static ImageSource? CreateRasterSourceFromBytes( ReadOnlyMemory<byte> bytes, int decodePixels )
	{
		if( bytes.Length == 0 ) {
			return null;
		}
		int minDesktopPixels = ComputeDecodePixels( DefaultTypeIconDipSize, GetDisplayScale() );
		int targetSize = Math.Clamp( Math.Max( decodePixels, minDesktopPixels ), MinRasterPixels, MaxRasterPixels );
		byte[] rawBytes = bytes.ToArray();
		WriteableBitmap placeholder = new( targetSize, targetSize );
		int generation = Volatile.Read( ref s_cacheGeneration );
		TrackBackgroundTask( Task.Run( () => {
			byte[]? pixels = BitmapImageLoader.TryDecodeSquareBgra( rawBytes, targetSize );
			if( pixels is null || Volatile.Read( ref s_cacheGeneration ) != generation ) {
				return;
			}
			UiDispatcher.RunOrPost( () => {
				if( Volatile.Read( ref s_cacheGeneration ) == generation ) {
					BitmapImageLoader.CopyBgraPixels( placeholder, pixels );
				}
			} );
		} ), "DecodeRasterBytes" );
		return placeholder;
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

	/// <summary>Updates cached icon rasterization and decode sizes to match the current entry icon container height.</summary>
	internal static void UpdateTargetDipSize( double typeDipSize )
	{
		int clamped = Math.Clamp( (int)Math.Round( typeDipSize ), MinIconDipSize, MaxIconDipSize );
		double scale = GetDisplayScale();
		int prevTypeDip = _targetTypeDipSize;
		double prevScale = double.IsNaN( s_lastAppliedScale ) ? scale : s_lastAppliedScale;
		if( clamped == prevTypeDip && Math.Abs( scale - prevScale ) <= 0.001 ) {
			return;
		}

		int prevStatusDip = TargetStatusDipSize;
		_targetTypeDipSize = clamped;
		s_lastAppliedScale = scale;
		int nextStatusDip = TargetStatusDipSize;

		int prevTypeRaster = ComputeRasterPixels( prevTypeDip, prevScale );
		int prevStatusRaster = ComputeRasterPixels( prevStatusDip, prevScale );
		int prevTypeDecode = ComputeDecodePixels( prevTypeDip, prevScale );
		int prevStatusDecode = ComputeDecodePixels( prevStatusDip, prevScale );

		int nextTypeRaster = ComputeRasterPixels( clamped, scale );
		int nextStatusRaster = ComputeRasterPixels( nextStatusDip, scale );
		int nextTypeDecode = ComputeDecodePixels( clamped, scale );
		int nextStatusDecode = ComputeDecodePixels( nextStatusDip, scale );

		bool rasterChanged = nextTypeRaster != prevTypeRaster || nextStatusRaster != prevStatusRaster;
		bool decodeChanged = nextTypeDecode != prevTypeDecode || nextStatusDecode != prevStatusDecode;
		if( !rasterChanged && !decodeChanged ) {
			return;
		}

#if WINDOWS
		if( rasterChanged ) {
			foreach( KeyValuePair<string, ImageSource?> kv in Cache ) {
				if( kv.Value is not SvgImageSource svg ) {
					continue;
				}
				int px = kv.Key.StartsWith( StatusKeyPrefix, StringComparison.Ordinal ) ? nextStatusRaster : nextTypeRaster;
				svg.RasterizePixelWidth = px;
				svg.RasterizePixelHeight = px;
			}
		}
		if( decodeChanged ) {
			Interlocked.Increment( ref s_cacheGeneration );
			foreach( KeyValuePair<string, ImageSource?> kv in Cache.ToArray() ) {
				if( kv.Value is BitmapImage ) {
					_ = Cache.Remove( kv.Key );
				}
			}
			TypeCache.Clear();
			Array.Clear( StatusCache );
			Array.Clear( StatusCached );
		}
#else
		InvalidateAllCache();
#endif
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
		if( !s_serverTypesObserved && OdooDefaults.Instance.ExtToType.Count > 0 ) {
			s_serverTypesObserved = true;
			TypeCache.Clear();
		}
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
		return TypeCache[ extension ] = fallback;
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
		Interlocked.Increment( ref s_cacheGeneration );
		Cache.Clear();
		TypeCache.Clear();
		Array.Clear( StatusCache );
		Array.Clear( StatusCached );
#if !WINDOWS
		s_preRasterizedSvgs.Clear();
		Volatile.Write( ref s_prewarmStarted, 0 );
#endif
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
		TrackBackgroundTask( LoadBitmapBytesAsync( image, bytes ), $"ServerTypeIcon:{extension}" );
		return Cache[ key ] = image;
#else
		int decodePixels = ComputeDecodePixels( Math.Max( _targetTypeDipSize, DefaultTypeIconDipSize ), GetDisplayScale() );
		int targetSize = Math.Clamp( decodePixels, MinRasterPixels, MaxRasterPixels );
		WriteableBitmap placeholder = new( targetSize, targetSize );
		int generation = Volatile.Read( ref s_cacheGeneration );
		TrackBackgroundTask( Task.Run( () => {
			byte[]? pixels = BitmapImageLoader.TryDecodeSquareBgra( bytes, targetSize );
			if( pixels is null || Volatile.Read( ref s_cacheGeneration ) != generation ) {
				return;
			}
			UiDispatcher.RunOrPost( () => {
				if( Volatile.Read( ref s_cacheGeneration ) == generation ) {
					BitmapImageLoader.CopyBgraPixels( placeholder, pixels );
				}
			} );
		} ), $"ServerTypeIcon:{extension}" );
		return Cache[ key ] = placeholder;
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