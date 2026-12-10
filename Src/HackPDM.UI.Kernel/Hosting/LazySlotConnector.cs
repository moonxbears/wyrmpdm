using System;
using System.Collections.Generic;

using Microsoft.UI.Xaml;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Binds deferred <c>x:Load</c> XAML subtrees on first realization and tears down all attached slot hosts
/// and event subscriptions deterministically via <see cref="UiSubscriptionScope"/>.
/// </summary>
public sealed class LazySlotConnector : IDisposable
{
	private sealed class BindingEntry( Func<object, IDisposable?> attach )
	{
		public Func<object, IDisposable?> Attach { get; } = attach;
		public IDisposable? ActiveHandle { get; set; }
		public bool IsAttached { get; set; }
	}

	private readonly FrameworkElement _root;
	private readonly Dictionary<string, BindingEntry> _bindings = new( StringComparer.Ordinal );
	private bool _disposed;

	public LazySlotConnector( FrameworkElement root )
	{
		ArgumentNullException.ThrowIfNull( root );
		this._root = root;
	}

	public LazySlotConnector Register<TElement>( string elementName, Func<TElement, IDisposable?> attach )
		where TElement : class
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( elementName );
		ArgumentNullException.ThrowIfNull( attach );
		this.ThrowIfDisposed();

		string key = elementName.Trim();
		if( this._bindings.ContainsKey( key ) ) {
			throw new InvalidOperationException( $"Lazy slot binding '{key}' is already registered." );
		}

		this._bindings[ key ] = new BindingEntry( obj => obj is TElement typed ? attach( typed ) : null );
		return this;
	}

	public LazySlotConnector Register<TElement>( string elementName, Action<TElement, UiSubscriptionScope> attach )
		where TElement : class
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( elementName );
		ArgumentNullException.ThrowIfNull( attach );
		return this.Register<TElement>( elementName, element => {
			UiSubscriptionScope childScope = new();
			try {
				attach( element, childScope );
				return childScope;
			} catch {
				childScope.Dispose();
				throw;
			}
		} );
	}

	public bool IsAttached( string elementName )
	{
		if( string.IsNullOrWhiteSpace( elementName ) ) {
			return false;
		}
		return this._bindings.TryGetValue( elementName.Trim(), out BindingEntry? entry ) && entry.IsAttached;
	}

	/// <summary>
	/// Realizes <paramref name="elementName"/> via <see cref="FrameworkElement.FindName"/> if not already attached
	/// and invokes its registered binder once.
	/// </summary>
	public bool EnsureAttached( string elementName )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( elementName );
		this.ThrowIfDisposed();

		string key = elementName.Trim();
		if( !this._bindings.TryGetValue( key, out BindingEntry? entry ) ) {
			return false;
		}
		if( entry.IsAttached ) {
			return true;
		}

		object? resolved = this._root.FindName( key );
		if( resolved is null ) {
			return false;
		}

		entry.ActiveHandle = entry.Attach( resolved );
		entry.IsAttached = true;
		return true;
	}

	/// <summary>
	/// Attaches an already-realized element reference without invoking <see cref="FrameworkElement.FindName"/>.
	/// </summary>
	public bool AttachElement<TElement>( string elementName, TElement element )
		where TElement : class
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( elementName );
		ArgumentNullException.ThrowIfNull( element );
		this.ThrowIfDisposed();

		string key = elementName.Trim();
		if( !this._bindings.TryGetValue( key, out BindingEntry? entry ) ) {
			return false;
		}
		if( entry.IsAttached ) {
			return true;
		}

		entry.ActiveHandle = entry.Attach( element );
		entry.IsAttached = true;
		return true;
	}

	public void Detach( string elementName )
	{
		if( string.IsNullOrWhiteSpace( elementName ) ) {
			return;
		}
		if( !this._bindings.TryGetValue( elementName.Trim(), out BindingEntry? entry ) || !entry.IsAttached ) {
			return;
		}

		IDisposable? handle = entry.ActiveHandle;
		entry.ActiveHandle = null;
		entry.IsAttached = false;
		handle?.Dispose();
	}

	/// <summary>Detaches all active subtrees while keeping registrations intact for future page re-entry.</summary>
	public void DetachAll()
	{
		foreach( BindingEntry entry in this._bindings.Values ) {
			if( !entry.IsAttached ) {
				continue;
			}
			IDisposable? handle = entry.ActiveHandle;
			entry.ActiveHandle = null;
			entry.IsAttached = false;
			handle?.Dispose();
		}
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this.DetachAll();
		this._bindings.Clear();
	}

	private void ThrowIfDisposed()
	{
		if( this._disposed ) {
			throw new ObjectDisposedException( nameof( LazySlotConnector ) );
		}
	}
}