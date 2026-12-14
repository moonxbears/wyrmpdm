using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Shell;
using HackPDM.Storage;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HackPDM;

/// <summary>Application entry point, crash handlers, 4-phase host boot, theme/typography setup, and deterministic shutdown.</summary>
public sealed partial class HackApp : Application
{
	public static HomeView? HomePage => HomeView.Current;
	public static Window? Window => WindowHelper.MainWindow;

	private static int s_terminating;

	private bool _shutdownCompleted;
	private bool _shutdownInProgress;
	private Task? _tempDirTask;
	private Task? _windowClosedShutdownTask;

	public HackApp()
	{
		// Phase 0 (RegisterSchema) runs BEFORE AppSettingsStore.StartPreload(); Phase 1 (Configure) follows immediately.
		IEditionServiceProvider sp = HackAppHost.Build(
			this.ConfigureEditionModules,
			afterSchemaRegistered: AppSettingsStore.StartPreload );
#if !WINDOWS
		if( sp.GetOptional<ITypographyController>()?.CurrentFontFamily?.Source is { Length: > 0 } fontUri
			&& fontUri.StartsWith( "ms-appx://", StringComparison.OrdinalIgnoreCase ) ) {
			Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = fontUri;
		}
		CompositionProgressRingVisualSourceProvider.Install();
#endif
		this.InitializeComponent();
#if !WINDOWS
		SupplementalBindableMetadataProvider.Install();
#endif
		this.RegisterCrashHandlers();

		AppUiConfig defaults = new();
		IThemeController? theme = sp.GetOptional<IThemeController>();
		theme?.ApplyStartupResources( this.Resources, this.RequestedTheme, defaults );
		if( theme is not null ) {
			this.SyncRequestedTheme( theme.IsDarkActive );
		}
		sp.GetOptional<ITypographyController>()?.ApplyStartupResources( this.Resources, defaults );
	}

	partial void ConfigureEditionModules( HackAppHostBuilder builder );

	private void SyncRequestedTheme( bool isDark )
	{
		ApplicationTheme target = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
		try {
			if( this.RequestedTheme != target ) {
				this.RequestedTheme = target;
			}
		} catch( Exception ex ) {
			HackLogger.Debug( "App", $"Could not sync RequestedTheme: {ex.Message}", ex );
		}
	}

	private void RegisterCrashHandlers()
	{
		this.UnhandledException += ( _, e ) => WriteCrashAndTerminate(
			"App.UnhandledException",
			e.Exception,
			$"ActivePage={HomePage?.CurrentPageType?.Name ?? "none"}",
			logDumpPath: true );

		AppDomain.CurrentDomain.UnhandledException += ( _, e ) => WriteCrashAndTerminate(
			"AppDomain.UnhandledException",
			e.ExceptionObject as Exception,
			$"IsTerminating={e.IsTerminating}",
			logDumpPath: false );

		TaskScheduler.UnobservedTaskException += ( _, e ) => {
			HackLogger.Error( "TaskScheduler", "Unobserved task exception", e.Exception );
			e.SetObserved();
		};
	}

	private static void WriteCrashAndTerminate(
		string source,
		Exception? ex,
		string? context = null,
		bool logDumpPath = false )
	{
		try {
			string? dump = HackLogger.WriteCrashDump( source, ex, ClientUpdate.CurrentText, context: context );
			if( logDumpPath ) {
				HackLogger.Critical( "App", $"Fatal UI unhandled exception; crash dump: {dump ?? "(unavailable)"}" );
			} else if( ex is not null ) {
				HackLogger.Critical( "App", $"Fatal error in {source}: {ex.Message}", ex );
			}
		} catch( Exception logEx ) {
			Console.Error.WriteLine( $"Failed writing crash dump for {source}: {logEx}" );
		}
		TerminateIfNotSmokeTest();
	}

	private static bool IsSmokeTestActive()
	{
		return HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.GetOptional<ISmokeTestBootstrap>()?.IsEnabled == true;
	}

	private static void TerminateIfNotSmokeTest()
	{
		if( IsSmokeTestActive() || Interlocked.Exchange( ref s_terminating, 1 ) != 0 ) {
			return;
		}
		HackAppHost.ShutdownOnCrash();
		Environment.Exit( 1 );
	}

	internal static async Task ShutdownForUpdateAsync( CancellationToken ct = default )
	{
		await RunSafeAsync( "capture layout state before update exit", async () => {
			if( UiDispatcher.Current.HasThreadAccess ) {
				CaptureAllStateSafe( logErrors: true );
			} else {
				await UiDispatcher.Current.RunAsync( () => CaptureAllStateSafe( logErrors: true ), ct ).ConfigureAwait( false );
			}
		} ).ConfigureAwait( false );
		await HackAppHost.ShutdownAsync( ct ).ConfigureAwait( false );
	}

