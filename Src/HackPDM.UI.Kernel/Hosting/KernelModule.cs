using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.State;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.UI.Contracts;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Built-in Kernel feature module registering schemas, window presets, Core/UI services,
/// default behavioral pipelines, built-in preview renderers, and Kernel shell/file-manager defaults.
/// </summary>
public sealed class KernelModule : IFeatureModule
{
	public const string ModuleId = "kernel";

	private static readonly PluginManifest s_manifest = new(
		Id: ModuleId,
		DisplayName: "HackPDM Kernel",
		Version: new Version( 1, 0, 0 ),
		TargetApiVersion: new Version( 1, 0, 0 ),
		Capabilities: PluginCapability.UiSlots
			| PluginCapability.UiCustomComponents
			| PluginCapability.CommandsAndShortcuts
			| PluginCapability.ReadOnlyQueries
			| PluginCapability.ThemeAndResources,
		FallbackOrder: 0,
		IsBuiltIn: true );

	public PluginManifest Manifest => s_manifest;

	public void RegisterSchema( ISchemaRegistry schema )
	{
		ArgumentNullException.ThrowIfNull( schema );
		AppSettingsBackend.RegisterSchema( schema );
		RegisterKernelWindowPresets( schema.WindowPresets );
	}

	public void Configure( IEditionServices services )
	{
		ArgumentNullException.ThrowIfNull( services );

		// Kernel UI infrastructure services
		services.Ui.TryAdd<IUiConfigStore>( static _ => new UiConfigStore() );
		services.Ui.TryAdd<IDisplayScaleProvider>( static _ => new DisplayScaleProvider() );
		services.Ui.TryAdd<IClipboardService>( static _ => new ClipboardService() );
		services.Ui.TryAdd<IDesktopShellService>( static _ => new DesktopShellService() );
		services.Ui.TryAdd<IFilePickerService>( static _ => new FilePickerService() );
		services.Ui.TryAdd<INavigationService>( static _ => new NavigationService() );
		services.Ui.TryAdd( static _ => new SettingsSectionNavigationState() );
		services.Ui.TryAdd<ISettingsNavigationService>( static sp => new SettingsSectionNavigator(
			sp.GetRequired<INavigationService>(),
			sp.GetRequired<SettingsSectionNavigationState>() ) );
		services.Ui.TryAdd<IWindowFactory>( static sp => new WindowFactory(
			sp.GetRequired<IPageActivator>(),
			sp.LifecycleHooks,
			sp.Events,
			sp ) );
		services.Ui.TryAdd<IDockablePanelService>( static sp => new DockablePanelService( sp ) );
		services.Ui.TryAdd( static sp => new DialogService(
			sp.GetRequired<IWindowFactory>(),
			sp.Shortcuts,
			sp.Commands ) );
		services.Ui.TryAdd<IDialogService>( static sp => sp.GetRequired<DialogService>() );
		services.Ui.TryAdd<IModalHostService>( static sp => sp.GetRequired<DialogService>() );
		services.Ui.TryAdd<IPreviewImageLoader>( static _ => new PreviewImageLoader() );
		services.Ui.TryAdd( static sp => new ThemeBrushCache(
			sp.GetOptional<IThemeController>(),
			sp.GetOptional<IUiConfigStore>(),
			sp.Events ) );

		// Default edition branding (overridable by Lite/Full/plugin modules)
		services.Ui.TryAdd<IEditionBranding>( static _ => new EditionBranding(
			EditionName: "HackPDM Lite",
			ProductDisplayName: "HackPDM Lite",
			Description: "Open-source, local-first product data management (PDM) desktop client for CAD & Odoo.",
			RepositoryUrl: "https://github.com/moonxbears/wyrmpdm",
			ReleasesUrl: "https://github.com/moonxbears/wyrmpdm/releases",
			SupportUrl: "https://github.com/moonxbears/wyrmpdm/issues",
			Tagline: "Version details, software updates, and diagnostics." ) );

		// Shared session & view-model backing services
		services.Ui.TryAdd( static sp => ( ( SealedPdmServices )sp.Pdm ).LoginSession );
		services.Ui.TryAdd( static _ => new FileManagerState( Directory.Exists ) );
		services.Ui.TryAdd<IEntryFileService>( static sp => new EntryFileService( sp.Pdm.OperationLock ) );
		services.Ui.TryAdd<IQueryEntryDetails>( static sp => new QueryEntryDetails(
			( ( SealedPdmServices )sp.Pdm ).DocumentParsers ) );
		services.Ui.TryAdd<IQueryTree>( static _ => new QueryTree() );
		services.Ui.TryAdd<IQueryEntryList>( static _ => new QueryEntryList() );
		services.Ui.TryAdd<IQuerySearch>( static _ => new QuerySearch() );
		services.Ui.TryAdd( static sp => new StatusWindowReporter(
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IDockablePanelService>(),
			() => sp.GetOptional<StatusDialogViewModel>() ) );
		services.Ui.TryAdd<IOperationReporter>( static sp => sp.GetRequired<StatusWindowReporter>() );
		services.Ui.TryAdd<IOperationReporterEvents>( static sp => sp.GetRequired<StatusWindowReporter>() );
		services.Ui.TryAdd( CreateStatusLog );
		services.Ui.TryAdd( CreateSearchOdoo );

		// Transient per-page ViewModels
		services.Ui.AddTransient( FileManagerKernelDefaults.CreateViewModel );
		services.Ui.AddTransient( CreateProfileManager );
		services.Ui.AddTransient( CreateHackSettings );
		services.Ui.AddTransient( CreateOdooSettings );
		services.Ui.AddTransient( CreateStatusSettings );
		services.Ui.AddTransient( CreateAboutUpdates );

		// Safe default UI behavior fallbacks (overridden by LiteDefaultModule / FullEditionModule)
		services.Ui.TryAdd<IThemeController>( static _ => new DefaultKernelThemeController() );
		services.Ui.TryAdd<ITypographyController>( static _ => new DefaultKernelTypographyController() );
		services.Ui.TryAdd<IScrollBehavior>( static _ => new DefaultKernelScrollBehavior() );
		services.Ui.TryAdd<IPreviewHost>( static _ => new DefaultKernelPreviewHost() );

		// Default Kernel pipelines & lifecycle hooks
		FileStatusDescriptorRegistry.RegisterKernelDefaults( services.FileStatuses );
		services.FileOpenHandlers.Add( new DefaultDesktopFileOpenHandler() );
		services.LifecycleHooks.AddWindowLockPolicyContributor( new DefaultKernelWindowLockPolicyContributor() );
		services.LifecycleHooks.AddAppHook( new KernelWorkflowShutdownHook() );

		// Built-in Shell, Search, Status, Settings, Profile, and FileManager slots/commands/shortcuts
		ShellKernelDefaults.Register( services );
		FileManagerKernelDefaults.Register( services );
	}

