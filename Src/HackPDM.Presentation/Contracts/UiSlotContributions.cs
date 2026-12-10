using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.State;

namespace HackPDM.Presentation.Contracts;

/// <summary>Kind of item rendered in the shell navigation rail.</summary>
public enum NavRailItemKind
{
	Page,
	DockPanelToggle,
	Command,
	CustomElement,
}

/// <summary>Declarative navigation rail contribution unifying pages, dock toggles, commands, and custom controls.</summary>
public sealed record NavRailItemContribution(
	string ContributionId,
	NavRailItemKind Kind,
	string Label,
	string Glyph,
	string Tooltip,
	string RailAutomationName,
	SlotAnchor Anchor,
	NavIconColors? Colors = null,
	NavPageId? PageId = null,
	DockPanelId? DockPanelId = null,
	string? CommandId = null,
	string? CustomComponentFactoryKey = null,
	bool RequiresActiveSession = false,
	bool AllowOnVersionMismatch = false,
	bool PinToBottom = false,
	Func<bool>? IsVisible = null,
	Func<bool>? IsEnabled = null )
	: IUiSlotContribution;

/// <summary>Kind of item rendered inside a reactive menu or flyout host.</summary>
public enum MenuItemKind
{
	Action,
	Toggle,
	Submenu,
	DynamicSubmenu,
	Separator,
	CustomElement,
}

/// <summary>Declarative menu item, submenu, toggle, separator, or custom element contribution.</summary>
public sealed record MenuContribution<TContext>(
	string ContributionId,
	MenuItemKind Kind,
	string Label,
	SlotAnchor Anchor,
	string? ParentSubmenuId = null,
	string? IconKey = null,
	string? CommandId = null,
	string? ShortcutId = null,
	string? CustomComponentFactoryKey = null,
	Func<TContext, bool>? IsVisible = null,
	Func<TContext, bool>? CanExecute = null,
	Func<TContext, bool>? IsChecked = null,
	Func<TContext, CancellationToken, Task>? ExecuteAsync = null,
	Func<TContext, IReadOnlyList<MenuContribution<TContext>>>? DynamicChildren = null )
	: IUiSlotContribution;

/// <summary>Kind of item rendered inside a reactive toolbar or header host.</summary>
public enum ToolbarItemKind
{
	Button,
	ChipToggle,
	DropdownButton,
	Pill,
	Separator,
	CustomElement,
}

/// <summary>Declarative toolbar, header pill, chip toggle, or dropdown contribution.</summary>
public sealed record ToolbarItemContribution<TContext>(
	string ContributionId,
	ToolbarItemKind Kind,
	string Label,
	SlotAnchor Anchor,
	string? IconKey = null,
	string? Tooltip = null,
	string? CommandId = null,
	string? DropdownMenuSlotKey = null,
	string? CustomComponentFactoryKey = null,
	Func<TContext, bool>? IsVisible = null,
	Func<TContext, bool>? CanExecute = null,
	Func<TContext, bool>? IsChecked = null,
	Func<TContext, CancellationToken, Task>? ExecuteAsync = null )
	: IUiSlotContribution;

/// <summary>Declarative footer status bar segment contribution.</summary>
public sealed record StatusBarItemContribution(
	string ContributionId,
	SlotAnchor Anchor,
	Func<string> GetText,
	Func<string?>? GetTooltip = null,
	string? IconKey = null,
	string? CommandId = null,
	string? CustomComponentFactoryKey = null,
	Func<bool>? IsVisible = null )
	: IUiSlotContribution;

/// <summary>Declarative File Manager workspace tab contribution (e.g., Entries, Changes, or custom tabs).</summary>
public sealed record WorkspaceTabContribution(
	string ContributionId,
	string TabId,
	string Header,
	SlotAnchor Anchor,
	string? IconKey = null,
	string? ContentComponentFactoryKey = null,
	Func<string>? GetHeader = null,
	Func<bool>? IsVisible = null,
	bool CanClose = false )
	: IUiSlotContribution;

/// <summary>Declarative dockable pane inside the File Manager workspace grid.</summary>
public sealed record WorkspacePaneContribution(
	string ContributionId,
	string PaneId,
	string Title,
	DockZone DefaultZone,
	double DefaultSize,
	double MinSize,
	double MaxSize,
	SlotAnchor Anchor,
	string? ComponentFactoryKey = null,
	bool VisibleByDefault = true,
	bool CanHide = true,
	bool CanRedock = true )
	: IUiSlotContribution;

/// <summary>Declarative workspace layout preset contribution.</summary>
public sealed record LayoutPresetContribution(
	string ContributionId,
	string PresetKey,
	string Label,
	SlotAnchor Anchor,
	string? IconKey = null,
	Action<WorkspaceLayoutSettings>? ApplyLayout = null,
	string? CommandId = null )
	: IUiSlotContribution;

/// <summary>Open value-type dock panel identifier replacing the closed DockPanelKind enum.</summary>
public readonly record struct DockPanelId( string Value )
{
	public static DockPanelId Search { get; } = new( "kernel.dock.search" );
	public static DockPanelId Status { get; } = new( "kernel.dock.status" );

	public override string ToString()
	{
		return this.Value ?? string.Empty;
	}
}

/// <summary>Edge zone where a dockable panel or workspace pane attaches.</summary>
public enum DockZone
{
	Left,
	Right,
	Bottom,
}

/// <summary>Declarative shell dockable drawer/panel contribution.</summary>
public sealed record DockPanelContribution(
	string ContributionId,
	DockPanelId PanelId,
	string Title,
	string IconKey,
	DockZone DefaultZone,
	string PanelComponentFactoryKey,
	string WindowPresetKey,
	SlotAnchor Anchor,
	bool SupportsMinimalMode = true,
	bool SupportsDetach = true,
	string? ShortcutId = null )
	: IUiSlotContribution;

