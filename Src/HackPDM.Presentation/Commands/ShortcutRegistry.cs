using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.Slots;

namespace HackPDM.Presentation.Commands;

/// <summary>
/// Pure-C# owner-tagged keyboard shortcut registry enforcing Dialog &gt; Container &gt; Page &gt; Global precedence,
/// UI-lock gating, and same-scope chord conflict diagnostics.
/// </summary>
public sealed class ShortcutRegistry : IShortcutRegistry, IShortcutReader
{
	private readonly OrderedContributionLedger<ShortcutDescriptor> _ledger;
	private readonly string _ownerModuleId;

	public ShortcutRegistry()
		: this(
			new OrderedContributionLedger<ShortcutDescriptor>( static s => s.ShortcutId, static s => s.Priority, lowerPriorityRunsFirst: false ),
			"host" )
	{
	}

	private ShortcutRegistry( OrderedContributionLedger<ShortcutDescriptor> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? ShortcutsChanged
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IShortcutRegistry CreateScopedRegistry( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new ShortcutRegistry( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( ShortcutDescriptor descriptor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		ValidateDescriptor( descriptor );
		this._ledger.Add( this._ownerModuleId, descriptor, policy );
	}

	public void Modify( string shortcutId, Func<ShortcutDescriptor, ShortcutDescriptor> transform, int priority = 0 )
	{
		this._ledger.Modify( this._ownerModuleId, shortcutId, transform, priority );
	}

	public void Replace( string shortcutId, ShortcutDescriptor replacement, bool strictTarget = true )
	{
		ValidateDescriptor( replacement );
		this._ledger.Replace( this._ownerModuleId, shortcutId, replacement, strictTarget );
	}

	public void Remove( string shortcutId )
	{
		this._ledger.Remove( this._ownerModuleId, shortcutId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public ShortcutDescriptor? GetById( string shortcutId )
	{
		return this._ledger.TryGetById( shortcutId, out ShortcutDescriptor? found ) ? found : null;
	}

	public IReadOnlyList<ShortcutDescriptor> GetAll()
	{
		return this._ledger.GetOrdered();
	}

	public IReadOnlyList<ShortcutDiagnostic> GetDiagnostics()
	{
		IReadOnlyList<LedgerProjectedItem<ShortcutDescriptor>> projected = this._ledger.GetProjectedItems();
		List<ShortcutDiagnostic> diagnostics = [];
		Dictionary<(ShortcutScopeKind Kind, string Target, KeyChord Chord), LedgerProjectedItem<ShortcutDescriptor>> seen = [];

		foreach( LedgerProjectedItem<ShortcutDescriptor> entry in projected.OrderBy( static x => x.Sequence ) ) {
			string normalizedTarget = entry.Item.Scope.TargetId?.ToUpperInvariant() ?? string.Empty;
			(ShortcutScopeKind, string, KeyChord) key = (entry.Item.Scope.Kind, normalizedTarget, entry.Item.Chord);
			if( seen.TryGetValue( key, out LedgerProjectedItem<ShortcutDescriptor> first ) ) {
				diagnostics.Add( new ShortcutDiagnostic(
					entry.Item.ShortcutId,
					entry.OwnerModuleId,
					entry.Item.Chord,
					entry.Item.Scope,
					"Warning",
					$"Shortcut '{entry.Item.ShortcutId}' conflicts with '{first.Item.ShortcutId}' on chord '{entry.Item.Chord}' in scope '{entry.Item.Scope.Kind}'." ) );
			} else {
				seen[ key ] = entry;
			}
		}

		return diagnostics;
	}

	public ShortcutDescriptor? Resolve( KeyChord chord, ShortcutContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		IReadOnlyList<LedgerProjectedItem<ShortcutDescriptor>> items = this._ledger.GetProjectedItems();
		LedgerProjectedItem<ShortcutDescriptor>? winner = null;

		for( int i = 0; i < items.Count; i++ ) {
			LedgerProjectedItem<ShortcutDescriptor> entry = items[ i ];
			ShortcutDescriptor desc = entry.Item;
			if( desc.Chord != chord || !ScopeMatches( desc.Scope, context ) )
				continue;
			if( context.IsUiLocked && !desc.AllowWhileUiLocked )
				continue;
			if( desc.CanInvoke is { } predicate && !predicate( context ) )
				continue;
			if( winner is null || ComparePrecedence( entry, winner.Value ) > 0 )
				winner = entry;
		}

		return winner?.Item;
	}

	private static void ValidateDescriptor( ShortcutDescriptor descriptor )
	{
		ArgumentNullException.ThrowIfNull( descriptor );
		_ = ContributionIdValidator.Validate( descriptor.CommandId, nameof( descriptor ) );
		if( string.IsNullOrWhiteSpace( descriptor.Chord.Key ) )
			throw new ArgumentException( "Shortcut chord key must not be empty.", nameof( descriptor ) );
	}

	private static bool ScopeMatches( ShortcutScope scope, ShortcutContext context )
	{
		return scope.Kind switch {
			ShortcutScopeKind.Global => true,
			ShortcutScopeKind.Page => context.ActivePage is { } page
				&& string.Equals( page.Value, scope.TargetId, StringComparison.OrdinalIgnoreCase ),
			ShortcutScopeKind.Container => !string.IsNullOrEmpty( context.FocusedContainerId )
				&& string.Equals( context.FocusedContainerId, scope.TargetId, StringComparison.OrdinalIgnoreCase ),
			ShortcutScopeKind.Dialog => !string.IsNullOrEmpty( context.ActiveDialogId )
				&& ( string.IsNullOrEmpty( scope.TargetId )
					|| string.Equals( context.ActiveDialogId, scope.TargetId, StringComparison.OrdinalIgnoreCase ) ),
			_ => false,
		};
	}

	private static int ComparePrecedence( LedgerProjectedItem<ShortcutDescriptor> left, LedgerProjectedItem<ShortcutDescriptor> right )
	{
		int cmp = left.Item.Scope.Kind.CompareTo( right.Item.Scope.Kind );
		if( cmp != 0 )
			return cmp;
		int leftSpec = string.IsNullOrEmpty( left.Item.Scope.TargetId ) ? 0 : 1;
		int rightSpec = string.IsNullOrEmpty( right.Item.Scope.TargetId ) ? 0 : 1;
		cmp = leftSpec.CompareTo( rightSpec );
		if( cmp != 0 )
			return cmp;
		cmp = left.Item.Priority.CompareTo( right.Item.Priority );
		return cmp != 0 ? cmp : left.Sequence.CompareTo( right.Sequence );
	}
}