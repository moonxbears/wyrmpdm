using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.State;

namespace HackPDM.Presentation.Contracts;

public static class UiSlotKeys
{
	public const string NavRailPages = "shell.navRail.pages";
	public const string SettingsSections = "settings.sections";
	public const string FileManagerToolbarTools = "fileManager.toolbar.tools";
	public const string FileManagerEntryContextMenu = "fileManager.entryList.contextMenu";
	public const string FileManagerPreviewActions = "fileManager.preview.headerActions";
	public const string FolderTreeHeaderActions = "folderTree.header.actions";
}

public interface IUiSlotContribution
{
	string ContributionId { get; }
	int Order { get; }
}

public sealed record SettingsSectionContribution(
	string ContributionId,
	string SectionKey,
	string Header,
	string Glyph,
	ArgbColor DarkTint,
	ArgbColor LightTint,
	Type PageType,
	int Order ) : IUiSlotContribution;

public sealed record MenuActionContribution<TContext>(
	string ContributionId,
	string Label,
	string? Glyph,
	int Order,
	Func<TContext, bool> CanExecute,
	Func<TContext, CancellationToken, Task> ExecuteAsync,
	bool SeparatorBefore = false ) : IUiSlotContribution;

public interface IUiSlotRegistry
{
	void Add<TContribution>( string slotKey, TContribution item ) where TContribution : IUiSlotContribution;
	void Replace<TContribution>( string slotKey, string contributionId, TContribution replacement ) where TContribution : IUiSlotContribution;
	bool Remove( string slotKey, string contributionId );
}

public interface IUiSlotReader
{
	IReadOnlyList<TContribution> Get<TContribution>( string slotKey ) where TContribution : IUiSlotContribution;
}

public sealed record FileManagerSelectionContext(
	IReadOnlyList<EntryRow> SelectedEntries,
	FileManagerState FileManagerState,
	IDialogService Dialogs,
	INavigationService Navigation,
	IEditionServiceProvider Services );

public sealed record FileManagerToolbarContext(
	FileManagerState FileManagerState,
	IDialogService Dialogs,
	INavigationService Navigation,
	IEditionServiceProvider Services,
	CancellationToken LifetimeToken );