/// <summary>Declarative inspector detail tab contribution.</summary>
public sealed record InspectorTabContribution(
	string ContributionId,
	string TabId,
	string Header,
	SlotAnchor Anchor,
	string? IconKey = null,
	string? ViewProviderKey = null,
	string? ContextMenuSlotKey = null,
	Func<EntryRow?, bool>? IsVisible = null )
	: IUiSlotContribution;

/// <summary>Declarative entry-list column shared across both flat and grouped entry renderers.</summary>
public sealed record EntryColumnContribution(
	string ContributionId,
	string ColumnKey,
	string Header,
	double DefaultWidth,
	double MinWidth,
	SlotAnchor Anchor,
	Func<EntryRow, string> FormatText,
	Func<EntryRow, object?>? SortKeySelector = null,
	Func<EntryRow, string>? GroupKeySelector = null,
	string? CellComponentFactoryKey = null,
	bool IsRightAligned = false,
	bool VisibleByDefault = true,
	bool AutoSize = false )
	: IUiSlotContribution;

/// <summary>Kind of search filter contribution rendered in the Search Vault panel.</summary>
public enum SearchFilterKind
{
	ScopeFlag,
	PropertySection,
	CustomSection,
}

/// <summary>Declarative search scope flag or filter section contribution.</summary>
public sealed record SearchFilterContribution(
	string ContributionId,
	string FilterKey,
	SearchFilterKind Kind,
	string Label,
	SlotAnchor Anchor,
	string? Tooltip = null,
	string? ComponentFactoryKey = null,
	bool DefaultChecked = false,
	bool RequiresRemoteSession = true )
	: IUiSlotContribution;

/// <summary>Declarative settings hub section contribution.</summary>
public sealed record SettingsSectionContribution(
	string ContributionId,
	string SectionKey,
	string Header,
	string Glyph,
	ArgbColor DarkTint,
	ArgbColor LightTint,
	Type PageType,
	SlotAnchor Anchor,
	string? PageFactoryKey = null )
	: IUiSlotContribution
{
	public int Order => this.Anchor.Order;
}

/// <summary>Declarative card rendered inside a settings section or configuration view.</summary>
public sealed record SettingsCardContribution(
	string ContributionId,
	string CardKey,
	string Title,
	SlotAnchor Anchor,
	string? Description = null,
	string? IconKey = null,
	string? ComponentFactoryKey = null,
	Func<bool>? IsVisible = null )
	: IUiSlotContribution;

/// <summary>Severity level for a non-blocking shell or workspace banner.</summary>
public enum BannerSeverity
{
	Info,
	Success,
	Warning,
	Error,
}

/// <summary>Declarative non-blocking banner contribution.</summary>
public sealed record BannerContribution(
	string ContributionId,
	string BannerKey,
	BannerSeverity Severity,
	SlotAnchor Anchor,
	Func<string> GetTitle,
	Func<string?>? GetMessage = null,
	Func<bool>? IsVisible = null,
	string? PrimaryActionLabel = null,
	string? PrimaryActionCommandId = null,
	string? SecondaryActionLabel = null,
	string? SecondaryActionCommandId = null,
	string? CustomComponentFactoryKey = null,
	bool IsDismissible = false )
	: IUiSlotContribution;

/// <summary>Edition-supplied product identity and link metadata consumed by shared About/Settings views.</summary>
public interface IEditionBranding
{
	string EditionName { get; }
	string ProductDisplayName { get; }
	string Description { get; }
	string RepositoryUrl { get; }
	string? ReleasesUrl { get; }
	string? SupportUrl { get; }
	string? Tagline { get; }
}

/// <summary>Immutable default implementation of <see cref="IEditionBranding"/>.</summary>
public sealed record EditionBranding(
	string EditionName,
	string ProductDisplayName,
	string Description,
	string RepositoryUrl,
	string? ReleasesUrl = null,
	string? SupportUrl = null,
	string? Tagline = null )
	: IEditionBranding;

/// <summary>Typed selection context passed to file-entry menu and toolbar contributions.</summary>
public sealed record FileManagerSelectionContext(
	IReadOnlyList<EntryRow> SelectedEntries,
	FileManagerState FileManagerState,
	IDialogService Dialogs,
	INavigationService Navigation,
	IEditionServiceProvider Services );

/// <summary>Typed toolbar context passed to File Manager toolbar and overflow menu contributions.</summary>
public sealed record FileManagerToolbarContext(
	FileManagerState FileManagerState,
	IDialogService Dialogs,
	INavigationService Navigation,
	IEditionServiceProvider Services,
	CancellationToken LifetimeToken );

/// <summary>Typed selection context passed to folder-tree context menu contributions.</summary>
public sealed record FolderSelectionContext(
	DirectoryRef? SelectedDirectory,
	string? SelectedPath,
	FileManagerState FileManagerState,
	IDialogService Dialogs,
	INavigationService Navigation,
	IEditionServiceProvider Services );

/// <summary>Typed selection context passed to inspector history context menu contributions.</summary>
public sealed record HistorySelectionContext(
	EntryRow? SelectedEntry,
	HistoryRow? SelectedHistory,
	FileManagerState FileManagerState,
	IDialogService Dialogs,
	IEditionServiceProvider Services );

/// <summary>Typed selection context passed to Search Vault result context menu contributions.</summary>
public sealed record SearchResultSelectionContext(
	IReadOnlyList<SearchRow> SelectedResults,
	IDialogService Dialogs,
	INavigationService Navigation,
	IEditionServiceProvider Services );