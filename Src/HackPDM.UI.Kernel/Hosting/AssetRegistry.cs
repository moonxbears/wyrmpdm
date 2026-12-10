using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

using HackPDM.UI.Contracts;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Thread-safe, owner-scoped runtime SVG/raster asset registry supporting Direct2D-safety validation
/// and alias resolution without modifying compile-time bundled asset folders.
/// </summary>
public sealed class AssetRegistry : IAssetRegistry
{
	private const int MaxAliasDepth = 16;

	private static readonly string[] s_forbiddenDirect2DTokens =
	[
		"transform-box",
		"bx:",
		"<image",
		"<filter",
		"<text",
	];

	private sealed record AssetEntry(
		string Key,
		string OwnerModuleId,
		long Sequence,
		ReadOnlyMemory<byte> Bytes,
		bool IsSvg,
		string? AliasTarget );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<AssetEntry> Entries = [];
		public readonly Dictionary<string, long> Versions = new( StringComparer.OrdinalIgnoreCase );
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public long NextSequence;
		public event Action<string>? AssetsChanged;

		public void RaiseChanged( string key )
		{
			this.AssetsChanged?.Invoke( key );
		}
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public AssetRegistry()
		: this( new StoreState(), "host", isRoot: true )
	{
	}

	private AssetRegistry( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public event Action<string>? AssetsChanged
	{
		add => this._state.AssetsChanged += value;
		remove => this._state.AssetsChanged -= value;
	}

	public IAssetRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new AssetRegistry( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public void RegisterSvg( string iconKey, ReadOnlyMemory<byte> utf8SvgBytes, bool validateDirect2DSafe = true )
	{
		string key = NormalizeKey( iconKey, nameof( iconKey ) );
		if( utf8SvgBytes.IsEmpty ) {
			throw new ArgumentException( "SVG payload must not be empty.", nameof( utf8SvgBytes ) );
		}

		if( validateDirect2DSafe ) {
			ValidateDirect2DSafeSvg( utf8SvgBytes.Span );
		}

		ReadOnlyMemory<byte> copy = utf8SvgBytes.ToArray();
		lock( this._state.Gate ) {
			this.UpsertLocked( new AssetEntry( key, this._ownerModuleId, ++this._state.NextSequence, copy, IsSvg: true, AliasTarget: null ) );
		}
		this._state.RaiseChanged( key );
	}

	public void RegisterRaster( string iconKey, ReadOnlyMemory<byte> pngBytes )
	{
		string key = NormalizeKey( iconKey, nameof( iconKey ) );
		if( pngBytes.IsEmpty ) {
			throw new ArgumentException( "Raster image payload must not be empty.", nameof( pngBytes ) );
		}

		ReadOnlyMemory<byte> copy = pngBytes.ToArray();
		lock( this._state.Gate ) {
			this.UpsertLocked( new AssetEntry( key, this._ownerModuleId, ++this._state.NextSequence, copy, IsSvg: false, AliasTarget: null ) );
		}
		this._state.RaiseChanged( key );
	}

	public void RegisterAlias( string iconKey, string targetIconKey )
	{
		string key = NormalizeKey( iconKey, nameof( iconKey ) );
		string target = NormalizeKey( targetIconKey, nameof( targetIconKey ) );
		if( string.Equals( key, target, StringComparison.OrdinalIgnoreCase ) ) {
			throw new ArgumentException( $"Asset alias '{key}' cannot target itself.", nameof( targetIconKey ) );
		}

		lock( this._state.Gate ) {
			this.UpsertLocked( new AssetEntry( key, this._ownerModuleId, ++this._state.NextSequence, ReadOnlyMemory<byte>.Empty, IsSvg: false, AliasTarget: target ) );
		}
		this._state.RaiseChanged( key );
	}

	public bool Remove( string iconKey )
	{
		string key = NormalizeKey( iconKey, nameof( iconKey ) );
		bool removed;
		lock( this._state.Gate ) {
			removed = this._state.Entries.RemoveAll( e =>
				string.Equals( e.Key, key, StringComparison.OrdinalIgnoreCase )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
			if( removed ) {
				this.BumpVersionLocked( key );
			}
		}
		if( removed ) {
			this._state.RaiseChanged( key );
		}
		return removed;
	}

	public bool Contains( string iconKey )
	{
		if( string.IsNullOrWhiteSpace( iconKey ) ) {
			return false;
		}
		lock( this._state.Gate ) {
			return this.ResolveEntryLocked( iconKey.Trim() ) is not null;
		}
	}

	public bool TryGetBytes( string assetKey, out ReadOnlyMemory<byte> bytes, out bool isSvg )
	{
		if( string.IsNullOrWhiteSpace( assetKey ) ) {
			bytes = default;
			isSvg = false;
			return false;
		}

		lock( this._state.Gate ) {
			if( this.ResolveEntryLocked( assetKey.Trim() ) is { } entry && !entry.Bytes.IsEmpty ) {
				bytes = entry.Bytes;
				isSvg = entry.IsSvg;
				return true;
			}
		}

		bytes = default;
		isSvg = false;
		return false;
	}

	public bool TryOpenStream( string iconKey, out Stream? stream, out bool isSvg )
	{
		if( !this.TryGetBytes( iconKey, out ReadOnlyMemory<byte> bytes, out isSvg ) ) {
			stream = null;
			return false;
		}
		stream = new MemoryStream( bytes.ToArray(), writable: false );
		return true;
	}

	public long GetVersion( string iconKey )
	{
		if( string.IsNullOrWhiteSpace( iconKey ) ) {
			return 0;
		}
		lock( this._state.Gate ) {
			return this._state.Versions.TryGetValue( iconKey.Trim(), out long version ) ? version : 0;
		}
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		HashSet<string> affected = new( StringComparer.OrdinalIgnoreCase );
		lock( this._state.Gate ) {
			bool changed = isActive
				? this._state.InactiveModules.Remove( ownerModuleId )
				: this._state.InactiveModules.Add( ownerModuleId );
			if( !changed ) {
				return;
			}
			for( int i = 0; i < this._state.Entries.Count; i++ ) {
				if( string.Equals( this._state.Entries[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
					string key = this._state.Entries[ i ].Key;
					this.BumpVersionLocked( key );
					affected.Add( key );
				}
			}
		}
		foreach( string key in affected ) {
			this._state.RaiseChanged( key );
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		HashSet<string> affected = new( StringComparer.OrdinalIgnoreCase );
		int removed;
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			for( int i = 0; i < this._state.Entries.Count; i++ ) {
				if( string.Equals( this._state.Entries[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
					string key = this._state.Entries[ i ].Key;
					this.BumpVersionLocked( key );
					affected.Add( key );
				}
			}
			removed = this._state.Entries.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
		foreach( string key in affected ) {
			this._state.RaiseChanged( key );
		}
		return removed;
	}

	internal static void ValidateDirect2DSafeSvg( ReadOnlySpan<byte> utf8SvgBytes )
	{
		string text = Encoding.UTF8.GetString( utf8SvgBytes );
		if( text.IndexOf( "<svg", StringComparison.OrdinalIgnoreCase ) < 0 ) {
			throw new ArgumentException( "SVG payload must contain an <svg> root element." );
		}
		for( int i = 0; i < s_forbiddenDirect2DTokens.Length; i++ ) {
			string forbidden = s_forbiddenDirect2DTokens[ i ];
			if( text.IndexOf( forbidden, StringComparison.OrdinalIgnoreCase ) >= 0 ) {
				throw new ArgumentException(
					$"SVG payload contains Direct2D-unsafe construct '{forbidden}'." );
			}
		}
	}

	private void UpsertLocked( AssetEntry entry )
	{
		this._state.Entries.RemoveAll( e =>
			string.Equals( e.Key, entry.Key, StringComparison.OrdinalIgnoreCase )
			&& string.Equals( e.OwnerModuleId, entry.OwnerModuleId, StringComparison.Ordinal ) );
		this._state.Entries.Add( entry );
		this.BumpVersionLocked( entry.Key );
	}

	private void BumpVersionLocked( string key )
	{
		this._state.Versions[ key ] = this._state.Versions.TryGetValue( key, out long current ) ? current + 1 : 1;
	}

	private AssetEntry? ResolveEntryLocked( string key )
	{
		string currentKey = key;
		HashSet<string> visited = new( StringComparer.OrdinalIgnoreCase );
		for( int depth = 0; depth < MaxAliasDepth; depth++ ) {
			if( !visited.Add( currentKey ) ) {
				return null;
			}
			AssetEntry? match = this.FindLatestActiveLocked( currentKey );
			if( match is null ) {
				return null;
			}
			if( string.IsNullOrEmpty( match.AliasTarget ) ) {
				return match;
			}
			currentKey = match.AliasTarget;
		}
		return null;
	}

	private AssetEntry? FindLatestActiveLocked( string key )
	{
		for( int i = this._state.Entries.Count - 1; i >= 0; i-- ) {
			AssetEntry entry = this._state.Entries[ i ];
			if( !this._state.InactiveModules.Contains( entry.OwnerModuleId )
				&& string.Equals( entry.Key, key, StringComparison.OrdinalIgnoreCase ) ) {
				return entry;
			}
		}
		return null;
	}

	private static string NormalizeKey( string key, string paramName )
	{
		if( string.IsNullOrWhiteSpace( key ) ) {
			throw new ArgumentException( "Asset key must not be null or whitespace.", paramName );
		}
		return key.Trim();
	}
}