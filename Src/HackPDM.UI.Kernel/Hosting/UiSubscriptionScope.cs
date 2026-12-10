using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Presentation.Contracts;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Tracks UI event teardown actions and <see cref="IDisposable"/> handles and disposes them deterministically in LIFO order.
/// Supports <see cref="Clear"/> for reusable page Loaded/Unloaded cycles as well as terminal <see cref="Dispose"/>.
/// </summary>
public sealed class UiSubscriptionScope : IDisposable
{
	private readonly Lock _gate = new();
	private readonly List<IDisposable> _items = [];
	private bool _disposed;

	public int Count {
		get {
			lock( this._gate ) {
				return this._items.Count;
			}
		}
	}

	public bool IsDisposed {
		get {
			lock( this._gate ) {
				return this._disposed;
			}
		}
	}

	public T Add<T>( T disposable ) where T : IDisposable
	{
		ArgumentNullException.ThrowIfNull( disposable );
		bool shouldDisposeImmediately = false;
		lock( this._gate ) {
			if( this._disposed ) {
				shouldDisposeImmediately = true;
			} else {
				this._items.Add( disposable );
			}
		}

		if( shouldDisposeImmediately ) {
			DisposeQuiet( disposable );
			throw new ObjectDisposedException( nameof( UiSubscriptionScope ) );
		}

		return disposable;
	}

	public void Add( Action teardown )
	{
		ArgumentNullException.ThrowIfNull( teardown );
		_ = this.Add( DisposeAction.Create( teardown ) );
	}

	public void AddRange( IEnumerable<IDisposable> disposables )
	{
		ArgumentNullException.ThrowIfNull( disposables );
		foreach( IDisposable item in disposables ) {
			_ = this.Add( item );
		}
	}

	/// <summary>Disposes all currently tracked items in LIFO order while keeping the scope reusable.</summary>
	public void Clear()
	{
		IDisposable[] snapshot;
		lock( this._gate ) {
			if( this._items.Count == 0 ) {
				return;
			}
			snapshot = [ .. this._items ];
			this._items.Clear();
		}

		DisposeSnapshotLifo( snapshot );
	}

	public void Dispose()
	{
		IDisposable[] snapshot;
		lock( this._gate ) {
			if( this._disposed ) {
				return;
			}
			this._disposed = true;
			snapshot = [ .. this._items ];
			this._items.Clear();
		}

		DisposeSnapshotLifo( snapshot );
	}

	private static void DisposeSnapshotLifo( IDisposable[] snapshot )
	{
		for( int i = snapshot.Length - 1; i >= 0; i-- ) {
			DisposeQuiet( snapshot[ i ] );
		}
	}

	private static void DisposeQuiet( IDisposable disposable )
	{
		try {
			disposable.Dispose();
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( UiSubscriptionScope ), $"Teardown failed: {ex.Message}", ex );
		}
	}
}