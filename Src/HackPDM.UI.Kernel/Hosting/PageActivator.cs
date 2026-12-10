using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Owner-scoped <see cref="IPageActivator"/> constructing pages via typed DI factories and applying
/// <see cref="IComponentDecorator{TContext}"/> decorations for <see cref="PageActivationContext"/>.
/// </summary>
public sealed class PageActivator : IPageActivator
{
	private sealed record PageFactoryEntry(
		Type PageType,
		string OwnerModuleId,
		long Sequence,
		Func<IEditionServiceProvider, Page> Factory );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<PageFactoryEntry> Entries = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public IEditionServiceProvider? Provider;
		public IUiComponentRegistry? Components;
		public long NextSequence;
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public PageActivator( IUiComponentRegistry? components = null )
		: this( new StoreState { Components = components }, "host", isRoot: true )
	{
	}

	private PageActivator( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	internal void AttachProvider( IEditionServiceProvider provider, IUiComponentRegistry? components = null )
	{
		ArgumentNullException.ThrowIfNull( provider );
		lock( this._state.Gate ) {
			this._state.Provider = provider;
			if( components is not null ) {
				this._state.Components = components;
			}
		}
	}

	public IPageActivator CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new PageActivator( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public void RegisterPage( Type pageType, Func<IEditionServiceProvider, Page> factory, bool allowReplace = false )
	{
		ArgumentNullException.ThrowIfNull( pageType );
		ArgumentNullException.ThrowIfNull( factory );
		if( !typeof( Page ).IsAssignableFrom( pageType ) ) {
			throw new ArgumentException( $"Type '{pageType.FullName}' does not derive from Page.", nameof( pageType ) );
		}

		lock( this._state.Gate ) {
			if( !allowReplace && this.FindActiveEntryLocked( pageType ) is not null ) {
				throw new InvalidOperationException( $"Page factory for '{pageType.FullName}' is already registered." );
			}
			this._state.Entries.RemoveAll( e =>
				e.PageType == pageType
				&& string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) );
			this._state.Entries.Add( new PageFactoryEntry(
				pageType,
				this._ownerModuleId,
				++this._state.NextSequence,
				factory ) );
		}
	}

	public void RegisterPage<TPage>( Func<IEditionServiceProvider, TPage> factory, bool allowReplace = false )
		where TPage : Page
	{
		ArgumentNullException.ThrowIfNull( factory );
		this.RegisterPage( typeof( TPage ), sp => factory( sp ), allowReplace );
	}

	public bool RemovePage( Type pageType )
	{
		ArgumentNullException.ThrowIfNull( pageType );
		lock( this._state.Gate ) {
			return this._state.Entries.RemoveAll( e =>
				e.PageType == pageType
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
		}
	}

	public bool CanActivate( Type pageType )
	{
		if( pageType is null ) {
			return false;
		}
		lock( this._state.Gate ) {
			return this.FindActiveEntryLocked( pageType ) is not null;
		}
	}

	public Page Activate( Type pageType, PageActivationContext? context = null )
	{
		ArgumentNullException.ThrowIfNull( pageType );

		PageFactoryEntry? entry;
		IEditionServiceProvider? defaultProvider;
		IUiComponentRegistry? components;
		lock( this._state.Gate ) {
			entry = this.FindActiveEntryLocked( pageType );
			defaultProvider = this._state.Provider;
			components = this._state.Components;
		}

		if( entry is null ) {
			throw new InvalidOperationException( $"No page factory is registered for '{pageType.FullName}'." );
		}

		IEditionServiceProvider sp = context?.Services ?? defaultProvider
			?? throw new InvalidOperationException( "PageActivator has no active IEditionServiceProvider." );
		Page page = entry.Factory( sp )
			?? throw new InvalidOperationException( $"Page factory for '{pageType.FullName}' returned null." );

		PageActivationContext effectiveContext = context ?? new PageActivationContext( null, pageType, null, sp );
		if( components is not null ) {
			string? pageKey = effectiveContext.PageId?.Value;
			if( !string.IsNullOrWhiteSpace( pageKey ) ) {
				UIElement decorated = components.ApplyDecorators( pageKey, page, effectiveContext );
				if( decorated is Page decoratedPage ) {
					page = decoratedPage;
				}
			}
			if( pageType.FullName is { Length: > 0 } fullName ) {
				UIElement decorated = components.ApplyDecorators( fullName, page, effectiveContext );
				if( decorated is Page decoratedPage ) {
					page = decoratedPage;
				}
			}
		}

		return page;
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._state.Gate ) {
			if( isActive ) {
				this._state.InactiveModules.Remove( ownerModuleId );
			} else {
				this._state.InactiveModules.Add( ownerModuleId );
			}
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			return this._state.Entries.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
	}

	private PageFactoryEntry? FindActiveEntryLocked( Type pageType )
	{
		for( int i = this._state.Entries.Count - 1; i >= 0; i-- ) {
			PageFactoryEntry entry = this._state.Entries[ i ];
			if( !this._state.InactiveModules.Contains( entry.OwnerModuleId ) && entry.PageType == pageType ) {
				return entry;
			}
		}
		return null;
	}
}