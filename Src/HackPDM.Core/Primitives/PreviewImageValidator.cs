namespace HackPDM.Core.Primitives;

/// <summary>Validates preview image bytes before upload to hp.version.preview_image.</summary>
public static class PreviewImageValidator
{
	public const int MaxBytes = 4 * 1024 * 1024;
	public static readonly string[] SupportedExtensions = [ ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" ];

	public static string? Validate( byte[]? bytes )
	{
		if( bytes is not { Length: > 0 } )
			return "The selected image file is empty.";
		return Validate( bytes.AsSpan() );
	}

	public static string? Validate( ReadOnlySpan<byte> bytes )
	{
		if( bytes.IsEmpty )
			return "The selected image file is empty.";
		if( bytes.Length > MaxBytes )
			return $"Preview images must be {MaxBytes / ( 1024 * 1024 )} MiB or smaller.";
		return HasSupportedImageHeader( bytes )
			? null
			: "Preview image must be a PNG, JPEG, BMP, GIF, or WebP image.";
	}

	public static bool IsPng( ReadOnlySpan<byte> bytes )
		=> bytes.StartsWith( ( ReadOnlySpan<byte> )[ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ] );

	public static bool HasSupportedImageHeader( ReadOnlySpan<byte> bytes )
		=> IsPng( bytes )
			|| bytes.StartsWith( ( ReadOnlySpan<byte> )[ 0xFF, 0xD8, 0xFF ] )
			|| bytes.StartsWith( "GIF87a"u8 )
			|| bytes.StartsWith( "GIF89a"u8 )
			|| bytes.StartsWith( "BM"u8 )
			|| ( bytes.Length >= 12 && bytes.StartsWith( "RIFF"u8 ) && bytes[ 8.. ].StartsWith( "WEBP"u8 ) );
}