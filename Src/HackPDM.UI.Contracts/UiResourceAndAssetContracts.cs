using System;
using System.Collections.Generic;
using System.IO;

using Microsoft.UI.Xaml;

namespace HackPDM.UI.Contracts;

/// <summary>
/// Manages runtime <see cref="ResourceDictionary"/> layers with host-enforced scope ownership
/// and automatic brush/theme cache invalidation.
/// </summary>
public interface IResourceRegistry
{
	event Action<string>? ResourcesChanged;

	IDisposable RegisterDictionary( string dictionaryId, ResourceDictionary dictionary, int priority = 0 );
	bool RemoveDictionary( string dictionaryId );
	bool ContainsDictionary( string dictionaryId );
}

/// <summary>
/// Runtime SVG and raster icon registry supporting both Windows Direct2D and Skia desktop rendering
/// without mutating compile-time bundled asset directories.
/// </summary>
public interface IIconRegistry
{
	event Action<string>? AssetsChanged;

	void RegisterSvg( string iconKey, ReadOnlyMemory<byte> utf8SvgBytes, bool validateDirect2DSafe = true );
	void RegisterRaster( string iconKey, ReadOnlyMemory<byte> pngBytes );
	void RegisterAlias( string iconKey, string targetIconKey );
	bool Remove( string iconKey );
	bool Contains( string iconKey );
	bool TryOpenStream( string iconKey, out Stream? stream, out bool isSvg );
	long GetVersion( string iconKey );
}

/// <summary>Unified runtime asset registry extending <see cref="IIconRegistry"/> with zero-copy byte lookup.</summary>
public interface IAssetRegistry : IIconRegistry
{
	bool TryGetBytes( string assetKey, out ReadOnlyMemory<byte> bytes, out bool isSvg );
}

/// <summary>Metadata describing a runtime or edition-provided font family.</summary>
public sealed record FontFamilyDescriptor(
	string FontKey,
	string DisplayName,
	string FontFamilySource,
	bool IsMonospace = false,
	int Priority = 0 );

/// <summary>Registry managing available font families for typography and display settings.</summary>
public interface IFontRegistry
{
	event Action<string>? FontsChanged;

	void RegisterFont( FontFamilyDescriptor descriptor, bool allowReplace = false );
	bool RemoveFont( string fontKey );
	bool TryGetFont( string fontKey, out FontFamilyDescriptor? descriptor );
	IReadOnlyList<FontFamilyDescriptor> GetAll();
}