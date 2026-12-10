using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Slots;

/// <summary>
/// Thread-safe, owner-tagged transactional slot store implementing <see cref="IUiSlotRegistry"/> and <see cref="IUiSlotReader"/>.
/// Projects immutable snapshots via <see cref="ContributionProjector"/> and emits coalesced <see cref="SlotChanged"/> notifications.
/// </summary>
public sealed class ContributionSlotStore : IUiSlotRegistry, IUiSlotReader
{
	private sealed record ModuleMeta( int TopologicalRank, IReadOnlySet<string> DeclaredDependencies );

	private readonly Lock _gate = new();
	private readonly Dictionary<string, List<SlotLedgerEntry>> _ledgers = new( StringComparer.Ordinal );
	private readonly Dictionary<string, long> _versions = new( StringComparer.Ordinal );
	private readonly Dictionary<string, IReadOnlyList<string>> _groupOrders = new( StringComparer.Ordinal );
	private readonly Dictionary<(string SlotKey, Type ContributionType), object> _snapshotCache = [];
	private readonly Dictionary<string, IReadOnlyList<SlotDiagnostic>> _diagnosticsBySlot = new( StringComparer.Ordinal );
	private readonly Dictionary<string, ModuleMeta> _moduleMeta = new( StringComparer.Ordinal );
	private readonly HashSet<string> _inactiveModules = new( StringComparer.Ordinal );
	private readonly Dictionary<string, HashSet<string>> _pendingDirtySlots = new( StringComparer.Ordinal );

	private long _nextSequence;
	private int _batchDepth;

	public event Action<SlotChangeEvent>? SlotChanged;

