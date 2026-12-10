using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Slots;

namespace HackPDM.Tests.Presentation;

/// <summary>
/// High-signal behavioral tests for <see cref="ContributionProjector"/> and <see cref="ContributionSlotStore"/>:
/// Add/Modify/Replace/Remove ledger projection, conflict policies, anchors, groups, cycle breaking, and batched events.
/// </summary>
public sealed class ContributionProjectorTests
{
	private sealed record TestContribution(
		string ContributionId,
		SlotAnchor Anchor,
		string Label,
		bool Enabled = true,
		string? Badge = null ) : IUiSlotContribution;

	[Fact]
	public void Modify_TransformChain_ComposesIndependentPluginsWithoutClobbering_AndRejectsInvalidTransforms()
	{
		const string slotKey = UiSlotKeys.FileManagerEntryContextMenu;
		ContributionSlotStore store = new();
		IUiSlotRegistry kernel = store.CreateScopedRegistry( "kernel", topologicalRank: 0 );
		IUiSlotRegistry badgePlugin = store.CreateScopedRegistry( "plugin.badge", topologicalRank: 10 );
		IUiSlotRegistry gatePlugin = store.CreateScopedRegistry( "plugin.gate", topologicalRank: 20 );

		kernel.Add( slotKey, new TestContribution( "kernel.entry.commit", SlotAnchor.InGroup( "commit", 10 ), "Commit" ) );
		badgePlugin.Modify<TestContribution>(
			slotKey,
			"kernel.entry.commit",
			static item => item with { Badge = "QA" } );
		gatePlugin.Modify<TestContribution>(
			slotKey,
			"kernel.entry.commit",
			static item => item with { Enabled = false, Label = $"{item.Label} [Gated]" } );

		IReadOnlyList<TestContribution> projected = store.Get<TestContribution>( slotKey );
		TestContribution single = Assert.Single( projected );
		Assert.Equal( "kernel.entry.commit", single.ContributionId );
		Assert.Equal( "Commit [Gated]", single.Label );
		Assert.Equal( "QA", single.Badge );
		Assert.False( single.Enabled );

		// Guardrail: Modify must fail fast and roll back if a transform mutates ContributionId or returns null.
		Assert.Throws<InvalidOperationException>( () => gatePlugin.Modify<TestContribution>(
			slotKey,
			"kernel.entry.commit",
			static item => item with { ContributionId = "plugin.gate.hijacked" } ) );
		Assert.Throws<InvalidOperationException>( () => gatePlugin.Modify<TestContribution>(
			slotKey,
			"kernel.entry.commit",
			static _ => null! ) );

		// Revoking one plugin drops only its transform while preserving the sibling plugin's modification.
		Assert.Equal( 1, store.RevokeOwner( "plugin.badge" ) );
		TestContribution afterRevoke = Assert.Single( store.Get<TestContribution>( slotKey ) );
		Assert.Equal( "Commit [Gated]", afterRevoke.Label );
		Assert.Null( afterRevoke.Badge );
		Assert.False( afterRevoke.Enabled );
	}

	[Fact]
	public void Replace_EnforcesStrictTarget_WarnsWithoutAppendingWhenNonStrict_AndRestoresOnRevoke()
	{
		const string slotKey = UiSlotKeys.FileManagerToolbarTools;
		ContributionSlotStore store = new();
		IUiSlotRegistry kernel = store.CreateScopedRegistry( "kernel", topologicalRank: 0 );
		IUiSlotRegistry plugin = store.CreateScopedRegistry( "plugin.tools", topologicalRank: 10 );

		kernel.Add( slotKey, new TestContribution( "kernel.tool.refresh", SlotAnchor.InGroup( "main", 10 ), "Refresh" ) );

		// Missing target with strictTarget: true fails fast and does not corrupt the ledger.
		Assert.Throws<InvalidOperationException>( () => plugin.Replace(
			slotKey,
			"kernel.tool.missing",
			new TestContribution( "kernel.tool.missing", SlotAnchor.Default, "Missing" ),
			strictTarget: true ) );
		Assert.Single( store.Get<TestContribution>( slotKey ) );

		// Missing target with strictTarget: false records a Warning diagnostic and never silently appends.
		plugin.Replace(
			slotKey,
			"kernel.tool.missing",
			new TestContribution( "kernel.tool.missing", SlotAnchor.Default, "Ghost" ),
			strictTarget: false );
		Assert.Single( store.Get<TestContribution>( slotKey ) );
		Assert.Contains(
			store.GetDiagnostics( slotKey ),
			static d => d.Severity == "Warning" && d.TargetId == "kernel.tool.missing" );

		// Replacement must preserve target ContributionId.
		Assert.Throws<InvalidOperationException>( () => plugin.Replace(
			slotKey,
			"kernel.tool.refresh",
			new TestContribution( "plugin.tools.other", SlotAnchor.Default, "WrongId" ),
			strictTarget: true ) );

		// Valid replacement substitutes payload and cleanly reverts on RevokeOwner.
		plugin.Replace(
			slotKey,
			"kernel.tool.refresh",
			new TestContribution( "kernel.tool.refresh", SlotAnchor.InGroup( "main", 10 ), "Smart Refresh" ),
			strictTarget: true );
		Assert.Equal( "Smart Refresh", Assert.Single( store.Get<TestContribution>( slotKey ) ).Label );

		_ = store.RevokeOwner( "plugin.tools" );
		Assert.Equal( "Refresh", Assert.Single( store.Get<TestContribution>( slotKey ) ).Label );
	}

