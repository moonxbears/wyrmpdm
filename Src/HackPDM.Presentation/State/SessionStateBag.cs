using System;
using System.Collections.Generic;
using System.Threading;

namespace HackPDM.Presentation.State;

/// <summary>Extensible session-scoped state bag allowing feature modules to attach isolated state without polluting Kernel.</summary>
public interface ISessionStateBag
{
	T GetOrCreate<T>( string key, Func<T> factory, Action<T>? onStale = null, Action<T>? onReset = null ) where T : class;
	bool TryGet<T>( string key, out T? value ) where T : class;
	bool Remove( string key );
	void NotifyStale();
	void ClearAll();
}

/// <summary>Thread-safe session-scoped state bag with strict fail-fast type checking and key revocation.</summary>
public sealed class SessionStateBag : ISessionStateBag
{
	private sealed record Entry( object Value, Action<object>? OnStale, Action<object>? OnReset );

	private readonly Lock _gate = new();
	private readonly Dictionary<string, Entry> _entries = new( StringComparer.Ordinal );

	public T GetOrCreate<T>( string key, Func<T> factory, Action<T>? onStale = null, Action<T>? onReset = null ) where T : class
	{
		ArgumentException.ThrowIfNullOrEmpty( key );
		ArgumentNullException.ThrowIfNull( factory );
		lock( this._gate ) {
			if( this._entries.TryGetValue( key, out Entry? existing ) ) {
				if( existing.Value is T typed ) {
					return typed;
				}
				throw new InvalidCastException(
					$"Session state key '{key}' holds '{existing.Value.GetType().FullName}', which cannot be cast to '{typeof( T ).FullName}'." );
			}

			T created = factory()
				?? throw new InvalidOperationException( $"Session state factory for key '{key}' returned null." );
			this._entries[ key ] = new Entry(
				created,
				onStale is null ? null : o => onStale( ( T )o ),
				onReset is null ? null : o => onReset( ( T )o ) );
			return created;
		}
	}

	public bool TryGet<T>( string key, out T? value ) where T : class
	{
		ArgumentException.ThrowIfNullOrEmpty( key );
		lock( this._gate ) {
			if( !this._entries.TryGetValue( key, out Entry? existing ) ) {
				value = null;
				return false;
			}
			if( existing.Value is T typed ) {
				value = typed;
				return true;
			}
			throw new InvalidCastException(
				$"Session state key '{key}' holds '{existing.Value.GetType().FullName}', which cannot be cast to '{typeof( T ).FullName}'." );
		}
	}

	public bool Remove( string key )
	{
		ArgumentException.ThrowIfNullOrEmpty( key );
		Entry? removed;
		lock( this._gate ) {
			if( !this._entries.Remove( key, out removed ) ) {
				return false;
			}
		}
		removed.OnReset?.Invoke( removed.Value );
		return true;
	}

	public void NotifyStale()
	{
		Entry[] snapshot;
		lock( this._gate ) {
			snapshot = [ .. this._entries.Values ];
		}
		for( int i = 0; i < snapshot.Length; i++ ) {
			snapshot[ i ].OnStale?.Invoke( snapshot[ i ].Value );
		}
	}

	public void ClearAll()
	{
		Entry[] snapshot;
		lock( this._gate ) {
			snapshot = [ .. this._entries.Values ];
		}
		for( int i = 0; i < snapshot.Length; i++ ) {
			snapshot[ i ].OnReset?.Invoke( snapshot[ i ].Value );
		}
	}
}