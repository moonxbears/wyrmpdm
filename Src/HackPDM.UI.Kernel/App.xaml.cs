using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Windowing;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HackPDM;

/// <summary>Application entry point, crash handlers, startup theme/typography setup, and main window lifecycle.</summary>
public sealed partial class HackApp : Application
{
	public static HomeView? HomePage => HomeView.Current;
	public static Window? Window => WindowHelper.MainWindow;

	private static readonly TimeSpan ShutdownStopTimeout = TimeSpan.FromSeconds( 3 );
	private static int _terminating;

	private bool _closeSaveCompleted;
	private bool _closeSaveInProgress;

	public HackApp()
	{
		AppSettingsStore.StartPreload();
		IEditionServiceProvider sp = HackAppHost.Build( ConfigureEditionModules );
#if !WINDOWS
		if( sp.GetOptional<ITypographyController>()?.CurrentFontFamily?.Source is { Length: > 0 } fontUri
			&& fontUri.StartsWith( "ms-appx://", StringComparison.OrdinalIgnoreCase ) )
		{
			Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = fontUri;
		}
		CompositionProgressRingVisualSourceProvider.Install();
#endif
		InitializeComponent();
#if !WINDOWS
		SupplementalBindableMetadataProvider.Install();
#endif
		RegisterCrashHandlers();

		AppUiConfig defaults = new();
		IThemeController? theme = sp.GetOptional<IThemeController>();
		theme?.ApplyStartupResources( Resources, RequestedTheme, defaults );
		if( theme is not null )
			SyncRequestedTheme( theme.IsDarkActive );
		sp.GetOptional<ITypographyController>()?.ApplyStartupResources( Resources, defaults );
	}

	partial void ConfigureEditionModules( HackAppHostBuilder builder );

	private void SyncRequestedTheme( bool isDark )
	{
		ApplicationTheme target = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
		try
		{
			if( RequestedTheme != target )
				RequestedTheme = target;
		}
		catch { }
	}

	private void RegisterCrashHandlers()
	{
		UnhandledException += ( _, e ) => WriteCrashAndTerminate(
			"App.UnhandledException",
			e.Exception,
			$"ActivePage={HomePage?.ContentFrame.CurrentSourcePageType?.Name ?? "none"}",
			logDumpPath: true );

		AppDomain.CurrentDomain.UnhandledException += ( _, e ) => WriteCrashAndTerminate(
			"AppDomain.UnhandledException",
			e.ExceptionObject as Exception,
			$"IsTerminating={e.IsTerminating}",
			logDumpPath: false );

		TaskScheduler.UnobservedTaskException += ( _, e ) =>
		{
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
		try
		{
			string? dump = HackLogger.WriteCrashDump( source, ex, ClientUpdate.CurrentText, context: context );
			if( logDumpPath )
				HackLogger.Critical( "App", $"Fatal UI unhandled exception; crash dump: {dump ?? "(unavailable)"}" );
			else if( ex is not null )
				HackLogger.Critical( "App", $"Fatal error in {source}: {ex.Message}", ex );
		}
		catch { }
		TerminateIfNotSmokeTest();
	}

	private static bool IsSmokeTestActive()
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.GetOptional<ISmokeTestBootstrap>()?.IsEnabled == true;

	private static void StopAutomationQuiet()
	{
		if( HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) )
			RunQuiet( () => sp?.GetOptional<IUiAutomationBootstrap>()?.Stop() );
	}

	private static Task StopAutomationAsync( CancellationToken ct )
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.GetOptional<IUiAutomationBootstrap>() is { } auto
			? auto.StopAsync( ct ).WaitAsync( ShutdownStopTimeout, ct )
			: Task.CompletedTask;

	private static void TerminateIfNotSmokeTest()
	{
		if( IsSmokeTestActive() || Interlocked.Exchange( ref _terminating, 1 ) != 0 )
			return;
		StopAutomationQuiet();
		RunQuiet( HackAppHost.DisposeLocalFilesIfCreated );
		Environment.Exit( 1 );
	}

	internal static async Task ShutdownForUpdateAsync( CancellationToken ct = default )
	{
		await RunSafeAsync( "capture layout state before update exit", async () =>
		{
			if( UiDispatcher.Current.HasThreadAccess )
				WindowStateTracker.CaptureAllTrackedLayouts();
			else
				await UiDispatcher.Current.RunAsync( WindowStateTracker.CaptureAllTrackedLayouts, ct ).ConfigureAwait( false );
		} );
		await FlushAndStopServicesAsync( "before update exit", disposeLocalFiles: true, ct ).ConfigureAwait( false );
	}

