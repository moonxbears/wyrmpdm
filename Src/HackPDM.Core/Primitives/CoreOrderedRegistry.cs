using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace HackPDM.Core.Primitives;

/// <summary>
/// Thread-safe, priority-ordered registry backing Core extension points with immutable snapshot reads
/// and optional non-removable protected identifiers.
/// </summary>
internal sealed class CoreOrderedRegistry<TItem>
	where TItem : class
{
	private sealed record Entry( string Id, int Priority, long Sequence, TItem Item, bool NonRemovable );

	private readonly Lock _gate = new();
	private readonly Func<TItem, string> _getId;
	private readonly Func<TItem, int> _getPriority;
	private readonly string _kindName;
	private readonly List<Entry> _entries = [];
	private long _nextSequence;
	private TItem[] _snapshot = [];

	public CoreOrderedRegistry(
		Func<TItem, string> getId,
		Func<TItem, int> getPriority,
		string kindName )
	{
		ArgumentNullException.ThrowIfNull( getId );
		ArgumentNullException.ThrowIfNull( getPriority );
		ArgumentException.ThrowIfNullOrWhiteSpace( kindName );

		this._getId = getId;
		this._getPriority = getPriority;
		this._kindName = kindName;
	}

	public void Add( TItem item, bool nonRemovable = false )
	{
		ArgumentNullException.ThrowIfNull( item );
		string id = this.ValidateId( this._getId( item ) );
		int priority = this._getPriority( item );

		lock( this._gate ) {
			if( this.FindIndexLocked( id ) >= 0 )
				throw new InvalidOperationException( $"{this._kindName} '{id}' is already registered." );

			this._entries.Add( new Entry( id, priority, ++this._nextSequence, item, nonRemovable ) );
			this.RebuildSnapshotLocked();
		}
	}

	public void Replace( string id, TItem replacement )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( id );
		ArgumentNullException.ThrowIfNull( replacement );
		string replacementId = this.ValidateId( this._getId( replacement ) );
		int priority = this._getPriority( replacement );

		lock( this._gate ) {
			int idx = this.FindIndexLocked( id );
			if( idx < 0 )
				throw new InvalidOperationException( $"{this._kindName} '{id}' is not registered." );

			Entry existing = this._entries[ idx ];
			if( existing.NonRemovable )
				throw new InvalidOperationException( $"{this._kindName} '{id}' is non-removable and cannot be replaced." );

			if( !string.Equals( id, replacementId, StringComparison.Ordinal ) && this.FindIndexLocked( replacementId ) >= 0 )
				throw new InvalidOperationException( $"{this._kindName} '{replacementId}' is already registered." );

			this._entries[ idx ] = new Entry( replacementId, priority, existing.Sequence, replacement, NonRemovable: false );
			this.RebuildSnapshotLocked();
		}
	}

	public bool Remove( string id )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( id );

		lock( this._gate ) {
			int idx = this.FindIndexLocked( id );
			if( idx < 0 )
				return false;

			if( this._entries[ idx ].NonRemovable )
				throw new InvalidOperationException( $"{this._kindName} '{id}' is non-removable and cannot be removed." );

			this._entries.RemoveAt( idx );
			this.RebuildSnapshotLocked();
			return true;
		}
	}

	public bool TryGet( string id, [MaybeNullWhen( false )] out TItem item )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( id );

		lock( this._gate ) {
			int idx = this.FindIndexLocked( id );
			if( idx >= 0 ) {
				item = this._entries[ idx ].Item;
				return true;
			}
		}

		item = null;
		return false;
	}

	public IReadOnlyList<TItem> GetAll()
	{
		return Volatile.Read( ref this._snapshot );
	}

	private string ValidateId( string id )
	{
		if( string.IsNullOrWhiteSpace( id ) )
			throw new ArgumentException( $"{this._kindName} identifier cannot be null or whitespace.", nameof( id ) );
		return id;
	}

	private int FindIndexLocked( string id )
	{
		for( int i = 0; i < this._entries.Count; i++ ) {
			if( string.Equals( this._entries[ i ].Id, id, StringComparison.Ordinal ) )
				return i;
		}
		return -1;
	}

	private void RebuildSnapshotLocked()
	{
		if( this._entries.Count == 0 ) {
			Volatile.Write( ref this._snapshot, [] );
			return;
		}

		Entry[] sorted = [ .. this._entries ];
		Array.Sort( sorted, static ( a, b ) => {
			int cmp = a.Priority.CompareTo( b.Priority );
			if( cmp != 0 )
				return cmp;
			cmp = a.Sequence.CompareTo( b.Sequence );
			return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( a.Id, b.Id );
		} );

		TItem[] items = new TItem[ sorted.Length ];
		for( int i = 0; i < sorted.Length; i++ )
			items[ i ] = sorted[ i ].Item;

		Volatile.Write( ref this._snapshot, items );
	}
}