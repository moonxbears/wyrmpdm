using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.Pipelines;
using HackPDM.UI.Contracts;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Owner-tracked UI service container supporting singleton (<c>Set</c>/<c>TryAdd</c>), multi-registration (<c>Add</c>/<c>GetAll</c>),
/// transient factories (<c>AddTransient</c>), FIFO decorators (<c>Decorate</c>), cycle detection, and deterministic
/// reverse-order disposal for both module revocation and host shutdown.
/// </summary>
internal sealed class EditionServiceContainer
{
	internal static readonly FrozenSet<Type> SealedPdmTypes = FrozenSet.ToFrozenSet(
	[
		typeof( IPdmWorkflowService ),
		typeof( IPdmReadClient ),
		typeof( IOdooReadOnlyGateway ),
		typeof( IPdmSessionContext ),
		typeof( IPdmOperationLock ),
		typeof( IPdmEventStream ),
		typeof( ILocalFileWatcher ),
		typeof( ISettingsProvider ),
		typeof( IPdmPolicyGate ),
		typeof( IPdmCallContextAccessor ),
		typeof( IOperationCatalog ),
		typeof( ISettingsSchemaRegistry ),
	] );

	private enum RegistrationKind
	{
		SingletonSet,
		SingletonTryAdd,
		Transient,
	}

	private sealed record ServiceEntry(
		Type ServiceType,
		string OwnerModuleId,
		long Sequence,
		RegistrationKind Kind,
		Func<IEditionServiceProvider, object> Factory );

	private sealed record MultiServiceEntry(
		Type ServiceType,
		string OwnerModuleId,
		long Sequence,
		Func<IEditionServiceProvider, object> Factory );

	private sealed record DecoratorEntry(
		Type ServiceType,
		string OwnerModuleId,
		long Sequence,
		Func<object, IEditionServiceProvider, object> Decorator );

	private sealed record CachedInstance(
		string OwnerModuleId,
		object Instance );

	[ThreadStatic]
	private static List<Type>? s_resolutionStack;

	private readonly Lock _gate = new();
	private readonly Dictionary<Type, List<ServiceEntry>> _entries = [];
	private readonly Dictionary<Type, List<MultiServiceEntry>> _multiEntries = [];
	private readonly Dictionary<Type, List<DecoratorEntry>> _decorators = [];
	private readonly Dictionary<Type, CachedInstance> _singletons = [];
	private readonly Dictionary<long, CachedInstance> _multiSingletons = [];
	private readonly List<object> _disposalOrder = [];
	private readonly HashSet<object> _trackedDisposables = new( ReferenceEqualityComparer.Instance );
	private readonly HashSet<string> _inactiveModules = new( StringComparer.Ordinal );
	private long _nextSequence;

	public IOverridableUiServices CreateScopedRegistrar( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new ScopedUiServiceRegistrar( this, ownerModuleId.Trim() );
	}

	public void RegisterHostSingleton<TService>( TService instance ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( instance );
		EnsureNotSealed<TService>();
		lock( this._gate ) {
			Type serviceType = typeof( TService );
			this.AddEntryLocked( serviceType, "host", RegistrationKind.SingletonSet, _ => instance );
			this._singletons[ serviceType ] = new CachedInstance( "host", instance );
			this.TrackIfDisposableLocked( instance );
		}
	}

	public TService? ResolveOptional<TService>( IEditionServiceProvider provider ) where TService : class
	{
		Type serviceType = typeof( TService );
		ServiceEntry? winning;
		List<DecoratorEntry>? activeDecorators;

		lock( this._gate ) {
			winning = this.ResolveWinningEntryLocked( serviceType );
			if( winning is null ) {
				return null;
			}

			if( winning.Kind != RegistrationKind.Transient && this._singletons.TryGetValue( serviceType, out CachedInstance? cached ) ) {
				return ( TService )cached.Instance;
			}

			activeDecorators = this.GetActiveDecoratorsLocked( serviceType );
		}

		List<Type> stack = s_resolutionStack ??= [];
		if( stack.Contains( serviceType ) ) {
			string chain = string.Join( " -> ", stack.Select( static t => t.Name ).Append( serviceType.Name ) );
			throw new InvalidOperationException( $"Circular UI service dependency detected: {chain}." );
		}

		stack.Add( serviceType );
		try {
			object created = winning.Factory( provider )
				?? throw new InvalidOperationException( $"UI service factory for '{serviceType.FullName}' returned null." );

			if( activeDecorators is { Count: > 0 } ) {
				for( int i = 0; i < activeDecorators.Count; i++ ) {
					created = activeDecorators[ i ].Decorator( created, provider )
						?? throw new InvalidOperationException( $"UI service decorator for '{serviceType.FullName}' returned null." );
				}
			}

			if( winning.Kind == RegistrationKind.Transient ) {
				return ( TService )created;
			}

			lock( this._gate ) {
				if( this._singletons.TryGetValue( serviceType, out CachedInstance? raceWinner ) ) {
					return ( TService )raceWinner.Instance;
				}
				this._singletons[ serviceType ] = new CachedInstance( winning.OwnerModuleId, created );
				this.TrackIfDisposableLocked( created );
				return ( TService )created;
			}
		} finally {
			stack.RemoveAt( stack.Count - 1 );
		}
	}

