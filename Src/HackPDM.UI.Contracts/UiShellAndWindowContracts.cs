using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.UI.Contracts;

/// <summary>Common contract implemented by dockable and detachable tool panels.</summary>
public interface IDockablePanel
{
	Window? HostWindow { get; set; }
	void SetHostMode( bool isDocked );
	void SetMinimalMode( bool minimal );
}

/// <summary>Manages keyed z-ordered UI overlay layers inside the shell and detached popups.</summary>
public interface IOverlayService
{
	IDisposable ShowOverlay( string overlayKey, UIElement element, int zIndex = 0 );
	IDisposable ShowAnchoredOverlay(
		string overlayKey,
		UIElement element,
		FrameworkElement anchor,
		double width,
		double fallbackHeight,
		int zIndex = 0 );
	bool HideOverlay( string overlayKey );
	bool IsOverlayVisible( string overlayKey );
}

/// <summary>Options controlling window creation through <see cref="IWindowFactory"/>.</summary>
public sealed record WindowCreationOptions(
	string? PresetKey = null,
	bool Activate = true,
	bool WithFrame = true,
	bool PersistBounds = true,
	string? TitleOverride = null );

/// <summary>Creates tracked windows with platform interop, theme/typography attachment, and lock coordination.</summary>
public interface IWindowFactory
{
	Window CreateWindow( WindowCreationOptions? options = null );
	Window CreateWindowForPage( Page page, WindowCreationOptions? options = null );
	Task<(TPage Page, Window Window)?> TryCreateWindowAndPageAsync<TPage>(
		WindowCreationOptions? options = null,
		CancellationToken ct = default )
		where TPage : Page;
	Window? GetWindowOf( Page page );
}

/// <summary>Presentation options for a custom modal dialog hosted via <see cref="IModalHostService"/>.</summary>
public sealed record ModalDialogOptions(
	string Title,
	string? PresetKey = null,
	double MinWidth = 360,
	double MinHeight = 180,
	bool AllowClose = true );

/// <summary>Hosts custom form or wizard modal dialogs inside tracked application windows.</summary>
public interface IModalHostService
{
	Task<TResult?> ShowModalAsync<TResult>(
		UIElement content,
		ModalDialogOptions options,
		Func<Action<TResult?>, IDisposable>? bindCompletion = null,
		CancellationToken ct = default );
	Task<bool> ShowModalAsync(
		UIElement content,
		ModalDialogOptions options,
		CancellationToken ct = default );
}

/// <summary>Typed shell facade providing main window, navigation, dock-panel, and overlay access without reflection.</summary>
public interface IUiShellHost
{
	Window MainWindow { get; }
	NavPageId? CurrentPage { get; }
	Type? CurrentPageType { get; }
	bool CanGoBack { get; }
	event Action<NavPageId?, Type?>? Navigated;

	void NavigateTo( NavPageId page );
	Task<bool> GoBackAsync( CancellationToken ct = default );
	bool IsDockPanelOpen( DockPanelId panelId );
	IDisposable ShowOverlay( string overlayKey, UIElement element, int zIndex = 0 );
}

/// <summary>Immutable typed snapshot of the active file manager view state.</summary>
public sealed record FileManagerViewSnapshot(
	DirectoryRef? SelectedDirectory,
	bool IsTreeLoaded,
	bool IsTreeLoading,
	bool IsListLoaded,
	bool IsEntriesLoading,
	string? EntriesLoadingStatus,
	bool IsEmptyDirectory,
	string? EntriesLabel,
	string? EntriesLabelLocal,
	string? EntriesLabelRemote,
	string? EntriesLabelModified,
	string? SelectionLabel,
	bool ShowInactive,
	bool IsGroupingEnabled,
	string? GroupField,
	string? SortField,
	bool SortDescending,
	string? SelectedDetailTab,
	string ActiveWorkspaceTabId,
	bool HasResumableDownload,
	bool IsOperationBusy,
	string? ActiveOperationName,
	IReadOnlyList<EntryRow> Entries,
	IReadOnlyList<EntryRow> SelectedEntries,
	int LocalChangesCount,
	int RemoteChangesCount );

/// <summary>Typed controller facade for querying and driving the file manager view without reflection.</summary>
public interface IFileManagerViewController
{
	bool IsViewActive { get; }
	bool IsTreeReady { get; }
	bool IsEntriesReady { get; }
	string ActiveWorkspaceTabId { get; }

	FileManagerViewSnapshot? GetSnapshot();
	void SelectWorkspaceTab( string tabId );
	Task<bool> SelectEntriesAsync( IReadOnlyList<int> entryIds, CancellationToken ct = default );
	Task<bool> SelectEntriesAsync( IReadOnlyList<EntryRow> entries, CancellationToken ct = default );
	Task LocateAsync(
		IReadOnlyList<string> segments,
		string? fileName,
		bool notifyOnFailure = true,
		CancellationToken ct = default );
	void RefreshFromServer();
}

/// <summary>Tracks per-operation error and cancellation outcomes across nested PDM workflows.</summary>
public interface IOperationTrackingScope : IDisposable
{
	bool HasErrors { get; }
	bool WasCancelled { get; }
	bool CompletedWithoutErrors { get; }
}

/// <summary>Typed operation reporter event, tracking-scope, and silent-cancel surface.</summary>
public interface IOperationReporterEvents
{
	event Action<StatusMessage, string>? Logged;
	IOperationTrackingScope BeginTrackingScope();
	void CancelSilent();
}