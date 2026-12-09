using System;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.IO;

using HackPDM.Core.Configuration;

using Microsoft.UI.Xaml.Media.Imaging;

using Windows.Storage;
using Windows.Storage.FileProperties;
#endif

using Microsoft.UI.Xaml.Media;

namespace HackPDM.Infrastructure;

[System.ComponentModel.Bindable( true )]
public sealed record EntryPreview( byte[]? ImageBytes, string? LocalFilePath );

public interface IPreviewImageLoader
{
	ValueTask<ImageSource?> FromBytesAsync( byte[]? bytes, CancellationToken token = default );
	ValueTask<ImageSource?> FromFileIconAsync( string? filePath, uint size = 512, CancellationToken token = default );
}

public sealed class PreviewImageLoader : IPreviewImageLoader
{
	private const int MaxPreviewDecodePixels = 512;

	public ValueTask<ImageSource?> FromBytesAsync( byte[]? bytes, CancellationToken token = default )
	{
		if( token.IsCancellationRequested || bytes is not { Length: > 0 } )
			return ValueTask.FromResult<ImageSource?>( null );
		return LoadFromBytesCoreAsync( bytes, token );
	}

	private static async ValueTask<ImageSource?> LoadFromBytesCoreAsync( byte[] bytes, CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return null;
#if WINDOWS
		BitmapImage image = new() { DecodePixelWidth = MaxPreviewDecodePixels };
		await BitmapImageLoader.LoadFromBytesAsync( image, bytes );
		return token.IsCancellationRequested ? null : image;
#else
		BitmapImageLoader.DecodedBgraBitmap? decoded = await Task.Run( () =>
			token.IsCancellationRequested
				? null
				: BitmapImageLoader.TryDecodeBgra( bytes, MaxPreviewDecodePixels ) );
		return decoded is { } bmp && !token.IsCancellationRequested
			? BitmapImageLoader.CreateWriteableBitmap( bmp )
			: null;
#endif
	}

	public ValueTask<ImageSource?> FromFileIconAsync( string? filePath, uint size = 512, CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return ValueTask.FromResult<ImageSource?>( null );
#if WINDOWS
		return string.IsNullOrEmpty( filePath )
			? ValueTask.FromResult<ImageSource?>( null )
			: LoadFileIconCoreAsync( filePath, size, token );
#else
		_ = ( filePath, size );
		return ValueTask.FromResult<ImageSource?>( null );
#endif
	}

#if WINDOWS
	private static async ValueTask<ImageSource?> LoadFileIconCoreAsync( string filePath, uint size, CancellationToken token )
	{
		try
		{
			if( token.IsCancellationRequested )
				return null;
			if( !await Task.Run( () => !token.IsCancellationRequested && File.Exists( filePath ) ) )
				return null;

			StorageFile file = await StorageFile.GetFileFromPathAsync( filePath );
			if( token.IsCancellationRequested )
				return null;
			using StorageItemThumbnail? thumbnail = await file.GetThumbnailAsync(
				ThumbnailMode.SingleItem, size, ThumbnailOptions.ResizeThumbnail );
			if( thumbnail is null || token.IsCancellationRequested )
				return null;

			BitmapImage image = new() { DecodePixelWidth = (int)Math.Clamp( size, 1, MaxPreviewDecodePixels ) };
			await image.SetSourceAsync( thumbnail );
			return token.IsCancellationRequested ? null : image;
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			return null;
		}
		catch( Exception ex )
		{
			HackLogger.Debug( nameof( PreviewImageLoader ), $"Failed to get file icon for '{filePath}': {ex.Message}", ex );
			return null;
		}
	}
#endif
}