	public IReadOnlyList<TService> ResolveAll<TService>( IEditionServiceProvider provider ) where TService : class
	{
		Type serviceType = typeof( TService );
		List<MultiServiceEntry>? entries;
		lock( this._gate ) {
			if( !this._multiEntries.TryGetValue( serviceType, out List<MultiServiceEntry>? list ) || list.Count == 0 ) {
				return [];
			}
			entries = list.Where( e => !this._inactiveModules.Contains( e.OwnerModuleId ) ).ToList();
		}

		if( entries.Count == 0 ) {
			return [];
		}

		List<TService> results = new( entries.Count );
		for( int i = 0; i < entries.Count; i++ ) {
			MultiServiceEntry entry = entries[ i ];
			object? cachedObj = null;
			lock( this._gate ) {
				if( this._multiSingletons.TryGetValue( entry.Sequence, out CachedInstance? cached ) ) {
					cachedObj = cached.Instance;
				}
			}

			if( cachedObj is TService existing ) {
				results.Add( existing );
				continue;
			}

			object created = entry.Factory( provider )
				?? throw new InvalidOperationException( $"Multi-registration factory for '{serviceType.FullName}' returned null." );

			lock( this._gate ) {
				if( this._multiSingletons.TryGetValue( entry.Sequence, out CachedInstance? race ) ) {
					created = race.Instance;
				} else {
					this._multiSingletons[ entry.Sequence ] = new CachedInstance( entry.OwnerModuleId, created );
					this.TrackIfDisposableLocked( created );
				}
			}
			results.Add( ( TService )created );
		}

		return results;
	}

	public async ValueTask SetModuleActiveAsync( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		List<object> toDispose = [];

		lock( this._gate ) {
			bool changed = isActive
				? this._inactiveModules.Remove( ownerModuleId )
				: this._inactiveModules.Add( ownerModuleId );
			if( !changed ) {
				return;
			}
			this.EvictCachedForOwnerLocked( ownerModuleId, toDispose );
		}

		await DisposeObjectsAsync( toDispose ).ConfigureAwait( false );
	}

	public async ValueTask RevokeOwnerAsync( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		List<object> toDispose = [];

		lock( this._gate ) {
			this._inactiveModules.Remove( ownerModuleId );
			this.EvictCachedForOwnerLocked( ownerModuleId, toDispose );

			foreach( List<ServiceEntry> list in this._entries.Values ) {
				list.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
			}
			foreach( List<MultiServiceEntry> list in this._multiEntries.Values ) {
				list.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
			}
			foreach( List<DecoratorEntry> list in this._decorators.Values ) {
				list.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
			}
		}

		await DisposeObjectsAsync( toDispose ).ConfigureAwait( false );
	}

	public async ValueTask DisposeAllAsync()
	{
		List<object> toDispose;
		lock( this._gate ) {
			toDispose = [ .. this._disposalOrder ];
			this._disposalOrder.Clear();
			this._trackedDisposables.Clear();
			this._singletons.Clear();
			this._multiSingletons.Clear();
		}

		toDispose.Reverse();
		await DisposeObjectsAsync( toDispose ).ConfigureAwait( false );
	}

	private void SetForOwner<TService>( string ownerModuleId, Func<IEditionServiceProvider, TService> factory ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( factory );
		EnsureNotSealed<TService>();
		lock( this._gate ) {
			this.AddEntryLocked( typeof( TService ), ownerModuleId, RegistrationKind.SingletonSet, sp => factory( sp ) );
		}
	}

