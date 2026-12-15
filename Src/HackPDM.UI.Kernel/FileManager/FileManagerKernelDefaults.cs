using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.State;
using HackPDM.Status;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;

namespace HackPDM.FileManager;

/// <summary>
/// Registers all built-in Kernel File Manager columns, inspector tabs, commands, keyboard shortcuts,
/// reactive container slots (Screenshots 1–4), page activator, and custom header/group-bar components.
/// </summary>
internal static class FileManagerKernelDefaults
{
	public const string FolderFilterContainerId = "kernel.tree.filterBox";

	// Component & slot contribution IDs referenced by Header/GroupBar factories
	public const string HeaderToggleFoldersId = "kernel.fm.header.toggleFolders";
	public const string HeaderNavUpId = "kernel.fm.header.navUp";
	public const string HeaderOriginPillId = "kernel.fm.header.originPill";
	public const string HeaderCopyPathId = "kernel.fm.header.copyPath";
	public const string HeaderSubfoldersId = "kernel.fm.header.subfolders";
	public const string HeaderLayoutId = "kernel.fm.header.layout";

	public const string GroupBarSummaryId = "kernel.fm.groupBar.summary";
	public const string GroupBarMenuId = "kernel.fm.groupBar.groupByMenu";
	public const string GroupBarExpandAllId = "kernel.fm.groupBar.expandAll";
	public const string GroupBarCollapseAllId = "kernel.fm.groupBar.collapseAll";

	public const string ChangesPanelLocalId = "kernel.changes.local";
	public const string ChangesPanelRemoteId = "kernel.changes.remote";

	// Shortcut IDs
	public const string ShortcutRefreshId = "kernel.shortcut.fm.refresh";
	public const string ShortcutOpenId = "kernel.shortcut.fm.open";
	public const string ShortcutNavigateUpId = "kernel.shortcut.fm.navigateUp";
	public const string ShortcutClearFolderFilterId = "kernel.shortcut.fm.clearFolderFilter";
	public const string ShellSearchShortcutId = "kernel.shortcut.shell.toggleSearch";
	public const string ShellStatusShortcutId = "kernel.shortcut.shell.toggleStatus";

	// Command IDs — FileManager general & toolbar
	public const string CmdRefresh = "kernel.cmd.fileManager.refresh";
	public const string CmdToggleFoldersPane = "kernel.cmd.fileManager.toggleFoldersPane";
	public const string CmdNavigateUp = "kernel.cmd.fileManager.navigateUp";
	public const string CmdCopyFolderPathRelative = "kernel.cmd.fileManager.copyFolderPathRelative";
	public const string CmdCopyFolderPathAbsolute = "kernel.cmd.fileManager.copyFolderPathAbsolute";
	public const string CmdToggleGrouped = "kernel.cmd.fileManager.toggleGrouped";
	public const string CmdToggleInactive = "kernel.cmd.fileManager.toggleInactive";
	public const string CmdTogglePin = "kernel.cmd.fileManager.togglePin";
	public const string CmdOpenSearch = "kernel.cmd.fileManager.openSearch";
	public const string CmdOpenStatusLog = "kernel.cmd.fileManager.openStatusLog";
	public const string CmdResumeDownload = "kernel.cmd.fileManager.resumeDownload";
	public const string CmdClearSavedDownload = "kernel.cmd.fileManager.clearSavedDownload";
	public const string CmdExpandAllGroups = "kernel.cmd.fileManager.expandAllGroups";
	public const string CmdCollapseAllGroups = "kernel.cmd.fileManager.collapseAllGroups";
	public const string CmdGroupBy = "kernel.cmd.fileManager.groupBy";

	// Command IDs — File entries
	public const string CmdOpen = "kernel.cmd.fileManager.open";
	public const string CmdOpenLatestRemote = "kernel.cmd.fileManager.openLatestRemote";
	public const string CmdOpenLatestLocal = "kernel.cmd.fileManager.openLatestLocal";
	public const string CmdOpenFolders = "kernel.cmd.fileManager.openFolders";
	public const string CmdCopyRelativePath = "kernel.cmd.fileManager.copyRelativePath";
	public const string CmdCopyAbsolutePath = "kernel.cmd.fileManager.copyAbsolutePath";
	public const string CmdDownload = "kernel.cmd.fileManager.download";
	public const string CmdForceGetLatest = "kernel.cmd.fileManager.forceGetLatest";
	public const string CmdCheckout = "kernel.cmd.fileManager.checkout";
	public const string CmdUndoCheckout = "kernel.cmd.fileManager.undoCheckout";
	public const string CmdForceUndoOtherMachine = "kernel.cmd.fileManager.forceUndoOtherMachine";
	public const string CmdCommit = "kernel.cmd.fileManager.commit";
	public const string CmdUploadPreview = "kernel.cmd.fileManager.uploadPreview";
	public const string CmdRestore = "kernel.cmd.fileManager.restore";
	public const string CmdLocalDelete = "kernel.cmd.fileManager.localDelete";
	public const string CmdLogicalDelete = "kernel.cmd.fileManager.logicalDelete";
	public const string CmdPermanentDelete = "kernel.cmd.fileManager.permanentDelete";

	// Command IDs — Folder tree
	public const string CmdTreeExpandAll = "kernel.cmd.tree.expandAll";
	public const string CmdTreeCollapseAll = "kernel.cmd.tree.collapseAll";
	public const string CmdTreeExpandSubtree = "kernel.cmd.tree.expandSubtree";
	public const string CmdTreeCollapseSubtree = "kernel.cmd.tree.collapseSubtree";
	public const string CmdTreeClearFilter = "kernel.cmd.tree.clearFilter";
	public const string CmdFolderDownloadAll = "kernel.cmd.folder.downloadLatestAll";
	public const string CmdFolderDownloadTop = "kernel.cmd.folder.downloadLatestTop";
	public const string CmdFolderCheckout = "kernel.cmd.folder.checkout";
	public const string CmdFolderUndoCheckout = "kernel.cmd.folder.undoCheckout";
	public const string CmdFolderCommit = "kernel.cmd.folder.commit";
	public const string CmdFolderLocalDelete = "kernel.cmd.folder.localDelete";
	public const string CmdFolderLogicalDelete = "kernel.cmd.folder.logicalDelete";
	public const string CmdFolderRestoreAll = "kernel.cmd.folder.restoreAll";
	public const string CmdFolderRestoreTop = "kernel.cmd.folder.restoreTop";
	public const string CmdFolderOpenDirectory = "kernel.cmd.folder.openDirectory";

	// Command IDs — Inspector history
	public const string CmdHistoryDownload = "kernel.cmd.history.download";
	public const string CmdHistoryDownloadToTemp = "kernel.cmd.history.downloadToTemp";
	public const string CmdHistoryDownloadOverwrite = "kernel.cmd.history.downloadOverwrite";
	public const string CmdHistoryOpenFromTemp = "kernel.cmd.history.openFromTemp";
	public const string CmdHistoryOpenOverwrite = "kernel.cmd.history.openOverwrite";
	public const string CmdHistoryMoveToTemp = "kernel.cmd.history.moveToTemp";
	public const string CmdHistoryMoveToWorking = "kernel.cmd.history.moveToWorking";
	public const string CmdHistoryDownloadWithDeps = "kernel.cmd.history.downloadWithDependencies";

	// Command IDs — Workspace layout
	public const string CmdLayoutPresetBalanced = "kernel.cmd.layout.presetBalanced";
	public const string CmdLayoutPresetRightInspector = "kernel.cmd.layout.presetRightInspector";
	public const string CmdLayoutPresetRightSidebar = "kernel.cmd.layout.presetRightSidebar";
	public const string CmdLayoutPresetFocusEntries = "kernel.cmd.layout.presetFocusEntries";
	public const string CmdLayoutToggleFolders = "kernel.cmd.layout.toggleFolders";
	public const string CmdLayoutToggleDetails = "kernel.cmd.layout.toggleDetails";
	public const string CmdLayoutTogglePreview = "kernel.cmd.layout.togglePreview";
	public const string CmdLayoutResetDefault = "kernel.cmd.layout.resetDefault";
	public const string CmdLayoutDockFoldersLeft = "kernel.cmd.layout.dockFoldersLeft";
	public const string CmdLayoutDockFoldersRight = "kernel.cmd.layout.dockFoldersRight";
	public const string CmdLayoutHideFolders = "kernel.cmd.layout.hideFolders";
	public const string CmdLayoutToggleInspectorDock = "kernel.cmd.layout.toggleInspectorDock";
	public const string CmdLayoutDockInspectorBottom = "kernel.cmd.layout.dockInspectorBottom";
	public const string CmdLayoutDockInspectorRight = "kernel.cmd.layout.dockInspectorRight";
	public const string CmdLayoutSwapPreview = "kernel.cmd.layout.swapPreview";
	public const string CmdLayoutHideDetails = "kernel.cmd.layout.hideDetails";
	public const string CmdLayoutHidePreview = "kernel.cmd.layout.hidePreview";

