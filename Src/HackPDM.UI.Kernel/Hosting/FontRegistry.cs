using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using HackPDM.UI.Contracts;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Thread-safe, owner-scoped implementation of <see cref="IFontRegistry"/>.</summary>
public sealed class FontRegistry : IFontRegistry
{
	public const string SystemFontKey = "kernel.font.system";

	private sealed record FontEntry(
		string OwnerModuleId,
		long Sequence,
		FontFamilyDescriptor Descriptor );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<FontEntry> Entries = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public long NextSequence;
		public event Action<string>? FontsChanged;

		public void RaiseChanged( string key )
		{
			this.FontsChanged?.Invoke( key );
		}
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public FontRegistry( bool registerSystemDefault = true )
		: this( new StoreState(), "host", isRoot: true )
	{
		if( registerSystemDefault ) {
			this.RegisterFont( new FontFamilyDescriptor(
				SystemFontKey,
				"System Default",
				"XamlAutoFontFamily",
				IsMonospace: false,
				Priority: 0 ) );
		}
	}

	private FontRegistry( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public event Action<string>? FontsChanged
	{
		add => this._state.FontsChanged += value;
		remove => this._state.FontsChanged -= value;
	}

	public IFontRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new FontRegistry( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public void RegisterFont( FontFamilyDescriptor descriptor, bool allowReplace = false )
	{
		ArgumentNullException.ThrowIfNull( descriptor );
		ArgumentException.ThrowIfNullOrWhiteSpace( descriptor.FontKey );
		ArgumentException.ThrowIfNullOrWhiteSpace( descriptor.DisplayName );
		ArgumentException.ThrowIfNullOrWhiteSpace( descriptor.FontFamilySource );

		string key = descriptor.FontKey.Trim();
		lock( this._state.Gate ) {
			bool exists = this._state.Entries.Any( e =>
				!this._state.InactiveModules.Contains( e.OwnerModuleId )
				&& string.Equals( e.Descriptor.FontKey, key, StringComparison.OrdinalIgnoreCase ) );
			if( exists && !allowReplace ) {
				throw new InvalidOperationException( $"Font '{key}' is already registered." );
			}
			this._state.Entries.RemoveAll( e =>
				string.Equals( e.Descriptor.FontKey, key, StringComparison.OrdinalIgnoreCase )
				&& ( allowReplace || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) );
			this._state.Entries.Add( new FontEntry( this._ownerModuleId, ++this._state.NextSequence, descriptor ) );
		}

		this._state.RaiseChanged( key );
	}

	public bool RemoveFont( string fontKey )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( fontKey );
		string key = fontKey.Trim();
		bool removed;
		lock( this._state.Gate ) {
			removed = this._state.Entries.RemoveAll( e =>
				string.Equals( e.Descriptor.FontKey, key, StringComparison.OrdinalIgnoreCase )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
		}
		if( removed ) {
			this._state.RaiseChanged( key );
		}
		return removed;
	}

	public bool TryGetFont( string fontKey, out FontFamilyDescriptor? descriptor )
	{
		if( string.IsNullOrWhiteSpace( fontKey ) ) {
			descriptor = null;
			return false;
		}

		string key = fontKey.Trim();
		lock( this._state.Gate ) {
			for( int i = this._state.Entries.Count - 1; i >= 0; i-- ) {
				FontEntry entry = this._state.Entries[ i ];
				if( !this._state.InactiveModules.Contains( entry.OwnerModuleId )
					&& string.Equals( entry.Descriptor.FontKey, key, StringComparison.OrdinalIgnoreCase ) ) {
					descriptor = entry.Descriptor;
					return true;
				}
			}
		}

		descriptor = null;
		return false;
	}

	public IReadOnlyList<FontFamilyDescriptor> GetAll()
	{
		lock( this._state.Gate ) {
			return this._state.Entries
				.Where( e => !this._state.InactiveModules.Contains( e.OwnerModuleId ) )
				.OrderBy( static e => e.Descriptor.Priority )
				.ThenBy( static e => e.Sequence )
				.Select( static e => e.Descriptor )
				.ToList();
		}
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		bool changed;
		lock( this._state.Gate ) {
			changed = isActive
				? this._state.InactiveModules.Remove( ownerModuleId )
				: this._state.InactiveModules.Add( ownerModuleId );
		}
		if( changed ) {
			this._state.RaiseChanged( ownerModuleId );
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		int removed;
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			removed = this._state.Entries.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
		if( removed > 0 ) {
			this._state.RaiseChanged( ownerModuleId );
		}
		return removed;
	}
}