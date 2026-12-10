using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Slots;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Scope-stamped runtime <see cref="ResourceDictionary"/> registry integrating with
/// <see cref="Application.Resources"/> without removing built-in XAML dictionaries, automatically
/// invalidating <see cref="ThemeBrushCache"/> and notifying <see cref="IThemeController.NotifyResourcesChanged"/>.
/// </summary>
public sealed class ResourceRegistry : IResourceRegistry, IDisposable
{
	private sealed record DictionaryEntry(
		string DictionaryId,
		string OwnerModuleId,
		ResourceDictionary Dictionary,
		int Priority,
		long Sequence );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<DictionaryEntry> Entries = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public readonly List<ResourceDictionary> Mounted = [];
		public Func<ThemeBrushCache?>? ResolveBrushCache;
		public Func<IThemeController?>? ResolveThemeController;
		public long NextSequence;
		public bool Disposed;
		public event Action<string>? ResourcesChanged;

		public void RaiseChanged( string dictionaryId )
		{
			this.ResourcesChanged?.Invoke( dictionaryId );
		}
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public ResourceRegistry()
		: this( new StoreState(), "host", isRoot: true )
	{
	}

	private ResourceRegistry( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public event Action<string>? ResourcesChanged
	{
		add => this._state.ResourcesChanged += value;
		remove => this._state.ResourcesChanged -= value;
	}

	internal void AttachNotificationTargets(
		Func<ThemeBrushCache?> resolveBrushCache,
		Func<IThemeController?> resolveThemeController )
	{
		this._state.ResolveBrushCache = resolveBrushCache;
		this._state.ResolveThemeController = resolveThemeController;
	}

	public IResourceRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new ResourceRegistry( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public IDisposable RegisterDictionary( string dictionaryId, ResourceDictionary dictionary, int priority = 0 )
	{
		string id = ContributionIdValidator.Validate( dictionaryId, nameof( dictionaryId ) );
		ArgumentNullException.ThrowIfNull( dictionary );

		lock( this._state.Gate ) {
			if( this._state.Disposed ) {
				throw new ObjectDisposedException( nameof( ResourceRegistry ) );
			}
			this._state.Entries.RemoveAll( e =>
				string.Equals( e.DictionaryId, id, StringComparison.Ordinal )
				&& string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) );
			this._state.Entries.Add( new DictionaryEntry(
				id,
				this._ownerModuleId,
				dictionary,
				priority,
				++this._state.NextSequence ) );
		}

		this.SyncAndNotify( id );
		return DisposeAction.Create( () => this.RemoveDictionary( id ) );
	}

	public bool RemoveDictionary( string dictionaryId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( dictionaryId );
		string id = dictionaryId.Trim();
		bool removed;
		lock( this._state.Gate ) {
			removed = this._state.Entries.RemoveAll( e =>
				string.Equals( e.DictionaryId, id, StringComparison.Ordinal )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
		}
		if( removed ) {
			this.SyncAndNotify( id );
		}
		return removed;
	}

	public bool ContainsDictionary( string dictionaryId )
	{
		if( string.IsNullOrWhiteSpace( dictionaryId ) ) {
			return false;
		}
		string id = dictionaryId.Trim();
		lock( this._state.Gate ) {
			return this._state.Entries.Any( e =>
				!this._state.InactiveModules.Contains( e.OwnerModuleId )
				&& string.Equals( e.DictionaryId, id, StringComparison.Ordinal ) );
		}
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		List<string> affected = [];
		lock( this._state.Gate ) {
			bool changed = isActive
				? this._state.InactiveModules.Remove( ownerModuleId )
				: this._state.InactiveModules.Add( ownerModuleId );
			if( !changed ) {
				return;
			}
			for( int i = 0; i < this._state.Entries.Count; i++ ) {
				if( string.Equals( this._state.Entries[ i ].OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
					affected.Add( this._state.Entries[ i ].DictionaryId );
				}
			}
		}

		if( affected.Count > 0 ) {
			this.SyncAndNotify( affected[ 0 ] );
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		int removed;
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			removed = this._state.Entries.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
		if( removed > 0 ) {
			this.SyncAndNotify( ownerModuleId );
		}
		return removed;
	}

	public void Dispose()
	{
		if( !this._isRoot ) {
			return;
		}
		lock( this._state.Gate ) {
			if( this._state.Disposed ) {
				return;
			}
			this._state.Disposed = true;
			this._state.Entries.Clear();
		}
		this.SyncMergedDictionaries();
	}

	private void SyncAndNotify( string reasonId )
	{
		UiDispatcher.RunOrPost( () => {
			this.SyncMergedDictionaries();
			this._state.ResolveBrushCache?.Invoke()?.Invalidate( $"ResourceRegistry:{reasonId}" );
			this._state.ResolveThemeController?.Invoke()?.NotifyResourcesChanged();
			this._state.RaiseChanged( reasonId );
		} );
	}

	private void SyncMergedDictionaries()
	{
		if( Application.Current?.Resources?.MergedDictionaries is not { } merged ) {
			return;
		}

		List<ResourceDictionary> desired;
		List<ResourceDictionary> previouslyMounted;
		lock( this._state.Gate ) {
			desired = this._state.Entries
				.Where( e => !this._state.InactiveModules.Contains( e.OwnerModuleId ) )
				.OrderBy( static e => e.Priority )
				.ThenBy( static e => e.Sequence )
				.Select( static e => e.Dictionary )
				.ToList();
			previouslyMounted = [ .. this._state.Mounted ];
			this._state.Mounted.Clear();
			this._state.Mounted.AddRange( desired );
		}

		for( int i = 0; i < previouslyMounted.Count; i++ ) {
			merged.Remove( previouslyMounted[ i ] );
		}
		for( int i = 0; i < desired.Count; i++ ) {
			if( !merged.Contains( desired[ i ] ) ) {
				merged.Add( desired[ i ] );
			}
		}
	}
}