	/// <summary>Per-host runtime anchor avoiding static mutable state across multiple hosts or tests.</summary>
	private sealed class RuntimeBinding
	{
		public IEditionServiceProvider? Services { get; private set; }
		public FileManagerViewController? Controller { get; private set; }

		public void Bind( IEditionServiceProvider services, FileManagerViewController controller )
		{
			this.Services = services;
			this.Controller = controller;
		}

		public FileManagerViewController? ResolveController( object? parameter )
		{
			if( ExtractServices( parameter ) is { } paramServices
				&& paramServices.GetOptional<FileManagerViewController>() is { } fromParam ) {
				return fromParam;
			}
			return this.Controller;
		}

		public IDockablePanelService? ResolvePanels( object? parameter )
		{
			return ( ExtractServices( parameter ) ?? this.Services )?.GetOptional<IDockablePanelService>();
		}

		private static IEditionServiceProvider? ExtractServices( object? parameter )
		{
			return parameter switch {
				FileManagerToolbarContext toolbar => toolbar.Services,
				FileManagerSelectionContext selection => selection.Services,
				FolderSelectionContext folder => folder.Services,
				HistorySelectionContext history => history.Services,
				IEditionServiceProvider sp => sp,
				_ => null,
			};
		}
	}

	/// <summary>Creates a constructor-injected <see cref="HackFileManagerViewModel"/> from <paramref name="sp"/>.</summary>
	public static HackFileManagerViewModel CreateViewModel( IEditionServiceProvider sp )
	{
		ArgumentNullException.ThrowIfNull( sp );
		return new HackFileManagerViewModel(
			sp.GetRequired<FileManagerState>(),
			sp.Pdm.Workflow,
			sp.Pdm.Reads,
			sp.Pdm.Events,
			sp.Pdm.Session,
			sp.GetRequired<IEntryFileService>(),
			sp.GetRequired<IQueryEntryDetails>(),
			sp.GetRequired<IDialogService>(),
			sp.GetRequired<IOperationReporter>(),
			sp.GetRequired<IQueryTree>(),
			sp.GetRequired<IQueryEntryList>(),
			sp.Pdm.LocalFiles,
			sp.GetOptional<IFilePickerService>(),
			sp.GetRequired<IUiConfigStore>(),
			sp.GetRequired<IClipboardService>(),
			sp.GetRequired<ICommandRegistry>(),
			sp.Commands,
			sp.Slots,
			sp.EntryColumns,
			sp.InspectorTabs,
			sp.Events,
			sp.EntryFilters,
			sp.FolderFilters,
			sp.EntryEnrichers,
			sp.FileOpenHandlers,
			sp.ChangeClassifiers,
			sp,
			sp.GetOptional<StatusDialogViewModel>() );
	}

	/// <summary>Binds shared controls (<see cref="ScrollBehaviorHost"/>, <see cref="RowSizing"/>) to the finalized service provider.</summary>
	public static void BindControls( IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( services );
		FileManagerViewController controller = services.GetRequired<FileManagerViewController>();
		services.GetOptional<RuntimeBinding>()?.Bind( services, controller );

		ScrollBehaviorHost.Configure( () => services.GetOptional<IScrollBehavior>() );
		RowSizing.Configure(
			() => services.GetOptional<ITypographyController>(),
			() => services.GetOptional<IUiConfigStore>() );
	}

	/// <summary>Registers <see cref="HackFileManagerView"/> page activation and custom File Manager header/group-bar component factories.</summary>
	public static void RegisterUiFactories( IPageActivator pages, IUiComponentRegistry components )
	{
		ArgumentNullException.ThrowIfNull( pages );
		ArgumentNullException.ThrowIfNull( components );

		pages.RegisterPage( static sp => new HackFileManagerView( CreateViewModel( sp ), sp ), allowReplace: true );
		components.RegisterFactory( new ToggleFoldersComponentFactory(), allowReplace: true );
		components.RegisterFactory( new OriginPillComponentFactory(), allowReplace: true );
		components.RegisterFactory( new CopyPathComponentFactory(), allowReplace: true );
		components.RegisterFactory( new SubfoldersComponentFactory(), allowReplace: true );
		components.RegisterFactory( new GroupBarSummaryComponentFactory(), allowReplace: true );
		components.RegisterFactory( new GroupBarMenuComponentFactory(), allowReplace: true );
	}

	/// <summary>Registers all built-in File Manager services, columns, inspector tabs, commands, shortcuts, and slots.</summary>
	public static void Register( IEditionServices services )
	{
		ArgumentNullException.ThrowIfNull( services );

		RuntimeBinding runtime = new();
		services.Ui.Set( _ => runtime );
		services.Ui.TryAdd( sp => {
			FileManagerViewController controller = new( sp.GetRequired<FileManagerState>() );
			runtime.Bind( sp, controller );
			return controller;
		} );
		services.Ui.TryAdd<IFileManagerViewController>( static sp => sp.GetRequired<FileManagerViewController>() );

		RegisterEntryColumns( services.EntryColumns );
		RegisterInspectorTabs( services.InspectorTabs );
		RegisterCommands( services.Commands, runtime );
		RegisterShortcuts( services.Shortcuts );

		using IDisposable batch = services.Slots.BeginBatch();
		RegisterHeaderAndLayoutSlots( services.Slots, runtime );
		RegisterWorkspaceAndToolbarSlots( services.Slots, runtime );
		RegisterFolderTreeSlots( services.Slots, runtime );
		RegisterEntryContextMenuSlots( services.Slots, runtime );
		RegisterInspectorAndPreviewSlots( services.Slots, runtime );
	}

	// ------------------------------------------------------------------ columns & inspector tabs

