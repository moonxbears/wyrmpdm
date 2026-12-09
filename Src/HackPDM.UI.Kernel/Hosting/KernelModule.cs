using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Ops;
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
using HackPDM.Presentation.State;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Core UI module registering Kernel navigation, settings sections, presets, and shared UI services.</summary>
public sealed class KernelModule : IFeatureModule
{
	private static class NavPalette
	{
		private static NavIconColors Colors( uint darkUnsel, uint darkSel, uint lightUnsel, uint lightSel )
			=> new(
				ArgbColor.FromPacked( darkUnsel ), ArgbColor.FromPacked( darkSel ),
				ArgbColor.FromPacked( lightUnsel ), ArgbColor.FromPacked( lightSel ) );

		public static readonly NavIconColors Files = Colors( 0xFF_DFB45E, 0xFF_F5CC72, 0xFF_9A6910, 0xFF_7E5306 );
		public static readonly NavIconColors Profiles = Colors( 0xFF_B59EE8, 0xFF_CCB8FA, 0xFF_674DA6, 0xFF_51388E );
		public static readonly NavIconColors Configs = Colors( 0xFF_E09775, 0xFF_F4AF8E, 0xFF_A65632, 0xFF_8A4220 );
		public static readonly NavIconColors Settings = Colors( 0xFF_A8B6C8, 0xFF_C6D4E6, 0xFF_526176, 0xFF_3C4A5D );
	}

	public string Id => "kernel";
	public int Order => 0;