	[Fact]
	public void Remove_HidesItemWithTombstone_AndRevokeOrDeactivateRestoresExactOriginalPosition()
	{
		const string slotKey = UiSlotKeys.FileManagerEntryContextMenu;
		ContributionSlotStore store = new();
		IUiSlotRegistry kernel = store.CreateScopedRegistry( "kernel", topologicalRank: 0 );
		IUiSlotRegistry kiosk = store.CreateScopedRegistry( "plugin.kiosk", topologicalRank: 10 );

		kernel.Add( slotKey, new TestContribution( "kernel.item.a", SlotAnchor.InGroup( "main", 10 ), "A" ) );
		kernel.Add( slotKey, new TestContribution( "kernel.item.b", SlotAnchor.InGroup( "main", 20 ), "B" ) );
		kernel.Add( slotKey, new TestContribution( "kernel.item.c", SlotAnchor.InGroup( "main", 30 ), "C" ) );

		// Strict remove on non-existent ID fails fast.
		Assert.Throws<InvalidOperationException>( () => kiosk.Remove( slotKey, "kernel.item.missing", strictTarget: true ) );

		kiosk.Remove( slotKey, "kernel.item.b" );
		Assert.Equal(
			[ "kernel.item.a", "kernel.item.c" ],
			store.Get<TestContribution>( slotKey ).Select( static x => x.ContributionId ).ToArray() );

		// Deactivating module restores item in exact original position; re-activating re-applies tombstone.
		store.SetModuleActive( "plugin.kiosk", isActive: false );
		Assert.Equal(
			[ "kernel.item.a", "kernel.item.b", "kernel.item.c" ],
			store.Get<TestContribution>( slotKey ).Select( static x => x.ContributionId ).ToArray() );

		store.SetModuleActive( "plugin.kiosk", isActive: true );
		Assert.Equal(
			[ "kernel.item.a", "kernel.item.c" ],
			store.Get<TestContribution>( slotKey ).Select( static x => x.ContributionId ).ToArray() );

		// Revoking owner permanently removes tombstone and restores original order.
		Assert.Equal( 1, store.RevokeOwner( "plugin.kiosk" ) );
		Assert.Equal(
			[ "kernel.item.a", "kernel.item.b", "kernel.item.c" ],
			store.Get<TestContribution>( slotKey ).Select( static x => x.ContributionId ).ToArray() );
	}

	public static TheoryData<ConflictPolicy, bool, int, int, bool, string, string> ConflictPolicyCases()
	{
		return new TheoryData<ConflictPolicy, bool, int, int, bool, string, string>
		{
			// policy, declareDep, firstPriority, secondPriority, expectThrow, expectedLabel, expectedSeverity
			{ ConflictPolicy.ThrowOnDuplicateId, false, 0, 0, true, "First", "Error" },
			{ ConflictPolicy.ExplicitOverride, false, 0, 0, true, "First", "Error" },
			{ ConflictPolicy.ExplicitOverride, true, 0, 0, false, "Second", "Info" },
			{ ConflictPolicy.HighestPriorityWins, false, 5, 20, false, "Second", "Warning" },
			{ ConflictPolicy.HighestPriorityWins, false, 50, 10, false, "First", "Warning" },
			{ ConflictPolicy.FirstWins, false, 0, 100, false, "First", "Warning" },
		};
	}