	private static void RegisterEntryColumns( IEntryColumnRegistry columns )
	{
		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.icon",
			ColumnKey: "Icon",
			Header: string.Empty,
			DefaultWidth: 54,
			MinWidth: 36,
			Anchor: new SlotAnchor( Order: 0 ),
			FormatText: static _ => string.Empty,
			VisibleByDefault: false ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.name",
			ColumnKey: nameof( EntryRow.Name ),
			Header: "Name",
			DefaultWidth: 260,
			MinWidth: 180,
			Anchor: new SlotAnchor( Order: 10 ),
			FormatText: static r => r.DisplayName ?? string.Empty,
			SortKeySelector: static r => r.DisplayName,
			GroupKeySelector: static r => r.DisplayName ?? string.Empty,
			AutoSize: true ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.type",
			ColumnKey: nameof( EntryRow.Type ),
			Header: "Type",
			DefaultWidth: 96,
			MinWidth: 74,
			Anchor: new SlotAnchor( Order: 20 ),
			FormatText: static r => r.Type ?? string.Empty,
			SortKeySelector: static r => r.Type ?? string.Empty,
			GroupKeySelector: static r => r.Type ?? string.Empty ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.size",
			ColumnKey: nameof( EntryRow.Size ),
			Header: "Size",
			DefaultWidth: 96,
			MinWidth: 90,
			Anchor: new SlotAnchor( Order: 30 ),
			FormatText: FormatFileSize,
			SortKeySelector: static r => r.Size,
			GroupKeySelector: FormatFileSize,
			IsRightAligned: true ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.status",
			ColumnKey: nameof( EntryRow.Status ),
			Header: "Status",
			DefaultWidth: 88,
			MinWidth: 70,
			Anchor: new SlotAnchor( Order: 40 ),
			FormatText: static r => r.StatusText ?? string.Empty,
			SortKeySelector: static r => Enum.GetName( r.Status ) ?? string.Empty,
			GroupKeySelector: static r => Enum.GetName( r.Status ) ?? string.Empty ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.checkout",
			ColumnKey: nameof( EntryRow.Checkout ),
			Header: "Checkout",
			DefaultWidth: 130,
			MinWidth: 106,
			Anchor: new SlotAnchor( Order: 50 ),
			FormatText: static r => r.CheckoutText ?? string.Empty,
			SortKeySelector: static r => r.CheckoutText ?? string.Empty,
			GroupKeySelector: static r => r.CheckoutText ?? string.Empty ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.localDate",
			ColumnKey: nameof( EntryRow.LocalDate ),
			Header: "Local Date",
			DefaultWidth: 180,
			MinWidth: 180,
			Anchor: new SlotAnchor( Order: 60 ),
			FormatText: static r => FormatLocalDateTime( r.LocalDate ),
			SortKeySelector: static r => r.LocalDate,
			GroupKeySelector: static r => FormatGroupDate( r.LocalDate ) ) );

		columns.Add( new EntryColumnContribution(
			ContributionId: "kernel.col.remoteDate",
			ColumnKey: nameof( EntryRow.RemoteDate ),
			Header: "Remote Date",
			DefaultWidth: 180,
			MinWidth: 180,
			Anchor: new SlotAnchor( Order: 70 ),
			FormatText: static r => FormatLocalDateTime( r.RemoteDate ),
			SortKeySelector: static r => r.RemoteDate,
			GroupKeySelector: static r => FormatGroupDate( r.RemoteDate ) ) );
	}

	private static void RegisterInspectorTabs( IInspectorTabRegistry tabs )
	{
		tabs.Add( new InspectorTabContribution(
			ContributionId: "kernel.inspector.history",
			TabId: PdmConstants.HistoryTab,
			Header: "History",
			Anchor: new SlotAnchor( Order: 10 ),
			ContextMenuSlotKey: UiSlotKeys.FileManagerInspectorHistoryContextMenu ) );

		tabs.Add( new InspectorTabContribution(
			ContributionId: "kernel.inspector.whereUsed",
			TabId: PdmConstants.ParentTab,
			Header: "Where Used",
			Anchor: new SlotAnchor( Order: 20 ),
			ContextMenuSlotKey: UiSlotKeys.InspectorTabContextMenu( PdmConstants.ParentTab ) ) );

		tabs.Add( new InspectorTabContribution(
			ContributionId: "kernel.inspector.dependents",
			TabId: PdmConstants.ChildTab,
			Header: "Dependents",
			Anchor: new SlotAnchor( Order: 30 ),
			ContextMenuSlotKey: UiSlotKeys.InspectorTabContextMenu( PdmConstants.ChildTab ) ) );

		tabs.Add( new InspectorTabContribution(
			ContributionId: "kernel.inspector.properties",
			TabId: PdmConstants.PropertiesTab,
			Header: "Properties",
			Anchor: new SlotAnchor( Order: 40 ),
			ContextMenuSlotKey: UiSlotKeys.InspectorTabContextMenu( PdmConstants.PropertiesTab ) ) );

		tabs.Add( new InspectorTabContribution(
			ContributionId: "kernel.inspector.info",
			TabId: PdmConstants.InfoTab,
			Header: "Info",
			Anchor: new SlotAnchor( Order: 50 ),
			ContextMenuSlotKey: UiSlotKeys.InspectorTabContextMenu( PdmConstants.InfoTab ) ) );
	}

	// ------------------------------------------------------------------ commands & shortcuts

	private static void RegisterCommands( ICommandRegistry commands, RuntimeBinding runtime )
	{
		// General & toolbar commands
		commands.Add( new CommandDescriptor(
			CmdRefresh,
			"Refresh View",
			p => runtime.ResolveController( p )?.ActiveViewModel is not null,
			( p, _ ) => {
				runtime.ResolveController( p )?.RefreshFromServer();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdToggleFoldersPane,
			"Toggle Folders Panel",
			p => runtime.ResolveController( p )?.IsViewActive == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.TogglePaneVisibility( "Folders" );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdNavigateUp,
			"Navigate Up",
			p => runtime.ResolveController( p )?.CanNavigateUp() == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.NavigateUp();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdCopyFolderPathRelative,
			"Copy Relative Folder Path",
			p => runtime.ResolveController( p )?.CanCopyCurrentFolderPath( absolute: false ) == true,
			( p, _ ) => runtime.ResolveController( p )?.CopyCurrentFolderPathAsync( absolute: false ) ?? Task.CompletedTask ) );

		commands.Add( new CommandDescriptor(
			CmdCopyFolderPathAbsolute,
			"Copy Absolute Folder Path",
			p => runtime.ResolveController( p )?.CanCopyCurrentFolderPath( absolute: true ) == true,
			( p, _ ) => runtime.ResolveController( p )?.CopyCurrentFolderPathAsync( absolute: true ) ?? Task.CompletedTask ) );

		commands.Add( new CommandDescriptor(
			CmdToggleGrouped,
			"Toggle Grouping",
			p => runtime.ResolveController( p )?.ActiveViewModel is not null,
			( p, _ ) => {
				runtime.ResolveController( p )?.ToggleGrouping();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdToggleInactive,
			"Toggle Inactive Entries",
			p => runtime.ResolveController( p )?.ActiveViewModel is not null,
			( p, _ ) => {
				runtime.ResolveController( p )?.ToggleShowInactive();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdTogglePin,
			"Toggle Always On Top",
			p => runtime.ResolveController( p )?.IsViewActive == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.ToggleWindowPinned();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdOpenSearch,
			"Search Vault",
			p => runtime.ResolvePanels( p ) is not null,
			( p, _ ) => {
				runtime.ResolvePanels( p )?.Show( DockPanelId.Search );
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdOpenStatusLog,
			"Status Log",
			p => runtime.ResolvePanels( p ) is not null,
			( p, _ ) => {
				runtime.ResolvePanels( p )?.Show( DockPanelId.Status );
				return Task.CompletedTask;
			},
			AllowWhileUiLocked: true ) );

		AddVmCommand( commands, runtime, CmdResumeDownload, "Resume Download", static vm => vm.ResumeSavedDownloadCommand );
		AddVmCommand( commands, runtime, CmdClearSavedDownload, "Clear Saved Download", static vm => vm.ClearSavedDownloadCommand );

		commands.Add( new CommandDescriptor(
			CmdExpandAllGroups,
			"Expand All Groups",
			p => runtime.ResolveController( p )?.IsViewActive == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.ExpandAllGroups();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdCollapseAllGroups,
			"Collapse All Groups",
			p => runtime.ResolveController( p )?.IsViewActive == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.CollapseAllGroups();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdGroupBy,
			"Group By Field",
			p => runtime.ResolveController( p )?.ActiveViewModel is not null,
			( p, ct ) => {
				ct.ThrowIfCancellationRequested();
				if( p is string field && runtime.ResolveController( p )?.ActiveViewModel is { } vm && vm.GroupByCommand.CanExecute( field ) ) {
					if( vm.GroupByCommand is IAsyncRelayCommand asyncCmd ) {
						return asyncCmd.ExecuteAsync( field );
					}
					vm.GroupByCommand.Execute( field );
				}
				return Task.CompletedTask;
			} ) );

		// Entry commands
		AddVmCommand( commands, runtime, CmdOpen, "Open", static vm => vm.OpenSelectedCommand );
		AddVmCommand( commands, runtime, CmdOpenLatestRemote, "Preview Latest Remote", static vm => vm.OpenSelectedLatestRemoteCommand );
		AddVmCommand( commands, runtime, CmdOpenLatestLocal, "Open Latest Local", static vm => vm.OpenSelectedLatestLocalCommand );
		AddVmCommand( commands, runtime, CmdOpenFolders, "Open File Directory", static vm => vm.OpenSelectedFoldersCommand );
		AddVmCommand( commands, runtime, CmdCopyRelativePath, "Copy Relative Path", static vm => vm.CopySelectedRelativePathCommand );
		AddVmCommand( commands, runtime, CmdCopyAbsolutePath, "Copy Absolute Path", static vm => vm.CopySelectedAbsolutePathCommand );
		AddVmCommand( commands, runtime, CmdDownload, "Download", static vm => vm.GetLatestSelectedCommand );
		AddVmCommand( commands, runtime, CmdForceGetLatest, "Force Get Latest", static vm => vm.ForceGetLatestCommand );
		AddVmCommand( commands, runtime, CmdCheckout, "Checkout", static vm => vm.CheckoutSelectedCommand );
		AddVmCommand( commands, runtime, CmdUndoCheckout, "Undo Checkout", static vm => vm.UndoCheckoutSelectedCommand );
		AddVmCommand( commands, runtime, CmdForceUndoOtherMachine, "Force Undo Checkout (Other Machine)", static vm => vm.ForceUndoOtherMachineCommand );
		AddVmCommand( commands, runtime, CmdCommit, "Commit", static vm => vm.CommitSelectedCommand );
		AddVmCommand( commands, runtime, CmdUploadPreview, "Upload Preview Image", static vm => vm.UploadPreviewImageCommand );
		AddVmCommand( commands, runtime, CmdRestore, "Restore", static vm => vm.RestoreSelectedCommand );
		AddVmCommand( commands, runtime, CmdLocalDelete, "Delete Local", static vm => vm.LocalDeleteSelectedCommand );
		AddVmCommand( commands, runtime, CmdLogicalDelete, "Logical Delete", static vm => vm.LogicalDeleteSelectedCommand );
		AddVmCommand( commands, runtime, CmdPermanentDelete, "Permanent Delete", static vm => vm.PermanentDeleteSelectedCommand );

		// Tree & folder commands
		commands.Add( new CommandDescriptor(
			CmdTreeExpandAll,
			"Expand All Folders",
			p => runtime.ResolveController( p )?.IsViewActive == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.ExpandAllTree();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdTreeCollapseAll,
			"Collapse All Folders",
			p => runtime.ResolveController( p )?.IsViewActive == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.CollapseAllTree();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdTreeExpandSubtree,
			"Expand Subtree",
			p => runtime.ResolveController( p )?.CanExpandOrCollapseSelectedSubtree() == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.ExpandSelectedSubtree();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdTreeCollapseSubtree,
			"Collapse Subtree",
			p => runtime.ResolveController( p )?.CanExpandOrCollapseSelectedSubtree() == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.CollapseSelectedSubtree();
				return Task.CompletedTask;
			} ) );

		commands.Add( new CommandDescriptor(
			CmdTreeClearFilter,
			"Clear Folder Filter",
			p => runtime.ResolveController( p )?.CanClearFolderFilter() == true,
			( p, _ ) => {
				runtime.ResolveController( p )?.ClearFolderFilter();
				return Task.CompletedTask;
			} ) );

		AddVmCommand( commands, runtime, CmdFolderDownloadAll, "Download Latest (All)", static vm => vm.GetLatestDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderDownloadTop, "Download Top Directory", static vm => vm.GetLatestDirectoryTopCommand );
		AddVmCommand( commands, runtime, CmdFolderCheckout, "Checkout Folder", static vm => vm.CheckoutDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderUndoCheckout, "Undo Checkout Folder", static vm => vm.UndoCheckoutDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderCommit, "Commit Folder", static vm => vm.CommitDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderLocalDelete, "Delete Local Folder", static vm => vm.LocalDeleteDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderLogicalDelete, "Logical Delete Folder", static vm => vm.LogicalDeleteDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderRestoreAll, "Restore All Folder", static vm => vm.RestoreDirectoryRecursiveCommand );
		AddVmCommand( commands, runtime, CmdFolderRestoreTop, "Restore Top Directory", static vm => vm.RestoreDirectoryCommand );
		AddVmCommand( commands, runtime, CmdFolderOpenDirectory, "Open Directory", static vm => vm.OpenDirectoryCommand );

		// History inspector commands
		AddVmCommand( commands, runtime, CmdHistoryDownload, "Download Version", static vm => vm.DownloadHistoryCommand );
		AddVmCommand( commands, runtime, CmdHistoryDownloadToTemp, "Download Version to Temporary", static vm => vm.DownloadHistoryToTempCommand );
		AddVmCommand( commands, runtime, CmdHistoryDownloadOverwrite, "Download Version Overwrite", static vm => vm.DownloadHistoryOverwriteCommand );
		AddVmCommand( commands, runtime, CmdHistoryOpenFromTemp, "Open Version from Temporary", static vm => vm.OpenHistoryFromTempCommand );
		AddVmCommand( commands, runtime, CmdHistoryOpenOverwrite, "Open Version Overwrite", static vm => vm.OpenHistoryOverwriteCommand );
		AddVmCommand( commands, runtime, CmdHistoryMoveToTemp, "Move Version to Temporary", static vm => vm.MoveHistoryToTempCommand );
		AddVmCommand( commands, runtime, CmdHistoryMoveToWorking, "Move Version to Working", static vm => vm.MoveHistoryToWorkingCommand );
		AddVmCommand( commands, runtime, CmdHistoryDownloadWithDeps, "Download Version with Dependencies", static vm => vm.DownloadHistoryWithDependenciesCommand );

		// Layout commands
		AddLayoutCommand( commands, runtime, CmdLayoutPresetBalanced, "Balanced Layout", nameof( WorkspaceLayoutPreset.Balanced ) );
		AddLayoutCommand( commands, runtime, CmdLayoutPresetRightInspector, "Widescreen Layout", nameof( WorkspaceLayoutPreset.RightInspector ) );
		AddLayoutCommand( commands, runtime, CmdLayoutPresetRightSidebar, "Sidebar Right Layout", nameof( WorkspaceLayoutPreset.RightSidebar ) );
		AddLayoutCommand( commands, runtime, CmdLayoutPresetFocusEntries, "Focus Files Layout", nameof( WorkspaceLayoutPreset.FocusEntries ) );
		AddLayoutCommand( commands, runtime, CmdLayoutResetDefault, "Reset Default Layout", nameof( WorkspaceLayoutPreset.Balanced ) );
		AddLayoutCommand( commands, runtime, CmdLayoutDockFoldersLeft, "Dock Folders Left", "DockFoldersLeft" );
		AddLayoutCommand( commands, runtime, CmdLayoutDockFoldersRight, "Dock Folders Right", "DockFoldersRight" );
		AddLayoutCommand( commands, runtime, CmdLayoutHideFolders, "Hide Folders Panel", "HideFolders" );
		AddLayoutCommand( commands, runtime, CmdLayoutToggleInspectorDock, "Toggle Inspector Dock", "ToggleInspectorDock" );
		AddLayoutCommand( commands, runtime, CmdLayoutDockInspectorBottom, "Dock Inspector Bottom", "DockInspectorBottom" );
		AddLayoutCommand( commands, runtime, CmdLayoutDockInspectorRight, "Dock Inspector Right", "DockInspectorRight" );
		AddLayoutCommand( commands, runtime, CmdLayoutSwapPreview, "Swap Details and Preview", "SwapPreview" );
		AddLayoutCommand( commands, runtime, CmdLayoutHideDetails, "Hide Details Inspector", "HideDetails" );
		AddLayoutCommand( commands, runtime, CmdLayoutHidePreview, "Hide Preview Panel", "HidePreview" );

		AddPaneToggleCommand( commands, runtime, CmdLayoutToggleFolders, "Folders Panel", "Folders" );
		AddPaneToggleCommand( commands, runtime, CmdLayoutToggleDetails, "Details Inspector", "Details" );
		AddPaneToggleCommand( commands, runtime, CmdLayoutTogglePreview, "Preview Panel", "Preview" );
	}

	private static void RegisterShortcuts( IShortcutRegistry shortcuts )
	{
		shortcuts.Add( new ShortcutDescriptor(
			ShortcutRefreshId,
			new KeyChord( "F5" ),
			ShortcutScope.Page( NavPageId.FileManager ),
			CmdRefresh ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutOpenId,
			new KeyChord( "O", KeyModifiers.Control ),
			ShortcutScope.Page( NavPageId.FileManager ),
			CmdOpen ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutNavigateUpId,
			new KeyChord( "Up", KeyModifiers.Alt ),
			ShortcutScope.Page( NavPageId.FileManager ),
			CmdNavigateUp ) );

		shortcuts.Add( new ShortcutDescriptor(
			ShortcutClearFolderFilterId,
			new KeyChord( "Escape" ),
			ShortcutScope.Container( FolderFilterContainerId ),
			CmdTreeClearFilter ) );
	}

	// ------------------------------------------------------------------ slots: header, banners, layout

	private static void RegisterHeaderAndLayoutSlots( IUiSlotRegistry slots, RuntimeBinding runtime )
	{
		// Top-left header actions (Shot 1 #2 left)
		slots.Add( UiSlotKeys.FileManagerHeaderLeft, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: HeaderToggleFoldersId,
			Kind: ToolbarItemKind.CustomElement,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			CustomComponentFactoryKey: HeaderToggleFoldersId ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLeft, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: HeaderNavUpId,
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE72B",
			Tooltip: "Go up one folder (Alt+Up)",
			CommandId: CmdNavigateUp ) );

		// Top-right header pills (Shot 1 #2 right)
		slots.Add( UiSlotKeys.FileManagerHeaderRight, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: HeaderOriginPillId,
			Kind: ToolbarItemKind.CustomElement,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			CustomComponentFactoryKey: HeaderOriginPillId ) );

		slots.Add( UiSlotKeys.FileManagerHeaderRight, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: HeaderCopyPathId,
			Kind: ToolbarItemKind.CustomElement,
			Label: "Copy path",
			Anchor: new SlotAnchor( Order: 20 ),
			CustomComponentFactoryKey: HeaderCopyPathId ) );

		slots.Add( UiSlotKeys.FileManagerHeaderRight, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: HeaderSubfoldersId,
			Kind: ToolbarItemKind.CustomElement,
			Label: "Subfolders",
			Anchor: new SlotAnchor( Order: 30 ),
			CustomComponentFactoryKey: HeaderSubfoldersId ) );

		slots.Add( UiSlotKeys.FileManagerHeaderRight, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: HeaderLayoutId,
			Kind: ToolbarItemKind.DropdownButton,
			Label: "Layout",
			Anchor: new SlotAnchor( Order: 40 ),
			Tooltip: "Rearrange or dock workspace panels",
			DropdownMenuSlotKey: UiSlotKeys.FileManagerHeaderLayoutMenu ) );

		// Copy path flyout menu
		slots.Add( UiSlotKeys.FileManagerHeaderCopyPathMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.copyPath.relative",
			Kind: MenuItemKind.Action,
			Label: "Relative Path",
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE8C8",
			CommandId: CmdCopyFolderPathRelative ) );

		slots.Add( UiSlotKeys.FileManagerHeaderCopyPathMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.copyPath.absolute",
			Kind: MenuItemKind.Action,
			Label: "Absolute Path",
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE8B7",
			CommandId: CmdCopyFolderPathAbsolute ) );

		// Layout flyout menu
		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.balanced",
			Kind: MenuItemKind.Action,
			Label: "Balanced (Folders Left · Details Bottom)",
			Anchor: SlotAnchor.InGroup( "presets", 10 ),
			CommandId: CmdLayoutPresetBalanced ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.rightInspector",
			Kind: MenuItemKind.Action,
			Label: "Widescreen (Inspector Right)",
			Anchor: SlotAnchor.InGroup( "presets", 20 ),
			CommandId: CmdLayoutPresetRightInspector ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.rightSidebar",
			Kind: MenuItemKind.Action,
			Label: "Sidebar Right (Folders Right)",
			Anchor: SlotAnchor.InGroup( "presets", 30 ),
			CommandId: CmdLayoutPresetRightSidebar ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.focusEntries",
			Kind: MenuItemKind.Action,
			Label: "Focus Files (Maximize List)",
			Anchor: SlotAnchor.InGroup( "presets", 40 ),
			CommandId: CmdLayoutPresetFocusEntries ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.toggleFolders",
			Kind: MenuItemKind.Toggle,
			Label: "Folders Panel",
			Anchor: SlotAnchor.InGroup( "panes", 10 ),
			CommandId: CmdLayoutToggleFolders,
			IsChecked: ctx => runtime.ResolveController( ctx )?.GetLayoutSettings()?.ShowFoldersPane == true ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.toggleDetails",
			Kind: MenuItemKind.Toggle,
			Label: "Details Inspector",
			Anchor: SlotAnchor.InGroup( "panes", 20 ),
			CommandId: CmdLayoutToggleDetails,
			IsChecked: ctx => runtime.ResolveController( ctx )?.GetLayoutSettings()?.ShowDetailsPane == true ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.togglePreview",
			Kind: MenuItemKind.Toggle,
			Label: "Preview Panel",
			Anchor: SlotAnchor.InGroup( "panes", 30 ),
			CommandId: CmdLayoutTogglePreview,
			IsChecked: ctx => runtime.ResolveController( ctx )?.GetLayoutSettings()?.ShowPreviewPane == true ) );

		slots.Add( UiSlotKeys.FileManagerHeaderLayoutMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.layout.reset",
			Kind: MenuItemKind.Action,
			Label: "Reset Default Layout",
			Anchor: SlotAnchor.InGroup( "reset", 10 ),
			CommandId: CmdLayoutResetDefault ) );

		// Declarative layout presets & workspace panes
		slots.Add( UiSlotKeys.FileManagerLayoutPresets, new LayoutPresetContribution(
			"kernel.layout.preset.balanced", nameof( WorkspaceLayoutPreset.Balanced ), "Balanced (Folders Left · Details Bottom)",
			new SlotAnchor( Order: 10 ), ApplyLayout: static l => l.ApplyPreset( WorkspaceLayoutPreset.Balanced ), CommandId: CmdLayoutPresetBalanced ) );
		slots.Add( UiSlotKeys.FileManagerLayoutPresets, new LayoutPresetContribution(
			"kernel.layout.preset.rightInspector", nameof( WorkspaceLayoutPreset.RightInspector ), "Widescreen (Inspector Right)",
			new SlotAnchor( Order: 20 ), ApplyLayout: static l => l.ApplyPreset( WorkspaceLayoutPreset.RightInspector ), CommandId: CmdLayoutPresetRightInspector ) );
		slots.Add( UiSlotKeys.FileManagerLayoutPresets, new LayoutPresetContribution(
			"kernel.layout.preset.rightSidebar", nameof( WorkspaceLayoutPreset.RightSidebar ), "Sidebar Right (Folders Right)",
			new SlotAnchor( Order: 30 ), ApplyLayout: static l => l.ApplyPreset( WorkspaceLayoutPreset.RightSidebar ), CommandId: CmdLayoutPresetRightSidebar ) );
		slots.Add( UiSlotKeys.FileManagerLayoutPresets, new LayoutPresetContribution(
			"kernel.layout.preset.focusEntries", nameof( WorkspaceLayoutPreset.FocusEntries ), "Focus Files (Maximize List)",
			new SlotAnchor( Order: 40 ), ApplyLayout: static l => l.ApplyPreset( WorkspaceLayoutPreset.FocusEntries ), CommandId: CmdLayoutPresetFocusEntries ) );

		slots.Add( UiSlotKeys.FileManagerWorkspacePanes, new WorkspacePaneContribution(
			"kernel.pane.folders", "Folders", "Folders", DockZone.Left, 280, 180, 560, new SlotAnchor( Order: 10 ) ) );
		slots.Add( UiSlotKeys.FileManagerWorkspacePanes, new WorkspacePaneContribution(
			"kernel.pane.details", "Details", "Details", DockZone.Bottom, 260, 140, 620, new SlotAnchor( Order: 20 ) ) );
		slots.Add( UiSlotKeys.FileManagerWorkspacePanes, new WorkspacePaneContribution(
			"kernel.pane.preview", "Preview", "Preview", DockZone.Right, 300, 160, 640, new SlotAnchor( Order: 30 ) ) );

		// Saved download resume banner
		slots.Add( UiSlotKeys.FileManagerBanners, new BannerContribution(
			ContributionId: "kernel.fm.banner.resumeDownload",
			BannerKey: "resume-download",
			Severity: BannerSeverity.Info,
			Anchor: new SlotAnchor( Order: 10 ),
			GetTitle: static () => "Unfinished download ready to resume",
			GetMessage: () => runtime.Controller?.ActiveViewModel?.ResumableDownloadSummary,
			IsVisible: () => runtime.Controller?.ActiveViewModel?.HasResumableDownload == true,
			PrimaryActionLabel: "Resume Download",
			PrimaryActionCommandId: CmdResumeDownload,
			SecondaryActionLabel: "Clear",
			SecondaryActionCommandId: CmdClearSavedDownload ) );
	}

	// ------------------------------------------------------------------ slots: workspace tabs, toolbar, group bar, status bar, changes

	private static void RegisterWorkspaceAndToolbarSlots( IUiSlotRegistry slots, RuntimeBinding runtime )
	{
		// Workspace tabs (Shot 1 #4)
		slots.Add( UiSlotKeys.FileManagerWorkspaceTabs, new WorkspaceTabContribution(
			ContributionId: FileManagerState.DefaultEntriesTabId,
			TabId: FileManagerState.DefaultEntriesTabId,
			Header: "Entries",
			Anchor: new SlotAnchor( Order: 10 ) ) );

		slots.Add( UiSlotKeys.FileManagerWorkspaceTabs, new WorkspaceTabContribution(
			ContributionId: FileManagerState.DefaultChangesTabId,
			TabId: FileManagerState.DefaultChangesTabId,
			Header: "Changes",
			Anchor: new SlotAnchor( Order: 20 ),
			GetHeader: () => runtime.Controller?.ActiveViewModel?.ChangesTabHeader ?? "Changes" ) );

		// Skia grouped-list group bar (Shot 1 #4)
		slots.Add( UiSlotKeys.FileManagerEntriesGroupBar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: GroupBarSummaryId,
			Kind: ToolbarItemKind.CustomElement,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			CustomComponentFactoryKey: GroupBarSummaryId ) );

		slots.Add( UiSlotKeys.FileManagerEntriesGroupBar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: GroupBarMenuId,
			Kind: ToolbarItemKind.CustomElement,
			Label: "Group by",
			Anchor: new SlotAnchor( Order: 20 ),
			CustomComponentFactoryKey: GroupBarMenuId ) );

		slots.Add( UiSlotKeys.FileManagerEntriesGroupBar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: GroupBarExpandAllId,
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE70D",
			Tooltip: "Expand all groups",
			CommandId: CmdExpandAllGroups ) );

		slots.Add( UiSlotKeys.FileManagerEntriesGroupBar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: GroupBarCollapseAllId,
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uE70E",
			Tooltip: "Collapse all groups",
			CommandId: CmdCollapseAllGroups ) );

		// Entries toolbar (Shot 1 #5)
		slots.Add( UiSlotKeys.FileManagerEntriesToolbar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.toolbar.grouped",
			Kind: ToolbarItemKind.ChipToggle,
			Label: "Grouped",
			Anchor: new SlotAnchor( Order: 10 ),
			Tooltip: "Group entries by status or property",
			CommandId: CmdToggleGrouped,
			IsChecked: ctx => runtime.ResolveController( ctx )?.ActiveViewModel?.IsGroupingEnabled == true ) );

		slots.Add( UiSlotKeys.FileManagerEntriesToolbar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.toolbar.inactive",
			Kind: ToolbarItemKind.ChipToggle,
			Label: "Inactive",
			Anchor: new SlotAnchor( Order: 20 ),
			Tooltip: "Show deleted/inactive files",
			CommandId: CmdToggleInactive,
			IsChecked: ctx => runtime.ResolveController( ctx )?.ActiveViewModel?.ShowInactive == true ) );

		slots.Add( UiSlotKeys.FileManagerEntriesToolbar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.toolbar.pin",
			Kind: ToolbarItemKind.ChipToggle,
			Label: "Pin",
			Anchor: new SlotAnchor( Order: 30 ),
			Tooltip: "Keep window always on top",
			CommandId: CmdTogglePin,
			IsChecked: ctx => runtime.ResolveController( ctx )?.IsWindowPinned() == true ) );

		slots.Add( UiSlotKeys.FileManagerEntriesToolbar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.toolbar.refresh",
			Kind: ToolbarItemKind.Button,
			Label: "Refresh",
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uE72C",
			Tooltip: "Refresh view (F5)",
			CommandId: CmdRefresh ) );

		slots.Add( UiSlotKeys.FileManagerEntriesToolbar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.toolbar.search",
			Kind: ToolbarItemKind.Button,
			Label: "Search",
			Anchor: new SlotAnchor( Order: 50 ),
			IconKey: "\uE721",
			Tooltip: "Search vault files (Ctrl+F)",
			CommandId: CmdOpenSearch ) );

		slots.Add( UiSlotKeys.FileManagerEntriesToolbar, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.fm.toolbar.overflow",
			Kind: ToolbarItemKind.DropdownButton,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 60 ),
			IconKey: "\uE712",
			Tooltip: "Additional tools",
			DropdownMenuSlotKey: UiSlotKeys.FileManagerToolbarTools ) );

		// Entries toolbar overflow menu (Shot 2)
		slots.Add( UiSlotKeys.FileManagerToolbarTools, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.tools.refreshView",
			Kind: MenuItemKind.Action,
			Label: "Refresh View",
			Anchor: SlotAnchor.InGroup( "view", 10 ),
			CommandId: CmdRefresh,
			ShortcutId: ShortcutRefreshId ) );

		slots.Add( UiSlotKeys.FileManagerToolbarTools, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.tools.search",
			Kind: MenuItemKind.Action,
			Label: "Search",
			Anchor: SlotAnchor.InGroup( "view", 20 ),
			CommandId: CmdOpenSearch,
			ShortcutId: ShellSearchShortcutId ) );

		slots.Add( UiSlotKeys.FileManagerToolbarTools, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.tools.statusLog",
			Kind: MenuItemKind.Action,
			Label: "Status Log",
			Anchor: SlotAnchor.InGroup( "diagnostics", 10 ),
			CommandId: CmdOpenStatusLog,
			ShortcutId: ShellStatusShortcutId ) );

		// Footer status bar left & right (Shot 1 #6)
		slots.Add( UiSlotKeys.FileManagerStatusBarLeft, new StatusBarItemContribution(
			ContributionId: "kernel.fm.status.total",
			Anchor: new SlotAnchor( Order: 10 ),
			GetText: () => runtime.Controller?.ActiveViewModel?.EntriesLabel ?? "Entries: 0" ) );

		slots.Add( UiSlotKeys.FileManagerStatusBarLeft, new StatusBarItemContribution(
			ContributionId: "kernel.fm.status.modified",
			Anchor: new SlotAnchor( Order: 20 ),
			GetText: () => runtime.Controller?.ActiveViewModel?.EntriesLabelModified ?? "Modified / Checked Out: 0" ) );

		slots.Add( UiSlotKeys.FileManagerStatusBarLeft, new StatusBarItemContribution(
			ContributionId: "kernel.fm.status.localOnly",
			Anchor: new SlotAnchor( Order: 30 ),
			GetText: () => runtime.Controller?.ActiveViewModel?.EntriesLabelLocal ?? "Local Only: 0" ) );

		slots.Add( UiSlotKeys.FileManagerStatusBarLeft, new StatusBarItemContribution(
			ContributionId: "kernel.fm.status.remoteOnly",
			Anchor: new SlotAnchor( Order: 40 ),
			GetText: () => runtime.Controller?.ActiveViewModel?.EntriesLabelRemote ?? "Remote Only: 0" ) );

		slots.Add( UiSlotKeys.FileManagerStatusBarRight, new StatusBarItemContribution(
			ContributionId: "kernel.fm.status.selectionSummary",
			Anchor: new SlotAnchor( Order: 10 ),
			GetText: () => runtime.Controller?.ActiveViewModel?.SelectionLabel ?? string.Empty,
			IsVisible: () => !string.IsNullOrEmpty( runtime.Controller?.ActiveViewModel?.SelectionLabel ) ) );

		// Changes tab panels & actions
		slots.Add( UiSlotKeys.FileManagerChangesPanels, new WorkspacePaneContribution(
			ContributionId: ChangesPanelLocalId,
			PaneId: "local",
			Title: "Local Changes",
			DefaultZone: DockZone.Left,
			DefaultSize: 1,
			MinSize: 200,
			MaxSize: 2000,
			Anchor: new SlotAnchor( Order: 10 ) ) );

		slots.Add( UiSlotKeys.FileManagerChangesPanels, new WorkspacePaneContribution(
			ContributionId: ChangesPanelRemoteId,
			PaneId: "remote",
			Title: "Server Updates",
			DefaultZone: DockZone.Right,
			DefaultSize: 1,
			MinSize: 200,
			MaxSize: 2000,
			Anchor: new SlotAnchor( Order: 20 ) ) );

		slots.Add( UiSlotKeys.FileManagerChangesActions, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.changes.action.commitFolder",
			Kind: ToolbarItemKind.Button,
			Label: "Commit Folder + Refs",
			Anchor: SlotAnchor.InGroup( "local", 10 ),
			CommandId: CmdFolderCommit ) );

		slots.Add( UiSlotKeys.FileManagerChangesActions, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.changes.action.downloadFolder",
			Kind: ToolbarItemKind.Button,
			Label: "Download Folder",
			Anchor: SlotAnchor.InGroup( "remote", 10 ),
			CommandId: CmdFolderDownloadTop ) );
	}

	// ------------------------------------------------------------------ slots: folder tree header & context menu (Shot 1 #3 + Shot 4)

	private static void RegisterFolderTreeSlots( IUiSlotRegistry slots, RuntimeBinding runtime )
	{
		// Folder pane header actions (Shot 1 #3)
		slots.Add( UiSlotKeys.FolderTreeHeaderActions, new ToolbarItemContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.expandAll",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE70D",
			Tooltip: "Expand all folders",
			CommandId: CmdTreeExpandAll ) );

		slots.Add( UiSlotKeys.FolderTreeHeaderActions, new ToolbarItemContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.collapseAll",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE70E",
			Tooltip: "Collapse all folders",
			CommandId: CmdTreeCollapseAll ) );

		slots.Add( UiSlotKeys.FolderTreeHeaderActions, new ToolbarItemContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.refresh",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE72C",
			Tooltip: "Refresh folder tree (F5)",
			CommandId: CmdRefresh ) );

		slots.Add( UiSlotKeys.FolderTreeHeaderActions, new ToolbarItemContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.dockOptions",
			Kind: ToolbarItemKind.DropdownButton,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uE712",
			Tooltip: "Dock options",
			DropdownMenuSlotKey: UiSlotKeys.FolderTreeHeaderDockMenu ) );

		// Folder header dock flyout
		slots.Add( UiSlotKeys.FolderTreeHeaderDockMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.dock.left",
			Kind: MenuItemKind.Action,
			Label: "Dock Left",
			Anchor: SlotAnchor.InGroup( "dock", 10 ),
			CommandId: CmdLayoutDockFoldersLeft ) );

		slots.Add( UiSlotKeys.FolderTreeHeaderDockMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.dock.right",
			Kind: MenuItemKind.Action,
			Label: "Dock Right",
			Anchor: SlotAnchor.InGroup( "dock", 20 ),
			CommandId: CmdLayoutDockFoldersRight ) );

		slots.Add( UiSlotKeys.FolderTreeHeaderDockMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.tree.dock.hide",
			Kind: MenuItemKind.Action,
			Label: "Hide Folders Panel",
			Anchor: SlotAnchor.InGroup( "visibility", 10 ),
			CommandId: CmdLayoutHideFolders ) );

		// Folder tree right-click context menu (Shot 4 — all 9 top-level items & 3 submenus)
		Func<FolderSelectionContext, bool> isNotBusy = ctx =>
			runtime.ResolveController( ctx )?.ActiveViewModel?.IsNotOperationBusy == true;

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.downloadLatestAll",
			Kind: MenuItemKind.Action,
			Label: "Download Latest (All)",
			Anchor: SlotAnchor.InGroup( "download", 10 ),
			CommandId: CmdFolderDownloadAll ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.downloadOptions",
			Kind: MenuItemKind.Submenu,
			Label: "Download Options",
			Anchor: SlotAnchor.InGroup( "download", 20 ),
			CanExecute: isNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.downloadOptions.all",
			Kind: MenuItemKind.Action,
			Label: "All",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.folder.downloadOptions",
			CommandId: CmdFolderDownloadAll ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.downloadOptions.topDirectory",
			Kind: MenuItemKind.Action,
			Label: "Top Directory",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.folder.downloadOptions",
			CommandId: CmdFolderDownloadTop ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.checkout",
			Kind: MenuItemKind.Action,
			Label: "Checkout",
			Anchor: SlotAnchor.InGroup( "checkout", 10 ),
			CommandId: CmdFolderCheckout ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.undoCheckout",
			Kind: MenuItemKind.Action,
			Label: "Undo Checkout",
			Anchor: SlotAnchor.InGroup( "checkout", 20 ),
			CommandId: CmdFolderUndoCheckout ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.commit",
			Kind: MenuItemKind.Action,
			Label: "Commit",
			Anchor: SlotAnchor.InGroup( "commit", 10 ),
			CommandId: CmdFolderCommit ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.delete",
			Kind: MenuItemKind.Submenu,
			Label: "Delete",
			Anchor: SlotAnchor.InGroup( "lifecycle", 10 ),
			CanExecute: isNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.delete.local",
			Kind: MenuItemKind.Action,
			Label: "Local",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.folder.delete",
			CommandId: CmdFolderLocalDelete ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.delete.logical",
			Kind: MenuItemKind.Action,
			Label: "Logical",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.folder.delete",
			CommandId: CmdFolderLogicalDelete ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.restoreAll",
			Kind: MenuItemKind.Action,
			Label: "Restore All",
			Anchor: SlotAnchor.InGroup( "lifecycle", 20 ),
			CommandId: CmdFolderRestoreAll ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.restoreOptions",
			Kind: MenuItemKind.Submenu,
			Label: "Restore Options",
			Anchor: SlotAnchor.InGroup( "lifecycle", 30 ),
			CanExecute: isNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.restoreOptions.all",
			Kind: MenuItemKind.Action,
			Label: "All",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.folder.restoreOptions",
			CommandId: CmdFolderRestoreAll ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.restoreOptions.topDirectory",
			Kind: MenuItemKind.Action,
			Label: "Top Directory",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.folder.restoreOptions",
			CommandId: CmdFolderRestoreTop ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.openDirectory",
			Kind: MenuItemKind.Action,
			Label: "Open Directory",
			Anchor: SlotAnchor.InGroup( "shell", 10 ),
			CommandId: CmdFolderOpenDirectory ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.expandSubtree",
			Kind: MenuItemKind.Action,
			Label: "Expand Subtree",
			Anchor: SlotAnchor.InGroup( "tree", 10 ),
			CommandId: CmdTreeExpandSubtree ) );

		slots.Add( UiSlotKeys.FileManagerFolderTreeContextMenu, new MenuContribution<FolderSelectionContext>(
			ContributionId: "kernel.folder.collapseSubtree",
			Kind: MenuItemKind.Action,
			Label: "Collapse Subtree",
			Anchor: SlotAnchor.InGroup( "tree", 20 ),
			CommandId: CmdTreeCollapseSubtree ) );
	}

	// ------------------------------------------------------------------ slots: file entry right-click context menu (Shot 3)

	private static void RegisterEntryContextMenuSlots( IUiSlotRegistry slots, RuntimeBinding runtime )
	{
		Func<FileManagerSelectionContext, bool> isNotBusy = ctx =>
			runtime.ResolveController( ctx )?.ActiveViewModel?.IsNotOperationBusy == true;

		// Group: open
		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.open",
			Kind: MenuItemKind.Action,
			Label: "Open",
			Anchor: SlotAnchor.InGroup( "open", 10 ),
			CommandId: CmdOpen,
			ShortcutId: ShortcutOpenId ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.openOptions",
			Kind: MenuItemKind.Submenu,
			Label: "Open Options",
			Anchor: SlotAnchor.InGroup( "open", 20 ),
			CanExecute: isNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.openOptions.previewLatestRemote",
			Kind: MenuItemKind.Action,
			Label: "Preview Latest Remote",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.entry.openOptions",
			CommandId: CmdOpenLatestRemote ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.openOptions.latestLocal",
			Kind: MenuItemKind.Action,
			Label: "Latest Local",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.entry.openOptions",
			CommandId: CmdOpenLatestLocal ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.openOptions.fileDirectory",
			Kind: MenuItemKind.Action,
			Label: "File Directory",
			Anchor: new SlotAnchor( Order: 30 ),
			ParentSubmenuId: "kernel.entry.openOptions",
			CommandId: CmdOpenFolders ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.copyPath",
			Kind: MenuItemKind.Submenu,
			Label: "Copy Path",
			Anchor: SlotAnchor.InGroup( "open", 30 ),
			CanExecute: ctx => runtime.ResolveController( ctx )?.ActiveViewModel?.CanCopySelectedPath == true ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.copyPath.relative",
			Kind: MenuItemKind.Action,
			Label: "Relative Path",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.entry.copyPath",
			CommandId: CmdCopyRelativePath ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.copyPath.absolute",
			Kind: MenuItemKind.Action,
			Label: "Absolute Path",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.entry.copyPath",
			CommandId: CmdCopyAbsolutePath ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.download",
			Kind: MenuItemKind.Action,
			Label: "Download",
			Anchor: SlotAnchor.InGroup( "open", 40 ),
			CommandId: CmdDownload ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.forceGetLatest",
			Kind: MenuItemKind.Action,
			Label: "Force Get Latest (Overwrite Local Changes)",
			Anchor: SlotAnchor.InGroup( "open", 50 ),
			CommandId: CmdForceGetLatest ) );

		// Group: checkout
		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.checkout",
			Kind: MenuItemKind.Action,
			Label: "Checkout",
			Anchor: SlotAnchor.InGroup( "checkout", 10 ),
			CommandId: CmdCheckout ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.undoCheckout",
			Kind: MenuItemKind.Action,
			Label: "Undo Checkout",
			Anchor: SlotAnchor.InGroup( "checkout", 20 ),
			CommandId: CmdUndoCheckout ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.forceUndoCheckout",
			Kind: MenuItemKind.Action,
			Label: "Force Undo Checkout (Other Machine)",
			Anchor: SlotAnchor.InGroup( "checkout", 30 ),
			CommandId: CmdForceUndoOtherMachine ) );

		// Group: view (dynamic Group By submenu driven by IEntryColumnReader)
		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.groupBy",
			Kind: MenuItemKind.DynamicSubmenu,
			Label: "Group By",
			Anchor: SlotAnchor.InGroup( "view", 10 ),
			DynamicChildren: ctx => BuildGroupByMenuItems( ctx, runtime ) ) );

		// Group: commit
		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.commit",
			Kind: MenuItemKind.Action,
			Label: "Commit",
			Anchor: SlotAnchor.InGroup( "commit", 10 ),
			CommandId: CmdCommit ) );

		// Group: metadata
		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.uploadPreview",
			Kind: MenuItemKind.Action,
			Label: "Upload Preview Image",
			Anchor: SlotAnchor.InGroup( "metadata", 10 ),
			CommandId: CmdUploadPreview ) );

		// Group: delete
		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.restore",
			Kind: MenuItemKind.Action,
			Label: "Restore",
			Anchor: SlotAnchor.InGroup( "delete", 10 ),
			CommandId: CmdRestore ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.deleteLocal",
			Kind: MenuItemKind.Action,
			Label: "Delete Local",
			Anchor: SlotAnchor.InGroup( "delete", 20 ),
			CommandId: CmdLocalDelete ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.deleteOptions",
			Kind: MenuItemKind.Submenu,
			Label: "Delete Options",
			Anchor: SlotAnchor.InGroup( "delete", 30 ),
			CanExecute: isNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.deleteOptions.local",
			Kind: MenuItemKind.Action,
			Label: "Local",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.entry.deleteOptions",
			CommandId: CmdLocalDelete ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.deleteOptions.logical",
			Kind: MenuItemKind.Action,
			Label: "Logical",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.entry.deleteOptions",
			CommandId: CmdLogicalDelete ) );

		slots.Add( UiSlotKeys.FileManagerEntryContextMenu, new MenuContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.entry.deleteOptions.permanent",
			Kind: MenuItemKind.Action,
			Label: "Permanent",
			Anchor: new SlotAnchor( Order: 30 ),
			ParentSubmenuId: "kernel.entry.deleteOptions",
			CommandId: CmdPermanentDelete ) );
	}

	// ------------------------------------------------------------------ slots: inspector & preview (Shot 1 #7 + #8)

	private static void RegisterInspectorAndPreviewSlots( IUiSlotRegistry slots, RuntimeBinding runtime )
	{
		// Inspector header actions (Shot 1 #7)
		slots.Add( UiSlotKeys.FileManagerInspectorHeaderActions, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.layout.toggleDock",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE8A9",
			Tooltip: "Switch Inspector between Bottom and Right dock",
			CommandId: CmdLayoutToggleInspectorDock ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHeaderActions, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.layout.dockOptions",
			Kind: ToolbarItemKind.DropdownButton,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 20 ),
			IconKey: "\uE712",
			Tooltip: "Inspector dock options",
			DropdownMenuSlotKey: UiSlotKeys.FileManagerInspectorDockMenu ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHeaderActions, new ToolbarItemContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.layout.close",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE711",
			Tooltip: "Hide Inspector",
			CommandId: CmdLayoutHideDetails ) );

		// Inspector dock menu
		slots.Add( UiSlotKeys.FileManagerInspectorDockMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.dock.bottom",
			Kind: MenuItemKind.Action,
			Label: "Dock Bottom",
			Anchor: SlotAnchor.InGroup( "dock", 10 ),
			CommandId: CmdLayoutDockInspectorBottom ) );

		slots.Add( UiSlotKeys.FileManagerInspectorDockMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.dock.right",
			Kind: MenuItemKind.Action,
			Label: "Dock Right",
			Anchor: SlotAnchor.InGroup( "dock", 20 ),
			CommandId: CmdLayoutDockInspectorRight ) );

		slots.Add( UiSlotKeys.FileManagerInspectorDockMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.dock.swapPreview",
			Kind: MenuItemKind.Action,
			Label: "Swap Details / Preview",
			Anchor: SlotAnchor.InGroup( "dock", 30 ),
			CommandId: CmdLayoutSwapPreview ) );

		slots.Add( UiSlotKeys.FileManagerInspectorDockMenu, new MenuContribution<FileManagerToolbarContext>(
			ContributionId: "kernel.inspector.dock.hide",
			Kind: MenuItemKind.Action,
			Label: "Hide Inspector",
			Anchor: SlotAnchor.InGroup( "visibility", 10 ),
			CommandId: CmdLayoutHideDetails ) );

		// History tab right-click context menu (Shot 1 #7 — all 5 items/submenus)
		Func<HistorySelectionContext, bool> isHistoryNotBusy = ctx =>
			runtime.ResolveController( ctx )?.ActiveViewModel?.IsNotOperationBusy == true;

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.download",
			Kind: MenuItemKind.Action,
			Label: "Download (Conflict Check)",
			Anchor: new SlotAnchor( Order: 10 ),
			CommandId: CmdHistoryDownload ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.downloadOptions",
			Kind: MenuItemKind.Submenu,
			Label: "Download Options",
			Anchor: new SlotAnchor( Order: 20 ),
			CanExecute: isHistoryNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.downloadOptions.temporary",
			Kind: MenuItemKind.Action,
			Label: "Temporary",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.history.downloadOptions",
			CommandId: CmdHistoryDownloadToTemp ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.downloadOptions.overwrite",
			Kind: MenuItemKind.Action,
			Label: "Overwrite",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.history.downloadOptions",
			CommandId: CmdHistoryDownloadOverwrite ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.open",
			Kind: MenuItemKind.Submenu,
			Label: "Open",
			Anchor: new SlotAnchor( Order: 30 ),
			CanExecute: isHistoryNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.open.temporary",
			Kind: MenuItemKind.Action,
			Label: "Temporary",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.history.open",
			CommandId: CmdHistoryOpenFromTemp ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.open.overwrite",
			Kind: MenuItemKind.Action,
			Label: "Overwrite",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.history.open",
			CommandId: CmdHistoryOpenOverwrite ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.moveToTemp",
			Kind: MenuItemKind.Action,
			Label: "Move to Temporary",
			Anchor: new SlotAnchor( Order: 40 ),
			CommandId: CmdHistoryMoveToTemp ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.moveOptions",
			Kind: MenuItemKind.Submenu,
			Label: "Move Options",
			Anchor: new SlotAnchor( Order: 50 ),
			CanExecute: isHistoryNotBusy ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.moveOptions.temporary",
			Kind: MenuItemKind.Action,
			Label: "Temporary",
			Anchor: new SlotAnchor( Order: 10 ),
			ParentSubmenuId: "kernel.history.moveOptions",
			CommandId: CmdHistoryMoveToTemp ) );

		slots.Add( UiSlotKeys.FileManagerInspectorHistoryContextMenu, new MenuContribution<HistorySelectionContext>(
			ContributionId: "kernel.history.moveOptions.overwrite",
			Kind: MenuItemKind.Action,
			Label: "Overwrite",
			Anchor: new SlotAnchor( Order: 20 ),
			ParentSubmenuId: "kernel.history.moveOptions",
			CommandId: CmdHistoryMoveToWorking ) );

		// Preview pane header actions (Shot 1 #8)
		slots.Add( UiSlotKeys.FileManagerPreviewActions, new ToolbarItemContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.preview.upload",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 10 ),
			IconKey: "\uE898",
			Tooltip: "Upload custom preview image for selected committed file",
			CommandId: CmdUploadPreview ) );

		slots.Add( UiSlotKeys.FileManagerPreviewActions, new ToolbarItemContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.preview.swap",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 30 ),
			IconKey: "\uE8AB",
			Tooltip: "Swap Preview and Details positions",
			CommandId: CmdLayoutSwapPreview ) );

		slots.Add( UiSlotKeys.FileManagerPreviewActions, new ToolbarItemContribution<FileManagerSelectionContext>(
			ContributionId: "kernel.preview.hide",
			Kind: ToolbarItemKind.Button,
			Label: string.Empty,
			Anchor: new SlotAnchor( Order: 40 ),
			IconKey: "\uE711",
			Tooltip: "Hide Preview panel",
			CommandId: CmdLayoutHidePreview ) );
	}

	// ------------------------------------------------------------------ private helpers

	private static IReadOnlyList<MenuContribution<FileManagerSelectionContext>> BuildGroupByMenuItems(
		FileManagerSelectionContext ctx,
		RuntimeBinding runtime )
	{
		IReadOnlyList<EntryColumnContribution> columns = ctx.Services.EntryColumns.GetAllColumns();
		string? activeField = runtime.ResolveController( ctx )?.ActiveViewModel?.ActiveGroupFieldName;
		List<MenuContribution<FileManagerSelectionContext>> items = new( columns.Count );
		int order = 10;

		for( int i = 0; i < columns.Count; i++ ) {
			EntryColumnContribution col = columns[ i ];
			if( string.Equals( col.ColumnKey, "Icon", StringComparison.OrdinalIgnoreCase ) ) {
				continue;
			}
			string fieldKey = col.ColumnKey;
			string label = string.IsNullOrWhiteSpace( col.Header ) ? fieldKey : col.Header;
			items.Add( new MenuContribution<FileManagerSelectionContext>(
				ContributionId: $"kernel.entry.groupBy.{fieldKey}",
				Kind: MenuItemKind.Toggle,
				Label: label,
				Anchor: new SlotAnchor( Order: order ),
				IsChecked: _ => string.Equals( activeField, fieldKey, StringComparison.OrdinalIgnoreCase ),
				ExecuteAsync: ( selCtx, ct ) => selCtx.Services.Commands.ExecuteAsync( CmdGroupBy, fieldKey, ct ) ) );
			order += 10;
		}

		return items;
	}

	private static void AddVmCommand(
		ICommandRegistry registry,
		RuntimeBinding runtime,
		string commandId,
		string title,
		Func<HackFileManagerViewModel, ICommand> selectCommand )
	{
		registry.Add( new CommandDescriptor(
			commandId,
			title,
			CanExecute: p => runtime.ResolveController( p )?.ActiveViewModel is { } vm && selectCommand( vm ).CanExecute( null ),
			ExecuteAsync: async ( p, ct ) => {
				ct.ThrowIfCancellationRequested();
				if( runtime.ResolveController( p )?.ActiveViewModel is { } vm ) {
					ICommand cmd = selectCommand( vm );
					if( cmd.CanExecute( null ) ) {
						if( cmd is IAsyncRelayCommand asyncCmd ) {
							await asyncCmd.ExecuteAsync( null );
						} else {
							cmd.Execute( null );
						}
					}
				}
			} ) );
	}

	private static void AddLayoutCommand(
		ICommandRegistry registry,
		RuntimeBinding runtime,
		string commandId,
		string title,
		string actionKey )
	{
		registry.Add( new CommandDescriptor(
			commandId,
			title,
			CanExecute: p => runtime.ResolveController( p )?.IsViewActive == true,
			ExecuteAsync: ( p, _ ) => {
				runtime.ResolveController( p )?.ApplyLayoutAction( actionKey );
				return Task.CompletedTask;
			} ) );
	}

	private static void AddPaneToggleCommand(
		ICommandRegistry registry,
		RuntimeBinding runtime,
		string commandId,
		string title,
		string paneKey )
	{
		registry.Add( new CommandDescriptor(
			commandId,
			title,
			CanExecute: p => runtime.ResolveController( p )?.IsViewActive == true,
			ExecuteAsync: ( p, _ ) => {
				runtime.ResolveController( p )?.TogglePaneVisibility( paneKey );
				return Task.CompletedTask;
			} ) );
	}

	private static string FormatFileSize( EntryRow row )
	{
		return row.Size is long bytes ? ByteSize.Format( bytes, " " ) : string.Empty;
	}

	private static string FormatLocalDateTime( DateTime? dt )
	{
		if( dt is not { Year: > 1 } value ) {
			return string.Empty;
		}
		DateTime local = value.Kind switch
		{
			DateTimeKind.Local => value,
			DateTimeKind.Utc => value.ToLocalTime(),
			_ => DateTime.SpecifyKind( value, DateTimeKind.Utc ).ToLocalTime(),
		};
		return local.ToString( "g", CultureInfo.CurrentCulture );
	}

	private static string FormatGroupDate( DateTime? dt )
	{
		if( dt is not { Year: > 1 } value ) {
			return string.Empty;
		}
		DateTime local = value.Kind switch
		{
			DateTimeKind.Local => value,
			DateTimeKind.Utc => value.ToLocalTime(),
			_ => DateTime.SpecifyKind( value, DateTimeKind.Utc ).ToLocalTime(),
		};
		return local.ToString( "yyyy-MM-dd", CultureInfo.InvariantCulture );
	}
}