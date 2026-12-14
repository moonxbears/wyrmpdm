using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.Slots;
using HackPDM.Presentation.State;
using HackPDM.Status;
using HackPDM.UI.Contracts;

using Microsoft.UI.Dispatching;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Composition root sealing Core PDM services behind <see cref="ISealedPdmServices"/> and orchestrating
/// 4-phase <see cref="IFeatureModule"/> composition, startup, shell readiness, and deterministic shutdown.
/// </summary>
public static class HackAppHost
{
	private static readonly Lock s_buildGate = new();
	private static EditionHostState? s_current;

	public static bool IsBuilt => Volatile.Read( ref s_current ) is not null;

	public static IEditionServiceProvider Services => Volatile.Read( ref s_current )?.Provider
		?? throw new InvalidOperationException( "HackAppHost has not been built yet. Call HackAppHost.Build(...) first." );

	public static bool TryGetServices( out IEditionServiceProvider? services )
	{
		services = Volatile.Read( ref s_current )?.Provider;
		return services is not null;
	}

	/// <summary>
	/// Executes Phase 0 (<see cref="IFeatureModule.RegisterSchema"/>), invokes optional
	/// <paramref name="afterSchemaRegistered"/> (e.g., <c>AppSettingsStore.StartPreload</c>),
	/// and executes Phase 1 (<see cref="IFeatureModule.Configure"/>) in topological dependency order.
	/// </summary>
	public static IEditionServiceProvider Build(
		Action<HackAppHostBuilder> configure,
		Action? afterSchemaRegistered = null )
	{
		ArgumentNullException.ThrowIfNull( configure );
		lock( s_buildGate ) {
			HackAppHostBuilder builder = new();
			builder.AddModule( new KernelModule() );
			configure( builder );

			EditionHostState state = builder.BuildCore( afterSchemaRegistered );
			Volatile.Write( ref s_current, state );
			return state.Provider;
		}
	}

	/// <summary>Phase 2: runs <see cref="IFeatureModule.StartAsync"/> across all configured modules.</summary>
	public static Task StartAsync( CancellationToken ct = default )
	{
		EditionHostState state = Volatile.Read( ref s_current )
			?? throw new InvalidOperationException( "HackAppHost has not been built yet." );
		return state.Plugins.StartAllAsync( ct );
	}

	/// <summary>Phase 3: runs <see cref="IFeatureModule.OnShellReadyAsync"/> after MainWindow and HomeView mount.</summary>
	public static Task NotifyShellReadyAsync( CancellationToken ct = default )
	{
		EditionHostState state = Volatile.Read( ref s_current )
			?? throw new InvalidOperationException( "HackAppHost has not been built yet." );
		return state.Plugins.NotifyShellReadyAsync( ct );
	}

	/// <summary>Evaluates cancellable <see cref="IAppLifecycleHook.OnBeforeShutdownAsync"/> hooks.</summary>
	public static Task<bool> RequestShutdownApprovalAsync( CancellationToken ct = default )
	{
		if( Volatile.Read( ref s_current ) is not { } state ) {
			return Task.FromResult( true );
		}
		return state.Plugins.RequestShutdownApprovalAsync( ct );
	}

	/// <summary>Runs deterministic reverse-topological module stop/dispose, singleton disposal, and log/settings flush.</summary>
	public static Task ShutdownAsync( CancellationToken ct = default )
	{
		if( Volatile.Read( ref s_current ) is not { } state ) {
			return Task.CompletedTask;
		}
		return state.Plugins.ShutdownAsync( ct );
	}

