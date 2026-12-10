using System;
using System.Collections.Generic;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.Pipelines;

namespace HackPDM.Presentation.Contracts;

/// <summary>
/// Read-only handle to sealed, non-overridable PDM core services.
/// Constructed exclusively by the host from HackPDM.Core;
/// no edition module (Lite, Full, or plugin) can replace or decorate server-mutating workflows.
/// </summary>
public interface ISealedPdmServices
{
	IPdmWorkflowService Workflow { get; }
	IPdmReadClient Reads { get; }
	IPdmSessionContext Session { get; }
	IPdmOperationLock OperationLock { get; }
	IPdmEventStream Events { get; }
	ILocalFileWatcher LocalFiles { get; }
	ISettingsProvider Settings { get; }
	IPdmPolicyGate PolicyGate { get; }
	IPdmCallContextAccessor CallContext { get; }
	IOperationCatalog OperationCatalog { get; }
	ISettingsSchemaRegistry SettingsSchemas { get; }
}

/// <summary>
/// Mutable registration surface for UI/presentation services ONLY.
/// Implementations reject registration of sealed PDM service types at runtime as defense-in-depth.
/// </summary>
public interface IOverridableUiServices
{
	/// <summary>Registers or replaces a singleton UI service (last writer wins).</summary>
	void Set<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class;

	/// <summary>Registers a singleton UI service only if no registration exists yet (first writer wins).</summary>
	void TryAdd<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class;

	/// <summary>Appends a service factory to the multi-registration collection resolved via <see cref="IEditionServiceProvider.GetAll{TService}"/>.</summary>
	void Add<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class;

	/// <summary>Registers a transient UI service factory invoked on every resolution (e.g., views and ViewModels).</summary>
	void AddTransient<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class;

	/// <summary>Wraps an existing singleton UI service registration in FIFO order.</summary>
	void Decorate<TService>( Func<TService, IEditionServiceProvider, TService> decorator ) where TService : class;
}

/// <summary>Owner-scoped registration facade passed to each <see cref="IFeatureModule"/> during Phase 1 composition.</summary>
public interface IEditionServices
{
	ISealedPdmServices Pdm { get; }
	IOverridableUiServices Ui { get; }
	IUiSlotRegistry Slots { get; }
	IWindowPresetRegistry WindowPresets { get; }

	// Core behavioral extension registries (executed inside sealed Core ports)
	IPdmWorkflowInterceptorRegistry CoreWorkflowInterceptors { get; }
	IPdmReadInterceptorRegistry CoreReadInterceptors { get; }
	IPdmPolicyEvaluatorRegistry CorePolicyEvaluators { get; }
	IExtensibleOperationCatalog CoreOperationCatalog { get; }
	IDocumentParserRegistry CoreDocumentParsers { get; }
	IWatcherNoiseFilterRegistry CoreWatcherNoiseFilters { get; }
	IPreviewValidatorRegistry CorePreviewValidators { get; }

	// Presentation behavioral registries
	ICommandRegistry Commands { get; }
	IShortcutRegistry Shortcuts { get; }
	IUiEventBus Events { get; }
	IEntryColumnRegistry EntryColumns { get; }
	IEntryFilterPipeline EntryFilters { get; }
	IFolderFilterPipeline FolderFilters { get; }
	IEntryRowEnricherPipeline EntryEnrichers { get; }
	IFileStatusDescriptorRegistry FileStatuses { get; }
	IFileOpenHandlerRegistry FileOpenHandlers { get; }
	IInspectorTabRegistry InspectorTabs { get; }
	ISearchFilterRegistry SearchFilters { get; }
	IChangeBucketClassifierRegistry ChangeClassifiers { get; }
	ILifecycleHookRegistry LifecycleHooks { get; }
	IAutomationCommandRegistry AutomationCommands { get; }
}

/// <summary>Runtime service provider injected into Kernel and edition controllers, views, and modules.</summary>
public interface IEditionServiceProvider
{
	ISealedPdmServices Pdm { get; }
	IUiSlotReader Slots { get; }
	IWindowPresetProvider WindowPresets { get; }
	IPluginManager Plugins { get; }
	ICommandDispatcher Commands { get; }
	IShortcutReader Shortcuts { get; }
	IUiEventBus Events { get; }
	IEntryColumnReader EntryColumns { get; }
	IEntryFilterPipeline EntryFilters { get; }
	IFolderFilterPipeline FolderFilters { get; }
	IEntryRowEnricherPipeline EntryEnrichers { get; }
	IFileStatusDescriptorRegistry FileStatuses { get; }
	IFileOpenHandlerRegistry FileOpenHandlers { get; }
	IInspectorTabReader InspectorTabs { get; }
	ISearchFilterRegistry SearchFilters { get; }
	IChangeBucketClassifierRegistry ChangeClassifiers { get; }
	ILifecycleHookRegistry LifecycleHooks { get; }
	IAutomationCommandRegistry AutomationCommands { get; }

	TService GetRequired<TService>() where TService : class;
	TService? GetOptional<TService>() where TService : class;
	IReadOnlyList<TService> GetAll<TService>() where TService : class;
}