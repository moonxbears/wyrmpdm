using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Slots;

namespace HackPDM.Presentation.Events;

/// <summary>Thread-safe, priority-ordered pure-C# UI event bus supporting owner revocation and cancellation veto.</summary>
public sealed class UiEventBus : IUiEventBus
{
	private sealed record Subscription(
		string SubscriberId,
		string OwnerModuleId,
		Type PayloadType,
		int Priority,
		long Sequence,
		bool InvokeWhenCancelled,
		Func<object, CancellationToken, ValueTask> Invoker );

	private sealed class BusState
	{
		public readonly Lock Gate = new();
		public readonly List<Subscription> Subscriptions = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public long NextSequence;
	}

	private readonly BusState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public UiEventBus()
		: this( new BusState(), "host", isRoot: true )
	{
	}

	private UiEventBus( BusState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public IUiEventBus CreateScopedBus( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new UiEventBus( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public IDisposable Subscribe<TPayload>(
		string subscriberId,
		Func<UiEventEnvelope<TPayload>, CancellationToken, ValueTask> handler,
		int priority = 0,
		bool invokeWhenCancelled = false )
	{
		string validatedId = ContributionIdValidator.Validate( subscriberId, nameof( subscriberId ) );
		ArgumentNullException.ThrowIfNull( handler );

		lock( this._state.Gate ) {
			if( this._state.Subscriptions.Any( s => string.Equals( s.SubscriberId, validatedId, StringComparison.Ordinal ) ) )
				throw new InvalidOperationException( $"Event subscriber '{validatedId}' is already registered." );
			this._state.Subscriptions.Add( new Subscription(
				validatedId,
				this._ownerModuleId,
				typeof( TPayload ),
				priority,
				++this._state.NextSequence,
				invokeWhenCancelled,
				( env, ct ) => handler( ( UiEventEnvelope<TPayload> )env, ct ) ) );
		}

		return DisposeAction.Create( () => this.UnsubscribeInternal( validatedId, removeAllOwners: false ) );
	}

	public IDisposable Subscribe<TPayload>(
		string subscriberId,
		Action<UiEventEnvelope<TPayload>> handler,
		int priority = 0,
		bool invokeWhenCancelled = false )
	{
		ArgumentNullException.ThrowIfNull( handler );
		return this.Subscribe<TPayload>(
			subscriberId,
			( envelope, _ ) => {
				handler( envelope );
				return ValueTask.CompletedTask;
			},
			priority,
			invokeWhenCancelled );
	}

	public bool Unsubscribe( string subscriberId )
	{
		return this.UnsubscribeInternal( subscriberId, removeAllOwners: this._isRoot );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._state.Gate ) {
			if( isActive )
				this._state.InactiveModules.Remove( ownerModuleId );
			else
				this._state.InactiveModules.Add( ownerModuleId );
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			return this._state.Subscriptions.RemoveAll( s => string.Equals( s.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
	}

	public async Task<UiEventEnvelope<TPayload>> PublishAsync<TPayload>( TPayload payload, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( payload );
		UiEventEnvelope<TPayload> envelope = new( payload );
		List<Subscription> snapshot;
		lock( this._state.Gate ) {
			snapshot = this._state.Subscriptions
				.Where( s => s.PayloadType == typeof( TPayload ) && !this._state.InactiveModules.Contains( s.OwnerModuleId ) )
				.OrderBy( static s => s.Priority )
				.ThenBy( static s => s.Sequence )
				.ToList();
		}

		for( int i = 0; i < snapshot.Count; i++ ) {
			Subscription sub = snapshot[ i ];
			if( envelope.IsCancelled && !sub.InvokeWhenCancelled )
				continue;
			await sub.Invoker( envelope, ct ).ConfigureAwait( false );
		}

		return envelope;
	}

	private bool UnsubscribeInternal( string subscriberId, bool removeAllOwners )
	{
		if( string.IsNullOrWhiteSpace( subscriberId ) )
			return false;
		lock( this._state.Gate ) {
			return this._state.Subscriptions.RemoveAll( s =>
				string.Equals( s.SubscriberId, subscriberId, StringComparison.Ordinal )
				&& ( removeAllOwners || string.Equals( s.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
		}
	}
}