	private void TryAddForOwner<TService>( string ownerModuleId, Func<IEditionServiceProvider, TService> factory ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( factory );
		EnsureNotSealed<TService>();
		lock( this._gate ) {
			this.AddEntryLocked( typeof( TService ), ownerModuleId, RegistrationKind.SingletonTryAdd, sp => factory( sp ) );
		}
	}

	private void AddMultiForOwner<TService>( string ownerModuleId, Func<IEditionServiceProvider, TService> factory ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( factory );
		EnsureNotSealed<TService>();
		lock( this._gate ) {
			Type serviceType = typeof( TService );
			if( !this._multiEntries.TryGetValue( serviceType, out List<MultiServiceEntry>? list ) ) {
				list = [];
				this._multiEntries[ serviceType ] = list;
			}
			list.Add( new MultiServiceEntry( serviceType, ownerModuleId, ++this._nextSequence, sp => factory( sp ) ) );
		}
	}

	private void AddTransientForOwner<TService>( string ownerModuleId, Func<IEditionServiceProvider, TService> factory ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( factory );
		EnsureNotSealed<TService>();
		lock( this._gate ) {
			this.AddEntryLocked( typeof( TService ), ownerModuleId, RegistrationKind.Transient, sp => factory( sp ) );
		}
	}

	private void DecorateForOwner<TService>( string ownerModuleId, Func<TService, IEditionServiceProvider, TService> decorator ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( decorator );
		EnsureNotSealed<TService>();
		lock( this._gate ) {
			Type serviceType = typeof( TService );
			if( !this._decorators.TryGetValue( serviceType, out List<DecoratorEntry>? list ) ) {
				list = [];
				this._decorators[ serviceType ] = list;
			}
			list.Add( new DecoratorEntry(
				serviceType,
				ownerModuleId,
				++this._nextSequence,
				( inner, sp ) => decorator( ( TService )inner, sp ) ) );
		}
	}

	private void AddEntryLocked( Type serviceType, string ownerModuleId, RegistrationKind kind, Func<IEditionServiceProvider, object> factory )
	{
		if( !this._entries.TryGetValue( serviceType, out List<ServiceEntry>? list ) ) {
			list = [];
			this._entries[ serviceType ] = list;
		}
		list.Add( new ServiceEntry( serviceType, ownerModuleId, ++this._nextSequence, kind, factory ) );
	}

	private ServiceEntry? ResolveWinningEntryLocked( Type serviceType )
	{
		if( !this._entries.TryGetValue( serviceType, out List<ServiceEntry>? list ) || list.Count == 0 ) {
			return null;
		}

		ServiceEntry? winner = null;
		for( int i = 0; i < list.Count; i++ ) {
			ServiceEntry candidate = list[ i ];
			if( this._inactiveModules.Contains( candidate.OwnerModuleId ) ) {
				continue;
			}
			if( candidate.Kind == RegistrationKind.SingletonTryAdd ) {
				winner ??= candidate;
			} else {
				winner = candidate;
			}
		}
		return winner;
	}

	private List<DecoratorEntry>? GetActiveDecoratorsLocked( Type serviceType )
	{
		if( !this._decorators.TryGetValue( serviceType, out List<DecoratorEntry>? list ) || list.Count == 0 ) {
			return null;
		}
		List<DecoratorEntry> active = [];
		for( int i = 0; i < list.Count; i++ ) {
			if( !this._inactiveModules.Contains( list[ i ].OwnerModuleId ) ) {
				active.Add( list[ i ] );
			}
		}
		return active;
	}