	public void Configure( IEditionServices services )
	{
		// Kernel navigation pages (Files, Profiles, Configs, Settings — ZERO DependencyGraph!)
		services.Slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			"nav.files", NavPageId.FileManager, typeof( HackFileManagerView ), WindowPresetKeys.HackFileManager,
			Order: 10, "FilesRailItem", "\uE8B7", "Files", "Hack File Manager (Ctrl+1)",
			NavPalette.Files, RequiresActiveSession: true ) );
		services.Slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			"nav.profiles", NavPageId.ProfileManager, typeof( ProfileManagerView ), WindowPresetKeys.ProfileManager,
			Order: 30, "ProfilesRailItem", "\uE77B", "Profiles", "Profile Manager (Ctrl+3)",
			NavPalette.Profiles, AllowOnVersionMismatch: true ) );
		services.Slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			"nav.configs", NavPageId.Configuration, typeof( ConfigurationView ), WindowPresetKeys.ConfigSettings,
			Order: 40, "ConfigsRailItem", "\uE9E9", "Configs", "Server & Folder Configurations (Ctrl+4)",
			NavPalette.Configs, AllowOnVersionMismatch: true ) );
		services.Slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			"nav.settings", NavPageId.Settings, typeof( ApplicationSettingsView ), WindowPresetKeys.AppSettings,
			Order: 100, "SettingsRailItem", "\uE713", "Settings", "Settings",
			NavPalette.Settings, AllowOnVersionMismatch: true, PinToBottom: true ) );

		// Kernel Settings sections (Status + About & Updates — ZERO Theme or Typography!)
		services.Slots.Add( UiSlotKeys.SettingsSections, new SettingsSectionContribution(
			"settings.status", ApplicationSettingsView.StatusSectionKey, "Status", "\uE8FD",
			ArgbColor.FromPacked( 0xFF_6DCA8D ), ArgbColor.FromPacked( 0xFF_1F7C45 ),
			typeof( StatusSettingsView ), Order: 20 ) );
		services.Slots.Add( UiSlotKeys.SettingsSections, new SettingsSectionContribution(
			"settings.about", ApplicationSettingsView.AboutSectionKey, "About & Updates", "\uE895",
			ArgbColor.FromPacked( 0xFF_66C4C8 ), ArgbColor.FromPacked( 0xFF_157880 ),
			typeof( AboutUpdatesView ), Order: 40 ) );

		RegisterKernelWindowPresets( services.WindowPresets );

		// Kernel UI services & state
		services.Ui.TryAdd<IUiConfigStore>( _ => new UiConfigStore() );
		services.Ui.TryAdd<IDisplayScaleProvider>( _ => new DisplayScaleProvider() );
		services.Ui.TryAdd<IClipboardService>( _ => new ClipboardService() );
		services.Ui.TryAdd<IDesktopShellService>( _ => new DesktopShellService() );
		services.Ui.TryAdd<IFilePickerService>( _ => new FilePickerService() );
		services.Ui.TryAdd<INavigationService>( _ => new NavigationService() );
		services.Ui.TryAdd<ISettingsNavigationService>( sp => new SettingsNavigationService( sp.GetRequired<INavigationService>() ) );
		services.Ui.TryAdd<IDockablePanelService>( sp => new DockablePanelService(
			sp.GetRequired<IUiConfigStore>(),
			sp.Pdm.Session ) );
		services.Ui.TryAdd<IDialogService>( _ => new DialogService() );

		// Shared session & view-model backing services
		services.Ui.TryAdd( sp => ( (SealedPdmServices)sp.Pdm ).LoginSession );
		services.Ui.TryAdd( _ => new FileManagerState() );
		services.Ui.TryAdd<IEntryFileService>( sp => new EntryFileService( sp.Pdm.OperationLock ) );
		services.Ui.TryAdd<IQueryEntryDetails>( sp => new QueryEntryDetails( sp.Pdm.OperationLock ) );
		services.Ui.TryAdd<IQueryTree>( _ => new QueryTree() );
		services.Ui.TryAdd<IQueryEntryList>( _ => new QueryEntryList() );
		services.Ui.TryAdd<IQuerySearch>( _ => new QuerySearch() );
		services.Ui.TryAdd( sp => new StatusWindowReporter(
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IDockablePanelService>(),
			() => sp.GetOptional<StatusDialogViewModel>() ) );
		services.Ui.TryAdd<IOperationReporter>( sp => sp.GetRequired<StatusWindowReporter>() );
		services.Ui.TryAdd( sp => CreateStatusLog( sp ) );
		services.Ui.TryAdd( sp => CreateSearchOdoo( sp ) );

		// Safe default fallbacks (overridden by LiteDefaultModule / FullEditionModule at Order = 100)
		services.Ui.TryAdd<IThemeController>( _ => new DefaultKernelThemeController() );
		services.Ui.TryAdd<ITypographyController>( _ => new DefaultKernelTypographyController() );
		services.Ui.TryAdd<IScrollBehavior>( _ => new DefaultKernelScrollBehavior() );
		services.Ui.TryAdd<IFolderTreeDecorator>( _ => new DefaultKernelFolderTreeDecorator() );
		services.Ui.TryAdd<IPreviewHost>( _ => new DefaultKernelPreviewHost() );
	}

	internal static HackFileManagerViewModel CreateFileManager( IEditionServiceProvider sp )
	{
		SealedPdmServices sealedPdm = (SealedPdmServices)sp.Pdm;
		return new HackFileManagerViewModel(
			sp.GetRequired<FileManagerState>(),
			sealedPdm.GetOrCreateWorkflow(),
			sp.GetRequired<IEntryFileService>(),
			sp.GetRequired<IQueryEntryDetails>(),
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IOperationReporter>(),
			sp.GetRequired<IQueryTree>(),
			sp.GetRequired<IQueryEntryList>(),
			sp.Pdm.LocalFiles,
			sp.GetRequired<IFilePickerService>(),
			sp.GetRequired<IUiConfigStore>(),
			sp.GetRequired<IClipboardService>(),
			sp.Pdm.Session,
			sp.GetRequired<StatusDialogViewModel>() );
	}

	internal static ProfileManagerViewModel CreateProfileManager( IEditionServiceProvider sp )
		=> new(
			sp.GetRequired<LoginSession>(),
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IFilePickerService>(),
			sp.GetRequired<INavigationService>(),
			HackAppHost.OnVaultPathChangedAsync,
			() => InspectSettingsStatus( sp.Pdm.Settings ),
			sp.GetRequired<SearchOdooViewModel>(),
			() => UiDispatcher.RunOrPost( () => sp.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState() ),
			sp.Pdm.OperationLock,
			sp.Pdm.Reads,
			sp.GetRequired<IDockablePanelService>() );

	internal static HackSettingsViewModel CreateHackSettings( IEditionServiceProvider sp )
		=> new(
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IFilePickerService>(),
			sp.GetRequired<LoginSession>(),
			HackAppHost.OnVaultPathChangedAsync,
			sp.Pdm.OperationLock );

	internal static OdooSettingsViewModel CreateOdooSettings( IEditionServiceProvider sp )
		=> new(
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<LoginSession>(),
			sp.GetRequired<FileManagerState>(),
			sp.GetRequired<SearchOdooViewModel>(),
			onAuthStateChanged: () => UiDispatcher.RunOrPost( () => sp.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState() ),
			operationLock: sp.Pdm.OperationLock );

	internal static StatusSettingsViewModel CreateStatusSettings( IEditionServiceProvider sp )
		=> new(
			sp.GetRequired<StatusDialogViewModel>(),
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<LoginSession>(),
			( (SealedPdmServices)sp.Pdm ).GetOrCreateWorkflow(),
			sp.Pdm.OperationLock );

	internal static AboutUpdatesViewModel CreateAboutUpdates( IEditionServiceProvider sp )
		=> new(
			sp.Pdm.OperationLock,
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IDesktopShellService>() );

	private static StatusDialogViewModel CreateStatusLog( IEditionServiceProvider sp )
	{
		SealedPdmServices sealedPdm = (SealedPdmServices)sp.Pdm;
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
				await sealedPdm.GetOrCreateWorkflow().ResumeDownloadAsync();
				sp.GetRequired<FileManagerState>().MarkStale( FileManagerRefresh.All );
			},
			() =>
			{
				if( sealedPdm.IsWorkflowCreated )
					sealedPdm.GetOrCreateWorkflow().ClearResumableDownload();
				else
					OpDownloadResume.Default.Clear();
			},
			() => sealedPdm.IsWorkflowCreated
				? sealedPdm.GetOrCreateWorkflow().GetResumableDownload()
				: PdmWorkflowService.GetStoredResumableDownload(),
			sp.Pdm.OperationLock );
		UiDispatcher.Post( vm.RefreshResumableDownloadState );
		return vm;
	}

	private static SearchOdooViewModel CreateSearchOdoo( IEditionServiceProvider sp )
	{
		SealedPdmServices sealedPdm = (SealedPdmServices)sp.Pdm;
		StatusWindowReporter reporter = sp.GetRequired<StatusWindowReporter>();
		FileManagerState fmState = sp.GetRequired<FileManagerState>();
		return new SearchOdooViewModel(
			sp.GetRequired<IQuerySearch>(),
			sealedPdm.GetOrCreateWorkflow(),
			sp.GetRequired<IEntryFileService>(),
			sp.GetRequired<IDialogService>(),
			reporter,
			HackAppHost.LocateInFileManagerAsync,
			async operation =>
			{
				using StatusWindowReporter.OperationScope scope = reporter.BeginTrackingScope();
				await operation();
				fmState.MarkStale( FileManagerRefresh.All );
				return scope.CompletedWithoutErrors;
			} );
	}

	private static IReadOnlyList<(StatusMessage Status, string Category, string Message)> InspectSettingsStatus( ISettingsProvider settings )
	{
		if( settings is JsonFileSettingsProvider json )
		{
			if( json.Errors.Count > 0 )
				return [ .. json.Errors.Select( err => ( StatusMessage.ERROR, ProfileStatusCategory.Settings, err ) ) ];
			string source = json.Existed ? json.FilePath : "defaults (not yet saved)";
			return [ ( StatusMessage.INFO, ProfileStatusCategory.Settings, $"App settings active from {source}." ) ];
		}
		return [ ( StatusMessage.INFO, ProfileStatusCategory.Settings, "App settings active." ) ];
	}

	private static void RegisterKernelWindowPresets( IWindowPresetRegistry presets )
	{
		presets.Register( new( WindowPresetKeys.MainWindow, "HackPDM", 1280, 820, 760, 520 ) );
		presets.Register( new( WindowPresetKeys.HackFileManager, "Hack File Manager", 1480, 880, 760, 520, DefaultMaximized: true, AssociatedPageType: typeof( HackFileManagerView ) ) );
		presets.Register( new( WindowPresetKeys.ProfileManager, "Profile Manager", 1000, 600, 640, 440, AssociatedPageType: typeof( ProfileManagerView ) ) );
		presets.Register( new( WindowPresetKeys.ConfigSettings, "Configuration Settings", 1000, 900, 640, 440, AssociatedPageType: typeof( ConfigurationView ) ) );
		presets.Register( new( WindowPresetKeys.AppSettings, "Settings", 1280, 820, 640, 440, AssociatedPageType: typeof( ApplicationSettingsView ) ) );
		presets.Register( new( WindowPresetKeys.ApplicationSettingsView, "Settings", 1280, 820, 640, 440 ) );
		presets.Register( new( WindowPresetKeys.OdooSettings, "Odoo Settings", 660, 560, 480, 320 ) );
		presets.Register( new( WindowPresetKeys.OdooSettingsView, "Odoo Settings", 660, 560, 480, 320 ) );
		presets.Register( new( WindowPresetKeys.HackSettings, "Hack Settings", 620, 340, 480, 320 ) );
		presets.Register( new( WindowPresetKeys.HackSettingsView, "Hack Settings", 620, 340, 480, 320 ) );
		presets.Register( new( WindowPresetKeys.NotLoggedIn, "Not Logged In", 900, 560, 640, 440, AssociatedPageType: typeof( NotLoggedInView ) ) );
		presets.Register( new( WindowPresetKeys.MessageBox, "Info", 520, 280, 380, 200, AssociatedPageType: typeof( MessageBox ) ) );
		presets.Register( new( WindowPresetKeys.StatusDialogView, "Status", 1180, 700, 680, 440, AssociatedPageType: typeof( StatusDialogView ) ) );
		presets.Register( new( WindowPresetKeys.StatusDialogViewMinimal, "Status", 920, 170, 560, 140, LinuxMinHeight: 320 ) );
		presets.Register( new( WindowPresetKeys.SearchOdooView, "Search Files", 1160, 760, 680, 440, AssociatedPageType: typeof( SearchOdooView ) ) );
		presets.Register( new( WindowPresetKeys.SearchOdooViewMinimal, "Search Files", 980, 320, 560, 220 ) );
		presets.Register( new( "TemplateWindow", "Window", 900, 620, 480, 320 ) );
	}
}