	/// <summary>Best-effort synchronous cleanup invoked from fatal unhandled crash handlers.</summary>
	internal static void ShutdownOnCrash()
	{
		if( Volatile.Read( ref s_current ) is not { } state ) {
			return;
		}
		try {
			state.Pdm.DisposeLocalFilesIfCreated();
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( HackAppHost ), $"Crash cleanup of local file watcher failed: {ex.Message}", ex );
		}
		try {
			state.Plugins.ShutdownSyncOnCrash();
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( HackAppHost ), $"Crash cleanup of plugin host failed: {ex.Message}", ex );
		}
	}

	internal static void InitializeDispatcher( DispatcherQueue queue )
	{
		UiDispatcher.Current = new DispatcherQueueUiDispatcher( queue );
	}

	internal static void InitializeDefaults()
	{
		ISettingsProvider settings = Services.Pdm.Settings;
		_ = new HackDefaults( settings );
		_ = new OdooDefaults( settings );
		if( settings.Get<string>( nameof( PdmConstants.TemporaryPath ) ) is { Length: > 0 } tempPath ) {
			PdmConstants.TemporaryPath = tempPath;
		}
	}

	internal static bool TryGetWorkflow( out IPdmWorkflowService? workflow )
	{
		if( Volatile.Read( ref s_current ) is { } host && host.Pdm.IsWorkflowCreated ) {
			workflow = host.Pdm.Workflow;
			return true;
		}
		workflow = null;
		return false;
	}

	public static void DisposeLocalFilesIfCreated()
	{
		Volatile.Read( ref s_current )?.Pdm.DisposeLocalFilesIfCreated();
	}

	internal static async Task OnVaultPathChangedAsync()
	{
		if( !TryGetServices( out IEditionServiceProvider? sp ) || sp is null ) {
			return;
		}

		UiDispatcher.RunOrPost( () => {
			EntryIcons.ClearServerCache();
			sp.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState();
		} );
		sp.GetRequired<FileManagerState>().Reset();
		string vault = PwaPaths.Vault;
		await Task.Run( () => sp.Pdm.LocalFiles.Watch( vault ) ).ConfigureAwait( false );

		IReadOnlyList<ISessionLifecycleHook> sessionHooks = sp.LifecycleHooks.GetSessionHooks();
		for( int i = 0; i < sessionHooks.Count; i++ ) {
			try {
				await sessionHooks[ i ].OnVaultPathChangedAsync( previousPath: null, vault ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( HackAppHost ), $"Session hook '{sessionHooks[ i ].HookId}' failed on vault change: {ex.Message}", ex );
			}
		}
	}

	internal static Task LocateInFileManagerAsync( IReadOnlyList<string> segments, string? fileName )
	{
		return LocateInFileManagerAsync( segments, fileName, notifyOnFailure: true );
	}

	internal static async Task LocateInFileManagerAsync(
		IReadOnlyList<string> segments,
		string? fileName,
		bool notifyOnFailure )
	{
		if( !TryGetServices( out IEditionServiceProvider? sp ) || sp is null ) {
			return;
		}

		UiEventEnvelope<LocateRequestEventPayload> envelope = await sp.Events.PublishAsync(
			new LocateRequestEventPayload( segments, fileName, notifyOnFailure ) );
		if( envelope.IsCancelled ) {
			return;
		}

		LocateRequestEventPayload payload = envelope.Payload;
		await UiDispatcher.RunAsync( async () => {
			if( sp.GetOptional<IFileManagerViewController>() is { IsViewActive: true } controller ) {
				await controller.LocateAsync( payload.Segments, payload.FileName, payload.NotifyOnFailure );
				return;
			}
			Task located = sp.GetRequired<FileManagerState>().RequestLocateAsync(
				payload.Segments, payload.FileName, payload.NotifyOnFailure );
			sp.GetRequired<INavigationService>().NavigateTo( NavPageId.FileManager );
			await located;
		} );
	}
}

public sealed class HackAppHostBuilder
{
	private readonly List<IFeatureModule> _modules = [];

	public HackAppHostBuilder AddModule( IFeatureModule module )
	{
		ArgumentNullException.ThrowIfNull( module );
		this._modules.Add( module );
		return this;
	}