	protected override async void OnLaunched( LaunchActivatedEventArgs args )
	{
		try
		{
			MainWindow mainWindow = new();
			WindowHelper.MainWindow = mainWindow;
			HackAppHost.InitializeDispatcher( mainWindow.DispatcherQueue );
			mainWindow.SetWindowType( AppWindowPresenterKind.Overlapped );
			X11WindowInterop.KeepRenderChildInSync( mainWindow );
			if( mainWindow.AppWindow is { } appWindow )
				appWindow.Closing += MainWindow_Closing;
			mainWindow.Closed += Window_Closed;

			await AppSettingsStore.EnsureLoadedAsync();
			IEditionServiceProvider sp = HackAppHost.Services;
			IUiConfigStore configStore = sp.GetRequired<IUiConfigStore>();
			ApplySavedThemeAndTypography( sp, configStore.GlobalData );
			HackAppHost.InitializeDefaults();

			WindowPreset startupPreset =
				WindowHelper.ApplyMainWindowStartupState( mainWindow, WindowPresetKeys.ProfileManager );
			HomeView home = new();
			mainWindow.ContentFrame.Content = home;

			sp.GetOptional<IThemeController>()?.Attach( mainWindow );
			sp.GetOptional<ITypographyController>()?.Attach( mainWindow );
			sp.GetOptional<IWindowTracker>()?.Track( mainWindow );

			mainWindow.Activate();
			WindowHelper.FinishActivation( mainWindow, startupPreset );

			EnsureTempDirectoryAsync();
			HackLogger.Info(
				"App",
				$"HackPDM {ClientUpdate.CurrentText} started "
				+ $"(UI config loaded={configStore.GlobalData.IsLoadedFromFile}, logs={HackLogger.LogDirectory})" );

			sp.GetOptional<IUiAutomationBootstrap>()?.Initialize( mainWindow );
			if( sp.GetOptional<ISmokeTestBootstrap>() is { IsEnabled: true } smoke )
				smoke.Start();
		}
		catch( Exception ex )
		{
			WriteCrashAndTerminate( "App.OnLaunched", ex );
		}
	}

	private void ApplySavedThemeAndTypography( IEditionServiceProvider sp, AppUiConfig config )
	{
		IThemeController? theme = sp.GetOptional<IThemeController>();
		theme?.ApplyStartupResources( Resources, RequestedTheme, config );
#if !WINDOWS
		if( theme is not null )
			SyncRequestedTheme( theme.IsDarkActive );
#endif
		sp.GetOptional<ITypographyController>()?.ApplyStartupResources( Resources, config );
	}