internal sealed class DesktopShellService : IDesktopShellService
{
	public bool OpenFile( string path ) => ShellLauncher.OpenFile( path );
	public bool OpenFolder( string path ) => ShellLauncher.OpenFolder( path );
	public bool OpenUrl( string url ) => ShellLauncher.OpenUrl( url );
}

internal sealed class ClipboardService : IClipboardService
{
	public bool TrySetText( string text, string? logContext = null )
		=> ClipboardHelper.TrySetText( text, logContext ?? "Clipboard" );
}

internal sealed class DisplayScaleProvider : IDisplayScaleProvider
{
	public double GetCurrentDpiScale() => WindowHelper.GetCurrentDpiScale();
}

internal sealed class SettingsNavigationService( INavigationService navigation ) : ISettingsNavigationService
{
	public void OpenSettingsSection( string sectionKey )
	{
		ApplicationSettingsView.RequestInitialSection( sectionKey );
		navigation.NavigateTo( NavPageId.Settings );
	}
}

internal sealed class DefaultKernelThemeController : IThemeController
{
	public bool IsDarkActive { get; private set; }
	public bool HighContrastText { get; private set; }
	public ArgbColor AlternateRowColor => IsDarkActive
		? new ArgbColor( 0x0B, 0xE2, 0xE2, 0xE9 )
		: new ArgbColor( 0x09, 0x1A, 0x1B, 0x21 );

