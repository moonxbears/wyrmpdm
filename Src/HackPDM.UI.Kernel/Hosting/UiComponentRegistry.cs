using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using HackPDM.Presentation.Slots;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Thread-safe, owner-scoped implementation of <see cref="IUiComponentRegistry"/> managing keyed
/// <see cref="IComponentFactory{TContext}"/> and priority-ordered <see cref="IComponentDecorator{TContext}"/> entries.
/// </summary>
public sealed class UiComponentRegistry : IUiComponentRegistry
{
	private sealed record FactoryEntry(
		string FactoryKey,
		string OwnerModuleId,
		long Sequence,
		Func<object?, UIElement?> Create );

	private sealed record DecoratorEntry(
		string DecoratorId,
		string TargetComponentId,
		string OwnerModuleId,
		int Priority,
		long Sequence,
		Func<UIElement, object?, UIElement> Decorate );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<FactoryEntry> Factories = [];
		public readonly List<DecoratorEntry> Decorators = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public long NextSequence;
		public event Action<string>? ComponentChanged;

		public void RaiseChanged( string key )
		{
			this.ComponentChanged?.Invoke( key );
		}
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public UiComponentRegistry()
		: this( new StoreState(), "host", isRoot: true )
	{
	}

	private UiComponentRegistry( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public event Action<string>? ComponentChanged
	{
		add => this._state.ComponentChanged += value;
		remove => this._state.ComponentChanged -= value;
	}

	public IUiComponentRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new UiComponentRegistry( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public void RegisterFactory<TContext>( IComponentFactory<TContext> factory, bool allowReplace = false )
	{
		ArgumentNullException.ThrowIfNull( factory );
		string key = ContributionIdValidator.Validate( factory.FactoryKey, nameof( factory ) );

		lock( this._state.Gate ) {
			int existingIndex = this.FindActiveFactoryIndexLocked( key );
			if( existingIndex >= 0 && !allowReplace ) {
				throw new InvalidOperationException( $"Component factory '{key}' is already registered." );
			}
			this._state.Factories.RemoveAll( e =>
				string.Equals( e.FactoryKey, key, StringComparison.Ordinal )
				&& string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) );
			this._state.Factories.Add( new FactoryEntry(
				key,
				this._ownerModuleId,
				++this._state.NextSequence,
				ctx => ctx is TContext typed ? factory.CreateElement( typed ) : null ) );
		}

		this._state.RaiseChanged( key );
	}

	public bool RemoveFactory( string factoryKey )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( factoryKey );
		string key = factoryKey.Trim();
		bool removed;
		lock( this._state.Gate ) {
			removed = this._state.Factories.RemoveAll( e =>
				string.Equals( e.FactoryKey, key, StringComparison.Ordinal )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
		}
		if( removed ) {
			this._state.RaiseChanged( key );
		}
		return removed;
	}

	public bool ContainsFactory( string factoryKey )
	{
		if( string.IsNullOrWhiteSpace( factoryKey ) ) {
			return false;
		}
		lock( this._state.Gate ) {
			return this.FindActiveFactoryIndexLocked( factoryKey.Trim() ) >= 0;
		}
	}

	public bool TryCreateElement<TContext>( string factoryKey, TContext context, out UIElement? element )
	{
		if( string.IsNullOrWhiteSpace( factoryKey ) ) {
			element = null;
			return false;
		}

		FactoryEntry? winner = null;
		lock( this._state.Gate ) {
			string key = factoryKey.Trim();
			for( int i = this._state.Factories.Count - 1; i >= 0; i-- ) {
				FactoryEntry candidate = this._state.Factories[ i ];
				if( !this._state.InactiveModules.Contains( candidate.OwnerModuleId )
					&& string.Equals( candidate.FactoryKey, key, StringComparison.Ordinal ) ) {
					winner = candidate;
					break;
				}
			}
		}

		if( winner is null ) {
			element = null;
			return false;
		}

		element = winner.Create( context );
		return element is not null;
	}

	public void RegisterDecorator<TContext>( IComponentDecorator<TContext> decorator )
	{
		ArgumentNullException.ThrowIfNull( decorator );
		string decoratorId = ContributionIdValidator.Validate( decorator.DecoratorId, nameof( decorator ) );
		string targetId = ContributionIdValidator.Validate( decorator.TargetComponentId, nameof( decorator ) );

		lock( this._state.Gate ) {
			if( this._state.Decorators.Any( d => string.Equals( d.DecoratorId, decoratorId, StringComparison.Ordinal ) ) ) {
				throw new InvalidOperationException( $"Component decorator '{decoratorId}' is already registered." );
			}
			this._state.Decorators.Add( new DecoratorEntry(
				decoratorId,
				targetId,
				this._ownerModuleId,
				decorator.Priority,
				++this._state.NextSequence,
				( inner, ctx ) => ctx is TContext typed ? decorator.Decorate( inner, typed ) : inner ) );
		}

		this._state.RaiseChanged( targetId );
	}

	public bool RemoveDecorator( string decoratorId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( decoratorId );
		string id = decoratorId.Trim();
		string? targetId = null;
		lock( this._state.Gate ) {
			for( int i = this._state.Decorators.Count - 1; i >= 0; i-- ) {
				DecoratorEntry d = this._state.Decorators[ i ];
				if( string.Equals( d.DecoratorId, id, StringComparison.Ordinal )
					&& ( this._isRoot || string.Equals( d.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) {
					targetId = d.TargetComponentId;
					this._state.Decorators.RemoveAt( i );
				}
			}
		}
		if( targetId is not null ) {
			this._state.RaiseChanged( targetId );
			return true;
		}
		return false;
	}

	public UIElement ApplyDecorators<TContext>( string componentId, UIElement inner, TContext context )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( componentId );
		ArgumentNullException.ThrowIfNull( inner );

		List<DecoratorEntry> matching;
		lock( this._state.Gate ) {
			matching = this._state.Decorators
				.Where( d => !this._state.InactiveModules.Contains( d.OwnerModuleId )
					&& string.Equals( d.TargetComponentId, componentId, StringComparison.Ordinal ) )
				.OrderBy( static d => d.Priority )
				.ThenBy( static d => d.Sequence )
				.ToList();
		}

		UIElement current = inner;
		for( int i = 0; i < matching.Count; i++ ) {
			current = matching[ i ].Decorate( current, context );
		}
		return current;
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		HashSet<string> affected = new( StringComparer.Ordinal );
		lock( this._state.Gate ) {
			bool changed = isActive
				? this._state.InactiveModules.Remove( ownerModuleId )
				: this._state.InactiveModules.Add( ownerModuleId );
			if( !changed ) {
				return;
			}
			this.CollectAffectedKeysLocked( ownerModuleId, affected );
		}
		foreach( string key in affected ) {
			this._state.RaiseChanged( key );
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		HashSet<string> affected = new( StringComparer.Ordinal );
		int removed;
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			this.CollectAffectedKeysLocked( ownerModuleId, affected );
			removed = this._state.Factories.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) )
				+ this._state.Decorators.RemoveAll( d => string.Equals( d.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
		foreach( string key in affected ) {
			this._state.RaiseChanged( key );
		}
		return removed;
	}

	private int FindActiveFactoryIndexLocked( string key )
	{
		for( int i = this._state.Factories.Count - 1; i >= 0; i-- ) {
			FactoryEntry entry = this._state.Factories[ i ];
			if( !this._state.InactiveModules.Contains( entry.OwnerModuleId )
				&& string.Equals( entry.FactoryKey, key, StringComparison.Ordinal ) ) {
				return i;
			}
		}
		return -1;
	}

	private void CollectAffectedKeysLocked( string ownerModuleId, HashSet<string> affected )
	{
		for( int i = 0; i < this._state.Factories.Count; i++ ) {
			if( string.Equals( this._state.Factories[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
				affected.Add( this._state.Factories[ i ].FactoryKey );
			}
		}
		for( int i = 0; i < this._state.Decorators.Count; i++ ) {
			if( string.Equals( this._state.Decorators[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
				affected.Add( this._state.Decorators[ i ].TargetComponentId );
			}
		}
	}
}