	[Theory]
	[MemberData( nameof( ConflictPolicyCases ) )]
	public void ConflictPolicies_ResolveDuplicateAddsDeterministically(
		ConflictPolicy policy,
		bool declareDependency,
		int firstPriority,
		int secondPriority,
		bool expectThrow,
		string expectedLabel,
		string expectedSeverity )
	{
		const string slotKey = UiSlotKeys.NavRailPages;
		TestContribution first = new( "kernel.nav.shared", SlotAnchor.Default, "First" );
		TestContribution second = new( "kernel.nav.shared", SlotAnchor.Default, "Second" );

		List<SlotLedgerEntry> ledger =
		[
			new SlotLedgerEntry( slotKey, "mod.a", 1, SlotMutationKind.Add, first.ContributionId, first, null, firstPriority, ConflictPolicy.ThrowOnDuplicateId, false, 0 ),
			new SlotLedgerEntry( slotKey, "mod.b", 2, SlotMutationKind.Add, second.ContributionId, second, null, secondPriority, policy, false, 10 ),
		];
		Dictionary<string, IReadOnlySet<string>> deps = new( StringComparer.Ordinal );
		if( declareDependency ) {
			deps[ "mod.b" ] = new HashSet<string>( StringComparer.Ordinal ) { "mod.a" };
		}

		if( expectThrow ) {
			Assert.Throws<InvalidOperationException>( () => ContributionProjector.Project<TestContribution>(
				slotKey, 1, ledger, moduleDependencies: deps, throwOnConflictOrStrictMiss: true ) );

			FrozenSlotSnapshot<TestContribution> nonThrowing = ContributionProjector.Project<TestContribution>(
				slotKey, 1, ledger, moduleDependencies: deps, throwOnConflictOrStrictMiss: false );
			Assert.Equal( expectedLabel, Assert.Single( nonThrowing.Items ).Label );
			Assert.Contains( nonThrowing.Diagnostics, d => d.Severity == expectedSeverity );
			return;
		}

		FrozenSlotSnapshot<TestContribution> snapshot = ContributionProjector.Project<TestContribution>(
			slotKey, 1, ledger, moduleDependencies: deps, throwOnConflictOrStrictMiss: true );
		Assert.Equal( expectedLabel, Assert.Single( snapshot.Items ).Label );
		Assert.Contains( snapshot.Diagnostics, d => d.Severity == expectedSeverity );
	}