	public void RegisterModuleMetadata(
		string ownerModuleId,
		int topologicalRank,
		IReadOnlySet<string>? declaredDependencies = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._gate ) {
			this._moduleMeta[ ownerModuleId ] = new ModuleMeta(
				topologicalRank,
				declaredDependencies ?? new HashSet<string>( StringComparer.Ordinal ) );
		}
	}

	public void RegisterGroupOrder( string slotKey, IReadOnlyList<string> groupOrder )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( groupOrder );

		List<SlotChangeEvent> events;
		lock( this._gate ) {
			this._groupOrders[ slotKey ] = [ .. groupOrder ];
			events = this.MarkDirtyLocked( slotKey, string.Empty );
		}
		this.RaiseEvents( events );
	}

	public IUiSlotRegistry CreateScopedRegistry(
		string ownerModuleId,
		int topologicalRank = 0,
		IReadOnlySet<string>? declaredDependencies = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		string normalized = ownerModuleId.Trim();
		this.RegisterModuleMetadata( normalized, topologicalRank, declaredDependencies );
		return new ScopedSlotRegistry( this, normalized );
	}

	public IDisposable BeginBatch()
	{
		lock( this._gate ) {
			this._batchDepth++;
		}
		return DisposeAction.Create( this.EndBatch );
	}

	public void Add<TContribution>(
		string slotKey,
		TContribution item,
		ConflictPolicy conflictPolicy = ConflictPolicy.ThrowOnDuplicateId )
		where TContribution : IUiSlotContribution
	{
		this.AddForOwner( "host", slotKey, item, conflictPolicy );
	}

	public void Modify<TContribution>(
		string slotKey,
		string targetContributionId,
		Func<TContribution, TContribution> transform,
		int priority = 0 )
		where TContribution : IUiSlotContribution
	{
		this.ModifyForOwner( "host", slotKey, targetContributionId, transform, priority );
	}

	public void Replace<TContribution>(
		string slotKey,
		string targetContributionId,
		TContribution replacement,
		bool strictTarget = true )
		where TContribution : IUiSlotContribution
	{
		this.ReplaceForOwner( "host", slotKey, targetContributionId, replacement, strictTarget );
	}

	public void Remove( string slotKey, string targetContributionId, bool strictTarget = false )
	{
		this.RemoveForOwner( "host", slotKey, targetContributionId, strictTarget );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		List<SlotChangeEvent> events = [];
		lock( this._gate ) {
			bool changed = isActive
				? this._inactiveModules.Remove( ownerModuleId )
				: this._inactiveModules.Add( ownerModuleId );
			if( !changed ) {
				return;
			}

			foreach( KeyValuePair<string, List<SlotLedgerEntry>> kv in this._ledgers ) {
				bool touchesSlot = false;
				for( int i = 0; i < kv.Value.Count; i++ ) {
					if( string.Equals( kv.Value[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
						touchesSlot = true;
						events.AddRange( this.MarkDirtyLocked( kv.Key, kv.Value[ i ].TargetId ) );
					}
				}
				if( touchesSlot ) {
					this.InvalidateSlotCacheLocked( kv.Key );
				}
			}
		}
		this.RaiseEvents( events );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		int totalRemoved = 0;
		List<SlotChangeEvent> events = [];

		lock( this._gate ) {
			this._inactiveModules.Remove( ownerModuleId );
			foreach( KeyValuePair<string, List<SlotLedgerEntry>> kv in this._ledgers ) {
				List<string> affectedTargets = [];
				for( int i = kv.Value.Count - 1; i >= 0; i-- ) {
					if( string.Equals( kv.Value[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
						affectedTargets.Add( kv.Value[ i ].TargetId );
						kv.Value.RemoveAt( i );
						totalRemoved++;
					}
				}
				for( int i = 0; i < affectedTargets.Count; i++ ) {
					events.AddRange( this.MarkDirtyLocked( kv.Key, affectedTargets[ i ] ) );
				}
			}
		}

		this.RaiseEvents( events );
		return totalRemoved;
	}

	public long GetVersion( string slotKey )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		lock( this._gate ) {
			return this._versions.TryGetValue( slotKey, out long version ) ? version : 0;
		}
	}

	public IReadOnlyList<TContribution> Get<TContribution>( string slotKey )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		lock( this._gate ) {
			FrozenSlotSnapshot<TContribution> snapshot = this.GetOrProjectLocked<TContribution>( slotKey, throwOnConflictOrStrictMiss: false );
			return snapshot.Items;
		}
	}

	public FrozenSlotSnapshot<TContribution> GetSnapshot<TContribution>( string slotKey )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		lock( this._gate ) {
			return this.GetOrProjectLocked<TContribution>( slotKey, throwOnConflictOrStrictMiss: false );
		}
	}

	public IReadOnlyList<SlotDiagnostic> GetDiagnostics( string? slotKey = null )
	{
		lock( this._gate ) {
			if( !string.IsNullOrEmpty( slotKey ) ) {
				return this._diagnosticsBySlot.TryGetValue( slotKey, out IReadOnlyList<SlotDiagnostic>? slotDiags )
					? slotDiags
					: [];
			}

			List<SlotDiagnostic> all = [];
			foreach( IReadOnlyList<SlotDiagnostic> list in this._diagnosticsBySlot.Values ) {
				all.AddRange( list );
			}
			return all;
		}
	}

	private void AddForOwner<TContribution>(
		string ownerModuleId,
		string slotKey,
		TContribution item,
		ConflictPolicy conflictPolicy )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( item );
		string contributionId = ContributionIdValidator.Validate( item.ContributionId, nameof( item ) );
		ArgumentNullException.ThrowIfNull( item.Anchor );

		List<SlotChangeEvent> events;
		lock( this._gate ) {
			int rank = this.GetRankLocked( ownerModuleId );
			SlotLedgerEntry entry = new(
				slotKey, ownerModuleId, ++this._nextSequence, SlotMutationKind.Add,
				contributionId, item, Transform: null, Priority: 0, conflictPolicy, StrictTarget: false, rank );
			events = this.AppendAndValidateLocked<TContribution>( slotKey, entry );
		}
		this.RaiseEvents( events );
	}

	private void ModifyForOwner<TContribution>(
		string ownerModuleId,
		string slotKey,
		string targetContributionId,
		Func<TContribution, TContribution> transform,
		int priority )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		string targetId = ContributionIdValidator.Validate( targetContributionId, nameof( targetContributionId ) );
		ArgumentNullException.ThrowIfNull( transform );

		List<SlotChangeEvent> events;
		lock( this._gate ) {
			int rank = this.GetRankLocked( ownerModuleId );
			SlotLedgerEntry entry = new(
				slotKey, ownerModuleId, ++this._nextSequence, SlotMutationKind.Modify,
				targetId, Payload: null, transform, priority, ConflictPolicy.ThrowOnDuplicateId, StrictTarget: false, rank );
			events = this.AppendAndValidateLocked<TContribution>( slotKey, entry );
		}
		this.RaiseEvents( events );
	}

	private void ReplaceForOwner<TContribution>(
		string ownerModuleId,
		string slotKey,
		string targetContributionId,
		TContribution replacement,
		bool strictTarget )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		string targetId = ContributionIdValidator.Validate( targetContributionId, nameof( targetContributionId ) );
		ArgumentNullException.ThrowIfNull( replacement );
		_ = ContributionIdValidator.Validate( replacement.ContributionId, nameof( replacement ) );
		ArgumentNullException.ThrowIfNull( replacement.Anchor );

		List<SlotChangeEvent> events;
		lock( this._gate ) {
			int rank = this.GetRankLocked( ownerModuleId );
			SlotLedgerEntry entry = new(
				slotKey, ownerModuleId, ++this._nextSequence, SlotMutationKind.Replace,
				targetId, replacement, Transform: null, Priority: 0, ConflictPolicy.ThrowOnDuplicateId, strictTarget, rank );
			events = this.AppendAndValidateLocked<TContribution>( slotKey, entry );
		}
		this.RaiseEvents( events );
	}

	private void RemoveForOwner(
		string ownerModuleId,
		string slotKey,
		string targetContributionId,
		bool strictTarget )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		string targetId = ContributionIdValidator.Validate( targetContributionId, nameof( targetContributionId ) );

		List<SlotChangeEvent> events;
		lock( this._gate ) {
			List<SlotLedgerEntry> ledger = this.GetOrCreateLedgerLocked( slotKey );
			if( strictTarget && !this.HasActiveAddLocked( ledger, targetId ) ) {
				string msg = $"Remove target '{targetId}' was not found in slot '{slotKey}' (owner '{ownerModuleId}').";
				throw new InvalidOperationException( msg );
			}

			int rank = this.GetRankLocked( ownerModuleId );
			SlotLedgerEntry entry = new(
				slotKey, ownerModuleId, ++this._nextSequence, SlotMutationKind.Remove,
				targetId, Payload: null, Transform: null, Priority: 0, ConflictPolicy.ThrowOnDuplicateId, strictTarget, rank );
			ledger.Add( entry );
			events = this.MarkDirtyLocked( slotKey, targetId );
		}
		this.RaiseEvents( events );
	}

	private List<SlotChangeEvent> AppendAndValidateLocked<TContribution>( string slotKey, SlotLedgerEntry entry )
		where TContribution : IUiSlotContribution
	{
		List<SlotLedgerEntry> ledger = this.GetOrCreateLedgerLocked( slotKey );
		ledger.Add( entry );
		try {
			long nextVersion = this.GetVersionLocked( slotKey ) + 1;
			FrozenSlotSnapshot<TContribution> validated = this.ProjectCoreLocked<TContribution>(
				slotKey, nextVersion, ledger, throwOnConflictOrStrictMiss: true );
			this._versions[ slotKey ] = nextVersion;
			this.InvalidateSlotCacheLocked( slotKey );
			this._snapshotCache[ (slotKey, typeof( TContribution )) ] = validated;
			this._diagnosticsBySlot[ slotKey ] = validated.Diagnostics;
			return this.RecordOrEmitDirtyLocked( slotKey, entry.TargetId, incrementVersion: false );
		} catch {
			ledger.RemoveAt( ledger.Count - 1 );
			throw;
		}
	}

	private FrozenSlotSnapshot<TContribution> GetOrProjectLocked<TContribution>( string slotKey, bool throwOnConflictOrStrictMiss )
		where TContribution : IUiSlotContribution
	{
		(string, Type) cacheKey = (slotKey, typeof( TContribution ));
		if( !throwOnConflictOrStrictMiss
			&& this._snapshotCache.TryGetValue( cacheKey, out object? cached )
			&& cached is FrozenSlotSnapshot<TContribution> typed ) {
			return typed;
		}

		long version = this.GetVersionLocked( slotKey );
		if( !this._ledgers.TryGetValue( slotKey, out List<SlotLedgerEntry>? ledger ) || ledger.Count == 0 ) {
			FrozenSlotSnapshot<TContribution> empty = new( slotKey, version, [], [] );
			this._snapshotCache[ cacheKey ] = empty;
			return empty;
		}

		FrozenSlotSnapshot<TContribution> snapshot = this.ProjectCoreLocked<TContribution>(
			slotKey, version, ledger, throwOnConflictOrStrictMiss );
		this._snapshotCache[ cacheKey ] = snapshot;
		this._diagnosticsBySlot[ slotKey ] = snapshot.Diagnostics;
		return snapshot;
	}

	private FrozenSlotSnapshot<TContribution> ProjectCoreLocked<TContribution>(
		string slotKey,
		long version,
		List<SlotLedgerEntry> ledger,
		bool throwOnConflictOrStrictMiss )
		where TContribution : IUiSlotContribution
	{
		HashSet<string>? activeModules = null;
		if( this._inactiveModules.Count > 0 ) {
			activeModules = new HashSet<string>( StringComparer.Ordinal );
			for( int i = 0; i < ledger.Count; i++ ) {
				string owner = ledger[ i ].OwnerModuleId;
				if( !this._inactiveModules.Contains( owner ) ) {
					activeModules.Add( owner );
				}
			}
		}

		Dictionary<string, IReadOnlySet<string>> deps = new( this._moduleMeta.Count, StringComparer.Ordinal );
		foreach( KeyValuePair<string, ModuleMeta> kv in this._moduleMeta ) {
			deps[ kv.Key ] = kv.Value.DeclaredDependencies;
		}

		this._groupOrders.TryGetValue( slotKey, out IReadOnlyList<string>? groupOrder );
		return ContributionProjector.Project<TContribution>(
			slotKey, version, ledger, activeModules, deps, groupOrder, throwOnConflictOrStrictMiss );
	}

	private List<SlotChangeEvent> MarkDirtyLocked( string slotKey, string targetId )
	{
		this.InvalidateSlotCacheLocked( slotKey );
		return this.RecordOrEmitDirtyLocked( slotKey, targetId, incrementVersion: true );
	}

	private List<SlotChangeEvent> RecordOrEmitDirtyLocked( string slotKey, string targetId, bool incrementVersion )
	{
		if( incrementVersion ) {
			this._versions[ slotKey ] = this.GetVersionLocked( slotKey ) + 1;
		}

		if( this._batchDepth > 0 ) {
			if( !this._pendingDirtySlots.TryGetValue( slotKey, out HashSet<string>? targets ) ) {
				targets = new HashSet<string>( StringComparer.Ordinal );
				this._pendingDirtySlots[ slotKey ] = targets;
			}
			if( !string.IsNullOrEmpty( targetId ) ) {
				targets.Add( targetId );
			}
			return [];
		}

		HashSet<string> affected = new( StringComparer.Ordinal );
		if( !string.IsNullOrEmpty( targetId ) ) {
			affected.Add( targetId );
		}
		return [ new SlotChangeEvent( slotKey, this.GetVersionLocked( slotKey ), affected ) ];
	}

	private void EndBatch()
	{
		List<SlotChangeEvent>? toEmit = null;
		lock( this._gate ) {
			if( this._batchDepth <= 0 ) {
				return;
			}
			this._batchDepth--;
			if( this._batchDepth == 0 && this._pendingDirtySlots.Count > 0 ) {
				toEmit = new List<SlotChangeEvent>( this._pendingDirtySlots.Count );
				foreach( KeyValuePair<string, HashSet<string>> kv in this._pendingDirtySlots ) {
					toEmit.Add( new SlotChangeEvent( kv.Key, this.GetVersionLocked( kv.Key ), kv.Value ) );
				}
				this._pendingDirtySlots.Clear();
			}
		}

		if( toEmit is not null ) {
			this.RaiseEvents( toEmit );
		}
	}

	private void RaiseEvents( List<SlotChangeEvent> events )
	{
		Action<SlotChangeEvent>? handlers = this.SlotChanged;
		if( handlers is null || events.Count == 0 ) {
			return;
		}
		for( int i = 0; i < events.Count; i++ ) {
			handlers( events[ i ] );
		}
	}

	private List<SlotLedgerEntry> GetOrCreateLedgerLocked( string slotKey )
	{
		if( !this._ledgers.TryGetValue( slotKey, out List<SlotLedgerEntry>? ledger ) ) {
			ledger = [];
			this._ledgers[ slotKey ] = ledger;
		}
		return ledger;
	}

	private void InvalidateSlotCacheLocked( string slotKey )
	{
		List<(string SlotKey, Type ContributionType)> toRemove = [];
		foreach( (string SlotKey, Type ContributionType) key in this._snapshotCache.Keys ) {
			if( string.Equals( key.SlotKey, slotKey, StringComparison.Ordinal ) ) {
				toRemove.Add( key );
			}
		}
		for( int i = 0; i < toRemove.Count; i++ ) {
			this._snapshotCache.Remove( toRemove[ i ] );
		}
	}

	private bool HasActiveAddLocked( List<SlotLedgerEntry> ledger, string targetId )
	{
		for( int i = 0; i < ledger.Count; i++ ) {
			SlotLedgerEntry entry = ledger[ i ];
			if( entry.Kind == SlotMutationKind.Add
				&& !this._inactiveModules.Contains( entry.OwnerModuleId )
				&& string.Equals( entry.TargetId, targetId, StringComparison.Ordinal ) ) {
				return true;
			}
		}
		return false;
	}

	private int GetRankLocked( string ownerModuleId )
	{
		return this._moduleMeta.TryGetValue( ownerModuleId, out ModuleMeta? meta ) ? meta.TopologicalRank : 0;
	}

	private long GetVersionLocked( string slotKey )
	{
		return this._versions.TryGetValue( slotKey, out long v ) ? v : 0;
	}

	private sealed class ScopedSlotRegistry( ContributionSlotStore store, string ownerModuleId ) : IUiSlotRegistry
	{
		private readonly ContributionSlotStore _store = store;
		private readonly string _ownerModuleId = ownerModuleId;

		public IDisposable BeginBatch()
		{
			return this._store.BeginBatch();
		}

		public void Add<TContribution>(
			string slotKey,
			TContribution item,
			ConflictPolicy conflictPolicy = ConflictPolicy.ThrowOnDuplicateId )
			where TContribution : IUiSlotContribution
		{
			this._store.AddForOwner( this._ownerModuleId, slotKey, item, conflictPolicy );
		}

		public void Modify<TContribution>(
			string slotKey,
			string targetContributionId,
			Func<TContribution, TContribution> transform,
			int priority = 0 )
			where TContribution : IUiSlotContribution
		{
			this._store.ModifyForOwner( this._ownerModuleId, slotKey, targetContributionId, transform, priority );
		}

		public void Replace<TContribution>(
			string slotKey,
			string targetContributionId,
			TContribution replacement,
			bool strictTarget = true )
			where TContribution : IUiSlotContribution
		{
			this._store.ReplaceForOwner( this._ownerModuleId, slotKey, targetContributionId, replacement, strictTarget );
		}

		public void Remove( string slotKey, string targetContributionId, bool strictTarget = false )
		{
			this._store.RemoveForOwner( this._ownerModuleId, slotKey, targetContributionId, strictTarget );
		}
	}
}