	protected override async void OnLaunched( LaunchActivatedEventArgs args )
	{
		try {
			MainWindow mainWindow = new();
			WindowHelper.MainWindow = mainWindow;
			HackAppHost.InitializeDispatcher( mainWindow.DispatcherQueue );
			mainWindow.SetWindowType( AppWindowPresenterKind.Overlapped );
			X11WindowInterop.KeepRenderChildInSync( mainWindow );
			if( mainWindow.AppWindow is { } appWindow ) {
				appWindow.Closing += this.MainWindow_Closing;
			}
			mainWindow.Closed += this.Window_Closed;

			await AppSettingsStore.EnsureLoadedAsync();
			IEditionServiceProvider sp = HackAppHost.Services;
			IUiConfigStore configStore = sp.GetRequired<IUiConfigStore>();
			this.ApplySavedThemeAndTypography( sp, configStore.GlobalData );
			HackAppHost.InitializeDefaults();

			// Phase 2: Async module initialization after settings and defaults are loaded.
			await HackAppHost.StartAsync();

			WindowPreset startupPreset =
				WindowHelper.ApplyMainWindowStartupState( mainWindow, WindowPresetKeys.ProfileManager );
			HomeView home = new( sp );
			mainWindow.ContentFrame.Content = home;

			sp.GetOptional<IThemeController>()?.Attach( mainWindow );
			sp.GetOptional<ITypographyController>()?.Attach( mainWindow );
			sp.GetOptional<IWindowTracker>()?.Track( mainWindow );

			mainWindow.Activate();
			WindowHelper.FinishActivation( mainWindow, startupPreset );

			this.EnsureTempDirectoryAsync();
			HackLogger.Info(
				"App",
				$"HackPDM {ClientUpdate.CurrentText} started "
				+ $"(UI config loaded={configStore.GlobalData.IsLoadedFromFile}, logs={HackLogger.LogDirectory})" );

			// Phase 3: Shell-ready hooks (opt-in automation/smoke bootstraps and shell UI extensions).
			await HackAppHost.NotifyShellReadyAsync();
		} catch( Exception ex ) {
			WriteCrashAndTerminate( "App.OnLaunched", ex );
		}
	}

	private void ApplySavedThemeAndTypography( IEditionServiceProvider sp, AppUiConfig config )
	{
		IThemeController? theme = sp.GetOptional<IThemeController>();
		theme?.ApplyStartupResources( this.Resources, this.RequestedTheme, config );
#if !WINDOWS
		if( theme is not null ) {
			this.SyncRequestedTheme( theme.IsDarkActive );
		}
#endif
		sp.GetOptional<ITypographyController>()?.ApplyStartupResources( this.Resources, config );
	}

	private void EnsureTempDirectoryAsync()
	{
		if( string.IsNullOrEmpty( PdmConstants.TemporaryPath ) ) {
			return;
		}
		string tempPath = PdmConstants.TemporaryPath;
		this._tempDirTask = Task.Run( () => {
			try {
				Directory.CreateDirectory( tempPath );
			} catch( Exception ex ) {
				HackLogger.Warn( "App", $"Could not create temp dir '{tempPath}': {ex.Message}", ex );
			}
		} );
	}

	private async void MainWindow_Closing( AppWindow sender, AppWindowClosingEventArgs args )
	{
		if( this._shutdownCompleted || IsSmokeTestActive() ) {
			return;
		}

		args.Cancel = true;
		if( this._shutdownInProgress ) {
			return;
		}

		this._shutdownInProgress = true;
		bool approved = await HackAppHost.RequestShutdownApprovalAsync();
		if( !approved ) {
			this._shutdownInProgress = false;
			return;
		}

		CaptureAllStateSafe( logErrors: true );
		try {
			await HackAppHost.ShutdownAsync();
		} catch( Exception ex ) {
			HackLogger.Warn( "App", $"Host shutdown encountered an error: {ex.Message}", ex );
		} finally {
			this._shutdownCompleted = true;
			this._shutdownInProgress = false;
		}

		Window?.Close();
	}

	private void Window_Closed( object sender, WindowEventArgs args )
	{
		if( sender is Window closedWindow && HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) ) {
			sp?.GetOptional<IThemeController>()?.Detach( closedWindow );
			sp?.GetOptional<ITypographyController>()?.Detach( closedWindow );
		}

		if( this._shutdownCompleted ) {
			return;
		}

		if( IsSmokeTestActive() ) {
			this._shutdownCompleted = true;
			CaptureAllStateSafe( logErrors: false );
			_ = AppSettingsStore.BeginFlushFromUiThread();
			return;
		}

		if( this._shutdownInProgress ) {
			return;
		}

		this._shutdownInProgress = true;
		this._shutdownCompleted = true;
		CaptureAllStateSafe( logErrors: false );
		this._windowClosedShutdownTask = Task.Run( async () => {
			try {
				await HackAppHost.ShutdownAsync().WaitAsync( TimeSpan.FromSeconds( 4 ) ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( "App", $"Host shutdown on window close failed: {ex.Message}", ex );
			}
		} );
	}

	private static void CaptureAllStateSafe( bool logErrors )
	{
		try {
			HomePage?.CaptureLayoutState();
			WindowStateTracker.CaptureAllTrackedLayouts();
		} catch( Exception ex ) {
			if( logErrors ) {
				HackLogger.Warn( "App", $"Could not capture window/layout state on close: {ex.Message}", ex );
			}
		}
	}

	private static async Task RunSafeAsync( string what, Func<Task> action )
	{
		try {
			await action().ConfigureAwait( false );
		} catch( Exception ex ) {
			HackLogger.Warn( "App", $"Could not {what}: {ex.Message}", ex );
		}
	}
}