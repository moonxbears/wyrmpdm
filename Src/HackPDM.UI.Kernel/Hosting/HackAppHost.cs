using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.State;
using HackPDM.Presentation.Windowing;
using HackPDM.Status;
using HackPDM.Storage;

using Microsoft.UI.Dispatching;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Composition root replacing static AppComposition.
/// Seals core PDM services behind <see cref="ISealedPdmServices"/> while allowing edition modules
/// to configure UI services, slots, and window presets.
/// </summary>
public static class HackAppHost
{
	private static readonly Lock BuildGate = new();
	private static EditionHostState? _current;

	public static bool IsBuilt => Volatile.Read( ref _current ) is not null;

	public static IEditionServiceProvider Services
		=> Volatile.Read( ref _current )?.Provider
			?? throw new InvalidOperationException( "HackAppHost has not been built yet. Call HackAppHost.Build(...) first." );

	public static bool TryGetServices( out IEditionServiceProvider? services )
	{
		services = Volatile.Read( ref _current )?.Provider;
		return services is not null;
	}

	public static IEditionServiceProvider Build( Action<HackAppHostBuilder> configure )
	{
		ArgumentNullException.ThrowIfNull( configure );
		lock( BuildGate )
		{
			HackAppHostBuilder builder = new();
			builder.AddModule( new KernelModule() );
			configure( builder );

			EditionHostState state = builder.BuildCore();
			Volatile.Write( ref _current, state );

			foreach( IFeatureModule module in state.OrderedModules )
				module.OnHostStarted( state.Provider );

			return state.Provider;
		}
	}

	internal static void InitializeDispatcher( DispatcherQueue queue )
		=> UiDispatcher.Current = new DispatcherQueueUiDispatcher( queue );

	internal static void InitializeDefaults()
	{
		ISettingsProvider settings = Services.Pdm.Settings;
		_ = new HackDefaults( settings );
		_ = new OdooDefaults( settings );
		if( settings.Get<string>( nameof( PdmConstants.TemporaryPath ) ) is { Length: > 0 } tempPath )
			PdmConstants.TemporaryPath = tempPath;
	}

	internal static bool TryGetWorkflow( out IPdmWorkflowService? workflow )
	{
		if( Volatile.Read( ref _current ) is { } host && host.Pdm.IsWorkflowCreated )
		{
			workflow = host.Pdm.Workflow;
			return true;
		}
		workflow = null;
		return false;
	}

	public static void DisposeLocalFilesIfCreated()
		=> Volatile.Read( ref _current )?.Pdm.DisposeLocalFilesIfCreated();

	internal static Task OnVaultPathChangedAsync()
	{
		if( !TryGetServices( out IEditionServiceProvider? sp ) || sp is null )
			return Task.CompletedTask;

		UiDispatcher.RunOrPost( () =>
		{
			EntryIcons.ClearServerCache();
			sp.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState();
		} );
		sp.GetRequired<FileManagerState>().Reset();
		string vault = PwaPaths.Vault;
		return Task.Run( () => sp.Pdm.LocalFiles.Watch( vault ) );
	}

	internal static Task LocateInFileManagerAsync( IReadOnlyList<string> segments, string? fileName )
		=> LocateInFileManagerAsync( segments, fileName, notifyOnFailure: true );

	internal static Task LocateInFileManagerAsync(
		IReadOnlyList<string> segments,
		string? fileName,
		bool notifyOnFailure )
	{
		if( !TryGetServices( out IEditionServiceProvider? sp ) || sp is null )
			return Task.CompletedTask;
		return UiDispatcher.RunAsync( () =>
		{
			Task located = sp.GetRequired<FileManagerState>().RequestLocateAsync( segments, fileName, notifyOnFailure );
			sp.GetRequired<INavigationService>().NavigateTo( NavPageId.FileManager );
			return located;
		} );
	}
}

public sealed class HackAppHostBuilder
{
	private readonly List<IFeatureModule> _modules = [];

	public HackAppHostBuilder AddModule( IFeatureModule module )
	{
		ArgumentNullException.ThrowIfNull( module );
		_modules.Add( module );
		return this;
	}

	internal EditionHostState BuildCore()
	{
		SealedPdmServices pdm = new();
		UiSlotRegistry slots = new();
		WindowPresetRegistry windowPresets = new();
		OverridableUiServices ui = new();
		EditionServices editionServices = new( pdm, ui, slots, windowPresets );

		List<IFeatureModule> ordered = _modules
			.Select( static ( m, i ) => ( Module: m, Index: i ) )
			.OrderBy( static x => x.Module.Order )
			.ThenBy( static x => x.Index )
			.Select( static x => x.Module )
			.ToList();

		foreach( IFeatureModule module in ordered )
			module.Configure( editionServices );

		EditionServiceProvider provider = new( pdm, slots, windowPresets, ui.SnapshotFactories(), ui.SnapshotDecorators() );
		pdm.AttachProvider( provider );
		return new EditionHostState( pdm, provider, ordered );
	}
}

