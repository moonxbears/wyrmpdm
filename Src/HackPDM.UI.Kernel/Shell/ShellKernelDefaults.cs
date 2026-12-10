using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Status;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Shell;

/// <summary>
/// Registers all built-in Kernel shell, navigation rail, dock panel, Search Vault, Status Drawer,
/// Settings, Configuration, Profile Manager, and Dialog slot contributions, commands, shortcuts,
/// page activators, and component factories.
/// </summary>
internal static class ShellKernelDefaults
{
	// Nav rail & shell IDs
	public const string NavBackId = "kernel.nav.back";
	public const string NavFilesId = "kernel.nav.files";
	public const string NavProfilesId = "kernel.nav.profiles";
	public const string NavConfigsId = "kernel.nav.configs";
	public const string NavSettingsId = "kernel.nav.settings";
	public const string NavDrawerSearchId = "kernel.nav.drawer.search";
	public const string NavDrawerStatusId = "kernel.nav.drawer.status";

	// Dock panel & config factory keys
	public const string DockSearchFactoryKey = "kernel.dock.search";
	public const string DockStatusFactoryKey = "kernel.dock.status";
	public const string ConfigOdooFactoryKey = "kernel.config.odoo";
	public const string ConfigLocalFoldersFactoryKey = "kernel.config.localFolders";
	public const string StatusAutoCloseFactoryKey = "kernel.status.footer.autoClose";

	// Search Vault slot contribution IDs
	public const string SearchSectionFilenameId = "kernel.search.section.filenameScope";
	public const string SearchSectionPropertyId = "kernel.search.section.propertyBuilder";
	public const string SearchFooterSearchId = "kernel.search.footer.search";
	public const string SearchResultsCheckoutMenuId = "kernel.search.results.checkoutMenu";

	// Status Drawer slot contribution IDs
	public const string StatusPillProcessingId = "kernel.status.pill.processing";
	public const string StatusPillInfoId = "kernel.status.pill.info";
	public const string StatusPillWarningsId = "kernel.status.pill.warnings";
	public const string StatusPillErrorsId = "kernel.status.pill.errors";
	public const string StatusFooterPauseId = "kernel.status.footer.pause";
	public const string StatusFooterCancelId = "kernel.status.footer.cancel";
	public const string StatusFooterCloseId = "kernel.status.footer.close";

	// Profile Manager slot contribution IDs
	public const string ProfileActionConfigurationsId = "kernel.profile.actions.configurations";
	public const string ProfileActionTestConnectionId = "kernel.profile.actions.testConnection";
	public const string ProfileActionLoginId = "kernel.profile.actions.login";
	public const string ProfileActionToolsId = "kernel.profile.actions.tools";
	public const string ProfileToolsSaveMenuId = "kernel.profile.tools.saveJson";

	// Canonical command IDs
	public const string CmdShellGoBack = "kernel.cmd.shell.goBack";
	public const string CmdShellToggleSearch = "kernel.cmd.shell.toggleSearch";
	public const string CmdShellToggleStatus = "kernel.cmd.shell.toggleStatus";
	public const string CmdShellNavIndexPrefix = "kernel.cmd.shell.navIndex.";
	public const string CmdSessionGateOpenProfiles = "kernel.cmd.sessionGate.openProfiles";
	public const string CmdSessionGateOpenConfig = "kernel.cmd.sessionGate.openConfig";
	public const string CmdSearchClose = "kernel.cmd.search.close";
	public const string CmdSearchExecute = "kernel.cmd.search.execute";
	public const string CmdSearchAddProperty = "kernel.cmd.search.addProperty";
	public const string CmdSearchSwapSide = "kernel.cmd.search.swapSide";
	public const string CmdSearchMinimal = "kernel.cmd.search.minimal";
	public const string CmdSearchDetach = "kernel.cmd.search.detach";
	public const string CmdSearchDock = "kernel.cmd.search.dock";
	public const string CmdSearchReset = "kernel.cmd.search.reset";
	public const string CmdStatusMinimal = "kernel.cmd.status.minimal";
	public const string CmdStatusDetach = "kernel.cmd.status.detach";
	public const string CmdStatusDock = "kernel.cmd.status.dock";
	public const string CmdStatusClose = "kernel.cmd.status.close";
	public const string CmdStatusResumeDownload = "kernel.cmd.status.resumeDownload";
	public const string CmdStatusClearDownload = "kernel.cmd.status.clearDownload";
	public const string CmdConfigOdooSubmit = "kernel.cmd.config.odoo.submit";
	public const string CmdDialogCancel = "kernel.cmd.dialog.cancel";
	public const string CmdDialogAcceptDefault = "kernel.cmd.dialog.acceptDefault";

	private static class NavPalette
	{
		private static NavIconColors Colors( uint darkUnsel, uint darkSel, uint lightUnsel, uint lightSel )
		{
			return new NavIconColors(
				ArgbColor.FromPacked( darkUnsel ),
				ArgbColor.FromPacked( darkSel ),
				ArgbColor.FromPacked( lightUnsel ),
				ArgbColor.FromPacked( lightSel ) );
		}

		public static readonly NavIconColors Files = Colors( 0xFF_DFB45E, 0xFF_F5CC72, 0xFF_9A6910, 0xFF_7E5306 );
		public static readonly NavIconColors Profiles = Colors( 0xFF_B59EE8, 0xFF_CCB8FA, 0xFF_674DA6, 0xFF_51388E );
		public static readonly NavIconColors Configs = Colors( 0xFF_E09775, 0xFF_F4AF8E, 0xFF_A65632, 0xFF_8A4220 );
		public static readonly NavIconColors Settings = Colors( 0xFF_A8B6C8, 0xFF_C6D4E6, 0xFF_526176, 0xFF_3C4A5D );
	}

	/// <summary>Registers all built-in shell services, slot contributions, commands, and shortcuts in Phase 1.</summary>
	public static void Register( IEditionServices services )
	{
		ArgumentNullException.ThrowIfNull( services );

		ShellKernelRuntime runtime = new();
		services.Ui.TryAdd( _ => runtime );
		services.Ui.TryAdd( sp => {
			runtime.Bind( sp );
			return new ShellHostBridge();
		} );
		services.Ui.TryAdd<IUiShellHost>( static sp => sp.GetRequired<ShellHostBridge>() );
		services.Ui.TryAdd<IOverlayService>( static sp => sp.GetRequired<ShellHostBridge>() );

		RegisterNavAndDockSlots( services.Slots );
		RegisterSearchSlots( services.Slots );
		RegisterStatusSlots( services.Slots, runtime );
		RegisterSettingsAndProfileSlots( services.Slots );
		RegisterCommands( services.Commands, runtime );
		RegisterShortcuts( services.Shortcuts );
	}

