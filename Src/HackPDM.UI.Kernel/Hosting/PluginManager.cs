using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.Slots;
using HackPDM.Storage;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Orchestrates 4-phase <see cref="IFeatureModule"/> lifecycle (<c>RegisterSchema</c>, <c>Configure</c>,
/// <c>StartAsync</c>, <c>OnShellReadyAsync</c>), per-module transactional scopes with atomic rollback,
/// runtime disable/enable/revocation, and deterministic reverse-topological shutdown.
/// </summary>
internal sealed class PluginManager : IPluginManager
{
	private sealed class ModuleRecord(
		IFeatureModule module,
		int topologicalRank,
		IReadOnlySet<string> declaredDependencies,
		PluginRegistrationScope scope )
	{
		public IFeatureModule Module { get; } = module;
		public PluginManifest Manifest => this.Module.Manifest;
		public int TopologicalRank { get; } = topologicalRank;
		public IReadOnlySet<string> DeclaredDependencies { get; } = declaredDependencies;
		public PluginRegistrationScope Scope { get; set; } = scope;
		public PluginLoadState State { get; set; } = PluginLoadState.Registered;
		public string? LastError { get; set; }

		public PluginStatusSnapshot ToSnapshot()
		{
			return new PluginStatusSnapshot( this.Manifest, this.State, this.LastError );
		}
	}

	private readonly Lock _gate = new();
	private readonly List<ModuleRecord> _ordered = [];
	private readonly Dictionary<string, ModuleRecord> _byId = new( StringComparer.OrdinalIgnoreCase );
	private readonly List<PluginDiagnostic> _diagnostics = [];
	private readonly List<Task> _pendingRollbacks = [];

	private readonly SealedPdmServices _pdm;
	private readonly ContributionSlotStore _slots;
	private readonly WindowPresetRegistry _windowPresets;
	private readonly CommandRegistry _commands;
	private readonly ShortcutRegistry _shortcuts;
	private readonly UiEventBus _events;
	private readonly EntryColumnRegistry _entryColumns;
	private readonly EntryFilterPipeline _entryFilters;
	private readonly FolderFilterPipeline _folderFilters;
	private readonly EntryRowEnricherPipeline _entryEnrichers;
	private readonly FileStatusDescriptorRegistry _fileStatuses;
	private readonly FileOpenHandlerRegistry _fileOpenHandlers;
	private readonly InspectorTabRegistry _inspectorTabs;
	private readonly SearchFilterRegistry _searchFilters;
	private readonly ChangeBucketClassifierRegistry _changeClassifiers;
	private readonly LifecycleHookRegistry _lifecycleHooks;
	private readonly AutomationCommandRegistry _automationCommands;
	private readonly EditionServiceContainer _container;
	private readonly UiComponentRegistry _components;
	private readonly PageActivator _pages;
	private readonly PreviewRendererRegistry _previewRenderers;
	private readonly ResourceRegistry _resources;
	private readonly AssetRegistry _assets;
	private readonly FontRegistry _fonts;

	private EditionServiceProvider? _provider;
	private Task? _shutdownTask;
	private int _started;
	private int _shellReady;
	private int _shutdownStarted;

	public PluginManager(
		IReadOnlyList<IFeatureModule> orderedModules,
		IReadOnlyDictionary<string, PluginRegistrationScope> initialScopes,
		IReadOnlyDictionary<string, Exception> phaseZeroFailures,
		SealedPdmServices pdm,
		ContributionSlotStore slots,
		WindowPresetRegistry windowPresets,
		CommandRegistry commands,
		ShortcutRegistry shortcuts,
		UiEventBus events,
		EntryColumnRegistry entryColumns,
		EntryFilterPipeline entryFilters,
		FolderFilterPipeline folderFilters,
		EntryRowEnricherPipeline entryEnrichers,
		FileStatusDescriptorRegistry fileStatuses,
		FileOpenHandlerRegistry fileOpenHandlers,
		InspectorTabRegistry inspectorTabs,
		SearchFilterRegistry searchFilters,
		ChangeBucketClassifierRegistry changeClassifiers,
		LifecycleHookRegistry lifecycleHooks,
		AutomationCommandRegistry automationCommands,
		EditionServiceContainer container,
		UiComponentRegistry components,
		PageActivator pages,
		PreviewRendererRegistry previewRenderers,
		ResourceRegistry resources,
		AssetRegistry assets,
		FontRegistry fonts,
		IReadOnlyList<Task>? initialPendingRollbacks = null )
	{
		ArgumentNullException.ThrowIfNull( orderedModules );
		ArgumentNullException.ThrowIfNull( initialScopes );
		ArgumentNullException.ThrowIfNull( phaseZeroFailures );

		this._pdm = pdm;
		this._slots = slots;
		this._windowPresets = windowPresets;
		this._commands = commands;
		this._shortcuts = shortcuts;
		this._events = events;
		this._entryColumns = entryColumns;
		this._entryFilters = entryFilters;
		this._folderFilters = folderFilters;
		this._entryEnrichers = entryEnrichers;
		this._fileStatuses = fileStatuses;
		this._fileOpenHandlers = fileOpenHandlers;
		this._inspectorTabs = inspectorTabs;
		this._searchFilters = searchFilters;
		this._changeClassifiers = changeClassifiers;
		this._lifecycleHooks = lifecycleHooks;
		this._automationCommands = automationCommands;
		this._container = container;
		this._components = components;
		this._pages = pages;
		this._previewRenderers = previewRenderers;
		this._resources = resources;
		this._assets = assets;
		this._fonts = fonts;
		if( initialPendingRollbacks is { Count: > 0 } ) {
			this._pendingRollbacks.AddRange( initialPendingRollbacks );
		}

		for( int i = 0; i < orderedModules.Count; i++ ) {
			IFeatureModule module = orderedModules[ i ];
			IReadOnlySet<string> deps = PluginModuleOrderResolver.GetDeclaredDependencySet( module );
			PluginRegistrationScope scope = initialScopes.TryGetValue( module.Manifest.Id, out PluginRegistrationScope? existingScope )
				? existingScope
				: new PluginRegistrationScope( module.Manifest.Id );
			ModuleRecord record = new( module, i, deps, scope );
			if( phaseZeroFailures.TryGetValue( module.Manifest.Id, out Exception? phaseZeroEx ) ) {
				record.State = PluginLoadState.Faulted;
				record.LastError = phaseZeroEx.Message;
				this._diagnostics.Add( new PluginDiagnostic(
					module.Manifest.Id,
					"RegisterSchema",
					"Error",
					phaseZeroEx.Message,
					phaseZeroEx ) );
			}
			this._ordered.Add( record );
			this._byId[ record.Manifest.Id ] = record;
		}
	}

	public event Action<PluginStatusSnapshot>? ModuleStateChanged;

	internal void AttachProvider( EditionServiceProvider provider )
	{
		this._provider = provider;
	}

	public IReadOnlyList<PluginStatusSnapshot> GetModules()
	{
		lock( this._gate ) {
			return [ .. this._ordered.Select( static m => m.ToSnapshot() ) ];
		}
	}

	public PluginStatusSnapshot? GetModule( string moduleId )
	{
		if( string.IsNullOrWhiteSpace( moduleId ) ) {
			return null;
		}
		lock( this._gate ) {
			return this._byId.TryGetValue( moduleId.Trim(), out ModuleRecord? record )
				? record.ToSnapshot()
				: null;
		}
	}

	public IReadOnlyList<PluginDiagnostic> GetDiagnostics( string? moduleId = null )
	{
		lock( this._gate ) {
			if( string.IsNullOrWhiteSpace( moduleId ) ) {
				return [ .. this._diagnostics ];
			}
			string filter = moduleId.Trim();
			return [ .. this._diagnostics.Where( d => string.Equals( d.ModuleId, filter, StringComparison.OrdinalIgnoreCase ) ) ];
		}
	}

	internal async Task RunRegisterSchemaAsync()
	{
		for( int i = 0; i < this._ordered.Count; i++ ) {
			ModuleRecord record = this._ordered[ i ];
			string id = record.Manifest.Id;
			try {
				IWindowPresetRegistry scopedPresets = this._windowPresets.CreateScopedRegistry( id );
				ScopedSchemaRegistry schemaRegistry = new( this._pdm.SettingsSchemasRegistry, scopedPresets, record.Scope );
				record.Module.RegisterSchema( schemaRegistry );
			} catch( Exception ex ) {
				await this.RollbackAsync( record, "RegisterSchema", ex ).ConfigureAwait( false );
				if( record.Manifest.IsBuiltIn ) {
					throw;
				}
			}
		}
	}

	internal void RunConfigure()
	{
		using IDisposable batch = this._slots.BeginBatch();
		for( int i = 0; i < this._ordered.Count; i++ ) {
			ModuleRecord record = this._ordered[ i ];
			if( record.State == PluginLoadState.Faulted ) {
				continue;
			}

			string id = record.Manifest.Id;
			try {
				IUiSlotRegistry scopedSlots = this._slots.CreateScopedRegistry(
					id, record.TopologicalRank, record.DeclaredDependencies );
				ScopedEditionServices scopedServices = new(
					pdm: this._pdm,
					ui: this._container.CreateScopedRegistrar( id ),
					slots: scopedSlots,
					windowPresets: this._windowPresets.CreateScopedRegistry( id ),
					coreWorkflowInterceptors: new ScopedWorkflowInterceptorRegistry( this._pdm.WorkflowInterceptors, record.Scope ),
					coreReadInterceptors: new ScopedReadInterceptorRegistry( this._pdm.ReadInterceptors, record.Scope ),
					corePolicyEvaluators: new ScopedPolicyEvaluatorRegistry( this._pdm.PolicyEvaluators, record.Scope ),
					coreOperationCatalog: new ScopedExtensibleOperationCatalog( this._pdm.ExtensibleOperationCatalog, record.Scope ),
					coreDocumentParsers: new ScopedDocumentParserRegistry( this._pdm.DocumentParsers, record.Scope ),
					coreWatcherNoiseFilters: new ScopedWatcherNoiseFilterRegistry( this._pdm.WatcherNoiseFilters, record.Scope ),
					corePreviewValidators: new ScopedPreviewValidatorRegistry( this._pdm.PreviewValidators, record.Scope ),
					commands: this._commands.CreateScopedRegistry( id ),
					shortcuts: this._shortcuts.CreateScopedRegistry( id ),
					events: this._events.CreateScopedBus( id ),
					entryColumns: this._entryColumns.CreateScoped( scopedSlots ),
					entryFilters: this._entryFilters.CreateScoped( id ),
					folderFilters: this._folderFilters.CreateScoped( id ),
					entryEnrichers: this._entryEnrichers.CreateScoped( id ),
					fileStatuses: this._fileStatuses.CreateScoped( id ),
					fileOpenHandlers: this._fileOpenHandlers.CreateScoped( id ),
					inspectorTabs: this._inspectorTabs.CreateScoped( scopedSlots ),
					searchFilters: this._searchFilters.CreateScoped( id ),
					changeClassifiers: this._changeClassifiers.CreateScoped( id ),
					lifecycleHooks: this._lifecycleHooks.CreateScoped( id ),
					automationCommands: this._automationCommands.CreateScoped( id ) );

				record.Module.Configure( scopedServices );
				this.SetState( record, PluginLoadState.Configured, error: null );
			} catch( Exception ex ) {
				this.RollbackConfigurePhase( record, ex );
				if( record.Manifest.IsBuiltIn ) {
					throw;
				}
			}
		}
	}

	internal async Task StartAllAsync( CancellationToken ct = default )
	{
		if( Interlocked.Exchange( ref this._started, 1 ) != 0 ) {
			return;
		}
		await this.FlushPendingRollbacksAsync( ct );
		EditionServiceProvider provider = this.RequireProvider();

		for( int i = 0; i < this._ordered.Count; i++ ) {
			ModuleRecord record = this._ordered[ i ];
			if( record.State != PluginLoadState.Configured ) {
				continue;
			}

			try {
				IEditionServiceProvider scopedProvider = provider.CreateScopedProvider( record.Manifest.Id );
				await record.Module.StartAsync( scopedProvider, ct );
				this.SetState( record, PluginLoadState.Active, error: null );
			} catch( Exception ex ) {
				await this.RollbackAsync( record, "StartAsync", ex );
				if( record.Manifest.IsBuiltIn ) {
					throw;
				}
			}
		}
	}

	internal async Task NotifyShellReadyAsync( CancellationToken ct = default )
	{
		if( Interlocked.Exchange( ref this._shellReady, 1 ) != 0 ) {
			return;
		}
		EditionServiceProvider provider = this.RequireProvider();

		for( int i = 0; i < this._ordered.Count; i++ ) {
			ModuleRecord record = this._ordered[ i ];
			if( record.State != PluginLoadState.Active ) {
				continue;
			}

			try {
				IEditionServiceProvider scopedProvider = provider.CreateScopedProvider( record.Manifest.Id );
				await record.Module.OnShellReadyAsync( scopedProvider, ct );
			} catch( Exception ex ) {
				this.RecordDiagnostic( record.Manifest.Id, "OnShellReadyAsync", "Error", ex.Message, ex );
				HackLogger.Warn( nameof( PluginManager ), $"Module '{record.Manifest.Id}' failed OnShellReadyAsync: {ex.Message}", ex );
				if( record.Manifest.IsBuiltIn ) {
					throw;
				}
			}
		}
	}

	public async Task<bool> DisableAsync( string moduleId, bool cascade = false, CancellationToken ct = default )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( moduleId );
		ModuleRecord? record = this.FindRecord( moduleId );
		if( record is null ) {
			return false;
		}
		if( record.Manifest.IsBuiltIn ) {
			throw new InvalidOperationException( $"Cannot disable built-in module '{record.Manifest.Id}'." );
		}
		if( record.State is not ( PluginLoadState.Active or PluginLoadState.Configured ) ) {
			return false;
		}

		await this.HandleReverseDependentsAsync( record.Manifest.Id, cascade, isRevoke: false, ct );

		try {
			await record.Module.StopAsync( ct );
		} catch( Exception ex ) {
			this.RecordDiagnostic( record.Manifest.Id, "StopAsync", "Warning", ex.Message, ex );
			HackLogger.Warn( nameof( PluginManager ), $"Module '{record.Manifest.Id}' threw during StopAsync: {ex.Message}", ex );
		}

		await this.SetModuleActiveAcrossRegistriesAsync( record.Manifest.Id, isActive: false );
		this.SetState( record, PluginLoadState.Disabled, error: null );
		return true;
	}

	public async Task<bool> EnableAsync( string moduleId, CancellationToken ct = default )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( moduleId );
		ModuleRecord? record = this.FindRecord( moduleId );
		if( record is null || record.State != PluginLoadState.Disabled ) {
			return false;
		}

		this.EnsureRequiredDependenciesActive( record );
		await this.SetModuleActiveAcrossRegistriesAsync( record.Manifest.Id, isActive: true );

		EditionServiceProvider provider = this.RequireProvider();
		IEditionServiceProvider scopedProvider = provider.CreateScopedProvider( record.Manifest.Id );
		try {
			await record.Module.StartAsync( scopedProvider, ct );
			this.SetState( record, PluginLoadState.Active, error: null );
			if( Volatile.Read( ref this._shellReady ) != 0 ) {
				await record.Module.OnShellReadyAsync( scopedProvider, ct );
			}
			return true;
		} catch( Exception ex ) {
			await this.SetModuleActiveAcrossRegistriesAsync( record.Manifest.Id, isActive: false );
			this.RecordDiagnostic( record.Manifest.Id, "EnableAsync", "Error", ex.Message, ex );
			this.SetState( record, PluginLoadState.Faulted, ex.Message );
			return false;
		}
	}

	public async Task<bool> RevokeAsync( string moduleId, bool cascade = false, CancellationToken ct = default )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( moduleId );
		ModuleRecord? record = this.FindRecord( moduleId );
		if( record is null ) {
			return false;
		}
		if( record.Manifest.IsBuiltIn ) {
			throw new InvalidOperationException( $"Cannot revoke built-in module '{record.Manifest.Id}'." );
		}
		if( record.State is PluginLoadState.Disposed or PluginLoadState.DisabledPendingRestart ) {
			return false;
		}

		await this.HandleReverseDependentsAsync( record.Manifest.Id, cascade, isRevoke: true, ct );

		try {
			await record.Module.StopAsync( ct );
		} catch( Exception ex ) {
			this.RecordDiagnostic( record.Manifest.Id, "StopAsync", "Warning", ex.Message, ex );
		}

		try {
			await record.Module.DisposeAsync();
		} catch( Exception ex ) {
			this.RecordDiagnostic( record.Manifest.Id, "DisposeAsync", "Warning", ex.Message, ex );
		}

		await this.RevokeOwnerAcrossRegistriesAsync( record );

		PluginLoadState finalState = record.Manifest.Capabilities.HasFlag( PluginCapability.UiCustomComponents )
			? PluginLoadState.DisabledPendingRestart
			: PluginLoadState.Disposed;
		this.SetState( record, finalState, error: null );
		return true;
	}

	internal async Task<bool> RequestShutdownApprovalAsync( CancellationToken ct = default )
	{
		IReadOnlyList<IAppLifecycleHook> hooks = this._lifecycleHooks.GetAppHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			IAppLifecycleHook hook = hooks[ i ];
			try {
				if( !await hook.OnBeforeShutdownAsync( ct ) ) {
					return false;
				}
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PluginManager ), $"App lifecycle hook '{hook.HookId}' failed before shutdown: {ex.Message}", ex );
			}
		}
		return true;
	}

	public async Task ShutdownAsync( CancellationToken ct = default )
	{
		Task? shutdownTask;
		lock( this._gate ) {
			shutdownTask = this._shutdownTask;
			if( shutdownTask is null ) {
				ct.ThrowIfCancellationRequested();
				shutdownTask = Interlocked.Exchange( ref this._shutdownStarted, 1 ) != 0
					? Task.CompletedTask
					: this.ShutdownCoreAsync( CancellationToken.None );
				this._shutdownTask = shutdownTask;
			}
		}

		await shutdownTask.WaitAsync( ct ).ConfigureAwait( false );
	}

	private async Task ShutdownCoreAsync( CancellationToken ct )
	{
		await this.FlushPendingRollbacksAsync( ct ).ConfigureAwait( false );

		IReadOnlyList<IAppLifecycleHook> hooks = this._lifecycleHooks.GetAppHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				await hooks[ i ].OnShuttingDownAsync( ct ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PluginManager ), $"App shutdown hook '{hooks[ i ].HookId}' failed: {ex.Message}", ex );
			}
		}

		IUiConfigStore? configStore = this._provider?.GetOptional<IUiConfigStore>();

		// Stop and dispose modules in reverse topological order.
		for( int i = this._ordered.Count - 1; i >= 0; i-- ) {
			ModuleRecord record = this._ordered[ i ];
			if( record.State is PluginLoadState.Disposed or PluginLoadState.Faulted ) {
				continue;
			}
			try {
				await record.Module.StopAsync( ct ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PluginManager ), $"Module '{record.Manifest.Id}' StopAsync failed: {ex.Message}", ex );
			}
			try {
				await record.Module.DisposeAsync().ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PluginManager ), $"Module '{record.Manifest.Id}' DisposeAsync failed: {ex.Message}", ex );
			}
			this.SetState( record, PluginLoadState.Disposed, error: null );
		}

		if( configStore is not null ) {
			try {
				await configStore.FlushAsync( ct ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PluginManager ), $"Could not flush UI config during shutdown: {ex.Message}", ex );
			}
		}

		await this._container.DisposeAllAsync().ConfigureAwait( false );

		for( int i = this._ordered.Count - 1; i >= 0; i-- ) {
			try {
				await this._ordered[ i ].Scope.RevokeAllAsync().ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Debug( nameof( PluginManager ), $"Scope revocation during shutdown for '{this._ordered[ i ].Manifest.Id}': {ex.Message}", ex );
			}
		}

		try {
			await AppSettingsStore.DisposeAsync().ConfigureAwait( false );
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( PluginManager ), $"Settings backend disposal during shutdown failed: {ex.Message}", ex );
		}

		this._pdm.Dispose();

		try {
			await HackLogger.FlushAsync().ConfigureAwait( false );
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( PluginManager ), $"Logger flush during shutdown: {ex.Message}", ex );
		}
	}

	/// <summary>Best-effort synchronous resource disposal invoked during fatal crash termination.</summary>
	internal void ShutdownSyncOnCrash()
	{
		if( Interlocked.Exchange( ref this._shutdownStarted, 1 ) != 0 ) {
			return;
		}
		this._pdm.Dispose();
	}

	private async Task HandleReverseDependentsAsync( string moduleId, bool cascade, bool isRevoke, CancellationToken ct )
	{
		IReadOnlyList<string> reverseDependents = this.GetActiveReverseDependents( moduleId );
		if( reverseDependents.Count == 0 ) {
			return;
		}
		if( !cascade ) {
			string verb = isRevoke ? "revoke" : "disable";
			throw new InvalidOperationException(
				$"Cannot {verb} module '{moduleId}' because active modules depend on it: {string.Join( ", ", reverseDependents )}." );
		}

		for( int i = reverseDependents.Count - 1; i >= 0; i-- ) {
			if( isRevoke ) {
				_ = await this.RevokeAsync( reverseDependents[ i ], cascade: true, ct );
			} else {
				_ = await this.DisableAsync( reverseDependents[ i ], cascade: true, ct );
			}
		}
	}

	private IReadOnlyList<string> GetActiveReverseDependents( string moduleId )
	{
		lock( this._gate ) {
			List<IFeatureModule> allModules = new( this._ordered.Count );
			HashSet<string> activeIds = new( StringComparer.OrdinalIgnoreCase );
			for( int i = 0; i < this._ordered.Count; i++ ) {
				ModuleRecord rec = this._ordered[ i ];
				allModules.Add( rec.Module );
				if( rec.State is PluginLoadState.Active or PluginLoadState.Configured ) {
					activeIds.Add( rec.Manifest.Id );
				}
			}
			return PluginModuleOrderResolver.GetActiveReverseDependents( moduleId, allModules, activeIds );
		}
	}

	private void EnsureRequiredDependenciesActive( ModuleRecord record )
	{
		if( record.Manifest.Dependencies is null ) {
			return;
		}
		lock( this._gate ) {
			for( int i = 0; i < record.Manifest.Dependencies.Count; i++ ) {
				PluginDependency dep = record.Manifest.Dependencies[ i ];
				if( dep.Optional ) {
					continue;
				}
				if( !this._byId.TryGetValue( dep.ModuleId, out ModuleRecord? target )
					|| target.State is not ( PluginLoadState.Active or PluginLoadState.Configured ) ) {
					throw new InvalidOperationException(
						$"Cannot enable module '{record.Manifest.Id}' because required dependency '{dep.ModuleId}' is not active." );
				}
			}
		}
	}

	private async Task SetModuleActiveAcrossRegistriesAsync( string moduleId, bool isActive )
	{
		using( this._slots.BeginBatch() ) {
			this._slots.SetModuleActive( moduleId, isActive );
			this._commands.SetModuleActive( moduleId, isActive );
			this._shortcuts.SetModuleActive( moduleId, isActive );
			this._events.SetModuleActive( moduleId, isActive );
			this._entryFilters.SetModuleActive( moduleId, isActive );
			this._folderFilters.SetModuleActive( moduleId, isActive );
			this._entryEnrichers.SetModuleActive( moduleId, isActive );
			this._fileStatuses.SetModuleActive( moduleId, isActive );
			this._fileOpenHandlers.SetModuleActive( moduleId, isActive );
			this._searchFilters.SetModuleActive( moduleId, isActive );
			this._changeClassifiers.SetModuleActive( moduleId, isActive );
			this._lifecycleHooks.SetModuleActive( moduleId, isActive );
			this._automationCommands.SetModuleActive( moduleId, isActive );
			this._components.SetModuleActive( moduleId, isActive );
			this._pages.SetModuleActive( moduleId, isActive );
			this._previewRenderers.SetModuleActive( moduleId, isActive );
			this._resources.SetModuleActive( moduleId, isActive );
			this._assets.SetModuleActive( moduleId, isActive );
			this._fonts.SetModuleActive( moduleId, isActive );
		}

		await this._container.SetModuleActiveAsync( moduleId, isActive ).ConfigureAwait( false );
	}

	private void RevokeSyncRegistries( string moduleId )
	{
		using( this._slots.BeginBatch() ) {
			_ = this._slots.RevokeOwner( moduleId );
			_ = this._windowPresets.RevokeOwner( moduleId );
			_ = this._commands.RevokeOwner( moduleId );
			_ = this._shortcuts.RevokeOwner( moduleId );
			_ = this._events.RevokeOwner( moduleId );
			_ = this._entryFilters.RevokeOwner( moduleId );
			_ = this._folderFilters.RevokeOwner( moduleId );
			_ = this._entryEnrichers.RevokeOwner( moduleId );
			_ = this._fileStatuses.RevokeOwner( moduleId );
			_ = this._fileOpenHandlers.RevokeOwner( moduleId );
			_ = this._searchFilters.RevokeOwner( moduleId );
			_ = this._changeClassifiers.RevokeOwner( moduleId );
			_ = this._lifecycleHooks.RevokeOwner( moduleId );
			_ = this._automationCommands.RevokeOwner( moduleId );
			_ = this._components.RevokeOwner( moduleId );
			_ = this._pages.RevokeOwner( moduleId );
			_ = this._previewRenderers.RevokeOwner( moduleId );
			_ = this._resources.RevokeOwner( moduleId );
			_ = this._assets.RevokeOwner( moduleId );
			_ = this._fonts.RevokeOwner( moduleId );
		}
	}

	private async Task RevokeOwnerAcrossRegistriesAsync( ModuleRecord record )
	{
		string moduleId = record.Manifest.Id;
		try {
			await record.Scope.RevokeAllAsync().ConfigureAwait( false );
		} catch( Exception ex ) {
			this.RecordDiagnostic( moduleId, "RevokeScope", "Warning", ex.Message, ex );
		}

		this.RevokeSyncRegistries( moduleId );
		await this._container.RevokeOwnerAsync( moduleId ).ConfigureAwait( false );
	}

	private void RollbackConfigurePhase( ModuleRecord record, Exception error )
	{
		string moduleId = record.Manifest.Id;
		this.RecordDiagnostic( moduleId, "Configure", "Error", error.Message, error );
		HackLogger.Error( nameof( PluginManager ), $"Module '{moduleId}' failed in Configure: {error.Message}", error );

		ValueTask scopeVt = record.Scope.RevokeAllAsync();
		if( !scopeVt.IsCompletedSuccessfully ) {
			this.TrackPendingRollback( this.ObserveRollbackValueTaskAsync( scopeVt, moduleId, "RevokeScope" ) );
		}

		this.RevokeSyncRegistries( moduleId );

		ValueTask containerVt = this._container.RevokeOwnerAsync( moduleId );
		if( !containerVt.IsCompletedSuccessfully ) {
			this.TrackPendingRollback( this.ObserveRollbackValueTaskAsync( containerVt, moduleId, "RevokeContainer" ) );
		}

		this.SetState( record, PluginLoadState.Faulted, error.Message );
	}

	private void TrackPendingRollback( Task task )
	{
		lock( this._gate ) {
			this._pendingRollbacks.Add( task );
		}
	}

	private async Task ObserveRollbackValueTaskAsync( ValueTask task, string moduleId, string step )
	{
		try {
			await task.ConfigureAwait( false );
		} catch( Exception ex ) {
			this.RecordDiagnostic( moduleId, step, "Warning", ex.Message, ex );
		}
	}

	private async Task FlushPendingRollbacksAsync( CancellationToken ct )
	{
		Task[] pending;
		lock( this._gate ) {
			if( this._pendingRollbacks.Count == 0 ) {
				return;
			}
			pending = [ .. this._pendingRollbacks ];
			this._pendingRollbacks.Clear();
		}
		await Task.WhenAll( pending ).WaitAsync( ct ).ConfigureAwait( false );
	}

	private async Task RollbackAsync( ModuleRecord record, string phase, Exception error )
	{
		this.RecordDiagnostic( record.Manifest.Id, phase, "Error", error.Message, error );
		HackLogger.Error( nameof( PluginManager ), $"Module '{record.Manifest.Id}' failed in {phase}: {error.Message}", error );
		await this.RevokeOwnerAcrossRegistriesAsync( record ).ConfigureAwait( false );
		this.SetState( record, PluginLoadState.Faulted, error.Message );
	}

	private ModuleRecord? FindRecord( string moduleId )
	{
		lock( this._gate ) {
			return this._byId.TryGetValue( moduleId.Trim(), out ModuleRecord? record ) ? record : null;
		}
	}

	private void SetState( ModuleRecord record, PluginLoadState nextState, string? error )
	{
		PluginStatusSnapshot snapshot;
		lock( this._gate ) {
			record.State = nextState;
			record.LastError = error;
			snapshot = record.ToSnapshot();
		}
		this.ModuleStateChanged?.Invoke( snapshot );
	}

	private void RecordDiagnostic( string moduleId, string phase, string severity, string message, Exception? error )
	{
		lock( this._gate ) {
			this._diagnostics.Add( new PluginDiagnostic( moduleId, phase, severity, message, error ) );
		}
	}

	private EditionServiceProvider RequireProvider()
	{
		return this._provider ?? throw new InvalidOperationException( "PluginManager has no attached EditionServiceProvider." );
	}
}