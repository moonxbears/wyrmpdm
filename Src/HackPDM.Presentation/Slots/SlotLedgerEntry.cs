using System;
using System.Collections.Generic;

using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Slots;

/// <summary>Mutation kind recorded inside a slot's owner-tagged ledger.</summary>
public enum SlotMutationKind
{
	Add,
	Replace,
	Modify,
	Remove,
}

/// <summary>Single owner-tagged mutation entry recorded in a slot ledger.</summary>
public sealed record SlotLedgerEntry(
	string SlotKey,
	string OwnerModuleId,
	long Sequence,
	SlotMutationKind Kind,
	string TargetId,
	object? Payload,
	Delegate? Transform,
	int Priority,
	ConflictPolicy ConflictPolicy,
	bool StrictTarget,
	int TopologicalRank = 0 );

/// <summary>Immutable projected view of a slot at a monotonic version along with projection diagnostics.</summary>
public sealed record FrozenSlotSnapshot<TContribution>(
	string SlotKey,
	long Version,
	IReadOnlyList<TContribution> Items,
	IReadOnlyList<SlotDiagnostic> Diagnostics )
	where TContribution : IUiSlotContribution;