	private static void EnsureTempDirectoryAsync()
	{
		if( string.IsNullOrEmpty( PdmConstants.TemporaryPath ) )
			return;
		string tempPath = PdmConstants.TemporaryPath;
		_ = Task.Run( () =>
		{
			try
			{
				Directory.CreateDirectory( tempPath );
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "App", $"Could not create temp dir '{tempPath}': {ex.Message}", ex );
			}
		} );
	}

	private async void MainWindow_Closing( AppWindow sender, AppWindowClosingEventArgs args )
	{
		if( _closeSaveCompleted || IsSmokeTestActive() )
			return;

		args.Cancel = true;
		if( _closeSaveInProgress )
			return;

		_closeSaveInProgress = true;
		if( HackAppHost.TryGetWorkflow( out IPdmWorkflowService? workflow ) && workflow is not null )
		{
			if( !await ConfirmCloseIfBusyAsync( workflow ) )
			{
				_closeSaveInProgress = false;
				return;
			}
			await RunSafeAsync( "flush active workflow state on close", () => PrepareWorkflowShutdownAsync( workflow ) );
		}

		CaptureAllStateSafe( logErrors: true );
		try
		{
			await FlushAndStopServicesAsync( "on close", disposeLocalFiles: false );
		}
		finally
		{
			_closeSaveCompleted = true;
			_closeSaveInProgress = false;
		}
		Window?.Close();
	}

	private static async Task<bool> ConfirmCloseIfBusyAsync( IPdmWorkflowService workflow )
	{
		(string msg, string title)? prompt = workflow.HasActiveCommit
			? ( "A commit operation is currently running or paused. Closing now will cancel the commit and "
				+ "roll back uncommitted server staging.\n\nClose anyway?", "Commit In Progress" )
			: workflow.OperationLock.IsLocked
				? ( $"{workflow.OperationLock.ActiveOperation ?? "A PDM operation"} is currently in progress. "
					+ "Closing now will cancel it.\n\nClose anyway?", "Operation In Progress" )
				: null;
		return prompt is not var (m, t)
			|| await HackAppHost.Services.GetRequired<IDialogService>().ConfirmAsync( m, t, MessageBoxIcon.Warning );
	}

	private void Window_Closed( object sender, WindowEventArgs args )
	{
		RunQuiet( HackAppHost.DisposeLocalFilesIfCreated );
		if( IsSmokeTestActive() )
		{
			StopAutomationQuiet();
			if( !_closeSaveCompleted )
			{
				_closeSaveCompleted = true;
				CaptureAllStateSafe( logErrors: false );
				_ = AppSettingsStore.BeginFlushFromUiThread();
			}
			return;
		}
		if( _closeSaveCompleted )
		{
			StopAutomationQuiet();
			Environment.Exit( 0 );
			return;
		}
		if( _closeSaveInProgress )
			return;
		_closeSaveInProgress = true;
		_closeSaveCompleted = true;

		CaptureAllStateSafe( logErrors: false );
		Task flushTask = RunQuiet( () => AppSettingsStore.BeginFlushFromUiThread(), Task.CompletedTask );
		Task stopAutomationTask = RunQuiet( () => StopAutomationAsync( CancellationToken.None ), Task.CompletedTask );
		new Thread( () =>
		{
			try
			{
				RunShutdownFlushAsync( flushTask, stopAutomationTask ).GetAwaiter().GetResult();
			}
			catch { }
			Environment.Exit( 0 );
		} )
		{
			IsBackground = false,
			Name = "UiConfigShutdownSave",
		}.Start();
	}

	private static async Task RunShutdownFlushAsync( Task flushTask, Task stopAutomationTask )
	{
		try
		{
			if( HackAppHost.TryGetWorkflow( out IPdmWorkflowService? workflow ) && workflow is not null )
				await PrepareWorkflowShutdownAsync( workflow, runOffThread: false ).ConfigureAwait( false );
		}
		catch { }
		try
		{
			await Task.WhenAll( flushTask, stopAutomationTask, HackLogger.FlushAsync() )
				.WaitAsync( TimeSpan.FromSeconds( 4 ) )
				.ConfigureAwait( false );
		}
		catch { }
	}

	private static async Task FlushAndStopServicesAsync(
		string context,
		bool disposeLocalFiles,
		CancellationToken ct = default )
	{
		await RunSafeAsync(
			$"flush UI config {context}",
			() => HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
				&& sp?.GetOptional<IUiConfigStore>() is { } store
					? store.FlushAsync( ct )
					: Task.CompletedTask )
			.ConfigureAwait( false );
		await RunSafeAsync(
			$"stop automation host {context}",
			() => StopAutomationAsync( ct ) )
			.ConfigureAwait( false );
		if( disposeLocalFiles )
			RunQuiet( HackAppHost.DisposeLocalFilesIfCreated );
		try
		{
			await HackLogger.FlushAsync().ConfigureAwait( false );
		}
		catch { }
	}

	private static void CaptureAllStateSafe( bool logErrors )
	{
		try
		{
			HomePage?.CaptureLayoutState();
			WindowStateTracker.CaptureAllTrackedLayouts();
		}
		catch( Exception ex )
		{
			if( logErrors )
				HackLogger.Warn( "App", $"Could not capture window/layout state on close: {ex.Message}", ex );
		}
	}

	private static async Task PrepareWorkflowShutdownAsync( IPdmWorkflowService workflow, bool runOffThread = true )
	{
		bool waitCommitCleanup = runOffThread
			? await Task.Run( workflow.PrepareForShutdown )
			: workflow.PrepareForShutdown();
		if( HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) )
			sp?.GetOptional<StatusWindowReporter>()?.CancelSilent();
		if( waitCommitCleanup )
			await workflow.WaitActiveCommitCleanupAsync( ShutdownStopTimeout ).ConfigureAwait( false );
	}

	private static async Task RunSafeAsync( string what, Func<Task> action )
	{
		try
		{
			await action().ConfigureAwait( false );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not {what}: {ex.Message}", ex );
		}
	}

	private static void RunQuiet( Action action )
	{
		try
		{
			action();
		}
		catch { }
	}

	private static T RunQuiet<T>( Func<T> action, T fallback )
	{
		try
		{
			return action();
		}
		catch
		{
			return fallback;
		}
	}
}