internal sealed class EditionHostState(
	SealedPdmServices pdm,
	EditionServiceProvider provider,
	IReadOnlyList<IFeatureModule> orderedModules )
{
	public SealedPdmServices Pdm { get; } = pdm;
	public EditionServiceProvider Provider { get; } = provider;
	public IReadOnlyList<IFeatureModule> OrderedModules { get; } = orderedModules;
}

internal sealed class SealedPdmServices : ISealedPdmServices
{
	private readonly Lock _workflowLock = new();
	private readonly Lock _localFilesLock = new();
	private readonly PdmEventStream _eventStream = new();
	private readonly HostOperationReporterProxy _reporterProxy = new();
	private PdmWorkflowService? _workflow;
	private LocalFileWatcher? _localFiles;
	private IEditionServiceProvider? _provider;

	public SealedPdmServices()
	{
		OperationLock = new PdmOperationLock();
		Settings = AppSettingsStore.GetOrOpen();
		LoginSession = CreateLoginSession( Settings );
		Session = new DefaultPdmSessionContext( OperationLock, LoginSession );
		Reads = new PdmReadClient();
	}

	public LoginSession LoginSession { get; }
	public IPdmOperationLock OperationLock { get; }
	public IPdmSessionContext Session { get; }
	public IPdmEventStream Events => _eventStream;
	public ISettingsProvider Settings { get; }
	public IPdmReadClient Reads { get; }
	public ILocalFileWatcher LocalFiles => GetOrCreate( ref _localFiles, _localFilesLock, CreateLocalFileWatcher );
	public IPdmWorkflowService Workflow => GetOrCreateWorkflow();
	public bool IsWorkflowCreated => Volatile.Read( ref _workflow ) is not null;

	internal void AttachProvider( IEditionServiceProvider provider )
	{
		_provider = provider;
		_reporterProxy.Attach( () => provider.GetOptional<StatusWindowReporter>() );
	}

	internal PdmWorkflowService GetOrCreateWorkflow()
		=> GetOrCreate( ref _workflow, _workflowLock, CreateWorkflow );

	public void DisposeLocalFilesIfCreated()
	{
		LocalFileWatcher? watcher;
		lock( _localFilesLock )
		{
			watcher = _localFiles;
			_localFiles = null;
		}
		watcher?.Dispose();
	}

	private PdmWorkflowService CreateWorkflow()
	{
		PdmWorkflowService workflow = new(
			_reporterProxy,
			LocalFiles,
			operationLock: OperationLock,
			sessionContext: Session,
			eventStream: _eventStream );
		workflow.ResumableDownloadChanged += () =>
		{
			if( _provider is not null )
				UiDispatcher.RunOrPost( () => _provider.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState() );
		};
		return workflow;
	}

	private LocalFileWatcher CreateLocalFileWatcher()
	{
		LocalFileWatcher watcher = new();
		watcher.Changed += batch =>
		{
			if( _provider?.GetOptional<FileManagerState>() is { } state )
				UiDispatcher.Post( () => state.LocalFilesChanged( batch ) );
		};
		watcher.Overflowed += () =>
		{
			if( _provider?.GetOptional<FileManagerState>() is { } state )
				UiDispatcher.Post( () => state.LocalFilesChanged( (IReadOnlyList<LocalFileChange>?)null ) );
		};
		return watcher;
	}

	private static LoginSession CreateLoginSession( ISettingsProvider settings )
	{
		LoginSession session = new();
		if( settings is JsonFileSettingsProvider json )
		{
			foreach( string error in json.Errors )
				session.LogError( ProfileStatusCategory.Settings, error );
			json.ErrorOccurred += error => session.LogError( ProfileStatusCategory.Settings, error );
		}
		return session;
	}

	private static T GetOrCreate<T>( ref T? slot, Lock gate, Func<T> factory ) where T : class
	{
		if( Volatile.Read( ref slot ) is { } existing )
			return existing;
		lock( gate )
			return slot ??= factory();
	}
}

internal sealed class HostOperationReporterProxy : IOperationReporter
{
	private Func<IOperationReporter?>? _resolve;

	public void Attach( Func<IOperationReporter?> resolve ) => _resolve = resolve;

	private IOperationReporter? Target => _resolve?.Invoke();