	internal EditionHostState BuildCore( Action? afterSchemaRegistered = null )
	{
		IReadOnlyList<IFeatureModule> ordered = PluginModuleOrderResolver.ResolveOrder( this._modules );

		SettingsSchemaRegistry settingsSchemas = new();
		WindowPresetRegistry windowPresets = new();
		ContributionSlotStore slots = new();
		CommandRegistry commands = new();
		ShortcutRegistry shortcuts = new();
		UiEventBus events = new();
		EntryColumnRegistry entryColumns = new( slots, slots );
		EntryFilterPipeline entryFilters = new();
		FolderFilterPipeline folderFilters = new();
		EntryRowEnricherPipeline entryEnrichers = new();
		FileStatusDescriptorRegistry fileStatuses = new();
		FileOpenHandlerRegistry fileOpenHandlers = new();
		InspectorTabRegistry inspectorTabs = new( slots, slots );
		SearchFilterRegistry searchFilters = new();
		ChangeBucketClassifierRegistry changeClassifiers = new();
		LifecycleHookRegistry lifecycleHooks = new();
		AutomationCommandRegistry automationCommands = new();

		EditionServiceContainer container = new();
		UiComponentRegistry components = new();
		PageActivator pages = new( components );
		PreviewRendererRegistry previewRenderers = new();
		ResourceRegistry resources = new();
		AssetRegistry assets = new();
		FontRegistry fonts = new( registerSystemDefault: true );

		// Phase 0: Register schemas, AOT JsonTypeInfo resolvers, recoverers, and window presets BEFORE settings preload.
		// Construct SealedPdmServices AFTER Phase 0 + afterSchemaRegistered so settings preload sees all resolvers.
		Dictionary<string, PluginRegistrationScope> moduleScopes = new( ordered.Count, StringComparer.OrdinalIgnoreCase );
		Dictionary<string, Exception> phaseZeroFailures = new( StringComparer.OrdinalIgnoreCase );
		List<Task> pendingPhaseZeroRollbacks = [];
		for( int i = 0; i < ordered.Count; i++ ) {
			IFeatureModule module = ordered[ i ];
			PluginRegistrationScope scope = new( module.Manifest.Id );
			moduleScopes[ module.Manifest.Id ] = scope;
			try {
				IWindowPresetRegistry scopedPresets = windowPresets.CreateScopedRegistry( module.Manifest.Id );
				ScopedSchemaRegistry schemaRegistry = new( settingsSchemas, scopedPresets, scope );
				module.RegisterSchema( schemaRegistry );
			} catch( Exception ex ) {
				HackLogger.Error( nameof( HackAppHostBuilder ), $"Module '{module.Manifest.Id}' RegisterSchema failed: {ex.Message}", ex );
				ValueTask revokeTask = scope.RevokeAllAsync();
				if( !revokeTask.IsCompletedSuccessfully ) {
					pendingPhaseZeroRollbacks.Add( ObservePhaseZeroRevokeAsync( revokeTask, module.Manifest.Id ) );
				}
				_ = windowPresets.RevokeOwner( module.Manifest.Id );
				phaseZeroFailures[ module.Manifest.Id ] = ex;
				if( module.Manifest.IsBuiltIn ) {
					throw;
				}
			}
		}

		afterSchemaRegistered?.Invoke();

		SealedPdmServices pdm = new( settingsSchemas );

		// Register host-owned UI contract registries and mutable command/shortcut registries in the container.
		container.RegisterHostSingleton<IUiComponentRegistry>( components );
		container.RegisterHostSingleton<IPageActivator>( pages );
		container.RegisterHostSingleton<IPreviewRendererRegistry>( previewRenderers );
		container.RegisterHostSingleton<IResourceRegistry>( resources );
		container.RegisterHostSingleton<IAssetRegistry>( assets );
		container.RegisterHostSingleton<IIconRegistry>( assets );
		container.RegisterHostSingleton<IFontRegistry>( fonts );
		container.RegisterHostSingleton<ICommandRegistry>( commands );
		container.RegisterHostSingleton<IShortcutRegistry>( shortcuts );
		container.RegisterHostSingleton( slots );

		EntryIcons.AttachAssetRegistry( assets );

		PluginManager plugins = new(
			ordered,
			moduleScopes,
			phaseZeroFailures,
			pdm,
			slots,
			windowPresets,
			commands,
			shortcuts,
			events,
			entryColumns,
			entryFilters,
			folderFilters,
			entryEnrichers,
			fileStatuses,
			fileOpenHandlers,
			inspectorTabs,
			searchFilters,
			changeClassifiers,
			lifecycleHooks,
			automationCommands,
			container,
			components,
			pages,
			previewRenderers,
			resources,
			assets,
			fonts,
			initialPendingRollbacks: pendingPhaseZeroRollbacks );

		// Phase 1: Configure modules in topological order.
		plugins.RunConfigure();

		EditionServiceProvider provider = new(
			pdm,
			slots,
			windowPresets,
			plugins,
			commands,
			shortcuts,
			events,
			entryColumns,
			entryFilters,
			folderFilters,
			entryEnrichers,
			fileStatuses,
			fileOpenHandlers,
			inspectorTabs,
			searchFilters,
			changeClassifiers,
			lifecycleHooks,
			automationCommands,
			container,
			components,
			pages,
			previewRenderers,
			resources,
			assets,
			fonts );

		pdm.AttachProvider( provider );
		pages.AttachProvider( provider, components );
		plugins.AttachProvider( provider );
		resources.AttachNotificationTargets(
			() => provider.GetOptional<ThemeBrushCache>(),
			() => provider.GetOptional<IThemeController>() );

		return new EditionHostState( pdm, provider, plugins );
	}

	private static async Task ObservePhaseZeroRevokeAsync( ValueTask revokeTask, string moduleId )
	{
		try {
			await revokeTask.ConfigureAwait( false );
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( HackAppHostBuilder ), $"Phase 0 scope revocation failed for '{moduleId}': {ex.Message}", ex );
		}
	}
}

internal sealed class EditionHostState(
	SealedPdmServices pdm,
	EditionServiceProvider provider,
	PluginManager plugins )
{
	public SealedPdmServices Pdm { get; } = pdm;
	public EditionServiceProvider Provider { get; } = provider;
	public PluginManager Plugins { get; } = plugins;
}