	public event Action? ThemeChanged;

	public void ApplyStartupResources( ResourceDictionary resources, ApplicationTheme requestedTheme, AppUiConfig config )
	{
		IsDarkActive = requestedTheme == ApplicationTheme.Dark;
		HighContrastText = config.Display.HighContrastText;
	}

	public void Attach( Window window )
	{
		if( window.Content is FrameworkElement fe )
		{
			bool dark = fe.ActualTheme == ElementTheme.Dark;
			if( dark != IsDarkActive )
			{
				IsDarkActive = dark;
				ThemeChanged?.Invoke();
			}
			fe.ActualThemeChanged += ( s, _ ) =>
			{
				bool next = s.ActualTheme == ElementTheme.Dark;
				if( next != IsDarkActive )
				{
					IsDarkActive = next;
					ThemeChanged?.Invoke();
				}
			};
		}
	}

	public void SetHighContrastText( bool enabled )
	{
		if( HighContrastText == enabled )
			return;
		HighContrastText = enabled;
		ThemeChanged?.Invoke();
	}
}

internal sealed class DefaultKernelTypographyController : ITypographyController
{
	private static readonly FontFamily SystemFont = new( "XamlAutoFontFamily" );

	public FontFamily CurrentFontFamily => SystemFont;
	public double EffectiveListFontSize => DisplaySettings.DefaultListFont;
	public double EffectiveChromeFontSize => DisplaySettings.DefaultChromeFont;
	public double EffectiveCellPadX => 8;
	public int CharacterSpacing => 0;
	public double ColumnScale => 1.0;
	public double EffectiveTracking => 0.0;