	private void EvictCachedForOwnerLocked( string ownerModuleId, List<object> toDispose )
	{
		HashSet<Type> affectedTypes = [];
		foreach( KeyValuePair<Type, List<ServiceEntry>> kv in this._entries ) {
			if( kv.Value.Any( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) ) {
				affectedTypes.Add( kv.Key );
			}
		}
		foreach( KeyValuePair<Type, List<DecoratorEntry>> kv in this._decorators ) {
			if( kv.Value.Any( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) ) {
				affectedTypes.Add( kv.Key );
			}
		}

		foreach( Type serviceType in affectedTypes ) {
			if( this._singletons.Remove( serviceType, out CachedInstance? cached ) ) {
				if( this._trackedDisposables.Remove( cached.Instance ) ) {
					this._disposalOrder.Remove( cached.Instance );
					toDispose.Add( cached.Instance );
				}
			}
		}

		List<long> multiToRemove = [];
		foreach( KeyValuePair<long, CachedInstance> kv in this._multiSingletons ) {
			if( string.Equals( kv.Value.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) ) {
				multiToRemove.Add( kv.Key );
				if( this._trackedDisposables.Remove( kv.Value.Instance ) ) {
					this._disposalOrder.Remove( kv.Value.Instance );
					toDispose.Add( kv.Value.Instance );
				}
			}
		}
		for( int i = 0; i < multiToRemove.Count; i++ ) {
			this._multiSingletons.Remove( multiToRemove[ i ] );
		}
	}

	private void TrackIfDisposableLocked( object instance )
	{
		if( instance is ( IDisposable or IAsyncDisposable ) && this._trackedDisposables.Add( instance ) ) {
			this._disposalOrder.Add( instance );
		}
	}

	private static async ValueTask DisposeObjectsAsync( List<object> objects )
	{
		for( int i = 0; i < objects.Count; i++ ) {
			object obj = objects[ i ];
			try {
				if( obj is IAsyncDisposable asyncDisposable ) {
					await asyncDisposable.DisposeAsync().ConfigureAwait( false );
				} else if( obj is IDisposable disposable ) {
					disposable.Dispose();
				}
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( EditionServiceContainer ), $"Disposing service '{obj.GetType().Name}' failed: {ex.Message}", ex );
			}
		}
	}

	private static void EnsureNotSealed<TService>()
	{
		if( SealedPdmTypes.Contains( typeof( TService ) ) ) {
			throw new InvalidOperationException(
				$"Service '{typeof( TService ).Name}' is a sealed PDM contract and cannot be overridden by an edition module." );
		}
	}

	private sealed class ScopedUiServiceRegistrar( EditionServiceContainer owner, string ownerModuleId ) : IOverridableUiServices
	{
		public void Set<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class
		{
			owner.SetForOwner( ownerModuleId, factory );
		}

		public void TryAdd<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class
		{
			owner.TryAddForOwner( ownerModuleId, factory );
		}

		public void Add<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class
		{
			owner.AddMultiForOwner( ownerModuleId, factory );
		}

		public void AddTransient<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class
		{
			owner.AddTransientForOwner( ownerModuleId, factory );
		}

		public void Decorate<TService>( Func<TService, IEditionServiceProvider, TService> decorator ) where TService : class
		{
			owner.DecorateForOwner( ownerModuleId, decorator );
		}
	}
}

