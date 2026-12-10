using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Slots;

namespace HackPDM.Presentation.Pipelines;

/// <summary>Projected item paired with its owning module ID and monotonic sequence number.</summary>
internal readonly record struct LedgerProjectedItem<TItem>( TItem Item, string OwnerModuleId, long Sequence );

/// <summary>
/// Reusable owner-tagged, reversible mutation ledger shared by Presentation commands, shortcuts, and pipelines.
/// Supports Add, Modify, Replace, Remove, module enable/disable, and clean owner revocation.
/// </summary>
internal sealed class OrderedContributionLedger<TItem>(
	Func<TItem, string> getId,
	Func<TItem, int> getPriority,
	bool lowerPriorityRunsFirst = true )
	where TItem : class
{
	private sealed record LedgerEntry(
		string OwnerModuleId,
		long Sequence,
		SlotMutationKind Kind,
		string ItemId,
		TItem? Payload,
		Func<TItem, TItem>? Transform,
		int Priority,
		ConflictPolicy ConflictPolicy,
		bool StrictTarget );

	private readonly Func<TItem, string> _getId = getId ?? throw new ArgumentNullException( nameof( getId ) );
	private readonly Func<TItem, int> _getPriority = getPriority ?? throw new ArgumentNullException( nameof( getPriority ) );
	private readonly bool _lowerPriorityRunsFirst = lowerPriorityRunsFirst;
	private readonly Lock _gate = new();
	private readonly List<LedgerEntry> _ledger = [];
	private readonly HashSet<string> _inactiveModules = new( StringComparer.Ordinal );
	private IReadOnlyList<TItem> _ordered = [];
	private IReadOnlyList<LedgerProjectedItem<TItem>> _projectedItems = [];
	private Dictionary<string, TItem> _byId = new( StringComparer.Ordinal );
	private long _nextSequence;

	public event Action? Changed;

	public void Add( string ownerModuleId, TItem item, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		ArgumentNullException.ThrowIfNull( item );
		string id = ContributionIdValidator.Validate( this._getId( item ), nameof( item ) );
		int priority = this._getPriority( item );

		lock( this._gate ) {
			this.AppendAndReprojectLocked( new LedgerEntry(
				ownerModuleId, ++this._nextSequence, SlotMutationKind.Add,
				id, item, Transform: null, priority, policy, StrictTarget: false ) );
		}
		this.Changed?.Invoke();
	}

	public void Modify( string ownerModuleId, string itemId, Func<TItem, TItem> transform, int priority = 0 )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		string id = ContributionIdValidator.Validate( itemId, nameof( itemId ) );
		ArgumentNullException.ThrowIfNull( transform );

		lock( this._gate ) {
			this.AppendAndReprojectLocked( new LedgerEntry(
				ownerModuleId, ++this._nextSequence, SlotMutationKind.Modify,
				id, Payload: null, transform, priority, ConflictPolicy.ThrowOnDuplicateId, StrictTarget: false ) );
		}
		this.Changed?.Invoke();
	}

	public void Replace( string ownerModuleId, string itemId, TItem replacement, bool strictTarget = true )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		string id = ContributionIdValidator.Validate( itemId, nameof( itemId ) );
		ArgumentNullException.ThrowIfNull( replacement );
		_ = ContributionIdValidator.Validate( this._getId( replacement ), nameof( replacement ) );
		int priority = this._getPriority( replacement );

		lock( this._gate ) {
			this.AppendAndReprojectLocked( new LedgerEntry(
				ownerModuleId, ++this._nextSequence, SlotMutationKind.Replace,
				id, replacement, Transform: null, priority, ConflictPolicy.ThrowOnDuplicateId, strictTarget ) );
		}
		this.Changed?.Invoke();
	}

	public bool Remove( string ownerModuleId, string itemId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		string id = ContributionIdValidator.Validate( itemId, nameof( itemId ) );
		bool existed;
		lock( this._gate ) {
			existed = this._byId.ContainsKey( id );
			this.AppendAndReprojectLocked( new LedgerEntry(
				ownerModuleId, ++this._nextSequence, SlotMutationKind.Remove,
				id, Payload: null, Transform: null, Priority: 0, ConflictPolicy.ThrowOnDuplicateId, StrictTarget: false ) );
		}
		this.Changed?.Invoke();
		return existed;
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		bool changed;
		lock( this._gate ) {
			changed = isActive
				? this._inactiveModules.Remove( ownerModuleId )
				: this._inactiveModules.Add( ownerModuleId );
			if( changed ) {
				this.ReprojectLocked( throwOnConflictOrStrictMiss: false );
			}
		}
		if( changed ) {
			this.Changed?.Invoke();
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		int removed;
		lock( this._gate ) {
			this._inactiveModules.Remove( ownerModuleId );
			removed = this._ledger.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
			if( removed > 0 ) {
				this.ReprojectLocked( throwOnConflictOrStrictMiss: false );
			}
		}
		if( removed > 0 ) {
			this.Changed?.Invoke();
		}
		return removed;
	}

	public IReadOnlyList<TItem> GetOrdered()
	{
		lock( this._gate )
			return this._ordered;
	}

	public IReadOnlyList<LedgerProjectedItem<TItem>> GetProjectedItems()
	{
		lock( this._gate )
			return this._projectedItems;
	}

	public bool ContainsId( string itemId )
	{
		if( string.IsNullOrEmpty( itemId ) )
			return false;
		lock( this._gate )
			return this._byId.ContainsKey( itemId );
	}

	public bool TryGetById( string itemId, out TItem? item )
	{
		if( string.IsNullOrEmpty( itemId ) ) {
			item = null;
			return false;
		}
		lock( this._gate )
			return this._byId.TryGetValue( itemId, out item );
	}

	private void AppendAndReprojectLocked( LedgerEntry entry )
	{
		this._ledger.Add( entry );
		try {
			this.ReprojectLocked( throwOnConflictOrStrictMiss: true );
		} catch {
			this._ledger.RemoveAt( this._ledger.Count - 1 );
			throw;
		}
	}

	private void ReprojectLocked( bool throwOnConflictOrStrictMiss )
	{
		Dictionary<string, LedgerProjectedItem<TItem>> items = new( StringComparer.Ordinal );
		List<LedgerEntry> active = this._ledger
			.Where( e => !this._inactiveModules.Contains( e.OwnerModuleId ) )
			.OrderBy( static e => e.Sequence )
			.ToList();

		for( int i = 0; i < active.Count; i++ ) {
			LedgerEntry e = active[ i ];
			if( e.Kind != SlotMutationKind.Add )
				continue;

			TItem payload = e.Payload!;
			if( !items.TryGetValue( e.ItemId, out LedgerProjectedItem<TItem> existing ) ) {
				items[ e.ItemId ] = new LedgerProjectedItem<TItem>( payload, e.OwnerModuleId, e.Sequence );
				continue;
			}

			switch( e.ConflictPolicy ) {
				case ConflictPolicy.ThrowOnDuplicateId:
				if( throwOnConflictOrStrictMiss )
					throw new InvalidOperationException( $"Duplicate registration ID '{e.ItemId}'." );
				break;
				case ConflictPolicy.ExplicitOverride:
				items[ e.ItemId ] = new LedgerProjectedItem<TItem>( payload, e.OwnerModuleId, e.Sequence );
				break;
				case ConflictPolicy.HighestPriorityWins: {
					int existingPriority = this._getPriority( existing.Item );
					bool wins = this._lowerPriorityRunsFirst
						? e.Priority < existingPriority || ( e.Priority == existingPriority && e.Sequence > existing.Sequence )
						: e.Priority > existingPriority || ( e.Priority == existingPriority && e.Sequence > existing.Sequence );
					if( wins )
						items[ e.ItemId ] = new LedgerProjectedItem<TItem>( payload, e.OwnerModuleId, e.Sequence );
					break;
				}
				case ConflictPolicy.FirstWins:
				break;
			}
		}

		foreach( LedgerEntry e in active.Where( static x => x.Kind == SlotMutationKind.Replace ).OrderBy( static x => x.Priority ).ThenBy( static x => x.Sequence ) ) {
			TItem replacement = e.Payload!;
			string replacementId = this._getId( replacement );
			if( !string.Equals( replacementId, e.ItemId, StringComparison.Ordinal ) )
				throw new InvalidOperationException( $"Replacement must preserve ID '{e.ItemId}' (received '{replacementId}')." );
			if( !items.ContainsKey( e.ItemId ) ) {
				if( e.StrictTarget && throwOnConflictOrStrictMiss )
					throw new InvalidOperationException( $"Replace target '{e.ItemId}' does not exist." );
				continue;
			}
			items[ e.ItemId ] = new LedgerProjectedItem<TItem>( replacement, e.OwnerModuleId, e.Sequence );
		}

		foreach( LedgerEntry e in active.Where( static x => x.Kind == SlotMutationKind.Modify ).OrderBy( static x => x.Priority ).ThenBy( static x => x.Sequence ) ) {
			if( !items.TryGetValue( e.ItemId, out LedgerProjectedItem<TItem> existing ) )
				continue;
			TItem updated = e.Transform!( existing.Item )
				?? throw new InvalidOperationException( $"Modify transform for '{e.ItemId}' returned null." );
			string updatedId = this._getId( updated );
			if( !string.Equals( updatedId, e.ItemId, StringComparison.Ordinal ) )
				throw new InvalidOperationException( $"Modify transform must not mutate ID from '{e.ItemId}' to '{updatedId}'." );
			items[ e.ItemId ] = existing with { Item = updated };
		}

		for( int i = 0; i < active.Count; i++ ) {
			if( active[ i ].Kind == SlotMutationKind.Remove )
				items.Remove( active[ i ].ItemId );
		}

		List<LedgerProjectedItem<TItem>> sorted = [ .. items.Values ];
		sorted.Sort( ( a, b ) => {
			int pa = this._getPriority( a.Item );
			int pb = this._getPriority( b.Item );
			int cmp = this._lowerPriorityRunsFirst ? pa.CompareTo( pb ) : pb.CompareTo( pa );
			if( cmp != 0 )
				return cmp;
			cmp = a.Sequence.CompareTo( b.Sequence );
			return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( this._getId( a.Item ), this._getId( b.Item ) );
		} );

		TItem[] orderedArray = new TItem[ sorted.Count ];
		Dictionary<string, TItem> byId = new( sorted.Count, StringComparer.Ordinal );
		for( int i = 0; i < sorted.Count; i++ ) {
			TItem item = sorted[ i ].Item;
			orderedArray[ i ] = item;
			byId[ this._getId( item ) ] = item;
		}
		this._ordered = orderedArray;
		this._projectedItems = [ .. sorted ];
		this._byId = byId;
	}
}