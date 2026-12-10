using System;
using System.Collections.Generic;

namespace HackPDM.Presentation.Contracts;

/// <summary>Canonical slot keys identifying every extensible UI container across the shell and views.</summary>
public static class UiSlotKeys
{
	// Existing canonical keys (string values preserved for compatibility)
	public const string NavRailPages = "shell.navRail.pages";
	public const string SettingsSections = "settings.sections";
	public const string FileManagerToolbarTools = "fileManager.toolbar.tools";
	public const string FileManagerEntryContextMenu = "fileManager.entryList.contextMenu";
	public const string FileManagerPreviewActions = "fileManager.preview.headerActions";
	public const string FolderTreeHeaderActions = "folderTree.header.actions";

	// Shell, navigation rail, dock panels, overlays & banners
	public const string NavRailTopActions = "shell.navRail.topActions";
	public const string NavRailDrawers = "shell.navRail.drawers";
	public const string NavRailBottom = "shell.navRail.bottom";
	public const string ShellDockPanels = "shell.dockPanels";
	public const string ShellOverlays = "shell.overlays";
	public const string ShellBanners = "shell.banners";
	public const string ShellSessionGate = "shell.sessionGate";
	public const string ShellSessionGateActions = "shell.sessionGate.actions";

	// File manager header, banners & folder tree
	public const string FileManagerHeaderLeft = "fileManager.header.left";
	public const string FileManagerHeaderRight = "fileManager.header.right";
	public const string FileManagerHeaderCopyPathMenu = "fileManager.header.copyPathMenu";
	public const string FileManagerHeaderSubfoldersMenu = "fileManager.header.subfoldersMenu";
	public const string FileManagerHeaderLayoutMenu = "fileManager.header.layoutMenu";
	public const string FileManagerBanners = "fileManager.banners";
	public const string FolderTreeHeaderDockMenu = "folderTree.header.dockMenu";
	public const string FileManagerFolderTreeContextMenu = "fileManager.folderTree.contextMenu";

	// File manager workspace, entries, toolbar, status bar & changes
	public const string FileManagerWorkspaceTabs = "fileManager.workspace.tabs";
	public const string FileManagerWorkspacePanes = "fileManager.workspace.panes";
	public const string FileManagerLayoutPresets = "fileManager.layout.presets";
	public const string FileManagerEntriesGroupBar = "fileManager.entries.groupBar";
	public const string FileManagerEntriesToolbar = "fileManager.entries.toolbar";
	public const string FileManagerEntryColumns = "fileManager.entries.columns";
	public const string FileManagerStatusBarLeft = "fileManager.entries.statusBar.left";
	public const string FileManagerStatusBarRight = "fileManager.entries.statusBar.right";
	public const string FileManagerChangesPanels = "fileManager.changes.panels";
	public const string FileManagerChangesActions = "fileManager.changes.actions";

	// Bottom inspector & preview
	public const string FileManagerInspectorTabs = "fileManager.inspector.tabs";
	public const string FileManagerInspectorHeaderActions = "fileManager.inspector.headerActions";
	public const string FileManagerInspectorDockMenu = "fileManager.inspector.dockMenu";
	public const string FileManagerInspectorHistoryContextMenu = "fileManager.inspector.tab.history.contextMenu";
	public const string FileManagerPreviewRenderers = "fileManager.preview.renderers";

	// Search Vault dockable drawer
	public const string SearchDrawerHeaderActions = "search.drawer.headerActions";
	public const string SearchQuerySections = "search.query.sections";
	public const string SearchQueryScopeFlags = "search.query.scopeFlags";
	public const string SearchRulesColumns = "search.rules.columns";
	public const string SearchResultsColumns = "search.results.columns";
	public const string SearchResultsContextMenu = "search.results.contextMenu";
	public const string SearchFooterActions = "search.footer.actions";
	public const string SearchMinimalOptionsMenu = "search.minimal.optionsMenu";

	// Status Log dockable drawer
	public const string StatusHeaderActions = "status.headerActions";
	public const string StatusBanners = "status.banners";
	public const string StatusPanes = "status.panes";
	public const string StatusColumns = "status.columns";
	public const string StatusCategoryPills = "status.categoryPills";
	public const string StatusFooterActions = "status.footerActions";

