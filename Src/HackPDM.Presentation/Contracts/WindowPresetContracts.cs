using System;
using System.Collections.Generic;
using System.Threading;

namespace HackPDM.Presentation.Contracts;

/// <summary>Declarative default window sizing and page-association metadata for a named window preset.</summary>
public sealed record WindowPresetRegistration(
	string Key,
	string DefaultTitle,
	int DefaultWidth,
	int DefaultHeight,
	int MinWidth,
	int MinHeight,
	bool DefaultMaximized = false,
	int? LinuxMinHeight = null,
	Type? AssociatedPageType = null );

/// <summary>Mutable registry for registering and revoking named window presets.</summary>
public interface IWindowPresetRegistry
{
	void Register( WindowPresetRegistration preset );
	bool Remove( string key );
}

/// <summary>Read-only provider of resolved window preset defaults.</summary>
public interface IWindowPresetProvider
{
	bool TryGetDefault( string key, out WindowPresetRegistration preset );
	string ResolveKeyForPage( Type pageType );
	(int MinWidth, int MinHeight) ResolveMinDimensions( string key, bool isWindows );
	IReadOnlyCollection<WindowPresetRegistration> AllDefaults { get; }
}

/// <summary>Owner-tracked, reversible pure-C# window preset registry supporting safe module revocation.</summary>
public sealed class WindowPresetRegistry : IWindowPresetRegistry, IWindowPresetProvider
{
	private sealed record PresetEntry( string OwnerModuleId, long Sequence, WindowPresetRegistration Preset );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<PresetEntry> Ledger = [];
		public readonly Dictionary<string, WindowPresetRegistration> Active = new( StringComparer.Ordinal );
		public long NextSequence;
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public WindowPresetRegistry()
		: this( new StoreState(), "host", isRoot: true )
	{
	}

	private WindowPresetRegistry( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public IReadOnlyCollection<WindowPresetRegistration> AllDefaults {
		get {
			lock( this._state.Gate )
				return [ .. this._state.Active.Values ];
		}
	}

	public IWindowPresetRegistry CreateScopedRegistry( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new WindowPresetRegistry( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public void Register( WindowPresetRegistration preset )
	{
		ArgumentNullException.ThrowIfNull( preset );
		ArgumentException.ThrowIfNullOrWhiteSpace( preset.Key );
		if( preset.DefaultWidth <= 0 || preset.DefaultHeight <= 0 )
			throw new ArgumentOutOfRangeException( nameof( preset ), "Window preset default dimensions must be positive." );
		if( preset.MinWidth <= 0 || preset.MinHeight <= 0 )
			throw new ArgumentOutOfRangeException( nameof( preset ), "Window preset minimum dimensions must be positive." );

		lock( this._state.Gate ) {
			this._state.Ledger.RemoveAll( e =>
				string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal )
				&& string.Equals( e.Preset.Key, preset.Key, StringComparison.Ordinal ) );
			this._state.Ledger.Add( new PresetEntry( this._ownerModuleId, ++this._state.NextSequence, preset ) );
			this.RebuildLocked();
		}
	}

	public bool Remove( string key )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( key );
		lock( this._state.Gate ) {
			int removed = this._state.Ledger.RemoveAll( e =>
				string.Equals( e.Preset.Key, key, StringComparison.Ordinal )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) );
			if( removed > 0 ) {
				this.RebuildLocked();
				return true;
			}
			return false;
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._state.Gate ) {
			int removed = this._state.Ledger.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
			if( removed > 0 )
				this.RebuildLocked();
			return removed;
		}
	}

	public bool TryGetDefault( string key, out WindowPresetRegistration preset )
	{
		if( string.IsNullOrEmpty( key ) ) {
			preset = null!;
			return false;
		}
		lock( this._state.Gate )
			return this._state.Active.TryGetValue( key, out preset! );
	}

	public string ResolveKeyForPage( Type pageType )
	{
		ArgumentNullException.ThrowIfNull( pageType );
		lock( this._state.Gate ) {
			foreach( WindowPresetRegistration reg in this._state.Active.Values ) {
				if( reg.AssociatedPageType == pageType )
					return reg.Key;
			}
		}
		return "TemplateWindow";
	}

	public (int MinWidth, int MinHeight) ResolveMinDimensions( string key, bool isWindows )
	{
		if( this.TryGetDefault( key, out WindowPresetRegistration preset ) ) {
			int minH = !isWindows && preset.LinuxMinHeight is { } linuxMinH ? linuxMinH : preset.MinHeight;
			return (preset.MinWidth, minH);
		}
		return (480, 320);
	}

	private void RebuildLocked()
	{
		this._state.Active.Clear();
		this._state.Ledger.Sort( static ( a, b ) => a.Sequence.CompareTo( b.Sequence ) );
		for( int i = 0; i < this._state.Ledger.Count; i++ ) {
			PresetEntry entry = this._state.Ledger[ i ];
			this._state.Active[ entry.Preset.Key ] = entry.Preset;
		}
	}
}