	/// <summary>Registers constructor-injected page activators and custom UI component factories in Phase 2.</summary>
	public static void RegisterUiFactories( IPageActivator pages, IUiComponentRegistry components )
	{
		ArgumentNullException.ThrowIfNull( pages );
		ArgumentNullException.ThrowIfNull( components );

		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new HomeView( sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new NotLoggedInView( sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new SearchOdooView( sp.GetRequired<SearchOdooViewModel>(), sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new StatusDialogView( sp.GetRequired<StatusDialogViewModel>(), sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new ApplicationSettingsView( sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new AboutUpdatesView( sp.GetRequired<AboutUpdatesViewModel>(), sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new ConfigurationView( sp );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new HackSettingsView( sp.GetRequired<HackSettingsViewModel>() );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new OdooSettingsView( sp.GetRequired<OdooSettingsViewModel>(), sp.Shortcuts, sp.Commands );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new StatusSettingsView( sp.GetRequired<StatusSettingsViewModel>() );
		}, allowReplace: true );
		pages.RegisterPage( static sp => {
			BindRuntime( sp );
			return new ProfileManagerView( sp.GetRequired<ProfileManagerViewModel>(), sp );
		}, allowReplace: true );

		components.RegisterFactory( new ActivatedPageComponentFactory( DockSearchFactoryKey, typeof( SearchOdooView ) ), allowReplace: true );
		components.RegisterFactory( new ActivatedPageComponentFactory( DockStatusFactoryKey, typeof( StatusDialogView ) ), allowReplace: true );
		components.RegisterFactory( new ActivatedPageComponentFactory( ConfigOdooFactoryKey, typeof( OdooSettingsView ) ), allowReplace: true );
		components.RegisterFactory( new ActivatedPageComponentFactory( ConfigLocalFoldersFactoryKey, typeof( HackSettingsView ) ), allowReplace: true );
		components.RegisterFactory( new StatusAutoCloseComponentFactory(), allowReplace: true );
	}

	// ------------------------------------------------------------------ nav rail, dock panels & session gate

	private static void RegisterNavAndDockSlots( IUiSlotRegistry slots )
	{
		slots.Add( UiSlotKeys.NavRailTopActions, new NavRailItemContribution(
			ContributionId: NavBackId,
			Kind: NavRailItemKind.Command,
			Label: "Back",
			Glyph: "\uE72B",
			Tooltip: "Back (Alt+Left)",
			RailAutomationName: "RailBackButton",
			Anchor: new SlotAnchor( Order: 10 ),
			CommandId: CmdShellGoBack ) );

		slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			ContributionId: NavFilesId,
			PageId: NavPageId.FileManager,
			PageType: typeof( HackFileManagerView ),
			WindowPresetKey: WindowPresetKeys.HackFileManager,
			Anchor: new SlotAnchor( Order: 10 ),
			RailAutomationName: "FilesRailItem",
			Glyph: "\uE8B7",
			Label: "Files",
			Tooltip: "Hack File Manager (Ctrl+1)",
			Colors: NavPalette.Files,
			RequiresActiveSession: true ) );

		slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			ContributionId: NavProfilesId,
			PageId: NavPageId.ProfileManager,
			PageType: typeof( ProfileManagerView ),
			WindowPresetKey: WindowPresetKeys.ProfileManager,
			Anchor: new SlotAnchor( Order: 30 ),
			RailAutomationName: "ProfilesRailItem",
			Glyph: "\uE77B",
			Label: "Profiles",
			Tooltip: "Profile Manager (Ctrl+2)",
			Colors: NavPalette.Profiles,
			AllowOnVersionMismatch: true ) );

		slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			ContributionId: NavConfigsId,
			PageId: NavPageId.Configuration,
			PageType: typeof( ConfigurationView ),
			WindowPresetKey: WindowPresetKeys.ConfigSettings,
			Anchor: new SlotAnchor( Order: 40 ),
			RailAutomationName: "ConfigsRailItem",
			Glyph: "\uE9E9",
			Label: "Configs",
			Tooltip: "Server & Folder Configurations (Ctrl+3)",
			Colors: NavPalette.Configs,
			AllowOnVersionMismatch: true ) );

		slots.Add( UiSlotKeys.NavRailPages, new NavPageContribution(
			ContributionId: NavSettingsId,
			PageId: NavPageId.Settings,
			PageType: typeof( ApplicationSettingsView ),
			WindowPresetKey: WindowPresetKeys.AppSettings,
			Anchor: new SlotAnchor( Order: 100 ),
			RailAutomationName: "SettingsRailItem",
			Glyph: "\uE713",
			Label: "Settings",
			Tooltip: "Settings",
			Colors: NavPalette.Settings,
			AllowOnVersionMismatch: true,
			PinToBottom: true ) );

		slots.Add( UiSlotKeys.NavRailDrawers, new NavRailItemContribution(
			ContributionId: NavDrawerSearchId,
			Kind: NavRailItemKind.DockPanelToggle,
			Label: "Search",
			Glyph: "\uE721",
			Tooltip: "Search Vault (Ctrl+F)",
			RailAutomationName: "SearchRailItem",
			Anchor: new SlotAnchor( Order: 10 ),
			DockPanelId: DockPanelId.Search ) );

		slots.Add( UiSlotKeys.NavRailDrawers, new NavRailItemContribution(
			ContributionId: NavDrawerStatusId,
			Kind: NavRailItemKind.DockPanelToggle,
			Label: "Status",
			Glyph: "\uE9D9",
			Tooltip: "Status Log (Alt+S)",
			RailAutomationName: "StatusRailItem",
			Anchor: new SlotAnchor( Order: 20 ),
			DockPanelId: DockPanelId.Status ) );

		slots.Add( UiSlotKeys.ShellDockPanels, new DockPanelContribution(
			ContributionId: DockSearchFactoryKey,
			PanelId: DockPanelId.Search,
			Title: "Search Vault",
			IconKey: "\uE721",
			DefaultZone: DockZone.Right,
			PanelComponentFactoryKey: DockSearchFactoryKey,
			WindowPresetKey: WindowPresetKeys.SearchOdooView,
			Anchor: new SlotAnchor( Order: 10 ),
			SupportsMinimalMode: true,
			SupportsDetach: true,
			ShortcutId: "kernel.shortcut.shell.toggleSearch" ) );

		slots.Add( UiSlotKeys.ShellDockPanels, new DockPanelContribution(
			ContributionId: DockStatusFactoryKey,
			PanelId: DockPanelId.Status,
			Title: "Status Log",
			IconKey: "\uE9D9",
			DefaultZone: DockZone.Bottom,
			PanelComponentFactoryKey: DockStatusFactoryKey,
			WindowPresetKey: WindowPresetKeys.StatusDialogView,
			Anchor: new SlotAnchor( Order: 20 ),
			SupportsMinimalMode: true,
			SupportsDetach: true,
			ShortcutId: "kernel.shortcut.shell.toggleStatus" ) );

		slots.Add( UiSlotKeys.ShellSessionGateActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.sessionGate.openProfiles",
			Kind: ToolbarItemKind.Button,
			Label: "Open Profile Manager",
			Anchor: new SlotAnchor( Order: 10 ),
			CommandId: CmdSessionGateOpenProfiles,
			IsVisible: static sp => sp.Pdm.Session.Current.VersionMismatchMessage is null ) );

		slots.Add( UiSlotKeys.ShellSessionGateActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.sessionGate.openConfig",
			Kind: ToolbarItemKind.Button,
			Label: "Open Configurations",
			Anchor: new SlotAnchor( Order: 20 ),
			CommandId: CmdSessionGateOpenConfig ) );
	}

	// ------------------------------------------------------------------ Search Vault slots (Screenshot 5)

	private static void RegisterSearchSlots( IUiSlotRegistry slots )
	{
		slots.Add( UiSlotKeys.SearchDrawerHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.search.header.minimal",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE73F",
			Tooltip: "Switch Search to compact bar",
			CommandId: CmdSearchMinimal ) );

		slots.Add( UiSlotKeys.SearchDrawerHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.search.header.swapSide",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE8AB",
			Tooltip: "Move Search drawer to other side",
			CommandId: CmdSearchSwapSide ) );

		slots.Add( UiSlotKeys.SearchDrawerHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.search.header.detach",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE8A7",
			Tooltip: "Detach Search into separate window",
			CommandId: CmdSearchDetach ) );

		slots.Add( UiSlotKeys.SearchDrawerHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.search.header.close",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uE711",
			Tooltip: "Close Search drawer",
			CommandId: CmdSearchClose ) );

		slots.Add( UiSlotKeys.SearchQuerySections, new SearchFilterContribution(
			ContributionId: SearchSectionFilenameId,
			FilterKey: "filenameScope",
			Kind: SearchFilterKind.CustomSection,
			Label: "Filename & Scope",
			Anchor: new SlotAnchor( Order: 10 ) ) );

		slots.Add( UiSlotKeys.SearchQuerySections, new SearchFilterContribution(
			ContributionId: SearchSectionPropertyId,
			FilterKey: "propertyBuilder",
			Kind: SearchFilterKind.PropertySection,
			Label: "Property Filters",
			Anchor: new SlotAnchor( Order: 20 ) ) );

		slots.Add( UiSlotKeys.SearchQueryScopeFlags, new SearchFilterContribution(
			ContributionId: "kernel.search.scope.checkedOutToMe",
			FilterKey: "checkedOutToMe",
			Kind: SearchFilterKind.ScopeFlag,
			Label: "Checked out to me",
			Anchor: SlotAnchor.InGroup( "filter", 10 ),
			RequiresRemoteSession: true ) );

		slots.Add( UiSlotKeys.SearchQueryScopeFlags, new SearchFilterContribution(
			ContributionId: "kernel.search.scope.localOnly",
			FilterKey: "localOnly",
			Kind: SearchFilterKind.ScopeFlag,
			Label: "Local only",
			Anchor: SlotAnchor.InGroup( "filter", 20 ),
			RequiresRemoteSession: false ) );

		slots.Add( UiSlotKeys.SearchQueryScopeFlags, new SearchFilterContribution(
			ContributionId: "kernel.search.scope.deletedOnServer",
			FilterKey: "deletedOnServer",
			Kind: SearchFilterKind.ScopeFlag,
			Label: "Deleted on server",
			Anchor: SlotAnchor.InGroup( "filter", 30 ),
			RequiresRemoteSession: true ) );

		slots.Add( UiSlotKeys.SearchQueryScopeFlags, new SearchFilterContribution(
			ContributionId: "kernel.search.scope.allVersions",
			FilterKey: "allVersions",
			Kind: SearchFilterKind.ScopeFlag,
			Label: "All versions",
			Anchor: SlotAnchor.InGroup( "scope", 10 ),
			RequiresRemoteSession: true ) );

		slots.Add( UiSlotKeys.SearchQueryScopeFlags, new SearchFilterContribution(
			ContributionId: "kernel.search.scope.presentLocally",
			FilterKey: "presentLocally",
			Kind: SearchFilterKind.ScopeFlag,
			Label: "Present locally",
			Anchor: SlotAnchor.InGroup( "scope", 20 ),
			RequiresRemoteSession: true ) );

		slots.Add( UiSlotKeys.SearchRulesColumns, new SearchTableColumnContribution(
			ContributionId: "kernel.search.rules.col.propertyName",
			ColumnKey: "propertyName",
			Header: "Property",
			SortMemberPath: "Name",
			Width: 160,
			IsStar: false,
			CellTemplateKey: "PropNameCellTemplate",
			Anchor: new SlotAnchor( Order: 10 ) ) );

		slots.Add( UiSlotKeys.SearchRulesColumns, new SearchTableColumnContribution(
			ContributionId: "kernel.search.rules.col.comparer",
			ColumnKey: "comparer",
			Header: "Comparer",
			SortMemberPath: "Comparer",
			Width: 120,
			IsStar: false,
			CellTemplateKey: "PropComparerCellTemplate",
			Anchor: new SlotAnchor( Order: 20 ) ) );

		slots.Add( UiSlotKeys.SearchRulesColumns, new SearchTableColumnContribution(
			ContributionId: "kernel.search.rules.col.value",
			ColumnKey: "value",
			Header: "Value",
			SortMemberPath: "Value",
			Width: 1,
			IsStar: true,
			CellTemplateKey: "PropValueCellTemplate",
			Anchor: new SlotAnchor( Order: 30 ) ) );

		slots.Add( UiSlotKeys.SearchResultsColumns, new SearchTableColumnContribution(
			ContributionId: "kernel.search.results.col.fileName",
			ColumnKey: "fileName",
			Header: "File Name",
			SortMemberPath: "Name",
			Width: 260,
			IsStar: false,
			CellTemplateKey: "ResultNameCellTemplate",
			Anchor: new SlotAnchor( Order: 10 ) ) );

		slots.Add( UiSlotKeys.SearchResultsColumns, new SearchTableColumnContribution(
			ContributionId: "kernel.search.results.col.filePath",
			ColumnKey: "filePath",
			Header: "Directory",
			SortMemberPath: "Directory",
			Width: 1,
			IsStar: true,
			CellTemplateKey: "ResultDirectoryCellTemplate",
			Anchor: new SlotAnchor( Order: 20 ) ) );

		// Search results context menu: exact 4 top-level items (Show in File Manager | Checkout submenu, Undo Checkout, Open)
		slots.Add( UiSlotKeys.SearchResultsContextMenu, new MenuContribution<SearchResultSelectionContext>(
			ContributionId: "kernel.search.results.showInFileManager",
			Kind: MenuItemKind.Action,
			Label: "Show in File Manager",
			Anchor: SlotAnchor.InGroup( "locate", 10 ),
			IconKey: "\uE8B7",
			CanExecute: static ctx => ctx.SelectedResults.Count > 0,
			ExecuteAsync: static async ( ctx, _ ) => {
				if( ctx.SelectedResults.Count == 0 ) {
					return;
				}
				SearchOdooViewModel vm = ctx.Services.GetRequired<SearchOdooViewModel>();
				await vm.LocateCommand.ExecuteAsync( ctx.SelectedResults[ 0 ] );
			} ) );

		slots.Add( UiSlotKeys.SearchResultsContextMenu, new MenuContribution<SearchResultSelectionContext>(
			ContributionId: SearchResultsCheckoutMenuId,
			Kind: MenuItemKind.Submenu,
			Label: "Checkout",
			Anchor: SlotAnchor.InGroup( "actions", 10 ),
			CanExecute: static ctx => ctx.SelectedResults.Count > 0 && !ctx.Services.GetRequired<SearchOdooViewModel>().IsOperationLocked ) );

		slots.Add( UiSlotKeys.SearchResultsContextMenu, new MenuContribution<SearchResultSelectionContext>(
			ContributionId: "kernel.search.results.checkout",
			Kind: MenuItemKind.Action,
			Label: "Checkout",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: SearchResultsCheckoutMenuId,
			CanExecute: static ctx => ctx.SelectedResults.Count > 0 && !ctx.Services.GetRequired<SearchOdooViewModel>().IsOperationLocked,
			ExecuteAsync: static async ( ctx, _ ) => {
				SearchOdooViewModel vm = ctx.Services.GetRequired<SearchOdooViewModel>();
				vm.SelectedResults = ctx.SelectedResults;
				await vm.CheckoutCommand.ExecuteAsync( null );
			} ) );

		slots.Add( UiSlotKeys.SearchResultsContextMenu, new MenuContribution<SearchResultSelectionContext>(
			ContributionId: "kernel.search.results.checkoutAndOpen",
			Kind: MenuItemKind.Action,
			Label: "Checkout and Open",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: SearchResultsCheckoutMenuId,
			CanExecute: static ctx => ctx.SelectedResults.Count > 0 && !ctx.Services.GetRequired<SearchOdooViewModel>().IsOperationLocked,
			ExecuteAsync: static async ( ctx, _ ) => {
				SearchOdooViewModel vm = ctx.Services.GetRequired<SearchOdooViewModel>();
				vm.SelectedResults = ctx.SelectedResults;
				await vm.CheckoutAndOpenCommand.ExecuteAsync( null );
			} ) );

		slots.Add( UiSlotKeys.SearchResultsContextMenu, new MenuContribution<SearchResultSelectionContext>(
			ContributionId: "kernel.search.results.undoCheckout",
			Kind: MenuItemKind.Action,
			Label: "Undo Checkout",
			Anchor: SlotAnchor.InGroup( "actions", 20 ),
			CanExecute: static ctx => ctx.SelectedResults.Count > 0 && !ctx.Services.GetRequired<SearchOdooViewModel>().IsOperationLocked,
			ExecuteAsync: static async ( ctx, _ ) => {
				SearchOdooViewModel vm = ctx.Services.GetRequired<SearchOdooViewModel>();
				vm.SelectedResults = ctx.SelectedResults;
				await vm.UndoCheckoutCommand.ExecuteAsync( null );
			} ) );

		slots.Add( UiSlotKeys.SearchResultsContextMenu, new MenuContribution<SearchResultSelectionContext>(
			ContributionId: "kernel.search.results.open",
			Kind: MenuItemKind.Action,
			Label: "Open",
			Anchor: SlotAnchor.InGroup( "actions", 30 ),
			CanExecute: static ctx => ctx.SelectedResults.Count > 0 && !ctx.Services.GetRequired<SearchOdooViewModel>().IsOperationLocked,
			ExecuteAsync: static async ( ctx, _ ) => {
				SearchOdooViewModel vm = ctx.Services.GetRequired<SearchOdooViewModel>();
				vm.SelectedResults = ctx.SelectedResults;
				await vm.OpenCommand.ExecuteAsync( null );
			} ) );

		slots.Add( UiSlotKeys.SearchFooterActions, new ToolbarItemContribution<SearchOdooView>(
			ContributionId: "kernel.search.footer.minimal",
			Kind: ToolbarItemKind.Button,
			Label: "Minimal",
			Anchor: SlotAnchor.InGroup( "secondary", 10 ),
			Tooltip: "Switch to compact search bar",
			CommandId: CmdSearchMinimal ) );

		slots.Add( UiSlotKeys.SearchFooterActions, new ToolbarItemContribution<SearchOdooView>(
			ContributionId: "kernel.search.footer.dock",
			Kind: ToolbarItemKind.Button,
			Label: "Dock",
			Anchor: SlotAnchor.InGroup( "secondary", 20 ),
			Tooltip: "Dock Search back into main window",
			CommandId: CmdSearchDock,
			IsVisible: static view => view.CanDock ) );

		slots.Add( UiSlotKeys.SearchFooterActions, new ToolbarItemContribution<SearchOdooView>(
			ContributionId: "kernel.search.footer.close",
			Kind: ToolbarItemKind.Button,
			Label: "Close",
			Anchor: SlotAnchor.InGroup( "secondary", 30 ),
			CommandId: CmdSearchClose,
			IsVisible: static view => view.HostWindow is not null ) );

		slots.Add( UiSlotKeys.SearchFooterActions, new ToolbarItemContribution<SearchOdooView>(
			ContributionId: "kernel.search.footer.reset",
			Kind: ToolbarItemKind.Button,
			Label: "Reset",
			Anchor: SlotAnchor.InGroup( "secondary", 40 ),
			CommandId: CmdSearchReset ) );

		slots.Add( UiSlotKeys.SearchFooterActions, new ToolbarItemContribution<SearchOdooView>(
			ContributionId: SearchFooterSearchId,
			Kind: ToolbarItemKind.Button,
			Label: "Search",
			Anchor: SlotAnchor.InGroup( "primary", 10 ),
			CommandId: CmdSearchExecute ) );
	}

	// ------------------------------------------------------------------ Status Drawer slots

	private static void RegisterStatusSlots( IUiSlotRegistry slots, ShellKernelRuntime runtime )
	{
		slots.Add( UiSlotKeys.StatusHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.status.header.minimal",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE73F",
			Tooltip: "Switch Status to minimal bar",
			CommandId: CmdStatusMinimal ) );

		slots.Add( UiSlotKeys.StatusHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.status.header.detach",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE8A7",
			Tooltip: "Detach Status into separate window",
			CommandId: CmdStatusDetach ) );

		slots.Add( UiSlotKeys.StatusHeaderActions, new ToolbarItemContribution<IEditionServiceProvider>(
			ContributionId: "kernel.status.header.close",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE711",
			Tooltip: "Close Status drawer",
			CommandId: CmdStatusClose ) );

		slots.Add( UiSlotKeys.StatusBanners, new BannerContribution(
			ContributionId: "kernel.status.banner.resumableDownload",
			BannerKey: "resumableDownload",
			Severity: BannerSeverity.Info,
			Anchor: new SlotAnchor( Order: 10 ),
			GetTitle: static () => "Interrupted download available",
			GetMessage: () => runtime.GetStatusVm()?.ResumableDownloadSummary,
			IsVisible: () => runtime.GetStatusVm()?.ShowResumableDownloadBanner == true,
			PrimaryActionLabel: "Resume",
			PrimaryActionCommandId: CmdStatusResumeDownload,
			SecondaryActionLabel: "Discard",
			SecondaryActionCommandId: CmdStatusClearDownload ) );

		slots.Add( UiSlotKeys.StatusCategoryPills, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusPillProcessingId,
			Kind: ToolbarItemKind.Pill,
			Label: "Processing",
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE9D9" ) );

		slots.Add( UiSlotKeys.StatusCategoryPills, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusPillInfoId,
			Kind: ToolbarItemKind.Pill,
			Label: "Info",
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE946" ) );

		slots.Add( UiSlotKeys.StatusCategoryPills, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusPillWarningsId,
			Kind: ToolbarItemKind.Pill,
			Label: "Warnings",
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE7BA" ) );

		slots.Add( UiSlotKeys.StatusCategoryPills, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusPillErrorsId,
			Kind: ToolbarItemKind.Pill,
			Label: "Errors",
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uEA39" ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: "kernel.status.footer.minimal",
			Kind: ToolbarItemKind.Button,
			Label: "Minimal",
			Anchor: new SlotAnchor( Order: 10 ),
			CommandId: CmdStatusMinimal ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: "kernel.status.footer.dock",
			Kind: ToolbarItemKind.Button,
			Label: "Dock",
			Anchor: new SlotAnchor( Order: 20 ),
			CommandId: CmdStatusDock,
			IsVisible: static view => view.CanDock ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: "kernel.status.footer.logsFolder",
			Kind: ToolbarItemKind.Button,
			Label: "Logs Folder",
			Anchor: new SlotAnchor( Order: 30 ),
			ExecuteAsync: static ( view, _ ) => view.ViewModel.OpenLogsFolderCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: "kernel.status.footer.copyDiagnostics",
			Kind: ToolbarItemKind.Button,
			Label: "Copy Diagnostics",
			Anchor: new SlotAnchor( Order: 40 ),
			ExecuteAsync: static ( view, _ ) => {
				view.CopyDiagnostics();
				return Task.CompletedTask;
			} ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: "kernel.status.footer.settings",
			Kind: ToolbarItemKind.Button,
			Label: "Settings",
			Anchor: new SlotAnchor( Order: 50 ),
			CanExecute: static view => !view.ViewModel.IsOperationLocked,
			ExecuteAsync: static ( view, _ ) => {
				view.OpenStatusSettingsWindow();
				return Task.CompletedTask;
			} ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusAutoCloseFactoryKey,
			Kind: ToolbarItemKind.CustomElement,
			Label: "Auto-close",
			Anchor: new SlotAnchor( Order: 60 ),
			CustomComponentFactoryKey: StatusAutoCloseFactoryKey ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusFooterPauseId,
			Kind: ToolbarItemKind.Button,
			Label: "Pause",
			Anchor: new SlotAnchor( Order: 70 ),
			IsVisible: static view => view.ViewModel.ShowPauseButton,
			CanExecute: static view => view.ViewModel.CanTogglePause,
			ExecuteAsync: static ( view, _ ) => {
				view.ViewModel.TogglePauseCommand.Execute( null );
				return Task.CompletedTask;
			} ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusFooterCancelId,
			Kind: ToolbarItemKind.Button,
			Label: "Cancel",
			Anchor: new SlotAnchor( Order: 80 ),
			CanExecute: static view => view.ViewModel.IsInProcess,
			ExecuteAsync: static ( view, _ ) => {
				view.ViewModel.CancelCommand.Execute( null );
				return Task.CompletedTask;
			} ) );

		slots.Add( UiSlotKeys.StatusFooterActions, new ToolbarItemContribution<StatusDialogView>(
			ContributionId: StatusFooterCloseId,
			Kind: ToolbarItemKind.Button,
			Label: "Close",
			Anchor: new SlotAnchor( Order: 90 ),
			ExecuteAsync: static ( view, _ ) => view.RequestCloseAsync() ) );
	}

	// ------------------------------------------------------------------ Settings, Configuration & Profile Manager slots

	private static void RegisterSettingsAndProfileSlots( IUiSlotRegistry slots )
	{
		slots.Add( UiSlotKeys.SettingsSections, new SettingsSectionContribution(
			ContributionId: "kernel.settings.status",
			SectionKey: ApplicationSettingsView.StatusSectionKey,
			Header: "Status",
			Glyph: "\uE8FD",
			DarkTint: ArgbColor.FromPacked( 0xFF_6DCA8D ),
			LightTint: ArgbColor.FromPacked( 0xFF_1F7C45 ),
			PageType: typeof( StatusSettingsView ),
			Anchor: SlotAnchor.InGroup( "general", 20 ) ) );

		slots.Add( UiSlotKeys.SettingsSections, new SettingsSectionContribution(
			ContributionId: "kernel.settings.about",
			SectionKey: ApplicationSettingsView.AboutSectionKey,
			Header: "About & Updates",
			Glyph: "\uE895",
			DarkTint: ArgbColor.FromPacked( 0xFF_66C4C8 ),
			LightTint: ArgbColor.FromPacked( 0xFF_157880 ),
			PageType: typeof( AboutUpdatesView ),
			Anchor: SlotAnchor.InGroup( "general", 40 ) ) );

		slots.Add( UiSlotKeys.ConfigSections, new SettingsCardContribution(
			ContributionId: ConfigOdooFactoryKey,
			CardKey: "odoo",
			Title: "Odoo Connection",
			Anchor: new SlotAnchor( Order: 10 ),
			Description: "Endpoint host, database, and login account.",
			ComponentFactoryKey: ConfigOdooFactoryKey ) );

		slots.Add( UiSlotKeys.ConfigSections, new SettingsCardContribution(
			ContributionId: ConfigLocalFoldersFactoryKey,
			CardKey: "localFolders",
			Title: "Local Folders",
			Anchor: new SlotAnchor( Order: 20 ),
			Description: "Local vault directory (PWA) and temporary preview/working folder.",
			ComponentFactoryKey: ConfigLocalFoldersFactoryKey ) );

		slots.Add( UiSlotKeys.ProfileManagerActions, new ToolbarItemContribution<ProfileManagerView>(
			ContributionId: ProfileActionConfigurationsId,
			Kind: ToolbarItemKind.Button,
			Label: "Configurations…",
			Anchor: new SlotAnchor( Order: 10 ),
			CanExecute: static view => view.ViewModel.IsIdle,
			ExecuteAsync: static ( view, _ ) => {
				view.ViewModel.OpenSettingsCommand.Execute( null );
				return Task.CompletedTask;
			} ) );

		slots.Add( UiSlotKeys.ProfileManagerActions, new ToolbarItemContribution<ProfileManagerView>(
			ContributionId: ProfileActionTestConnectionId,
			Kind: ToolbarItemKind.Button,
			Label: "Test Connection",
			Anchor: new SlotAnchor( Order: 20 ),
			CanExecute: static view => view.ViewModel.IsIdle,
			ExecuteAsync: static ( view, _ ) => view.ViewModel.TestConnectionCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerActions, new ToolbarItemContribution<ProfileManagerView>(
			ContributionId: ProfileActionLoginId,
			Kind: ToolbarItemKind.Button,
			Label: "Odoo Login",
			Anchor: new SlotAnchor( Order: 30 ),
			CanExecute: static view => view.ViewModel.CanMutateSession,
			ExecuteAsync: static ( view, _ ) => view.ViewModel.LoginCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerActions, new ToolbarItemContribution<ProfileManagerView>(
			ContributionId: ProfileActionToolsId,
			Kind: ToolbarItemKind.DropdownButton,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uE712",
			Tooltip: "Profile JSON & Tools",
			DropdownMenuSlotKey: UiSlotKeys.ProfileManagerToolsMenu,
			CanExecute: static view => view.ViewModel.IsIdle ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.loadJson",
			Kind: MenuItemKind.Action,
			Label: "Load JSON Profile…",
			Anchor: SlotAnchor.InGroup( "profileIo", 10 ),
			CanExecute: static view => view.ViewModel.CanMutateSession,
			ExecuteAsync: static ( view, _ ) => view.ViewModel.LoadProfileCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: ProfileToolsSaveMenuId,
			Kind: MenuItemKind.Submenu,
			Label: "Save Profile to JSON",
			Anchor: SlotAnchor.InGroup( "profileIo", 20 ) ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.saveJson.withPassword",
			Kind: MenuItemKind.Action,
			Label: "With Password…",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: ProfileToolsSaveMenuId,
			ExecuteAsync: static ( view, _ ) => view.ViewModel.SaveProfileCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.saveJson.withoutPassword",
			Kind: MenuItemKind.Action,
			Label: "Without Password…",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: ProfileToolsSaveMenuId,
			ExecuteAsync: static ( view, _ ) => view.ViewModel.SaveProfileWithoutPasswordCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.createTemplate",
			Kind: MenuItemKind.Action,
			Label: "Create Template JSON…",
			Anchor: SlotAnchor.InGroup( "profileIo", 30 ),
			ExecuteAsync: static ( view, _ ) => view.ViewModel.CreateTemplateCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.checkStatus",
			Kind: MenuItemKind.Action,
			Label: "Check Configurations & Settings",
			Anchor: SlotAnchor.InGroup( "diagnostics", 10 ),
			CanExecute: static view => view.ViewModel.IsIdle,
			ExecuteAsync: static ( view, _ ) => view.ViewModel.CheckStatusCommand.ExecuteAsync( null ) ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.clearStatus",
			Kind: MenuItemKind.Action,
			Label: "Clear Status Messages",
			Anchor: SlotAnchor.InGroup( "diagnostics", 20 ),
			CanExecute: static view => view.ViewModel.IsIdle,
			ExecuteAsync: static ( view, _ ) => {
				view.ViewModel.ClearStatusCommand.Execute( null );
				return Task.CompletedTask;
			} ) );

		slots.Add( UiSlotKeys.ProfileManagerToolsMenu, new MenuContribution<ProfileManagerView>(
			ContributionId: "kernel.profile.tools.openStatusLog",
			Kind: MenuItemKind.Action,
			Label: "Open Status Log",
			Anchor: SlotAnchor.InGroup( "diagnostics", 30 ),
			ExecuteAsync: static ( view, _ ) => {
				view.ViewModel.OpenStatusLog();
				return Task.CompletedTask;
			} ) );
	}

	// ------------------------------------------------------------------ Commands

	private static void RegisterCommands( ICommandRegistry commands, ShellKernelRuntime runtime )
	{
		commands.Add( new CommandDescriptor(
			CommandId: CmdShellGoBack,
			Title: "Navigate Back",
			CanExecute: param => ResolveShellHost( param, runtime )?.CanGoBack == true,
			ExecuteAsync: async ( param, ct ) => {
				if( ResolveShellHost( param, runtime ) is { } host ) {
					await host.GoBackAsync( ct );
				}
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdShellToggleSearch,
			Title: "Toggle Search Vault",
			CanExecute: param => ResolveServices( param, runtime )?.Pdm.Session.Current.VersionMismatchMessage is null,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Toggle( DockPanelId.Search );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdShellToggleStatus,
			Title: "Toggle Status Log",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Toggle( DockPanelId.Status );
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		for( int index = 1; index <= 9; index++ ) {
			int oneBased = index;
			commands.Add( new CommandDescriptor(
				CommandId: $"{CmdShellNavIndexPrefix}{oneBased}",
				Title: $"Navigate to Rail Page {oneBased}",
				CanExecute: param => ResolveNavPageByIndex( param, runtime, oneBased ) is not null,
				ExecuteAsync: ( param, _ ) => {
					if( ResolveNavPageByIndex( param, runtime, oneBased ) is { } target ) {
						ResolveServices( param, runtime )?.GetOptional<INavigationService>()?.NavigateTo( target );
					}
					return Task.CompletedTask;
				} ) );
		}

		commands.Add( new CommandDescriptor(
			CommandId: CmdSessionGateOpenProfiles,
			Title: "Open Profile Manager",
			CanExecute: param => ResolveServices( param, runtime )?.Pdm.Session.Current.VersionMismatchMessage is null,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<INavigationService>()?.NavigateTo( NavPageId.ProfileManager );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSessionGateOpenConfig,
			Title: "Open Configurations",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<INavigationService>()?.NavigateTo( NavPageId.Configuration );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchMinimal,
			Title: "Search Minimal Mode",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.SetMinimalMode( DockPanelId.Search, true );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchSwapSide,
			Title: "Swap Search Drawer Side",
			CanExecute: static _ => HomeView.Current is not null,
			ExecuteAsync: static ( _, _ ) => {
				HomeView.Current?.SwapSearchSide();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchDetach,
			Title: "Detach Search Drawer",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Detach( DockPanelId.Search );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchDock,
			Title: "Dock Search Window",
			CanExecute: static _ => HomeView.Current is not null,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Dock( DockPanelId.Search );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchClose,
			Title: "Close Search",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				if( param is SearchOdooView searchView ) {
					searchView.CloseView();
				} else {
					ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Close( DockPanelId.Search );
				}
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchReset,
			Title: "Reset Search Filters",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				SearchOdooViewModel? vm = ( param as SearchOdooView )?.ViewModel
					?? ResolveServices( param, runtime )?.GetOptional<SearchOdooViewModel>();
				vm?.ResetCommand.Execute( null );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchExecute,
			Title: "Run Vault Search",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				SearchOdooViewModel? vm = ( param as SearchOdooView )?.ViewModel
					?? ResolveServices( param, runtime )?.GetOptional<SearchOdooViewModel>();
				return vm is not null ? vm.SearchCommand.ExecuteAsync( null ) : Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdSearchAddProperty,
			Title: "Add Search Property Rule",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				SearchOdooViewModel? vm = ( param as SearchOdooView )?.ViewModel
					?? ResolveServices( param, runtime )?.GetOptional<SearchOdooViewModel>();
				return vm is not null ? vm.AddPropertyCommand.ExecuteAsync( null ) : Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdStatusMinimal,
			Title: "Status Minimal Mode",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.SetMinimalMode( DockPanelId.Status, true );
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdStatusDetach,
			Title: "Detach Status Drawer",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Detach( DockPanelId.Status );
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdStatusDock,
			Title: "Dock Status Window",
			CanExecute: static _ => HomeView.Current is not null,
			ExecuteAsync: ( param, _ ) => {
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Dock( DockPanelId.Status );
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdStatusClose,
			Title: "Close Status Drawer",
			CanExecute: static _ => true,
			ExecuteAsync: ( param, _ ) => {
				if( HomeView.Current is { } home ) {
					return home.CloseStatusDrawerAsync();
				}
				ResolveServices( param, runtime )?.GetOptional<IDockablePanelService>()?.Close( DockPanelId.Status );
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdStatusResumeDownload,
			Title: "Resume Saved Download",
			CanExecute: param => ResolveStatusVm( param, runtime )?.ResumeSavedDownloadCommand.CanExecute( null ) == true,
			ExecuteAsync: ( param, _ ) => {
				StatusDialogViewModel? vm = ResolveStatusVm( param, runtime );
				return vm is not null ? vm.ResumeSavedDownloadCommand.ExecuteAsync( null ) : Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdStatusClearDownload,
			Title: "Discard Saved Download",
			CanExecute: param => ResolveStatusVm( param, runtime )?.ClearSavedDownloadCommand.CanExecute( null ) == true,
			ExecuteAsync: ( param, _ ) => {
				StatusDialogViewModel? vm = ResolveStatusVm( param, runtime );
				return vm is not null ? vm.ClearSavedDownloadCommand.ExecuteAsync( null ) : Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdConfigOdooSubmit,
			Title: "Save Odoo Connection Settings",
			CanExecute: static param => param is OdooSettingsViewModel vm && vm.SubmitCommand.CanExecute( null ),
			ExecuteAsync: static ( param, _ ) =>
				param is OdooSettingsViewModel vm ? vm.SubmitCommand.ExecuteAsync( null ) : Task.CompletedTask ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdDialogCancel,
			Title: "Cancel Dialog",
			CanExecute: static param => param is MessageBox,
			ExecuteAsync: static ( param, _ ) => {
				if( param is MessageBox box ) {
					box.CancelFromCommand();
				}
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		commands.Add( new CommandDescriptor(
			CommandId: CmdDialogAcceptDefault,
			Title: "Accept Dialog Default",
			CanExecute: static param => param is MessageBox box && box.CanAcceptDefaultOnEnter(),
			ExecuteAsync: static ( param, _ ) => {
				if( param is MessageBox box ) {
					box.AcceptDefaultFromCommand();
				}
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );
	}

	// ------------------------------------------------------------------ Shortcuts

	private static void RegisterShortcuts( IShortcutRegistry shortcuts )
	{
		// Global shell shortcuts
		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.shell.toggleStatus",
			Chord: new KeyChord( "S", KeyModifiers.Alt ),
			Scope: ShortcutScope.Global,
			CommandId: CmdShellToggleStatus,
			AllowWhileUiLocked: true ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.shell.goBack",
			Chord: new KeyChord( "Left", KeyModifiers.Alt ),
			Scope: ShortcutScope.Global,
			CommandId: CmdShellGoBack ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.shell.toggleSearch",
			Chord: new KeyChord( "F", KeyModifiers.Control ),
			Scope: ShortcutScope.Global,
			CommandId: CmdShellToggleSearch ) );

		for( int index = 1; index <= 9; index++ ) {
			shortcuts.Add( new ShortcutDescriptor(
				ShortcutId: $"kernel.shortcut.shell.navIndex.{index}",
				Chord: new KeyChord( index.ToString(), KeyModifiers.Control ),
				Scope: ShortcutScope.Global,
				CommandId: $"{CmdShellNavIndexPrefix}{index}" ) );
		}

		// Search Vault container shortcuts
		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.search.close",
			Chord: new KeyChord( "Escape" ),
			Scope: ShortcutScope.Container( SearchOdooView.DrawerShortcutContainerId ),
			CommandId: CmdSearchClose ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.search.execute",
			Chord: new KeyChord( "Enter" ),
			Scope: ShortcutScope.Container( SearchOdooView.FilenameShortcutContainerId ),
			CommandId: CmdSearchExecute ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.search.addProperty",
			Chord: new KeyChord( "Enter" ),
			Scope: ShortcutScope.Container( SearchOdooView.PropertyValueShortcutContainerId ),
			CommandId: CmdSearchAddProperty ) );

		// Configuration Odoo password container shortcut
		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.config.odoo.submit",
			Chord: new KeyChord( "Enter" ),
			Scope: ShortcutScope.Container( OdooSettingsView.PasswordShortcutContainerId ),
			CommandId: CmdConfigOdooSubmit ) );

		// MessageBox modal dialog shortcuts
		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.dialog.cancel",
			Chord: new KeyChord( "Escape" ),
			Scope: ShortcutScope.Dialog( MessageBox.ShortcutDialogId ),
			CommandId: CmdDialogCancel,
			AllowWhileUiLocked: true ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutId: "kernel.shortcut.dialog.acceptDefault",
			Chord: new KeyChord( "Enter" ),
			Scope: ShortcutScope.Dialog( MessageBox.ShortcutDialogId ),
			CommandId: CmdDialogAcceptDefault,
			AllowWhileUiLocked: true ) );
	}

	// ------------------------------------------------------------------ runtime & factory helpers

	private static void BindRuntime( IEditionServiceProvider sp )
	{
		sp.GetOptional<ShellKernelRuntime>()?.Bind( sp );
	}

	private static IEditionServiceProvider? ResolveServices( object? param, ShellKernelRuntime runtime )
	{
		return param as IEditionServiceProvider ?? runtime.Services;
	}

	private static IUiShellHost? ResolveShellHost( object? param, ShellKernelRuntime runtime )
	{
		return ResolveServices( param, runtime )?.GetOptional<IUiShellHost>();
	}

	private static StatusDialogViewModel? ResolveStatusVm( object? param, ShellKernelRuntime runtime )
	{
		return ( param as StatusDialogView )?.ViewModel
			?? ResolveServices( param, runtime )?.GetOptional<StatusDialogViewModel>();
	}

	private static NavPageId? ResolveNavPageByIndex( object? param, ShellKernelRuntime runtime, int oneBasedIndex )
	{
		IEditionServiceProvider? sp = ResolveServices( param, runtime );
		if( sp is null ) {
			return null;
		}
		IReadOnlyList<NavPageContribution> pages = ShellNavigationRules.GetOrderedPages( sp.Slots );
		return ShellNavigationRules.ResolveShortcutPage( pages, oneBasedIndex );
	}

	private sealed class ShellKernelRuntime
	{
		private IEditionServiceProvider? _services;

		public IEditionServiceProvider? Services => Volatile.Read( ref this._services );

		public void Bind( IEditionServiceProvider services )
		{
			Volatile.Write( ref this._services, services );
		}

		public StatusDialogViewModel? GetStatusVm()
		{
			return this.Services?.GetOptional<StatusDialogViewModel>();
		}
	}

	private sealed class ActivatedPageComponentFactory( string factoryKey, Type pageType )
		: IComponentFactory<IEditionServiceProvider>
	{
		public string FactoryKey => factoryKey;

		public UIElement CreateElement( IEditionServiceProvider context )
		{
			ArgumentNullException.ThrowIfNull( context );
			BindRuntime( context );
			IPageActivator activator = context.GetRequired<IPageActivator>();
			return activator.Activate( pageType, new PageActivationContext( null, pageType, null, context ) );
		}
	}

	private sealed class StatusAutoCloseComponentFactory : IComponentFactory<StatusDialogView>
	{
		public string FactoryKey => StatusAutoCloseFactoryKey;

		public UIElement CreateElement( StatusDialogView context )
		{
			ArgumentNullException.ThrowIfNull( context );

			CheckBox cb = new()
			{
				Content = "Auto-close",
				MinWidth = 0,
				VerticalAlignment = VerticalAlignment.Center,
				IsChecked = context.ViewModel.AutoClose,
			};

			bool syncing = false;
			RoutedEventHandler onCheckedChanged = ( _, _ ) =>
			{
				if( syncing ) {
					return;
				}
				context.ViewModel.AutoClose = cb.IsChecked == true;
			};

			PropertyChangedEventHandler onVmChanged = ( _, args ) =>
			{
				if( args.PropertyName != nameof( StatusDialogViewModel.AutoClose ) ) {
					return;
				}
				UiDispatcher.RunOrPost( () =>
				{
					syncing = true;
					try {
						bool expected = context.ViewModel.AutoClose;
						if( cb.IsChecked != expected ) {
							cb.IsChecked = expected;
						}
					} finally {
						syncing = false;
					}
				} );
			};

			UiSubscriptionScope scope = new();
			cb.Loaded += ( _, _ ) => {
				scope.Clear();
				cb.Checked += onCheckedChanged;
				cb.Unchecked += onCheckedChanged;
				context.ViewModel.PropertyChanged += onVmChanged;
				scope.Add( () => cb.Checked -= onCheckedChanged );
				scope.Add( () => cb.Unchecked -= onCheckedChanged );
				scope.Add( () => context.ViewModel.PropertyChanged -= onVmChanged );

				syncing = true;
				try {
					cb.IsChecked = context.ViewModel.AutoClose;
				} finally {
					syncing = false;
				}
			};
			cb.Unloaded += ( _, _ ) => scope.Clear();

			return cb;
		}
	}
}