/// <summary>Concrete <see cref="IEditionServiceProvider"/> wired by <see cref="HackAppHostBuilder"/>.</summary>
internal sealed class EditionServiceProvider(
	ISealedPdmServices pdm,
	IUiSlotReader slots,
	IWindowPresetProvider windowPresets,
	IPluginManager plugins,
	ICommandDispatcher commands,
	IShortcutReader shortcuts,
	IUiEventBus events,
	IEntryColumnReader entryColumns,
	IEntryFilterPipeline entryFilters,
	IFolderFilterPipeline folderFilters,
	IEntryRowEnricherPipeline entryEnrichers,
	IFileStatusDescriptorRegistry fileStatuses,
	IFileOpenHandlerRegistry fileOpenHandlers,
	IInspectorTabReader inspectorTabs,
	ISearchFilterRegistry searchFilters,
	IChangeBucketClassifierRegistry changeClassifiers,
	ILifecycleHookRegistry lifecycleHooks,
	IAutomationCommandRegistry automationCommands,
	EditionServiceContainer container,
	UiComponentRegistry componentRegistry,
	PageActivator pageActivator,
	PreviewRendererRegistry previewRendererRegistry,
	ResourceRegistry resourceRegistry,
	AssetRegistry assetRegistry,
	FontRegistry fontRegistry ) : IEditionServiceProvider
{
	public ISealedPdmServices Pdm { get; } = pdm;
	public IUiSlotReader Slots { get; } = slots;
	public IWindowPresetProvider WindowPresets { get; } = windowPresets;
	public IPluginManager Plugins { get; } = plugins;
	public ICommandDispatcher Commands { get; } = commands;
	public IShortcutReader Shortcuts { get; } = shortcuts;
	public IUiEventBus Events { get; } = events;
	public IEntryColumnReader EntryColumns { get; } = entryColumns;
	public IEntryFilterPipeline EntryFilters { get; } = entryFilters;
	public IFolderFilterPipeline FolderFilters { get; } = folderFilters;
	public IEntryRowEnricherPipeline EntryEnrichers { get; } = entryEnrichers;
	public IFileStatusDescriptorRegistry FileStatuses { get; } = fileStatuses;
	public IFileOpenHandlerRegistry FileOpenHandlers { get; } = fileOpenHandlers;
	public IInspectorTabReader InspectorTabs { get; } = inspectorTabs;
	public ISearchFilterRegistry SearchFilters { get; } = searchFilters;
	public IChangeBucketClassifierRegistry ChangeClassifiers { get; } = changeClassifiers;
	public ILifecycleHookRegistry LifecycleHooks { get; } = lifecycleHooks;
	public IAutomationCommandRegistry AutomationCommands { get; } = automationCommands;

	public IEditionServiceProvider CreateScopedProvider( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new ScopedEditionServiceProvider(
			this,
			componentRegistry.CreateScoped( ownerModuleId ),
			pageActivator.CreateScoped( ownerModuleId ),
			previewRendererRegistry.CreateScoped( ownerModuleId ),
			resourceRegistry.CreateScoped( ownerModuleId ),
			assetRegistry.CreateScoped( ownerModuleId ),
			fontRegistry.CreateScoped( ownerModuleId ) );
	}

	public TService GetRequired<TService>() where TService : class
	{
		return this.GetOptional<TService>()
			?? throw new InvalidOperationException( $"No UI service registered for '{typeof( TService ).FullName}'." );
	}

	public TService? GetOptional<TService>() where TService : class
	{
		return container.ResolveOptional<TService>( this );
	}

	public IReadOnlyList<TService> GetAll<TService>() where TService : class
	{
		return container.ResolveAll<TService>( this );
	}

	/// <summary>
	/// Module-scoped provider passed to <see cref="IFeatureModule.StartAsync"/> and <see cref="IFeatureModule.OnShellReadyAsync"/>
	/// so registrations into UI contract registries are automatically scope-stamped to the owning module.
	/// </summary>
	private sealed class ScopedEditionServiceProvider(
		EditionServiceProvider root,
		IUiComponentRegistry components,
		IPageActivator pages,
		IPreviewRendererRegistry previewRenderers,
		IResourceRegistry resources,
		IAssetRegistry assets,
		IFontRegistry fonts ) : IEditionServiceProvider
	{
		public ISealedPdmServices Pdm => root.Pdm;
		public IUiSlotReader Slots => root.Slots;
		public IWindowPresetProvider WindowPresets => root.WindowPresets;
		public IPluginManager Plugins => root.Plugins;
		public ICommandDispatcher Commands => root.Commands;
		public IShortcutReader Shortcuts => root.Shortcuts;
		public IUiEventBus Events => root.Events;
		public IEntryColumnReader EntryColumns => root.EntryColumns;
		public IEntryFilterPipeline EntryFilters => root.EntryFilters;
		public IFolderFilterPipeline FolderFilters => root.FolderFilters;
		public IEntryRowEnricherPipeline EntryEnrichers => root.EntryEnrichers;
		public IFileStatusDescriptorRegistry FileStatuses => root.FileStatuses;
		public IFileOpenHandlerRegistry FileOpenHandlers => root.FileOpenHandlers;
		public IInspectorTabReader InspectorTabs => root.InspectorTabs;
		public ISearchFilterRegistry SearchFilters => root.SearchFilters;
		public IChangeBucketClassifierRegistry ChangeClassifiers => root.ChangeClassifiers;
		public ILifecycleHookRegistry LifecycleHooks => root.LifecycleHooks;
		public IAutomationCommandRegistry AutomationCommands => root.AutomationCommands;

		public TService GetRequired<TService>() where TService : class
		{
			return this.GetOptional<TService>()
				?? throw new InvalidOperationException( $"No UI service registered for '{typeof( TService ).FullName}'." );
		}

		public TService? GetOptional<TService>() where TService : class
		{
			Type target = typeof( TService );
			if( target == typeof( IUiComponentRegistry ) ) {
				return ( TService )components;
			}
			if( target == typeof( IPageActivator ) ) {
				return ( TService )pages;
			}
			if( target == typeof( IPreviewRendererRegistry ) ) {
				return ( TService )previewRenderers;
			}
			if( target == typeof( IResourceRegistry ) ) {
				return ( TService )resources;
			}
			if( target == typeof( IAssetRegistry ) || target == typeof( IIconRegistry ) ) {
				return ( TService )assets;
			}
			if( target == typeof( IFontRegistry ) ) {
				return ( TService )fonts;
			}
			return root.GetOptional<TService>();
		}

		public IReadOnlyList<TService> GetAll<TService>() where TService : class
		{
			return root.GetAll<TService>();
		}
	}
}

