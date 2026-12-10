using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Slots;

/// <summary>
/// Pure 5-stage deterministic slot projection engine:
/// 1) Active Add collision resolution via ConflictPolicy
/// 2) Replace application
/// 3) Modify TransformChain application
/// 4) Remove tombstone filtering
/// 5) Group partitioning and Kahn topological anchor sort with deterministic cycle breaking.
/// </summary>
public static class ContributionProjector
{
	private sealed class ProjectedItem<TContribution>(
		TContribution item,
		string ownerModuleId,
		int priority,
		int topologicalRank,
		long sequence )
		where TContribution : IUiSlotContribution
	{
		public TContribution Item { get; set; } = item;
		public string OwnerModuleId { get; set; } = ownerModuleId;
		public int Priority { get; set; } = priority;
		public int TopologicalRank { get; set; } = topologicalRank;
		public long Sequence { get; set; } = sequence;
	}

	private readonly record struct AnchorEdge( string From, string To, long Sequence, string OwnerModuleId );

	private readonly record struct SortKey( int Order, int TopologicalRank, long Sequence, string ContributionId ) : IComparable<SortKey>
	{
		public int CompareTo( SortKey other )
		{
			int cmp = this.Order.CompareTo( other.Order );
			if( cmp != 0 ) {
				return cmp;
			}
			cmp = this.TopologicalRank.CompareTo( other.TopologicalRank );
			if( cmp != 0 ) {
				return cmp;
			}
			cmp = this.Sequence.CompareTo( other.Sequence );
			if( cmp != 0 ) {
				return cmp;
			}
			return StringComparer.Ordinal.Compare( this.ContributionId, other.ContributionId );
		}
	}

	public static FrozenSlotSnapshot<TContribution> Project<TContribution>(
		string slotKey,
		long version,
		IReadOnlyList<SlotLedgerEntry> entries,
		IReadOnlySet<string>? activeModuleIds = null,
		IReadOnlyDictionary<string, IReadOnlySet<string>>? moduleDependencies = null,
		IReadOnlyList<string>? declaredGroupOrder = null,
		bool throwOnConflictOrStrictMiss = false )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( slotKey );
		ArgumentNullException.ThrowIfNull( entries );

		List<SlotDiagnostic> diagnostics = [];
		List<SlotLedgerEntry> relevant = FilterRelevantEntries<TContribution>( slotKey, entries, activeModuleIds );
		if( relevant.Count == 0 ) {
			return new FrozenSlotSnapshot<TContribution>( slotKey, version, [], diagnostics );
		}

		// Stage 1: Collect active Adds and resolve ID collisions
		Dictionary<string, ProjectedItem<TContribution>> items = ApplyAdds<TContribution>(
			slotKey, relevant, moduleDependencies, diagnostics, throwOnConflictOrStrictMiss );
		HashSet<string> stage1Ids = new( items.Keys, StringComparer.Ordinal );

		// Stage 2: Apply Replace mutations
		ApplyReplaces<TContribution>( slotKey, relevant, items, diagnostics, throwOnConflictOrStrictMiss );

		// Stage 3: Apply Modify TransformChains
		ApplyModifies<TContribution>( slotKey, relevant, items, diagnostics );

		// Stage 4: Apply Remove tombstones
		ApplyRemoves( slotKey, relevant, items, stage1Ids, diagnostics, throwOnConflictOrStrictMiss );

		// Stage 5: Partition by group and run deterministic Kahn topological anchor sort
		List<TContribution> ordered = OrderItemsByGroupAndAnchors( slotKey, items, declaredGroupOrder, diagnostics );