	[Fact]
	public void Projection_OrdersGroupsAndBeforeAfterAnchors_FallsBackOnMissingAnchor_AndBreaksCyclesDeterministically()
	{
		const string slotKey = UiSlotKeys.FileManagerEntryContextMenu;
		ContributionSlotStore store = new();
		store.RegisterGroupOrder( slotKey, [ "open", "commit", "delete" ] );

		IUiSlotRegistry kernel = store.CreateScopedRegistry( "kernel", topologicalRank: 0 );
		IUiSlotRegistry pluginA = store.CreateScopedRegistry( "plugin.a", topologicalRank: 10 );
		IUiSlotRegistry pluginB = store.CreateScopedRegistry( "plugin.b", topologicalRank: 20 );

		// Mixed group registration order + unknown plugin group ("extensions") + Before/After anchors + missing anchor target.
		kernel.Add( slotKey, new TestContribution( "kernel.delete", SlotAnchor.InGroup( "delete", 10 ), "Delete" ) );
		kernel.Add( slotKey, new TestContribution( "kernel.commit", SlotAnchor.InGroup( "commit", 10 ), "Commit" ) );
		kernel.Add( slotKey, new TestContribution( "kernel.open", SlotAnchor.InGroup( "open", 10 ), "Open" ) );
		pluginA.Add( slotKey, new TestContribution( "plugin.a.beforeCommit", SlotAnchor.Before( "kernel.commit", "commit" ), "Before Commit" ) );
		pluginB.Add( slotKey, new TestContribution( "plugin.b.afterCommit", SlotAnchor.After( "kernel.commit", "commit" ), "After Commit" ) );
		pluginB.Add( slotKey, new TestContribution( "plugin.b.missingAnchor", new SlotAnchor( "open", BeforeId: "kernel.nonexistent", Order: 20 ), "Fallback" ) );
		pluginA.Add( slotKey, new TestContribution( "plugin.a.customGroup", SlotAnchor.InGroup( "extensions", 10 ), "Custom" ) );

		string[] orderedIds = store.Get<TestContribution>( slotKey ).Select( static x => x.ContributionId ).ToArray();
		Assert.Equal(
			[
				"kernel.open",
				"plugin.b.missingAnchor",
				"plugin.a.beforeCommit",
				"kernel.commit",
				"plugin.b.afterCommit",
				"kernel.delete",
				"plugin.a.customGroup",
			],
			orderedIds );
		Assert.Contains(
			store.GetDiagnostics( slotKey ),
			static d => d.Severity == "Warning" && d.TargetId == "kernel.nonexistent" );

		// Direct anchor cycle (x before y, y before x) + self-anchor breaks deterministically without hanging.
		const string cycleSlot = UiSlotKeys.FileManagerEntriesToolbar;
		pluginA.Add( cycleSlot, new TestContribution( "plugin.a.x", SlotAnchor.Before( "plugin.b.y", "main" ), "X" ) );
		pluginB.Add( cycleSlot, new TestContribution( "plugin.b.y", SlotAnchor.Before( "plugin.a.x", "main" ), "Y" ) );
		pluginB.Add( cycleSlot, new TestContribution( "plugin.b.self", SlotAnchor.Before( "plugin.b.self", "main" ), "Self" ) );

		FrozenSlotSnapshot<TestContribution> cycleSnapshot = store.GetSnapshot<TestContribution>( cycleSlot );
		Assert.Equal( 3, cycleSnapshot.Items.Count );
		// Self-anchor edge is dropped up front (in-degree 0), then the x <-> y cycle breaks deterministically (highest-seq edge dropped).
		Assert.Equal(
			[ "plugin.b.self", "plugin.a.x", "plugin.b.y" ],
			cycleSnapshot.Items.Select( static x => x.ContributionId ).ToArray() );
		Assert.Contains(
			cycleSnapshot.Diagnostics,
			static d => d.Severity == "Error" && d.Message.Contains( "AnchorCycle", StringComparison.Ordinal ) );
		Assert.Contains(
			cycleSnapshot.Diagnostics,
			static d => d.Severity == "Error" && d.TargetId == "plugin.b.self" );
	}

	[Fact]
	public void BeginBatch_CoalescesNestedMutationsIntoSingleSlotChangedEventPerSlot()
	{
		const string slotA = UiSlotKeys.FileManagerHeaderRight;
		const string slotB = UiSlotKeys.FileManagerStatusBarLeft;

		ContributionSlotStore store = new();
		List<SlotChangeEvent> received = [];
		store.SlotChanged += received.Add;

		IUiSlotRegistry kernel = store.CreateScopedRegistry( "kernel", topologicalRank: 0 );
		kernel.Add( slotA, new TestContribution( "kernel.header.one", SlotAnchor.Default, "One" ) );
		Assert.Single( received );
		received.Clear();

		using( store.BeginBatch() ) {
			using( store.BeginBatch() ) {
				kernel.Add( slotA, new TestContribution( "kernel.header.two", SlotAnchor.Default, "Two" ) );
				kernel.Modify<TestContribution>( slotA, "kernel.header.one", static item => item with { Label = "One+" } );
				kernel.Add( slotB, new TestContribution( "kernel.status.ready", SlotAnchor.Default, "Ready" ) );
			}
			// Inner batch disposed, outermost still open -> still zero notifications.
			Assert.Empty( received );
			kernel.Remove( slotA, "kernel.header.two" );
		}

		Assert.Equal( 2, received.Count );
		SlotChangeEvent evA = Assert.Single( received, static e => e.SlotKey == slotA );
		Assert.Equal( store.GetVersion( slotA ), evA.Version );
		Assert.Contains( "kernel.header.one", evA.AffectedContributionIds );
		Assert.Contains( "kernel.header.two", evA.AffectedContributionIds );

		SlotChangeEvent evB = Assert.Single( received, static e => e.SlotKey == slotB );
		Assert.Equal( store.GetVersion( slotB ), evB.Version );
		Assert.Contains( "kernel.status.ready", evB.AffectedContributionIds );
	}
}