	public OperationPauseController? PauseController => Target?.PauseController;
	public void Log( StatusMessage status, string message ) => Target?.Log( status, message );
	public void ShowWindow() => Target?.ShowWindow();
	public CancellationTokenSource BeginOperation() => Target?.BeginOperation() ?? new CancellationTokenSource();
	public CancellationTokenSource BeginOperation( bool canPause ) => Target?.BeginOperation( canPause ) ?? new CancellationTokenSource();
	public void Cancel() => Target?.Cancel();
	public void SetTotal( int total ) => Target?.SetTotal( total );
	public void Advance( int processed, int skipped = 0 ) => Target?.Advance( processed, skipped );
	public void SetProcessed( int processed ) => Target?.SetProcessed( processed );
	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
		=> Target?.RestoreProgress( total, processed, skipped, downloadedBytes );
	public void AddDownloadedBytes( long bytes ) => Target?.AddDownloadedBytes( bytes );
	public void AddUploadedBytes( long bytes ) => Target?.AddUploadedBytes( bytes );
	public void BeginDownloadTransfer() => Target?.BeginDownloadTransfer();
	public void EndDownloadTransfer() => Target?.EndDownloadTransfer();
	public void BeginUploadTransfer() => Target?.BeginUploadTransfer();
	public void EndUploadTransfer() => Target?.EndUploadTransfer();
	public void Complete() => Target?.Complete();
	public Task NotifyAsync( string message, string caption = "Status" ) => Target?.NotifyAsync( message, caption ) ?? Task.CompletedTask;
}

internal sealed class EditionServices(
	ISealedPdmServices pdm,
	IOverridableUiServices ui,
	IUiSlotRegistry slots,
	IWindowPresetRegistry windowPresets ) : IEditionServices
{
	public ISealedPdmServices Pdm { get; } = pdm;
	public IOverridableUiServices Ui { get; } = ui;
	public IUiSlotRegistry Slots { get; } = slots;
	public IWindowPresetRegistry WindowPresets { get; } = windowPresets;
}

internal sealed class OverridableUiServices : IOverridableUiServices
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
	] );

	private readonly Dictionary<Type, Func<IEditionServiceProvider, object>> _factories = [];
	private readonly Dictionary<Type, List<Func<object, IEditionServiceProvider, object>>> _decorators = [];

	public void Set<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( factory );
		EnsureNotSealed<TService>();
		_factories[ typeof( TService ) ] = sp => factory( sp );
	}

	public void TryAdd<TService>( Func<IEditionServiceProvider, TService> factory ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( factory );
		EnsureNotSealed<TService>();
		_factories.TryAdd( typeof( TService ), sp => factory( sp ) );
	}

	public void Decorate<TService>( Func<TService, IEditionServiceProvider, TService> decorator ) where TService : class
	{
		ArgumentNullException.ThrowIfNull( decorator );
		EnsureNotSealed<TService>();
		if( !_decorators.TryGetValue( typeof( TService ), out List<Func<object, IEditionServiceProvider, object>>? list ) )
		{
			list = [];
			_decorators[ typeof( TService ) ] = list;
		}
		list.Add( ( inner, sp ) => decorator( (TService)inner, sp ) );
	}

	public void RegisterSectionSerializer<TSection>( string sectionKey, JsonTypeInfo<TSection> typeInfo ) where TSection : class, new()
	{
		ArgumentException.ThrowIfNullOrEmpty( sectionKey );
		ArgumentNullException.ThrowIfNull( typeInfo );
		if( typeInfo.Options.TypeInfoResolver is { } resolver )
			JsonFileSettingsProvider.RegisterTypeInfoResolver( resolver );
	}

	internal Dictionary<Type, Func<IEditionServiceProvider, object>> SnapshotFactories()
		=> new( _factories );

	internal Dictionary<Type, List<Func<object, IEditionServiceProvider, object>>> SnapshotDecorators()
		=> _decorators.ToDictionary( static kv => kv.Key, static kv => new List<Func<object, IEditionServiceProvider, object>>( kv.Value ) );

	private static void EnsureNotSealed<TService>()
	{
		if( SealedPdmTypes.Contains( typeof( TService ) ) )
		{
			throw new InvalidOperationException(
				$"Service '{typeof( TService ).Name}' is a sealed PDM contract and cannot be overridden by an edition module." );
		}
	}
}