	public event Action? TypographyChanged { add { } remove { } }

	public double ComputeRowHeight( double baseHeight ) => Math.Clamp( baseHeight, DisplaySettings.MinRowHeight, DisplaySettings.MaxRowHeight );
	public double ComputeTreeRowHeight() => DisplaySettings.DefaultTreeHeight;
	public void ApplyStartupResources( ResourceDictionary resources, AppUiConfig config ) { }
	public void Attach( Window window ) { }
	public void ApplyToElement( FrameworkElement? element ) { }
}

internal sealed class DefaultKernelScrollBehavior : IScrollBehavior
{
	public IDisposable Attach( FrameworkElement host, ScrollProfile profile )
		=> HackPDM.Presentation.Contracts.DisposeAction.NoOp;
}

internal sealed class DefaultKernelFolderTreeDecorator : IFolderTreeDecorator
{
	public UIElement? CreateHeaderToggle( TreeView tree, Func<TreeViewNode?> getSelectedNode ) => null;
	public UIElement? CreateItemLeadingElement( TreeData nodeData ) => null;
	public void OnSelectionChanged( TreeView tree, TreeViewNode? selectedNode ) { }
	public void OnBranchStructureChanged( TreeView tree, TreeViewNode? selectedNode ) { }
	public void OnThemeOrLayoutChanged( TreeView tree, TreeViewNode? selectedNode, bool refreshBrushes = true ) { }
}

internal sealed class DefaultKernelPreviewHost : IPreviewHost
{
	public bool SupportsPopOut => false;
	public bool IsPoppedOut => false;
	public event Action? PopOutStateChanged { add { } remove { } }
	public UIElement? CreateHeaderAction( Func<PreviewSnapshot> getCurrentSnapshot ) => null;
	public void UpdatePreview( PreviewSnapshot snapshot ) { }
	public void ClosePopOut() { }
	public void Dispose() { }
}
