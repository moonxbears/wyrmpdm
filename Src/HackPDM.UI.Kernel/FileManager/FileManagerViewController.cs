using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.FileManager;
using HackPDM.Presentation.State;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml.Media;

namespace HackPDM.FileManager;

/// <summary>
/// Singleton typed controller bridging <see cref="IFileManagerViewController"/> consumers (automation, plugins,
/// commands) with the currently mounted <see cref="HackFileManagerView"/> without reflection or <c>FindName</c> lookups.
/// </summary>
internal sealed class FileManagerViewController : IFileManagerViewController
{
	private readonly FileManagerState _state;
	private WeakReference<HackFileManagerView>? _activeView;

	public FileManagerViewController( FileManagerState state )
	{
		ArgumentNullException.ThrowIfNull( state );
		this._state = state;
	}

	internal HackFileManagerView? ActiveView =>
		this._activeView is not null && this._activeView.TryGetTarget( out HackFileManagerView? view ) && !view.IsLeft
			? view
			: null;

	internal HackFileManagerViewModel? ActiveViewModel => this.ActiveView?.ViewModel;

	public bool IsViewActive => this.ActiveView is not null;

	public bool IsTreeReady => this.ActiveViewModel?.IsTreeLoaded == true;

	public bool IsEntriesReady => this.ActiveViewModel?.IsListLoaded == true;

	public string ActiveWorkspaceTabId =>
		this.ActiveViewModel?.ActiveWorkspaceTabId ?? this._state.ActiveWorkspaceTabId;

	internal void Attach( HackFileManagerView view )
	{
		ArgumentNullException.ThrowIfNull( view );
		this._activeView = new WeakReference<HackFileManagerView>( view );
	}

	internal void Detach( HackFileManagerView view )
	{
		ArgumentNullException.ThrowIfNull( view );
		if( this._activeView is not null
			&& this._activeView.TryGetTarget( out HackFileManagerView? current )
			&& ReferenceEquals( current, view ) ) {
			this._activeView = null;
		}
	}

	public FileManagerViewSnapshot? GetSnapshot()
	{
		if( this.ActiveViewModel is not { } vm ) {
			return null;
		}

		(string Field, bool Descending)? sort = vm.EntrySort;
		return new FileManagerViewSnapshot(
			SelectedDirectory: vm.SelectedDirectory,
			IsTreeLoaded: vm.IsTreeLoaded,
			IsTreeLoading: vm.IsTreeLoading,
			IsListLoaded: vm.IsListLoaded,
			IsEntriesLoading: vm.IsEntriesLoading,
			EntriesLoadingStatus: vm.EntriesLoadingStatus,
			IsEmptyDirectory: vm.IsEmptyDirectory,
			EntriesLabel: vm.EntriesLabel,
			EntriesLabelLocal: vm.EntriesLabelLocal,
			EntriesLabelRemote: vm.EntriesLabelRemote,
			EntriesLabelModified: vm.EntriesLabelModified,
			SelectionLabel: vm.SelectionLabel,
			ShowInactive: vm.ShowInactive,
			IsGroupingEnabled: vm.IsGroupingEnabled,
			GroupField: vm.GroupField,
			SortField: sort?.Field,
			SortDescending: sort?.Descending == true,
			SelectedDetailTab: vm.SelectedDetailTab,
			ActiveWorkspaceTabId: vm.ActiveWorkspaceTabId,
			HasResumableDownload: vm.HasResumableDownload,
			IsOperationBusy: vm.IsOperationBusy,
			ActiveOperationName: vm.ActiveOperationName,
			Entries: [ .. vm.Entries ],
			SelectedEntries: [ .. vm.SelectedEntries ],
			LocalChangesCount: vm.LocalChangesCount,
			RemoteChangesCount: vm.RemoteChangesCount );
	}

	public void SelectWorkspaceTab( string tabId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( tabId );
		this.ActiveView?.SelectWorkspaceTab( tabId );
	}

	public async Task<bool> SelectEntriesAsync( IReadOnlyList<int> entryIds, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( entryIds );
		if( this.ActiveView is not { } view ) {
			return false;
		}

		ct.ThrowIfCancellationRequested();
		if( entryIds.Count == 0 ) {
			await view.SelectEntriesAsync( [] );
			return true;
		}

		HashSet<int> requested = [ .. entryIds ];
		List<EntryRow> matched = new( Math.Min( entryIds.Count, view.ViewModel.Entries.Count ) );
		for( int i = 0; i < view.ViewModel.Entries.Count; i++ ) {
			EntryRow row = view.ViewModel.Entries[ i ];
			if( row.Id is int id && requested.Contains( id ) ) {
				matched.Add( row );
			}
		}

		if( matched.Count == 0 ) {
			return false;
		}

		await view.SelectEntriesAsync( matched );
		return true;
	}