		return new FrozenSlotSnapshot<TContribution>( slotKey, version, ordered, diagnostics );
	}

	private static List<SlotLedgerEntry> FilterRelevantEntries<TContribution>(
		string slotKey,
		IReadOnlyList<SlotLedgerEntry> entries,
		IReadOnlySet<string>? activeModuleIds )
		where TContribution : IUiSlotContribution
	{
		List<SlotLedgerEntry> result = [];
		for( int i = 0; i < entries.Count; i++ ) {
			SlotLedgerEntry entry = entries[ i ];
			if( !string.Equals( entry.SlotKey, slotKey, StringComparison.Ordinal ) ) {
				continue;
			}
			if( activeModuleIds is not null && !activeModuleIds.Contains( entry.OwnerModuleId ) ) {
				continue;
			}
			bool matchesType = entry.Kind switch
			{
				SlotMutationKind.Add => entry.Payload is TContribution,
				SlotMutationKind.Replace => entry.Payload is TContribution,
				SlotMutationKind.Modify => entry.Transform is Func<TContribution, TContribution>,
				SlotMutationKind.Remove => true,
				_ => false,
			};
			if( matchesType ) {
				result.Add( entry );
			}
		}
		return result;
	}

	private static Dictionary<string, ProjectedItem<TContribution>> ApplyAdds<TContribution>(
		string slotKey,
		List<SlotLedgerEntry> relevant,
		IReadOnlyDictionary<string, IReadOnlySet<string>>? moduleDependencies,
		List<SlotDiagnostic> diagnostics,
		bool throwOnConflict )
		where TContribution : IUiSlotContribution
	{
		Dictionary<string, ProjectedItem<TContribution>> items = new( StringComparer.Ordinal );
		List<SlotLedgerEntry> adds = relevant
			.Where( static e => e.Kind == SlotMutationKind.Add )
			.OrderBy( static e => e.TopologicalRank )
			.ThenBy( static e => e.Sequence )
			.ToList();

		for( int i = 0; i < adds.Count; i++ ) {
			SlotLedgerEntry entry = adds[ i ];
			TContribution payload = (TContribution)entry.Payload!;
			string id = payload.ContributionId;

			if( !items.TryGetValue( id, out ProjectedItem<TContribution>? existing ) ) {
				items[ id ] = new ProjectedItem<TContribution>(
					payload, entry.OwnerModuleId, entry.Priority, entry.TopologicalRank, entry.Sequence );
				continue;
			}

			ResolveAddCollision( slotKey, entry, payload, existing, items, moduleDependencies, diagnostics, throwOnConflict );
		}

		return items;
	}

	private static void ResolveAddCollision<TContribution>(
		string slotKey,
		SlotLedgerEntry incoming,
		TContribution payload,
		ProjectedItem<TContribution> existing,
		Dictionary<string, ProjectedItem<TContribution>> items,
		IReadOnlyDictionary<string, IReadOnlySet<string>>? moduleDependencies,
		List<SlotDiagnostic> diagnostics,
		bool throwOnConflict )
		where TContribution : IUiSlotContribution
	{
		string id = payload.ContributionId;
		switch( incoming.ConflictPolicy ) {
			case ConflictPolicy.ThrowOnDuplicateId: {
				string msg = $"Duplicate contribution ID '{id}' in slot '{slotKey}' (existing owner '{existing.OwnerModuleId}', incoming owner '{incoming.OwnerModuleId}').";
				diagnostics.Add( new SlotDiagnostic( slotKey, incoming.OwnerModuleId, id, "Error", msg ) );
				if( throwOnConflict ) {
					throw new InvalidOperationException( msg );
				}
				break;
			}
			case ConflictPolicy.ExplicitOverride: {
				bool allowed = string.Equals( incoming.OwnerModuleId, existing.OwnerModuleId, StringComparison.Ordinal )
					|| ( moduleDependencies is not null
						&& moduleDependencies.TryGetValue( incoming.OwnerModuleId, out IReadOnlySet<string>? deps )
						&& deps.Contains( existing.OwnerModuleId ) );
				if( !allowed ) {
					string msg = $"ExplicitOverride for '{id}' in slot '{slotKey}' requires module '{incoming.OwnerModuleId}' to declare a dependency or After edge on '{existing.OwnerModuleId}'.";
					diagnostics.Add( new SlotDiagnostic( slotKey, incoming.OwnerModuleId, id, "Error", msg ) );
					if( throwOnConflict ) {
						throw new InvalidOperationException( msg );
					}
					break;
				}
				items[ id ] = new ProjectedItem<TContribution>(
					payload, incoming.OwnerModuleId, incoming.Priority, incoming.TopologicalRank, incoming.Sequence );
				diagnostics.Add( new SlotDiagnostic(
					slotKey, incoming.OwnerModuleId, id, "Info",
					$"Contribution '{id}' explicitly overridden by '{incoming.OwnerModuleId}' over '{existing.OwnerModuleId}'." ) );
				break;
			}
			case ConflictPolicy.HighestPriorityWins: {
				bool incomingWins = ComparePriority( incoming, existing ) > 0;
				if( incomingWins ) {
					diagnostics.Add( new SlotDiagnostic(
						slotKey, existing.OwnerModuleId, id, "Warning",
						$"Contribution '{id}' from '{existing.OwnerModuleId}' shadowed by higher-priority '{incoming.OwnerModuleId}'." ) );
					items[ id ] = new ProjectedItem<TContribution>(
						payload, incoming.OwnerModuleId, incoming.Priority, incoming.TopologicalRank, incoming.Sequence );
				} else {
					diagnostics.Add( new SlotDiagnostic(
						slotKey, incoming.OwnerModuleId, id, "Warning",
						$"Contribution '{id}' from '{incoming.OwnerModuleId}' shadowed by higher-priority '{existing.OwnerModuleId}'." ) );
				}
				break;
			}
			case ConflictPolicy.FirstWins: {
				diagnostics.Add( new SlotDiagnostic(
					slotKey, incoming.OwnerModuleId, id, "Warning",
					$"Duplicate contribution '{id}' from '{incoming.OwnerModuleId}' ignored (FirstWins kept '{existing.OwnerModuleId}')." ) );
				break;
			}
		}
	}

	private static int ComparePriority<TContribution>( SlotLedgerEntry incoming, ProjectedItem<TContribution> existing )
		where TContribution : IUiSlotContribution
	{
		int cmp = incoming.Priority.CompareTo( existing.Priority );
		if( cmp != 0 ) {
			return cmp;
		}
		cmp = incoming.TopologicalRank.CompareTo( existing.TopologicalRank );
		if( cmp != 0 ) {
			return cmp;
		}
		return incoming.Sequence.CompareTo( existing.Sequence );
	}

	private static void ApplyReplaces<TContribution>(
		string slotKey,
		List<SlotLedgerEntry> relevant,
		Dictionary<string, ProjectedItem<TContribution>> items,
		List<SlotDiagnostic> diagnostics,
		bool throwOnStrictMiss )
		where TContribution : IUiSlotContribution
	{
		List<SlotLedgerEntry> replaces = relevant
			.Where( static e => e.Kind == SlotMutationKind.Replace )
			.OrderBy( static e => e.TopologicalRank )
			.ThenBy( static e => e.Priority )
			.ThenBy( static e => e.Sequence )
			.ToList();

		for( int i = 0; i < replaces.Count; i++ ) {
			SlotLedgerEntry entry = replaces[ i ];
			TContribution replacement = (TContribution)entry.Payload!;
			if( !string.Equals( replacement.ContributionId, entry.TargetId, StringComparison.Ordinal ) ) {
				throw new InvalidOperationException(
					$"Replace in slot '{slotKey}' attempted to change ContributionId from '{entry.TargetId}' to '{replacement.ContributionId}'." );
			}

			if( !items.TryGetValue( entry.TargetId, out ProjectedItem<TContribution>? target ) ) {
				string severity = entry.StrictTarget ? "Error" : "Warning";
				string msg = $"Replace target '{entry.TargetId}' was not found in slot '{slotKey}' (owner '{entry.OwnerModuleId}').";
				diagnostics.Add( new SlotDiagnostic( slotKey, entry.OwnerModuleId, entry.TargetId, severity, msg ) );
				if( entry.StrictTarget && throwOnStrictMiss ) {
					throw new InvalidOperationException( msg );
				}
				continue;
			}

			target.Item = replacement;
			target.OwnerModuleId = entry.OwnerModuleId;
			target.Priority = entry.Priority;
		}
	}

	private static void ApplyModifies<TContribution>(
		string slotKey,
		List<SlotLedgerEntry> relevant,
		Dictionary<string, ProjectedItem<TContribution>> items,
		List<SlotDiagnostic> diagnostics )
		where TContribution : IUiSlotContribution
	{
		List<SlotLedgerEntry> modifies = relevant
			.Where( static e => e.Kind == SlotMutationKind.Modify )
			.OrderBy( static e => e.TopologicalRank )
			.ThenBy( static e => e.Priority )
			.ThenBy( static e => e.Sequence )
			.ToList();

		for( int i = 0; i < modifies.Count; i++ ) {
			SlotLedgerEntry entry = modifies[ i ];
			if( !items.TryGetValue( entry.TargetId, out ProjectedItem<TContribution>? target ) ) {
				diagnostics.Add( new SlotDiagnostic(
					slotKey, entry.OwnerModuleId, entry.TargetId, "Warning",
					$"Modify target '{entry.TargetId}' was not found in slot '{slotKey}' (owner '{entry.OwnerModuleId}')." ) );
				continue;
			}

			Func<TContribution, TContribution> transform = (Func<TContribution, TContribution>)entry.Transform!;
			TContribution transformed = transform( target.Item )
				?? throw new InvalidOperationException(
					$"Modify transform for '{entry.TargetId}' in slot '{slotKey}' returned null." );
			if( !string.Equals( transformed.ContributionId, entry.TargetId, StringComparison.Ordinal ) ) {
				throw new InvalidOperationException(
					$"Modify transform in slot '{slotKey}' must not mutate ContributionId from '{entry.TargetId}' to '{transformed.ContributionId}'." );
			}

			target.Item = transformed;
		}
	}

	private static void ApplyRemoves<TContribution>(
		string slotKey,
		List<SlotLedgerEntry> relevant,
		Dictionary<string, ProjectedItem<TContribution>> items,
		HashSet<string> stage1Ids,
		List<SlotDiagnostic> diagnostics,
		bool throwOnStrictMiss )
		where TContribution : IUiSlotContribution
	{
		List<SlotLedgerEntry> removes = relevant
			.Where( static e => e.Kind == SlotMutationKind.Remove )
			.OrderBy( static e => e.TopologicalRank )
			.ThenBy( static e => e.Sequence )
			.ToList();

		for( int i = 0; i < removes.Count; i++ ) {
			SlotLedgerEntry entry = removes[ i ];
			if( items.Remove( entry.TargetId ) ) {
				diagnostics.Add( new SlotDiagnostic(
					slotKey, entry.OwnerModuleId, entry.TargetId, "Info",
					$"Contribution '{entry.TargetId}' removed by module '{entry.OwnerModuleId}'." ) );
				continue;
			}

			if( stage1Ids.Contains( entry.TargetId ) ) {
				diagnostics.Add( new SlotDiagnostic(
					slotKey, entry.OwnerModuleId, entry.TargetId, "Info",
					$"Contribution '{entry.TargetId}' was already removed before module '{entry.OwnerModuleId}'." ) );
				continue;
			}

			string severity = entry.StrictTarget ? "Error" : "Warning";
			string msg = $"Remove target '{entry.TargetId}' was not found in slot '{slotKey}' (owner '{entry.OwnerModuleId}').";
			diagnostics.Add( new SlotDiagnostic( slotKey, entry.OwnerModuleId, entry.TargetId, severity, msg ) );
			if( entry.StrictTarget && throwOnStrictMiss ) {
				throw new InvalidOperationException( msg );
			}
		}
	}

	private static List<TContribution> OrderItemsByGroupAndAnchors<TContribution>(
		string slotKey,
		Dictionary<string, ProjectedItem<TContribution>> items,
		IReadOnlyList<string>? declaredGroupOrder,
		List<SlotDiagnostic> diagnostics )
		where TContribution : IUiSlotContribution
	{
		if( items.Count == 0 ) {
			return [];
		}

		Dictionary<string, List<ProjectedItem<TContribution>>> groups = new( StringComparer.Ordinal );
		foreach( ProjectedItem<TContribution> item in items.Values ) {
			string groupKey = item.Item.Anchor.Group ?? string.Empty;
			if( !groups.TryGetValue( groupKey, out List<ProjectedItem<TContribution>>? bucket ) ) {
				bucket = [];
				groups[ groupKey ] = bucket;
			}
			bucket.Add( item );
		}

		List<string> orderedGroupKeys = ResolveGroupOrder( groups, declaredGroupOrder );
		List<TContribution> output = new( items.Count );
		for( int i = 0; i < orderedGroupKeys.Count; i++ ) {
			List<ProjectedItem<TContribution>> bucket = groups[ orderedGroupKeys[ i ] ];
			List<TContribution> sortedBucket = SortGroupWithKahn( slotKey, bucket, diagnostics );
			output.AddRange( sortedBucket );
		}

		return output;
	}

	private static List<string> ResolveGroupOrder<TContribution>(
		Dictionary<string, List<ProjectedItem<TContribution>>> groups,
		IReadOnlyList<string>? declaredGroupOrder )
		where TContribution : IUiSlotContribution
	{
		List<string> ordered = new( groups.Count );
		HashSet<string> emitted = new( StringComparer.Ordinal );

		if( declaredGroupOrder is not null ) {
			for( int i = 0; i < declaredGroupOrder.Count; i++ ) {
				string key = declaredGroupOrder[ i ] ?? string.Empty;
				if( groups.ContainsKey( key ) && emitted.Add( key ) ) {
					ordered.Add( key );
				}
			}
		}

		List<(string Key, int MinRank, long MinSeq)> remaining = [];
		foreach( KeyValuePair<string, List<ProjectedItem<TContribution>>> kv in groups ) {
			if( emitted.Contains( kv.Key ) ) {
				continue;
			}
			int minRank = int.MaxValue;
			long minSeq = long.MaxValue;
			for( int i = 0; i < kv.Value.Count; i++ ) {
				ProjectedItem<TContribution> item = kv.Value[ i ];
				if( item.TopologicalRank < minRank ) {
					minRank = item.TopologicalRank;
				}
				if( item.Sequence < minSeq ) {
					minSeq = item.Sequence;
				}
			}
			remaining.Add( (kv.Key, minRank, minSeq) );
		}

		remaining.Sort( static ( a, b ) => {
			int cmp = a.MinRank.CompareTo( b.MinRank );
			if( cmp != 0 ) {
				return cmp;
			}
			cmp = a.MinSeq.CompareTo( b.MinSeq );
			if( cmp != 0 ) {
				return cmp;
			}
			return StringComparer.Ordinal.Compare( a.Key, b.Key );
		} );

		for( int i = 0; i < remaining.Count; i++ ) {
			ordered.Add( remaining[ i ].Key );
		}

		return ordered;
	}

	private static List<TContribution> SortGroupWithKahn<TContribution>(
		string slotKey,
		List<ProjectedItem<TContribution>> groupItems,
		List<SlotDiagnostic> diagnostics )
		where TContribution : IUiSlotContribution
	{
		Dictionary<string, ProjectedItem<TContribution>> byId = new( groupItems.Count, StringComparer.Ordinal );
		for( int i = 0; i < groupItems.Count; i++ ) {
			ProjectedItem<TContribution> item = groupItems[ i ];
			byId[ item.Item.ContributionId ] = item;
		}

		Dictionary<string, List<AnchorEdge>> outgoing = new( groupItems.Count, StringComparer.Ordinal );
		Dictionary<string, int> inDegree = new( groupItems.Count, StringComparer.Ordinal );
		foreach( string id in byId.Keys ) {
			outgoing[ id ] = [];
			inDegree[ id ] = 0;
		}

		List<AnchorEdge> activeEdges = BuildAnchorEdges( slotKey, groupItems, byId, outgoing, inDegree, diagnostics );

		PriorityQueue<string, SortKey> ready = new();
		foreach( KeyValuePair<string, int> kv in inDegree ) {
			if( kv.Value == 0 ) {
				ProjectedItem<TContribution> item = byId[ kv.Key ];
				ready.Enqueue( kv.Key, BuildSortKey( item ) );
			}
		}

		List<TContribution> result = new( groupItems.Count );
		HashSet<string> emitted = new( groupItems.Count, StringComparer.Ordinal );

		while( emitted.Count < groupItems.Count ) {
			if( ready.Count == 0 ) {
				BreakHighestSequenceCycleEdge( slotKey, activeEdges, emitted, outgoing, inDegree, byId, ready, diagnostics );
				continue;
			}

			string currentId = ready.Dequeue();
			if( !emitted.Add( currentId ) ) {
				continue;
			}

			result.Add( byId[ currentId ].Item );
			List<AnchorEdge> edges = outgoing[ currentId ];
			for( int i = 0; i < edges.Count; i++ ) {
				string nextId = edges[ i ].To;
				if( emitted.Contains( nextId ) ) {
					continue;
				}
				int nextDegree = inDegree[ nextId ] - 1;
				inDegree[ nextId ] = nextDegree;
				if( nextDegree == 0 ) {
					ready.Enqueue( nextId, BuildSortKey( byId[ nextId ] ) );
				}
			}
		}

		return result;
	}

	private static List<AnchorEdge> BuildAnchorEdges<TContribution>(
		string slotKey,
		List<ProjectedItem<TContribution>> groupItems,
		Dictionary<string, ProjectedItem<TContribution>> byId,
		Dictionary<string, List<AnchorEdge>> outgoing,
		Dictionary<string, int> inDegree,
		List<SlotDiagnostic> diagnostics )
		where TContribution : IUiSlotContribution
	{
		List<AnchorEdge> activeEdges = [];
		HashSet<(string From, string To)> seenEdges = [];

		for( int i = 0; i < groupItems.Count; i++ ) {
			ProjectedItem<TContribution> item = groupItems[ i ];
			string id = item.Item.ContributionId;
			SlotAnchor anchor = item.Item.Anchor;

			if( !string.IsNullOrEmpty( anchor.BeforeId ) ) {
				TryAddEdge(
					slotKey, id, anchor.BeforeId, item.Sequence, item.OwnerModuleId,
					byId, outgoing, inDegree, activeEdges, seenEdges, diagnostics );
			}

			if( !string.IsNullOrEmpty( anchor.AfterId ) ) {
				TryAddEdge(
					slotKey, anchor.AfterId, id, item.Sequence, item.OwnerModuleId,
					byId, outgoing, inDegree, activeEdges, seenEdges, diagnostics );
			}
		}

		return activeEdges;
	}

	private static void TryAddEdge<TContribution>(
		string slotKey,
		string from,
		string to,
		long sequence,
		string ownerModuleId,
		Dictionary<string, ProjectedItem<TContribution>> byId,
		Dictionary<string, List<AnchorEdge>> outgoing,
		Dictionary<string, int> inDegree,
		List<AnchorEdge> activeEdges,
		HashSet<(string From, string To)> seenEdges,
		List<SlotDiagnostic> diagnostics )
		where TContribution : IUiSlotContribution
	{
		if( string.Equals( from, to, StringComparison.Ordinal ) ) {
			diagnostics.Add( new SlotDiagnostic(
				slotKey, ownerModuleId, from, "Error",
				$"Self-referencing anchor detected for '{from}' in slot '{slotKey}'." ) );
			return;
		}

		if( !byId.ContainsKey( from ) || !byId.ContainsKey( to ) ) {
			string missing = !byId.ContainsKey( from ) ? from : to;
			diagnostics.Add( new SlotDiagnostic(
				slotKey, ownerModuleId, missing, "Warning",
				$"Anchor target '{missing}' not found in group for slot '{slotKey}'; falling back to Order." ) );
			return;
		}

		if( !seenEdges.Add( (from, to) ) ) {
			return;
		}

		AnchorEdge edge = new( from, to, sequence, ownerModuleId );
		outgoing[ from ].Add( edge );
		inDegree[ to ]++;
		activeEdges.Add( edge );
	}

	private static void BreakHighestSequenceCycleEdge<TContribution>(
		string slotKey,
		List<AnchorEdge> activeEdges,
		HashSet<string> emitted,
		Dictionary<string, List<AnchorEdge>> outgoing,
		Dictionary<string, int> inDegree,
		Dictionary<string, ProjectedItem<TContribution>> byId,
		PriorityQueue<string, SortKey> ready,
		List<SlotDiagnostic> diagnostics )
		where TContribution : IUiSlotContribution
	{
		int victimIndex = -1;
		for( int i = 0; i < activeEdges.Count; i++ ) {
			AnchorEdge candidate = activeEdges[ i ];
			if( emitted.Contains( candidate.From ) || emitted.Contains( candidate.To ) ) {
				continue;
			}
			if( victimIndex < 0 || CompareCycleEdge( candidate, activeEdges[ victimIndex ] ) > 0 ) {
				victimIndex = i;
			}
		}

		if( victimIndex < 0 ) {
			foreach( KeyValuePair<string, ProjectedItem<TContribution>> kv in byId ) {
				if( !emitted.Contains( kv.Key ) ) {
					ready.Enqueue( kv.Key, BuildSortKey( kv.Value ) );
				}
			}
			return;
		}

		AnchorEdge dropped = activeEdges[ victimIndex ];
		activeEdges.RemoveAt( victimIndex );
		outgoing[ dropped.From ].Remove( dropped );
		int updatedDegree = Math.Max( 0, inDegree[ dropped.To ] - 1 );
		inDegree[ dropped.To ] = updatedDegree;

		diagnostics.Add( new SlotDiagnostic(
			slotKey, dropped.OwnerModuleId, dropped.To, "Error",
			$"AnchorCycle broken deterministically in slot '{slotKey}' by dropping edge '{dropped.From}' -> '{dropped.To}'." ) );

		if( updatedDegree == 0 ) {
			ready.Enqueue( dropped.To, BuildSortKey( byId[ dropped.To ] ) );
		}
	}

	private static int CompareCycleEdge( AnchorEdge a, AnchorEdge b )
	{
		int cmp = a.Sequence.CompareTo( b.Sequence );
		if( cmp != 0 ) {
			return cmp;
		}
		cmp = StringComparer.Ordinal.Compare( a.From, b.From );
		if( cmp != 0 ) {
			return cmp;
		}
		return StringComparer.Ordinal.Compare( a.To, b.To );
	}

	private static SortKey BuildSortKey<TContribution>( ProjectedItem<TContribution> item )
		where TContribution : IUiSlotContribution
	{
		return new SortKey( item.Item.Anchor.Order, item.TopologicalRank, item.Sequence, item.Item.ContributionId );
	}
}