	// Settings hub & inner views
	public const string SettingsAboutSections = "settings.about.sections";

	// Profile manager page
	public const string ProfileManagerBanners = "profileManager.banners";
	public const string ProfileManagerCards = "profileManager.cards";
	public const string ProfileManagerActions = "profileManager.actions";
	public const string ProfileManagerToolsMenu = "profileManager.toolsMenu";
	public const string ProfileManagerStatusColumns = "profileManager.statusColumns";

	// Configuration page
	public const string ConfigSections = "config.sections";
	public const string ConfigOdooFields = "config.odoo.fields";
	public const string ConfigLocalFields = "config.local.fields";

	/// <summary>Builds the context-menu slot key for a specific inspector tab.</summary>
	public static string InspectorTabContextMenu( string tabId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( tabId );
		return $"fileManager.inspector.tab.{tabId.Trim()}.contextMenu";
	}

	/// <summary>Builds the inner card slot key for a specific settings section.</summary>
	public static string SettingsSectionCards( string sectionKey )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionKey );
		return $"settings.section.{sectionKey.Trim()}.cards";
	}
}

/// <summary>Controls how duplicate contribution IDs are resolved during slot projection.</summary>
public enum ConflictPolicy
{
	ThrowOnDuplicateId,
	ExplicitOverride,
	HighestPriorityWins,
	FirstWins,
}

/// <summary>Declarative group and anchor-relative positioning metadata for a UI slot contribution.</summary>
public sealed record SlotAnchor(
	string? Group = null,
	string? BeforeId = null,
	string? AfterId = null,
	int Order = 0 )
{
	public static SlotAnchor Default { get; } = new();

	public static SlotAnchor Before( string targetId, string? group = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( targetId );
		return new( group, BeforeId: targetId );
	}

	public static SlotAnchor After( string targetId, string? group = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( targetId );
		return new( group, AfterId: targetId );
	}

	public static SlotAnchor InGroup( string group, int order = 0 )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( group );
		return new( group, Order: order );
	}
}

/// <summary>Base contract implemented by every declarative contribution stored in a UI slot.</summary>
public interface IUiSlotContribution
{
	string ContributionId { get; }
	SlotAnchor Anchor { get; }
}

/// <summary>Diagnostic entry produced while projecting a slot's mutation ledger.</summary>
public sealed record SlotDiagnostic(
	string SlotKey,
	string OwnerModuleId,
	string TargetId,
	string Severity,
	string Message );

/// <summary>Coalesced notification emitted whenever a slot's projected snapshot changes.</summary>
public sealed record SlotChangeEvent(
	string SlotKey,
	long Version,
	IReadOnlySet<string> AffectedContributionIds );

/// <summary>Owner-scoped, transactional contribution mutation surface for UI slots.</summary>
public interface IUiSlotRegistry
{
	IDisposable BeginBatch();

	void Add<TContribution>(
		string slotKey,
		TContribution item,
		ConflictPolicy conflictPolicy = ConflictPolicy.ThrowOnDuplicateId )
		where TContribution : IUiSlotContribution;

	void Modify<TContribution>(
		string slotKey,
		string targetContributionId,
		Func<TContribution, TContribution> transform,
		int priority = 0 )
		where TContribution : IUiSlotContribution;

	void Replace<TContribution>(
		string slotKey,
		string targetContributionId,
		TContribution replacement,
		bool strictTarget = true )
		where TContribution : IUiSlotContribution;

	void Remove( string slotKey, string targetContributionId, bool strictTarget = false );
}

/// <summary>Reactive read-only snapshot reader consumed by slot hosts and views.</summary>
public interface IUiSlotReader
{
	event Action<SlotChangeEvent>? SlotChanged;
	long GetVersion( string slotKey );
	IReadOnlyList<TContribution> Get<TContribution>( string slotKey ) where TContribution : IUiSlotContribution;
	IReadOnlyList<SlotDiagnostic> GetDiagnostics( string? slotKey = null );
}