	public async Task<bool> SelectEntriesAsync( IReadOnlyList<EntryRow> entries, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( entries );
		if( this.ActiveView is not { } view ) {
			return false;
		}

		ct.ThrowIfCancellationRequested();
		await view.SelectEntriesAsync( entries );
		return true;
	}

	public Task LocateAsync(
		IReadOnlyList<string> segments,
		string? fileName,
		bool notifyOnFailure = true,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( segments );
		ct.ThrowIfCancellationRequested();

		if( this.ActiveView is { } view ) {
			return view.LocateAsync( segments, fileName, notifyOnFailure );
		}

		return this._state.RequestLocateAsync( segments, fileName, notifyOnFailure );
	}

	public void RefreshFromServer()
	{
		this.ActiveViewModel?.RefreshFromServer();
	}

	// ------------------------------------------------------------------ internal command dispatch helpers

	internal bool CanNavigateUp()
	{
		return this.ActiveView?.CanNavigateUp == true;
	}

	internal void NavigateUp()
	{
		this.ActiveView?.NavigateUp();
	}

	internal bool CanClearFolderFilter()
	{
		return this.ActiveView?.CanClearFolderFilter == true;
	}

	internal void ClearFolderFilter()
	{
		this.ActiveView?.ClearFolderFilter();
	}

	internal bool IsWindowPinned()
	{
		return this.ActiveView?.IsWindowPinned == true;
	}

	internal void ToggleWindowPinned()
	{
		this.ActiveView?.ToggleWindowPinned();
	}

	internal bool CanCopyCurrentFolderPath( bool absolute )
	{
		return this.ActiveView?.CanCopyCurrentFolderPath( absolute ) == true;
	}

	internal Task CopyCurrentFolderPathAsync( bool absolute )
	{
		return this.ActiveView is { } view
			? view.CopyBreadcrumbPathAsync( absolute )
			: Task.CompletedTask;
	}

	internal WorkspaceLayoutSettings? GetLayoutSettings()
	{
		return this.ActiveView?.CurrentLayoutSettings;
	}

	internal void ApplyLayoutAction( string actionKey )
	{
		this.ActiveView?.ExecuteLayoutAction( actionKey );
	}

	internal void TogglePaneVisibility( string paneKey )
	{
		this.ActiveView?.TogglePaneVisibility( paneKey );
	}

	internal void ExpandAllTree()
	{
		this.ActiveView?.ExpandAllTreeFolders();
	}

	internal void CollapseAllTree()
	{
		this.ActiveView?.CollapseAllTreeFolders();
	}

	internal bool CanExpandOrCollapseSelectedSubtree()
	{
		return this.ActiveView?.CanExpandOrCollapseSelectedSubtree == true;
	}

	internal void ExpandSelectedSubtree()
	{
		this.ActiveView?.ExpandSelectedTreeSubtree();
	}

	internal void CollapseSelectedSubtree()
	{
		this.ActiveView?.CollapseSelectedTreeSubtree();
	}

	internal void ExpandAllGroups()
	{
		this.ActiveView?.SetAllGroupsExpanded( true );
	}

	internal void CollapseAllGroups()
	{
		this.ActiveView?.SetAllGroupsExpanded( false );
	}

	internal void ToggleGrouping()
	{
		if( this.ActiveViewModel is { } vm ) {
			vm.IsGroupingEnabled = !vm.IsGroupingEnabled;
		}
	}

	internal void ToggleShowInactive()
	{
		if( this.ActiveViewModel is { } vm ) {
			vm.ShowInactive = !vm.ShowInactive;
		}
	}

	internal IReadOnlyList<FolderRowSnapshot> GetSubfolderRows()
	{
		return this.ActiveView?.GetSubfolderRows() ?? [];
	}

	internal void JumpToSubfolder( FolderNodeId nodeId )
	{
		this.ActiveView?.JumpToSubfolderNode( nodeId );
	}

	internal event Action? ChromeStateChanged;
	internal event Action? CopyFeedbackTriggered;

	internal void RefreshSlotChrome()
	{
		this.ActiveView?.RefreshAllSlotHosts();
	}

	internal void NotifyChromeStateChanged()
	{
		this.ChromeStateChanged?.Invoke();
	}

	internal void NotifyCopyFeedbackTriggered()
	{
		this.CopyFeedbackTriggered?.Invoke();
	}

	internal FolderRowSnapshot? GetCurrentFolderSnapshot()
	{
		return this.ActiveView?.GetSelectedFolderSnapshot();
	}

	internal static string FormatOriginLabel( FolderOriginKind origin )
	{
		return origin switch {
			FolderOriginKind.LocalOnly => "Local only",
			FolderOriginKind.RemoteOnly => "Server only",
			_ => "Synced",
		};
	}

	internal string? ResolveCurrentFolderPath( bool absolute )
	{
		return this.ActiveView?.ResolveCurrentFolderPath( absolute );
	}

	internal SolidColorBrush? ResolveOriginBrush( FolderOriginKind origin )
	{
		return this.ActiveView?.ResolveOriginBrush( origin );
	}
}