internal sealed class EditionServiceProvider(
	ISealedPdmServices pdm,
	IUiSlotReader slots,
	IWindowPresetProvider windowPresets,
	Dictionary<Type, Func<IEditionServiceProvider, object>> factories,
	Dictionary<Type, List<Func<object, IEditionServiceProvider, object>>> decorators ) : IEditionServiceProvider
{
	private readonly Lock _cacheGate = new();
	private readonly Dictionary<Type, object> _singletons = [];

	public ISealedPdmServices Pdm { get; } = pdm;
	public IUiSlotReader Slots { get; } = slots;
	public IWindowPresetProvider WindowPresets { get; } = windowPresets;

	public TService GetRequired<TService>() where TService : class
		=> GetOptional<TService>()
			?? throw new InvalidOperationException( $"No UI service registered for '{typeof( TService ).FullName}'." );

	public TService? GetOptional<TService>() where TService : class
	{
		Type serviceType = typeof( TService );
		if( !factories.TryGetValue( serviceType, out Func<IEditionServiceProvider, object>? factory ) )
			return null;

		lock( _cacheGate )
		{
			if( _singletons.TryGetValue( serviceType, out object? cached ) )
				return (TService)cached;

			object instance = factory( this );
			if( decorators.TryGetValue( serviceType, out List<Func<object, IEditionServiceProvider, object>>? list ) )
			{
				foreach( Func<object, IEditionServiceProvider, object> dec in list )
					instance = dec( instance, this );
			}
			_singletons[ serviceType ] = instance;
			return (TService)instance;
		}
	}
}

internal sealed class UiSlotRegistry : IUiSlotRegistry, IUiSlotReader
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, List<IUiSlotContribution>> _slots = new( StringComparer.Ordinal );

	public void Add<TContribution>( string slotKey, TContribution item ) where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrEmpty( slotKey );
		ArgumentNullException.ThrowIfNull( item );
		lock( _gate )
		{
			if( !_slots.TryGetValue( slotKey, out List<IUiSlotContribution>? list ) )
			{
				list = [];
				_slots[ slotKey ] = list;
			}
			list.Add( item );
		}
	}

	public void Replace<TContribution>( string slotKey, string contributionId, TContribution replacement )
		where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrEmpty( slotKey );
		ArgumentException.ThrowIfNullOrEmpty( contributionId );
		ArgumentNullException.ThrowIfNull( replacement );
		lock( _gate )
		{
			if( !_slots.TryGetValue( slotKey, out List<IUiSlotContribution>? list ) )
			{
				list = [];
				_slots[ slotKey ] = list;
			}
			int idx = list.FindIndex( item => string.Equals( item.ContributionId, contributionId, StringComparison.Ordinal ) );
			if( idx >= 0 )
				list[ idx ] = replacement;
			else
				list.Add( replacement );
		}
	}

	public bool Remove( string slotKey, string contributionId )
	{
		ArgumentException.ThrowIfNullOrEmpty( slotKey );
		ArgumentException.ThrowIfNullOrEmpty( contributionId );
		lock( _gate )
		{
			if( !_slots.TryGetValue( slotKey, out List<IUiSlotContribution>? list ) )
				return false;
			return list.RemoveAll( item => string.Equals( item.ContributionId, contributionId, StringComparison.Ordinal ) ) > 0;
		}
	}

	public IReadOnlyList<TContribution> Get<TContribution>( string slotKey ) where TContribution : IUiSlotContribution
	{
		ArgumentException.ThrowIfNullOrEmpty( slotKey );
		lock( _gate )
		{
			if( !_slots.TryGetValue( slotKey, out List<IUiSlotContribution>? list ) || list.Count == 0 )
				return [];
			return [ .. list.OfType<TContribution>().OrderBy( static x => x.Order ) ];
		}
	}
}

internal sealed class WindowPresetRegistry : IWindowPresetRegistry, IWindowPresetProvider
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, WindowPresetRegistration> _presets = new( StringComparer.Ordinal );

	public void Register( WindowPresetRegistration preset )
	{
		ArgumentNullException.ThrowIfNull( preset );
		lock( _gate )
			_presets[ preset.Key ] = preset;
	}

	public bool TryGetDefault( string key, out WindowPresetRegistration preset )
	{
		lock( _gate )
			return _presets.TryGetValue( key, out preset! );
	}

	public string ResolveKeyForPage( Type pageType )
	{
		ArgumentNullException.ThrowIfNull( pageType );
		lock( _gate )
		{
			foreach( WindowPresetRegistration reg in _presets.Values )
			{
				if( reg.AssociatedPageType == pageType )
					return reg.Key;
			}
		}
		return "TemplateWindow";
	}

	public (int MinWidth, int MinHeight) ResolveMinDimensions( string key, bool isWindows )
	{
		if( TryGetDefault( key, out WindowPresetRegistration preset ) )
		{
			int minH = !isWindows && preset.LinuxMinHeight is { } linuxMinH ? linuxMinH : preset.MinHeight;
			return ( preset.MinWidth, minH );
		}
		return ( 480, 320 );
	}

	public IReadOnlyCollection<WindowPresetRegistration> AllDefaults
	{
		get
		{
			lock( _gate )
				return [ .. _presets.Values ];
		}
	}
}