	public Task StartAsync( IEditionServiceProvider services, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );

		IPageActivator pages = services.GetRequired<IPageActivator>();
		IUiComponentRegistry components = services.GetRequired<IUiComponentRegistry>();
		IPreviewRendererRegistry previewRenderers = services.GetRequired<IPreviewRendererRegistry>();

		ShellKernelDefaults.RegisterUiFactories( pages, components );
		FileManagerKernelDefaults.RegisterUiFactories( pages, components );
		FileManagerKernelDefaults.BindControls( services );

		IPreviewImageLoader imageLoader = services.GetRequired<IPreviewImageLoader>();
		IPreviewValidatorRegistry? previewValidators = services.Pdm is SealedPdmServices sealedPdm
			? sealedPdm.PreviewValidators
			: null;
		previewRenderers.Add( new RasterImagePreviewRenderer( imageLoader, previewValidators ), allowReplace: true );
		previewRenderers.Add( new FileIconFallbackPreviewRenderer( imageLoader ), allowReplace: true );

		// Ensure centralized brush cache attaches to active IThemeController before any view loads.
		_ = services.GetOptional<ThemeBrushCache>();

		return Task.CompletedTask;
	}

	internal static HackFileManagerViewModel CreateFileManager( IEditionServiceProvider sp )
	{
		return FileManagerKernelDefaults.CreateViewModel( sp );
	}

	internal static ProfileManagerViewModel CreateProfileManager( IEditionServiceProvider sp )
	{
		return new ProfileManagerViewModel(
			sp.GetRequired<LoginSession>(),
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IFilePickerService>(),
			sp.GetRequired<INavigationService>(),
			HackAppHost.OnVaultPathChangedAsync,
			() => InspectSettingsStatus( sp.Pdm.Settings ),
			sp.GetRequired<SearchOdooViewModel>(),
			onAuthStateChanged: () => UiDispatcher.RunOrPost( () => sp.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState() ),
			operationLock: sp.Pdm.OperationLock,
			readClient: sp.Pdm.Reads,
			panels: sp.GetRequired<IDockablePanelService>(),
			workflow: sp.Pdm.Workflow,
			pdmSession: sp.Pdm.Session,
			lifecycleHooks: sp.LifecycleHooks,
			settings: sp.Pdm.Settings,
			shell: sp.GetRequired<IDesktopShellService>() );
	}

	internal static HackSettingsViewModel CreateHackSettings( IEditionServiceProvider sp )
	{
		return new HackSettingsViewModel(
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IFilePickerService>(),
			sp.GetRequired<LoginSession>(),
			HackAppHost.OnVaultPathChangedAsync,
			sp.Pdm.OperationLock,
			sp.Pdm.Settings,
			sp.LifecycleHooks );
	}

	internal static OdooSettingsViewModel CreateOdooSettings( IEditionServiceProvider sp )
	{
		return new OdooSettingsViewModel(
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<LoginSession>(),
			sp.GetRequired<FileManagerState>(),
			sp.GetRequired<SearchOdooViewModel>(),
			accountChanged: HackAppHost.OnVaultPathChangedAsync,
			onAuthStateChanged: () => UiDispatcher.RunOrPost( () => sp.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState() ),
			operationLock: sp.Pdm.OperationLock,
			workflow: sp.Pdm.Workflow );
	}

	internal static StatusSettingsViewModel CreateStatusSettings( IEditionServiceProvider sp )
	{
		return new StatusSettingsViewModel(
			sp.GetRequired<StatusDialogViewModel>(),
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<LoginSession>(),
			sp.Pdm.Workflow,
			sp.Pdm.Reads,
			sp.Pdm.OperationLock );
	}

	internal static AboutUpdatesViewModel CreateAboutUpdates( IEditionServiceProvider sp )
	{
		return new AboutUpdatesViewModel(
			sp.Pdm.OperationLock,
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IDesktopShellService>(),
			sp.GetOptional<IEditionBranding>() );
	}

	private static StatusDialogViewModel CreateStatusLog( IEditionServiceProvider sp )
	{
		StatusWindowReporter reporter = sp.GetRequired<StatusWindowReporter>();
		StatusDialogViewModel vm = new(
			sp.GetRequired<IDialogService>(),
			reporter.Cancel,
			reporter.CancelSilent,
			reporter.TogglePause,
			async () =>
			{
				using IDisposable operationLease = sp.Pdm.OperationLock.AcquireOrThrow( "Resume Download" );
				reporter.ShowWindow();
				_ = await sp.Pdm.Workflow.ExecuteResumeDownloadAsync();
				sp.GetRequired<FileManagerState>().MarkStale( FileManagerRefresh.All );
			},
			async () => _ = await sp.Pdm.Workflow.ClearResumableDownloadAsync(),
			async () =>
			{
				PdmResult<DownloadResumeDto?> result = await sp.Pdm.Reads.GetResumableDownloadAsync();
				return result.IsSuccess ? result.Value : null;
			},
			sp.Pdm.OperationLock,
			sp.GetRequired<IDesktopShellService>(),
			sp.Pdm.Settings,
			sp.Pdm.Session );
		UiDispatcher.Post( vm.RefreshResumableDownloadState );
		return vm;
	}

	private static SearchOdooViewModel CreateSearchOdoo( IEditionServiceProvider sp )
	{
		StatusWindowReporter reporter = sp.GetRequired<StatusWindowReporter>();
		FileManagerState fmState = sp.GetRequired<FileManagerState>();
		return new SearchOdooViewModel(
			sp.GetRequired<IQuerySearch>(),
			sp.Pdm.Workflow,
			sp.GetRequired<IEntryFileService>(),
			sp.GetRequired<IDialogService>(),
			reporter,
			HackAppHost.LocateInFileManagerAsync,
			async operation => {
				using StatusWindowReporter.OperationScope scope = reporter.BeginTrackingScope();
				await operation();
				fmState.MarkStale( FileManagerRefresh.All );
				return scope.CompletedWithoutErrors;
			},
			sp.SearchFilters,
			sp.Pdm.Session );
	}

	private static IReadOnlyList<(StatusMessage Status, string Category, string Message)> InspectSettingsStatus( ISettingsProvider settings )
	{
		if( settings is JsonFileSettingsProvider json ) {
			if( json.Errors.Count > 0 ) {
				return [ .. json.Errors.Select( static err => (StatusMessage.ERROR, ProfileStatusCategory.Settings, err) ) ];
			}
			string source = json.Existed ? json.FilePath : "defaults (not yet saved)";
			return [ (StatusMessage.INFO, ProfileStatusCategory.Settings, $"App settings active from {source}.") ];
		}
		return [ (StatusMessage.INFO, ProfileStatusCategory.Settings, "App settings active.") ];
	}

	private static void RegisterKernelWindowPresets( IWindowPresetRegistry presets )
	{
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.MainWindow, "HackPDM", 1280, 820, 760, 520 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.HackFileManager, "Hack File Manager", 1480, 880, 760, 520, DefaultMaximized: true, AssociatedPageType: typeof( HackFileManagerView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.ProfileManager, "Profile Manager", 1000, 600, 640, 440, AssociatedPageType: typeof( ProfileManagerView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.ConfigSettings, "Configuration Settings", 1000, 900, 640, 440, AssociatedPageType: typeof( ConfigurationView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.AppSettings, "Settings", 1280, 820, 640, 440, AssociatedPageType: typeof( ApplicationSettingsView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.ApplicationSettingsView, "Settings", 1280, 820, 640, 440 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.OdooSettings, "Odoo Settings", 660, 560, 480, 320 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.OdooSettingsView, "Odoo Settings", 660, 560, 480, 320 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.HackSettings, "Hack Settings", 620, 340, 480, 320 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.HackSettingsView, "Hack Settings", 620, 340, 480, 320 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.NotLoggedIn, "Not Logged In", 900, 560, 640, 440, AssociatedPageType: typeof( NotLoggedInView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.MessageBox, "Info", 520, 280, 380, 200, AssociatedPageType: typeof( MessageBox ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.StatusDialogView, "Status", 1180, 700, 680, 440, AssociatedPageType: typeof( StatusDialogView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.StatusDialogViewMinimal, "Status", 920, 170, 560, 140, LinuxMinHeight: 320 ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.SearchOdooView, "Search Files", 1160, 760, 680, 440, AssociatedPageType: typeof( SearchOdooView ) ) );
		presets.Register( new WindowPresetRegistration( WindowPresetKeys.SearchOdooViewMinimal, "Search Files", 980, 320, 560, 220 ) );
		presets.Register( new WindowPresetRegistration( "TemplateWindow", "Window", 900, 620, 480, 320 ) );
	}
}

internal sealed class DefaultDesktopFileOpenHandler : IFileOpenHandler
{
	public const string BuiltInId = "kernel.fileOpen.desktopShell";

	public string HandlerId => BuiltInId;
	public int Priority => 1000;

	public bool CanHandle( FileOpenContext context )
	{
		return context is not null && !string.IsNullOrWhiteSpace( context.LocalFilePath );
	}

	public Task<bool> OpenAsync( FileOpenContext context, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( context );
		IDesktopShellService shell = context.Services.GetRequired<IDesktopShellService>();
		return Task.FromResult( shell.OpenFile( context.LocalFilePath ) );
	}
}

internal sealed class KernelWorkflowShutdownHook : IAppLifecycleHook
{
	private static readonly TimeSpan s_shutdownCommitTimeout = TimeSpan.FromSeconds( 3 );

	public string HookId => "kernel.lifecycle.workflowShutdown";
	public int Priority => 0;

	public async ValueTask<bool> OnBeforeShutdownAsync( CancellationToken ct = default )
	{
		if( !HackAppHost.TryGetWorkflow( out IPdmWorkflowService? workflow ) || workflow is null ) {
			return true;
		}

		(string Message, string Title)? prompt = workflow.HasActiveCommit
			? ( "A commit operation is currently running or paused. Closing now will cancel the commit and "
				+ "roll back uncommitted server staging.\n\nClose anyway?", "Commit In Progress" )
			: workflow.OperationLock.IsLocked
				? ( $"{workflow.OperationLock.ActiveOperation ?? "A PDM operation"} is currently in progress. "
					+ "Closing now will cancel it.\n\nClose anyway?", "Operation In Progress" )
				: null;

		if( prompt is not (string message, string title ) ) {
			return true;
		}

		if( !HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) || sp is null ) {
			return true;
		}

		return await sp.GetRequired<IDialogService>().ConfirmAsync( message, title, MessageBoxIcon.Warning );
	}

	public async ValueTask OnShuttingDownAsync( CancellationToken ct = default )
	{
		if( !HackAppHost.TryGetWorkflow( out IPdmWorkflowService? workflow ) || workflow is null ) {
			return;
		}

		bool waitCommitCleanup = await Task.Run( workflow.PrepareForShutdown, ct ).ConfigureAwait( false );
		if( HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) ) {
			sp?.GetOptional<IOperationReporterEvents>()?.CancelSilent();
		}
		if( waitCommitCleanup ) {
			await workflow.WaitActiveCommitCleanupAsync( s_shutdownCommitTimeout ).ConfigureAwait( false );
		}
	}
}

internal sealed class DesktopShellService : IDesktopShellService
{
	public bool OpenFile( string path )
	{
		return ShellLauncher.OpenFile( path );
	}

	public bool OpenFolder( string path )
	{
		return ShellLauncher.OpenFolder( path );
	}

	public bool OpenUrl( string url )
	{
		return ShellLauncher.OpenUrl( url );
	}
}

internal sealed class ClipboardService : IClipboardService
{
	public bool TrySetText( string text, string? logContext = null )
	{
		return ClipboardHelper.TrySetText( text, logContext ?? "Clipboard" );
	}
}

internal sealed class DisplayScaleProvider : IDisplayScaleProvider
{
	public double GetCurrentDpiScale()
	{
		return WindowHelper.GetCurrentDpiScale();
	}
}

internal sealed class DefaultKernelThemeController : IThemeController
{
	private readonly ConditionalWeakTable<Window, FrameworkElement> _attachedWindows = new();

	public bool IsDarkActive { get; private set; }
	public bool HighContrastText { get; private set; }
	public ArgbColor AlternateRowColor => this.IsDarkActive
		? new ArgbColor( 0x0B, 0xE2, 0xE2, 0xE9 )
		: new ArgbColor( 0x09, 0x1A, 0x1B, 0x21 );

	public event Action? ThemeChanged;

	public void ApplyStartupResources( ResourceDictionary resources, ApplicationTheme requestedTheme, AppUiConfig config )
	{
		this.IsDarkActive = requestedTheme == ApplicationTheme.Dark;
		this.HighContrastText = config.Display.HighContrastText;
	}

	public void Attach( Window window )
	{
		ArgumentNullException.ThrowIfNull( window );
		if( window.Content is not FrameworkElement fe ) {
			return;
		}

		if( this._attachedWindows.TryGetValue( window, out FrameworkElement? existing ) ) {
			if( ReferenceEquals( existing, fe ) ) {
				this.SyncFromElement( fe );
				return;
			}
			existing.ActualThemeChanged -= this.OnActualThemeChanged;
		}

		this._attachedWindows.AddOrUpdate( window, fe );
		fe.ActualThemeChanged += this.OnActualThemeChanged;
		this.SyncFromElement( fe );
	}

	public void Detach( Window window )
	{
		ArgumentNullException.ThrowIfNull( window );
		if( this._attachedWindows.TryGetValue( window, out FrameworkElement? fe ) ) {
			fe.ActualThemeChanged -= this.OnActualThemeChanged;
			this._attachedWindows.Remove( window );
		}
	}

	public void SetHighContrastText( bool enabled )
	{
		if( this.HighContrastText == enabled ) {
			return;
		}
		this.HighContrastText = enabled;
		this.ThemeChanged?.Invoke();
	}

	public void NotifyResourcesChanged()
	{
		this.ThemeChanged?.Invoke();
	}

	private void OnActualThemeChanged( FrameworkElement sender, object args )
	{
		this.SyncFromElement( sender );
	}

	private void SyncFromElement( FrameworkElement element )
	{
		bool dark = element.ActualTheme == ElementTheme.Dark;
		if( dark != this.IsDarkActive ) {
			this.IsDarkActive = dark;
			this.ThemeChanged?.Invoke();
		}
	}
}

internal sealed class DefaultKernelTypographyController : ITypographyController
{
	private static readonly FontFamily s_systemFont = new( "XamlAutoFontFamily" );

	public FontFamily CurrentFontFamily => s_systemFont;
	public double EffectiveListFontSize => DisplaySettings.DefaultListFont;
	public double EffectiveChromeFontSize => DisplaySettings.DefaultChromeFont;
	public double EffectiveCellPadX => 8;
	public int CharacterSpacing => 0;
	public double ColumnScale => 1.0;
	public double EffectiveTracking => 0.0;

	public event Action? TypographyChanged { add { } remove { } }

	public double ComputeRowHeight( double baseHeight )
	{
		return Math.Clamp( baseHeight, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight );
	}

	public double ComputeTreeRowHeight()
	{
		return DisplaySettings.DefaultTreeHeight;
	}

	public void ApplyStartupResources( ResourceDictionary resources, AppUiConfig config )
	{
	}

	public void Attach( Window window )
	{
	}

	public void Detach( Window window )
	{
	}

	public void ApplyToElement( FrameworkElement? element )
	{
	}
}

internal sealed class DefaultKernelScrollBehavior : IScrollBehavior
{
	public IDisposable Attach( FrameworkElement host, ScrollProfile profile )
	{
		return DisposeAction.NoOp;
	}
}

internal sealed class DefaultKernelPreviewHost : IPreviewHost
{
	public bool SupportsPopOut => false;
	public bool IsPoppedOut => false;
	public event Action? PopOutStateChanged { add { } remove { } }

	public UIElement? CreateHeaderAction( Func<PreviewSnapshot> getCurrentSnapshot )
	{
		return null;
	}

	public void UpdatePreview( PreviewSnapshot snapshot )
	{
	}

	public void ClosePopOut()
	{
	}

	public void Dispose()
	{
	}
}