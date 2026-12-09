using System.Text.Json.Serialization.Metadata;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;

namespace HackPDM.Presentation.Contracts;

/// <summary>
/// Read-only handle to sealed, non-overridable PDM core services.
/// Constructed exclusively by the host from HackPDM.Core;
/// no edition module (Lite or Full) can replace or decorate server-mutating workflows.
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
}

/// <summary>
/// Mutable registration surface for UI/presentation services ONLY.
/// Implementations reject registration of sealed PDM service types at runtime as defense-in-depth.
/// </summary>
public interface IOverridableUiServices
{
	void Set<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class;
	void TryAdd<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class;
	void Decorate<TService>( Func<TService, IEditionServiceProvider, TService> decorator ) where TService : class;
	void RegisterSectionSerializer<TSection>( string sectionKey, JsonTypeInfo<TSection> typeInfo ) where TSection : class, new();
}

/// <summary>Passed to each <see cref="IFeatureModule"/> during host construction.</summary>
public interface IEditionServices
{
	ISealedPdmServices Pdm { get; }
	IOverridableUiServices Ui { get; }
	IUiSlotRegistry Slots { get; }
	IWindowPresetRegistry WindowPresets { get; }
}

/// <summary>Frozen runtime service locator injected into Kernel views/controllers.</summary>
public interface IEditionServiceProvider
{
	ISealedPdmServices Pdm { get; }
	IUiSlotReader Slots { get; }
	IWindowPresetProvider WindowPresets { get; }
	TService GetRequired<TService>() where TService : class;
	TService? GetOptional<TService>() where TService : class;
}

/// <summary>Modular composition unit implemented by KernelModule, LiteDefaultModule, and Full feature modules.</summary>
public interface IFeatureModule
{
	string Id { get; }
	int Order { get; }
	void Configure( IEditionServices services );
	void OnHostStarted( IEditionServiceProvider services ) { }
}