internal sealed class ScopedEditionServices(
	ISealedPdmServices pdm,
	IOverridableUiServices ui,
	IUiSlotRegistry slots,
	IWindowPresetRegistry windowPresets,
	IPdmWorkflowInterceptorRegistry coreWorkflowInterceptors,
	IPdmReadInterceptorRegistry coreReadInterceptors,
	IPdmPolicyEvaluatorRegistry corePolicyEvaluators,
	IExtensibleOperationCatalog coreOperationCatalog,
	IDocumentParserRegistry coreDocumentParsers,
	IWatcherNoiseFilterRegistry coreWatcherNoiseFilters,
	IPreviewValidatorRegistry corePreviewValidators,
	ICommandRegistry commands,
	IShortcutRegistry shortcuts,
	IUiEventBus events,
	IEntryColumnRegistry entryColumns,
	IEntryFilterPipeline entryFilters,
	IFolderFilterPipeline folderFilters,
	IEntryRowEnricherPipeline entryEnrichers,
	IFileStatusDescriptorRegistry fileStatuses,
	IFileOpenHandlerRegistry fileOpenHandlers,
	IInspectorTabRegistry inspectorTabs,
	ISearchFilterRegistry searchFilters,
	IChangeBucketClassifierRegistry changeClassifiers,
	ILifecycleHookRegistry lifecycleHooks,
	IAutomationCommandRegistry automationCommands ) : IEditionServices
{
	public ISealedPdmServices Pdm { get; } = pdm;
	public IOverridableUiServices Ui { get; } = ui;
	public IUiSlotRegistry Slots { get; } = slots;
	public IWindowPresetRegistry WindowPresets { get; } = windowPresets;
	public IPdmWorkflowInterceptorRegistry CoreWorkflowInterceptors { get; } = coreWorkflowInterceptors;
	public IPdmReadInterceptorRegistry CoreReadInterceptors { get; } = coreReadInterceptors;
	public IPdmPolicyEvaluatorRegistry CorePolicyEvaluators { get; } = corePolicyEvaluators;
	public IExtensibleOperationCatalog CoreOperationCatalog { get; } = coreOperationCatalog;
	public IDocumentParserRegistry CoreDocumentParsers { get; } = coreDocumentParsers;
	public IWatcherNoiseFilterRegistry CoreWatcherNoiseFilters { get; } = coreWatcherNoiseFilters;
	public IPreviewValidatorRegistry CorePreviewValidators { get; } = corePreviewValidators;
	public ICommandRegistry Commands { get; } = commands;
	public IShortcutRegistry Shortcuts { get; } = shortcuts;
	public IUiEventBus Events { get; } = events;
	public IEntryColumnRegistry EntryColumns { get; } = entryColumns;
	public IEntryFilterPipeline EntryFilters { get; } = entryFilters;
	public IFolderFilterPipeline FolderFilters { get; } = folderFilters;
	public IEntryRowEnricherPipeline EntryEnrichers { get; } = entryEnrichers;
	public IFileStatusDescriptorRegistry FileStatuses { get; } = fileStatuses;
	public IFileOpenHandlerRegistry FileOpenHandlers { get; } = fileOpenHandlers;
	public IInspectorTabRegistry InspectorTabs { get; } = inspectorTabs;
	public ISearchFilterRegistry SearchFilters { get; } = searchFilters;
	public IChangeBucketClassifierRegistry ChangeClassifiers { get; } = changeClassifiers;
	public ILifecycleHookRegistry LifecycleHooks { get; } = lifecycleHooks;
	public IAutomationCommandRegistry AutomationCommands { get; } = automationCommands;
}