using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Controls;
using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.Status;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.FileManager;

/// <summary>View model for the Hack File Manager page: tree, entries, grouping, sorting, details, preview, and PDM commands.</summary>
[Bindable]
public sealed partial class HackFileManagerViewModel : OperationViewModel
{
	private const int SettingsSaveDebounceMs = 300;
	private const int EntryInitialSeedCount = 16;
	private const int EntrySliceSize = 24;
	private const int EntrySliceBudgetMs = 4;
	private static readonly Func<EntryRow, IComparable?> GroupByStatus = static row => row.Status;

	private readonly FileManagerState _state;
	private readonly IPdmWorkflowService _workflow;
	private readonly IPdmReadClient _reads;
	private readonly IPdmEventStream _events;
	private readonly IEntryFileService _files;
	private readonly IQueryEntryDetails _details;
	private readonly IQueryTree _directoryTree;
	private readonly IQueryEntryList _entryList;
	private readonly ILocalFileWatcher _localFiles;
	private readonly IFilePickerService? _pickers;
	private readonly IUiConfigStore _configStore;
	private readonly IClipboardService _clipboard;
	private readonly IPdmSessionContext _session;
	private readonly StatusDialogViewModel? _statusLog;
	private readonly Lock _treeLock = new();
	private readonly CancellationTokenSource _pageCancellation = new();
	private readonly Timer _settingsSaveTimer;
	private readonly bool _restoring;
	private readonly string? _selectionFolder;

	private CancellationTokenSource? _eventsSubscriptionCancellation;
	private CancellationTokenSource? _treeLoadCancellation;
	private CancellationTokenSource? _sortCancellation;
	private CancellationTokenSource? _flatSyncCancellation;
	private TaskCompletionSource _treeLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private TaskCompletionSource _listLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private IReadOnlyList<string> _selectionToRestore;
	private Func<EntryRow, IComparable?> _groupKey = GroupByStatus;
	private int _entriesLoadGeneration;
	private int _dispatchedStaleVersion = -1;
	private int _settingsSaveDirty;
	private List<EntryRow>? _pendingLocalChanges;
	private List<EntryRow>? _pendingRemoteChanges;
	private int _pendingChangesGeneration;
	private bool _changesListsPopulated;
	private bool _active;
	private bool _isTreeLoadRunning;
	private bool _pendingTreeReload;
	private bool _pendingTreeReloadFromServer;

	public HackFileManagerViewModel(
		FileManagerState state,
		IPdmWorkflowService workflow,
		IPdmReadClient reads,
		IPdmEventStream events,
		IEntryFileService files,
		IQueryEntryDetails details,
		IDialogService dialogs,
		IOperationReporter reporter,
		IQueryTree directoryTree,
		IQueryEntryList entryList,
		ILocalFileWatcher localFiles,
		IFilePickerService? pickers = null,
		IUiConfigStore? configStore = null,
		IClipboardService? clipboard = null,
		IPdmSessionContext? session = null,
		StatusDialogViewModel? statusLog = null ) : base( dialogs, reporter, workflow.OperationLock )
	{
		this._state = state;
		this._workflow = workflow;
		this._reads = reads;
		this._events = events;
		this._files = files;
		_details = details;
		_directoryTree = directoryTree;
		_entryList = entryList;
		_localFiles = localFiles;
		_pickers = pickers;
		_configStore = configStore ?? HackAppHost.Services.GetRequired<IUiConfigStore>();
		_clipboard = clipboard ?? HackAppHost.Services.GetRequired<IClipboardService>();
		_session = session ?? HackAppHost.Services.Pdm.Session;
		_statusLog = statusLog ?? HackAppHost.Services.GetOptional<StatusDialogViewModel>();
		DetailStore = new EntryDetailStore( details );

		_settingsSaveTimer = new Timer(
			static s => UiDispatcher.Post( ( ( HackFileManagerViewModel )s! ).FlushPendingSettingsSave ),
			this,
			Timeout.Infinite,
			Timeout.Infinite );
		InitializeWatcher();

		_restoring = true;
		if( state.GroupField is null ) {
			state.IsGroupingEnabled = _configStore.GlobalData.ColumnsSettings.GroupingEnabled;
			string? configuredGroup = _configStore.GlobalData.ColumnsSettings.GroupBy?.FieldName;
			state.GroupField = !string.IsNullOrWhiteSpace( configuredGroup ) && EntryRowKeys.TryGetGroupKey( configuredGroup, out _ )
				? configuredGroup
				: nameof( EntryRow.Status );
		}
		ShowInactive = state.ShowInactive;
		IsGroupingEnabled = state.IsGroupingEnabled;
		GroupField = state.GroupField;
		if( EntryRowKeys.TryGetGroupKey( state.GroupField, out Func<EntryRow, IComparable?>? groupKey ) )
			_groupKey = groupKey!;
		_selectionToRestore = state.SelectedEntryNames;
		_selectionFolder = state.SelectedPath;
		_restoring = false;

		IsOperationBusy = LockGate.IsLocked;
		ActiveOperationName = _workflow.OperationLock.ActiveOperation;
	}

	public event Action<FileManagerRefresh>? RefreshRequested;
	public event Action? GroupingChanged;
	public event Func<DirectoryNode, Task>? TreeLoaded;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateRequested;
	public event Action<string, LocalChangeKind>? FolderChanged;
	public event Action<bool>? LiveBatchApplying;
	public event Action<IReadOnlyDictionary<EntryRow, EntryRow?>>? RowsReplaced;

	public bool IsDisposed { get; private set; }
	public bool IsCurrentUserPdmAdmin => _session.Current.IsPdmAdmin || OdooDefaults.Instance.IsCurrentUserPdmAdmin;

	protected override bool IsShuttingDown => IsDisposed;
	public bool HasKeptTree => _state.Tree is not null && ( _state.Stale & FileManagerRefresh.Tree ) == 0;
	public bool IsEntriesStale => ( _state.Stale & FileManagerRefresh.Entries ) != 0;

	[ObservableProperty] public partial bool IsTreeLoaded { get; set; }
	partial void OnIsTreeLoadedChanged( bool value ) => UpdateLoadedTcs( value, ref _treeLoadedTcs );

	[ObservableProperty] public partial bool IsListLoaded { get; set; }
	partial void OnIsListLoadedChanged( bool value ) => UpdateLoadedTcs( value, ref _listLoadedTcs );

	[ObservableProperty] public partial bool IsTreeLoading { get; set; }
	[ObservableProperty] public partial string TreeLoadingStatus { get; set; } = "Syncing server & local folders…";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ), nameof( IsEntriesProgressAnimating ) )]
	public partial bool IsEntriesLoading { get; set; }

	[ObservableProperty] public partial string EntriesLoadingStatus { get; set; } = "Loading folder contents…";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsEntriesProgressAnimating ) )]
	public partial bool IsEntriesProgressIndeterminate { get; set; } = true;

	public bool IsEntriesProgressAnimating => IsEntriesLoading && IsEntriesProgressIndeterminate;

	[ObservableProperty] public partial double EntriesLoadingPercent { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool IsEmptyDirectory { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool HasLoadError { get; set; }

	[ObservableProperty] public partial string LoadErrorMessage { get; set; } = string.Empty;

	public bool ShowEmptyState => !IsEntriesLoading && !HasLoadError && IsEmptyDirectory;
	[ObservableProperty] public partial bool IsDetailsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNotOperationBusy ) )]
	public partial bool IsOperationBusy { get; private set; }
	partial void OnIsOperationBusyChanged( bool value ) => NotifyBusyCommandsChanged();

	public bool IsNotOperationBusy => !IsOperationBusy;

	[ObservableProperty] public partial string? ActiveOperationName { get; private set; }

	[ObservableProperty] public partial bool HasResumableDownload { get; private set; }
	partial void OnHasResumableDownloadChanged( bool value ) => NotifyDownloadCommandsChanged();

	[ObservableProperty] public partial string ResumableDownloadSummary { get; private set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor(
		nameof( IsPreviewVisible ),
		nameof( IsNoPreviewVisible ),
		nameof( IsPreviewBusy ),
		nameof( PreviewStatusText ) )]
	public partial bool IsPreviewLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(
		nameof( IsPreviewVisible ),
		nameof( IsNoPreviewVisible ),
		nameof( IsPreviewBusy ),
		nameof( PreviewStatusText ) )]
	public partial bool IsPreviewDecoding { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ), nameof( IsNoPreviewVisible ) )]
	public partial EntryPreview? Preview { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ), nameof( IsNoPreviewVisible ) )]
	public partial bool HasPreviewImage { get; set; }

	partial void OnPreviewChanged( EntryPreview? value )
	{
		if( value is null ) {
			HasPreviewImage = false;
			IsPreviewDecoding = false;
		}
	}

	public bool IsPreviewVisible => !IsPreviewLoading && !IsPreviewDecoding && Preview is not null && HasPreviewImage;
	public bool IsNoPreviewVisible => !IsPreviewVisible;
	public bool IsPreviewBusy => IsPreviewLoading || IsPreviewDecoding;
	public string PreviewStatusText => IsPreviewBusy ? "Loading preview…" : "No preview";

	[ObservableProperty] public partial string EntriesLabel { get; set; } = "Entries: 0";
	[ObservableProperty] public partial string EntriesLabelLocal { get; set; } = "Local Only: 0";
	[ObservableProperty] public partial string EntriesLabelRemote { get; set; } = "Remote Only: 0";
	[ObservableProperty] public partial string EntriesLabelModified { get; set; } = "Modified / Checked Out: 0";
	[ObservableProperty] public partial string SelectionLabel { get; set; } = string.Empty;
	[ObservableProperty] public partial string ChangesTabHeader { get; set; } = "Changes";
	[ObservableProperty] public partial string LocalChangesHeader { get; set; } = "Local Changes (0)";
	[ObservableProperty] public partial string RemoteChangesHeader { get; set; } = "Server Updates (0)";
	[ObservableProperty] public partial bool IsFlatTableLoaded { get; set; }
	[ObservableProperty] public partial bool IsGroupedListLoaded { get; set; }
	[ObservableProperty] public partial bool IsChangesTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsInspectorLoaded { get; set; }
	public bool IsChangesTabSelected { get; set; }
	public int LocalChangesCount
		=> _changesListsPopulated ? LocalChanges.Count : ( _pendingLocalChanges?.Count ?? LocalChanges.Count );
	public int RemoteChangesCount
		=> _changesListsPopulated ? RemoteChanges.Count : ( _pendingRemoteChanges?.Count ?? RemoteChanges.Count );

	[ObservableProperty] public partial bool ShowInactive { get; set; }
	partial void OnShowInactiveChanged( bool value )
	{
		if( _restoring )
			return;
		_state.ShowInactive = value;
		RequestRefresh( FileManagerRefresh.All );
	}

	[ObservableProperty] public partial bool IsGroupingEnabled { get; set; }
	partial void OnIsGroupingEnabledChanged( bool value )
	{
		if( _restoring )
			return;
		_state.IsGroupingEnabled = value;
		_configStore.GlobalData.ColumnsSettings.GroupingEnabled = value;
		ScheduleSettingsSave();
		GroupingChanged?.Invoke();
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ActiveGroupFieldName ), nameof( GroupedByLabelText ) )]
	public partial string? GroupField { get; set; }

	partial void OnGroupFieldChanged( string? value )
	{
		if( _restoring )
			return;
		_state.GroupField = value;
		if( !string.IsNullOrWhiteSpace( value ) ) {
			_configStore.GlobalData.ColumnsSettings.GroupBy.FieldName = value;
			ScheduleSettingsSave();
		}
	}

	public RangeObservableCollection<EntryRow> Entries { get; } = [];
	public RangeObservableCollection<EntryRow> FlatEntries { get; } = [];
	public RangeObservableCollection<EntryRow> LocalChanges { get; } = [];
	public RangeObservableCollection<EntryRow> RemoteChanges { get; } = [];
	public EntryDetailStore DetailStore { get; }
	public RangeObservableCollection<HistoryRow> OHistories => DetailStore.History;
	public RangeObservableCollection<ParentRow> OParents => DetailStore.Parents;
	public RangeObservableCollection<ChildrenRow> OChildren => DetailStore.Children;
	public RangeObservableCollection<PropertiesRow> OProperties => DetailStore.Properties;
	public RangeObservableCollection<VersionRow> OVersions => DetailStore.Versions;

	public Func<EntryRow, IComparable?>? ActiveGroupKey => IsGroupingEnabled ? _groupKey : null;
	public string ActiveGroupFieldName => GroupField ?? nameof( EntryRow.Status );
	public string GroupedByLabelText => $"Grouped by {ActiveGroupFieldName}";
	public IReadOnlySet<string> ExpandedPaths => _state.ExpandedPaths;
	public (string Field, bool Descending)? EntrySort => _state.Sort;

	public HistoryRow? SelectedHistory {
		get;
		set {
			field = value;
			UploadPreviewImageCommand.NotifyCanExecuteChanged();
		}
	}

	public DirectoryRef? SelectedDirectory {
		get => _state.SelectedDirectory;
		set {
			_state.SelectedDirectory = value;
			LastSelectedNodePath = value?.TreePath;
			NotifyDirectoryCommandsChanged();
			RefreshCopyPathCommandState();
		}
	}

	public string? LastSelectedNodePath {
		get => _state.SelectedPath;
		set => _state.SelectedPath = value;
	}

	public string? SelectedDetailTab {
		get => _state.SelectedDetailTab;
		set => _state.SelectedDetailTab = value;
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( CanCopySelectedPath ) )]
	public partial IReadOnlyList<EntryRow> SelectedEntries { get; set; } = [];

	partial void OnSelectedEntriesChanged( IReadOnlyList<EntryRow> value )
	{
		NotifySelectionCommandsChanged();
		if( IsListLoaded && !IsDisposed )
			_state.SelectedEntryNames = [ .. value.Select( static r => r.Name ).OfType<string>() ];
		SelectionLabel = EntryListRules.FormatSelectionLabel( value );
	}

	private string? SelectedLocalDirectory => _files.ResolveLocalDirectory( LastSelectedNodePath );

	public Task WaitForTreeLoadedAsync( CancellationToken token = default )
		=> IsTreeLoaded ? Task.CompletedTask : _treeLoadedTcs.Task.WaitAsync( token );

	public Task WaitForListLoadedAsync( CancellationToken token = default )
		=> IsListLoaded ? Task.CompletedTask : _listLoadedTcs.Task.WaitAsync( token );

	internal Task<(TreePlanNode? Plan, int ShownCount, int TotalCount)> BuildTreePlanAsync(
		DirectoryNode root, string query, CancellationToken token = default )
		=> Task.Run( () => {
			if( token.IsCancellationRequested )
				return (null, 0, 0);
			lock( _treeLock ) {
				HashSet<string> expandedSnapshot = new( _state.ExpandedPaths, StringComparer.OrdinalIgnoreCase );
				return TreeRules.TryFilterAndBuildPlan( root, query, expandedSnapshot, token );
			}
		} );

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? Activate()
	{
		if( !_active && !IsDisposed ) {
			SetActiveSubscriptions( true );
			StartWatchingVault( PwaPaths.Vault );
		}
		RefreshResumableDownload();
		return _state.TakePendingLocateWithOptions();
	}

	public void RefreshResumableDownload()
	{
		if( this.IsDisposed )
			return;
		_ = RunGuardedAsync( async ct => {
			PdmResult<DownloadResumeDto?> result = await this._reads.GetResumableDownloadAsync( ct );
			if( this.IsDisposed || ct.IsCancellationRequested )
				return;
			DownloadResumeDto? state = result.IsSuccess ? result.Value : null;
			this.HasResumableDownload = state is { IsValid: true };
			this.ResumableDownloadSummary = this.HasResumableDownload
				? ( !string.IsNullOrWhiteSpace( state!.Summary )
					? state.Summary!
					: $"{state.OperationName}: {state.RemainingVersionIds.Count} file(s) remaining" )
				: string.Empty;
		}, this._pageCancellation.Token, "Checking resumable download state" );
	}

	internal void ScheduleSettingsSave()
	{
		if( IsDisposed )
			return;
		Interlocked.Exchange( ref _settingsSaveDirty, 1 );
		try { _settingsSaveTimer.Change( SettingsSaveDebounceMs, Timeout.Infinite ); } catch( ObjectDisposedException ) { }
	}

	internal void FlushPendingSettingsSave()
	{
		try { _settingsSaveTimer.Change( Timeout.Infinite, Timeout.Infinite ); } catch( ObjectDisposedException ) { }
		if( Interlocked.Exchange( ref _settingsSaveDirty, 0 ) != 0 )
			_configStore.SaveSafe();
	}

	public override void Dispose()
	{
		if( IsDisposed )
			return;
		FlushPendingSettingsSave();
		IsDisposed = true;
		if( this._active )
			this.SetActiveSubscriptions( false );
		CtsHelper.CancelAndDispose( ref this._eventsSubscriptionCancellation );
		CtsHelper.CancelAndDispose( this._pageCancellation );
		_settingsSaveTimer.Dispose();
		_treeLoadedTcs.TrySetCanceled();
		_listLoadedTcs.TrySetCanceled();
		CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
		CtsHelper.CancelAndDispose( ref _sortCancellation );
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		DisposeInspector();
		DisposeWatcher();
		base.Dispose();
	}

	public void RefreshFromServer() => _ = RefreshFromServerAsync();

	public async Task RefreshFromServerAsync()
	{
		if( IsDisposed )
			return;
		ClearLoadError();
		await RunGuardedAsync( async token => {
			if( _session.Current.IsAuthenticated ) {
				Result<OdooLookupCache> refreshed = await OdooDefaults.Instance.RefreshLookupsAsync( token );
				if( !refreshed.Ok )
					HackLogger.Warn( "FileManager", $"Refreshing Odoo lookup tables failed: {refreshed.Error}" );
			}
		}, _pageCancellation.Token, "Refreshing Odoo lookup tables" );
		if( IsDisposed )
			return;
		NotifySelectionCommandsChanged();
		RequestRefresh( FileManagerRefresh.All );
	}

	[RelayCommand]
	private void RetryLoad() => RefreshFromServer();

	internal void RequestRefresh( FileManagerRefresh what )
	{
		_state.MarkStale( what );
		_dispatchedStaleVersion = _state.StaleVersion;
		RefreshRequested?.Invoke( what );
	}

	public void SetExpanded( string? treePath, bool expanded )
	{
		if( string.IsNullOrEmpty( treePath ) || IsDisposed )
			return;
		lock( _treeLock ) {
			if( expanded )
				_state.ExpandedPaths.Add( treePath );
			else
				_state.ExpandedPaths.Remove( treePath );
		}
	}

	public IReadOnlyList<EntryRow> TakeSelectionToRestore()
	{
		IReadOnlyList<string> names = _selectionToRestore;
		_selectionToRestore = [];
		return EntryListRules.MatchSelectionToRestore( names, _selectionFolder, LastSelectedNodePath, Entries );
	}

	internal Task NotifyLocateFailedAsync( string message )
		=> Dialogs.ShowMessageAsync( message, "Locate Entry", MessageBoxButtons.OK, MessageBoxIcon.Warning );

	public async Task LoadDirectoryTreeAsync( bool fromServer = false )
	{
		if( IsDisposed )
			return;
		if( _isTreeLoadRunning ) {
			_pendingTreeReload = true;
			_pendingTreeReloadFromServer |= fromServer;
			CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
			return;
		}

		_isTreeLoadRunning = true;
		try {
			bool nextFromServer = fromServer;
			while( !IsDisposed ) {
				_pendingTreeReload = false;
				_pendingTreeReloadFromServer = false;
				IsTreeLoaded = false;
				IsTreeLoading = true;
				ClearLoadError();
				TreeLoadingStatus = !nextFromServer && HasKeptTree ? "Restoring folder tree…" : "Fetching folder structure from Odoo…";

				CancellationTokenSource iterCts = CtsHelper.Replace( ref _treeLoadCancellation );
				await RunLinkedLoadAsync( iterCts.Token, async token => {
					IProgress<string> progress = new UiThreadProgress<string>( status =>
					{
						if( !IsDisposed && IsTreeLoading )
							TreeLoadingStatus = status;
					} );
					bool includeDeleted = ShowInactive;
					DirectoryNode? root = !nextFromServer && HasKeptTree
						? _state.Tree
						: token.IsCancellationRequested
							? null
							: await Task.Run<DirectoryNode?>( async () =>
								token.IsCancellationRequested
									? null
									: await _directoryTree.LoadAsync( progress, includeDeleted, token ).ConfigureAwait( false ) );
					if( token.IsCancellationRequested )
						return;
					if( root is not null && !ReferenceEquals( root, _state.Tree ) )
						_state.TreeRefreshed( root );
					if( root is not null && !IsDisposed && TreeLoaded is { } handler )
						await handler( root );
				}, ex => SetLoadError( "Loading directory tree", ex, "Failed to load folder tree" ) );

				if( !_pendingTreeReload || _pageCancellation.IsCancellationRequested )
					break;
				nextFromServer = _pendingTreeReloadFromServer;
			}
		} finally {
			CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
			if( !IsDisposed ) {
				IsTreeLoading = false;
				IsTreeLoaded = true;
			}
			_isTreeLoadRunning = false;
		}
	}

	public async Task LoadEntriesAsync( CancellationToken token = default )
	{
		if( IsDisposed )
			return;
		IsListLoaded = false;
		CtsHelper.CancelAndDispose( ref _sortCancellation );
		int generation = Interlocked.Increment( ref _entriesLoadGeneration );
		_pendingChangesDuringLoad.Clear();
		ClearLoadError();

		if( SelectedDirectory is { } target && !_state.TryGetEntries( target.TreePath, ShowInactive, out _ ) )
			BeginEntriesLoadingBanner( $"Opening {target.Name}…", resetPercent: true );

		bool wasCancelled = true;
		try {
			wasCancelled = await RunLinkedLoadAsync(
				token,
				linkedToken => LoadEntriesCoreAsync( generation, linkedToken ),
				ex => {
					if( generation == Volatile.Read( ref _entriesLoadGeneration ) )
						SetLoadError( "Loading entries", ex, "Could not load folder entries" );
				} );
		} finally {
			if( !IsDisposed ) {
				bool currentGen = generation == Volatile.Read( ref _entriesLoadGeneration );
				if( currentGen )
					IsEntriesLoading = false;
				if( !wasCancelled ) {
					IsListLoaded = true;
					ReplayPendingDuringLoadIfAny();
				} else if( currentGen ) {
					_pendingChangesDuringLoad.Clear();
				}
			}
		}
	}

	private async Task LoadEntriesCoreAsync( int generation, CancellationToken linkedToken )
	{
		await WaitForTreeLoadedAsync( linkedToken );
		if( SelectedDirectory is not { } directory ) {
			Entries.ClearIfNonEmpty();
			SelectedEntries = [];
			ClearDetails();
			Preview = null;
			IsDetailsLoading = false;
			IsPreviewLoading = false;
			IsEmptyDirectory = false;
			return;
		}

		bool includeDeleted = ShowInactive;
		if( !_state.TryGetEntries( directory.TreePath, includeDeleted, out EntryListResult? result ) ) {
			Entries.ClearIfNonEmpty();
			BeginEntriesLoadingBanner( $"Fetching {directory.Name}…", resetPercent: false );

			IProgress<EntryLoadProgress> progress = new UiThreadProgress<EntryLoadProgress>( p =>
			{
				if( IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
					return;
				EntriesLoadingStatus = p.Phase;
				IsEntriesProgressIndeterminate = p.Total <= 0;
				if( p.Total > 0 )
					EntriesLoadingPercent = Math.Clamp( p.Completed * 100.0 / p.Total, 0, 100 );
			} );

			result = await Task.Run<EntryListResult?>( async () =>
				linkedToken.IsCancellationRequested
					? null
					: await _entryList.LoadAsync(
						directory.DirectoryId, directory.TreePath, includeDeleted,
						filterUnknownTypes: true, progress, linkedToken ).ConfigureAwait( false ) );
			if( result is null || linkedToken.IsCancellationRequested )
				return;
			_state.RememberEntries( directory.TreePath, includeDeleted, result );
		}

		(string Field, bool Descending)? sort = _state.Sort;
		PreparedEntriesPresentation? prepared = await Task.Run( () =>
			linkedToken.IsCancellationRequested ? null : EntryListRules.PreparePresentation( result, sort ) );
		if( prepared is null || linkedToken.IsCancellationRequested || IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
			return;

		await ApplyEntriesSlicedAsync( prepared.Rows, generation, linkedToken );
		if( IsDisposed || linkedToken.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
			return;

		IsEmptyDirectory = Entries.Count == 0;
		ApplyEntryLabels( result, prepared.LocalPending, prepared.RemotePending, prepared.ModifiedCount, generation, immediate: false );
		GroupingChanged?.Invoke();

		if( IsChangesTabSelected )
			await PopulateChangesListsSlicedAsync( prepared.LocalPending, prepared.RemotePending, generation, linkedToken );
	}

	public async Task EnsureChangesListsPopulatedAsync()
	{
		if( IsDisposed || _changesListsPopulated || !IsChangesTabSelected )
			return;
		if( _pendingLocalChanges is not { } local || _pendingRemoteChanges is not { } remote
			|| _pendingChangesGeneration != Volatile.Read( ref _entriesLoadGeneration ) )
			return;
		await RunGuardedAsync(
			ct => PopulateChangesListsSlicedAsync( local, remote, _pendingChangesGeneration, ct ),
			_pageCancellation.Token );
	}

	public void ClearFlatEntries()
	{
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		FlatEntries.ClearIfNonEmpty();
	}

	public Task SyncFlatEntriesSlicedAsync()
	{
		if( IsDisposed || IsGroupingEnabled )
			return Task.CompletedTask;
		List<EntryRow> snapshot = [ .. Entries ];
		return RunSlotLoadAsync( ref _flatSyncCancellation, token => FlatEntries.ReplaceSlicedAsync(
			snapshot, EntryInitialSeedCount, EntrySliceSize, EntrySliceBudgetMs,
			shouldContinue: () => !IsDisposed && !IsGroupingEnabled, token: token ) );
	}

	[RelayCommand]
	private void GroupBy( string? propertyName )
	{
		if( !EntryRowKeys.TryGetGroupKey( propertyName, out Func<EntryRow, IComparable?>? key ) )
			return;
		if( IsGroupingEnabled && string.Equals( GroupField, propertyName, StringComparison.Ordinal ) )
			return;
		_groupKey = key!;
		GroupField = propertyName;
		if( !IsGroupingEnabled )
			IsGroupingEnabled = true;
		else
			GroupingChanged?.Invoke();
	}

	public Task SortEntriesAsync( string? fieldName, bool descending )
	{
		if( IsDisposed || !EntryRowKeys.TryGetSortKey( fieldName, out Func<EntryRow, IComparable?>? key ) )
			return Task.CompletedTask;

		_state.Sort = (fieldName!, descending);
		int generation = Volatile.Read( ref _entriesLoadGeneration );
		List<EntryRow> snapshot = [ .. Entries ];

		return RunSlotLoadAsync( ref _sortCancellation, async token => {
			List<EntryRow>? sorted = await Task.Run( () =>
				token.IsCancellationRequested ? null : EntryListRules.SortRows( snapshot, key!, descending ) );
			if( sorted is null || IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
				return;

			LiveBatchApplying?.Invoke( true );
			try {
				await ApplyEntriesSlicedAsync( sorted, generation, token );
				if( IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
					return;
				if( SelectedEntries.Count > 0 )
					RowsReplaced?.Invoke( new Dictionary<EntryRow, EntryRow?>() );
				if( IsGroupingEnabled )
					GroupingChanged?.Invoke();
			} finally {
				LiveBatchApplying?.Invoke( false );
			}
		}, $"Sorting entries by '{fieldName}'" );
	}

	private void SetActiveSubscriptions( bool attach )
	{
		_active = attach;
		_state.LivePages += attach ? 1 : -1;
		if( attach ) {
			this._state.LocateWithOptionsRequested += this.ForwardLocateAsync;
			this.StartEventStreamSubscription();
			this._session.Changed += this.OnSessionChanged;
			if( this._statusLog is not null )
				this._statusLog.OperationCompleted += this.OnStatusOperationCompleted;
		} else {
			this._state.LocateWithOptionsRequested -= this.ForwardLocateAsync;
			CtsHelper.CancelAndDispose( ref this._eventsSubscriptionCancellation );
			this._session.Changed -= this.OnSessionChanged;
			if( this._statusLog is not null )
				this._statusLog.OperationCompleted -= this.OnStatusOperationCompleted;
		}
	}

	private void StartEventStreamSubscription()
	{
		CancellationToken ct = CtsHelper.Replace( ref this._eventsSubscriptionCancellation ).Token;
		_ = Task.Run( async () => {
			try {
				PdmEventFilter filter = new( Kinds: new HashSet<PdmDomainEventKind> { PdmDomainEventKind.ResumableDownloadChanged } );
				await foreach( PdmDomainEvent _ in this._events.SubscribeAsync( filter, ct ).ConfigureAwait( false ) )
					this.OnWorkflowResumableDownloadChanged();
			} catch( OperationCanceledException ) {
			} catch( Exception ex ) {
				HackLogger.Warn( "FileManager", $"Event stream subscription terminated: {ex.Message}", ex );
			}
		}, ct );
	}

	private void OnSessionChanged( PdmSessionSnapshot _ )
	{
		if( !IsDisposed )
			UiDispatcher.RunOrPost( () => {
				if( !IsDisposed )
					NotifySelectionCommandsChanged();
			} );
	}

	private static void UpdateLoadedTcs( bool value, ref TaskCompletionSource tcs )
	{
		if( value )
			tcs.TrySetResult();
		else if( tcs.Task.IsCompleted )
			tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	}

	private Task ForwardLocateAsync( IReadOnlyList<string> segments, string? fileName, bool notifyOnFailure )
		=> LocateRequested?.Invoke( segments, fileName, notifyOnFailure ) ?? Task.CompletedTask;

	private void OnWorkflowResumableDownloadChanged()
	{
		if( !IsDisposed )
			UiDispatcher.RunOrPost( RefreshResumableDownload );
	}

	private void OnStatusOperationCompleted()
	{
		if( !IsDisposed && _active )
			UiDispatcher.Post( DispatchPendingStaleRefresh );
	}

	protected override void OnOperationLockChanged() => SyncOperationLockState();

	private void SyncOperationLockState()
	{
		if( IsDisposed )
			return;
		bool wasBusy = IsOperationBusy;
		ActiveOperationName = _workflow.OperationLock.ActiveOperation;
		IsOperationBusy = _workflow.OperationLock.IsLocked;
		if( wasBusy && !IsOperationBusy )
			DispatchPendingStaleRefresh();
	}

	private void DispatchPendingStaleRefresh()
	{
		if( !IsDisposed && _active && _state.Stale != FileManagerRefresh.None && _state.StaleVersion != _dispatchedStaleVersion ) {
			_dispatchedStaleVersion = _state.StaleVersion;
			RefreshRequested?.Invoke( _state.Stale );
		}
	}

	private void BeginEntriesLoadingBanner( string status, bool resetPercent )
	{
		EntriesLoadingStatus = status;
		IsEntriesProgressIndeterminate = true;
		if( resetPercent )
			EntriesLoadingPercent = 0;
		IsEmptyDirectory = false;
		IsEntriesLoading = true;
	}

	private void ClearLoadError()
	{
		HasLoadError = false;
		LoadErrorMessage = string.Empty;
	}

	private void SetLoadError( string logPrefix, Exception ex, string userPrefix )
	{
		HackLogger.Error( "FileManager", $"{logPrefix} failed: {ex.Message}", ex );
		if( !IsDisposed ) {
			HasLoadError = true;
			LoadErrorMessage = $"{userPrefix}: {ex.Message}";
		}
	}

	private Task RunSlotLoadAsync( ref CancellationTokenSource? slot, Func<CancellationToken, Task> work, string? warnContext = null )
	{
		var (_, linked, token) = CtsHelper.BeginLinked( ref slot, _pageCancellation );
		return RunOwnedLinkedAsync( linked, token, work, warnContext );
	}

	private static async Task RunOwnedLinkedAsync(
		CancellationTokenSource? linked,
		CancellationToken token,
		Func<CancellationToken, Task> work,
		string? warnContext )
	{
		using CancellationTokenSource? guard = linked;
		if( !token.IsCancellationRequested )
			await RunGuardedAsync( work, token, warnContext );
	}

	private static async Task RunGuardedAsync(
		Func<CancellationToken, Task> work,
		CancellationToken token,
		string? warnContext = null,
		Action<Exception>? onError = null )
	{
		try {
			await work( token );
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) { } catch( Exception ex ) when( onError is not null || warnContext is not null ) {
			if( onError is not null )
				onError( ex );
			else
				HackLogger.Warn( "FileManager", $"{warnContext} failed: {ex.Message}", ex );
		}
	}

	private async Task<bool> RunLinkedLoadAsync( CancellationToken token, Func<CancellationToken, Task> work, Action<Exception> onError )
	{
		CancellationTokenSource? linked = CtsHelper.TryLink( token, _pageCancellation );
		if( linked is null )
			return true;
		using CancellationTokenSource guard = linked;
		await RunGuardedAsync( work, linked.Token, onError: onError );
		return linked.IsCancellationRequested;
	}

	private Task ApplyEntriesSlicedAsync( List<EntryRow> rows, int generation, CancellationToken token )
	{
#if WINDOWS
		token.ThrowIfCancellationRequested();
		if( IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
			return Task.CompletedTask;
		// On WinUI 3, TableView virtualizes rows via ItemsStackPanel (~1.5 viewport buffer) and CollectionView
		// groups in a single O(N) pass on Reset, avoiding hundreds of per-item Add notifications and layout jumps.
		Entries.ReplaceAll( rows );
		return Task.CompletedTask;
#else
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		Entries.ReplaceAll( rows );
		if( IsGroupingEnabled )
		{
			FlatEntries.ClearIfNonEmpty();
			return Task.CompletedTask;
		}
		return FlatEntries.ReplaceSlicedAsync(
			rows, EntryInitialSeedCount, EntrySliceSize, EntrySliceBudgetMs,
			shouldContinue: () => !IsDisposed && !IsGroupingEnabled && generation == Volatile.Read( ref _entriesLoadGeneration ),
			token: token );
#endif
	}

	private async Task PopulateChangesListsSlicedAsync(
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int generation,
		CancellationToken token )
	{
		if( ( localPending.Count > 0 || remotePending.Count > 0 ) && !await UiDispatcher.TryYieldSliceAsync( token ) )
			return;
		Func<bool> isCurrent = () => !IsDisposed && generation == Volatile.Read( ref _entriesLoadGeneration );
		bool localDone = await LocalChanges.ReplaceSlicedAsync(
			localPending, EntrySliceSize, EntrySliceSize, EntrySliceBudgetMs, isCurrent, token: token );
		if( !localDone )
			return;
		await RemoteChanges.ReplaceSlicedAsync(
			remotePending, EntrySliceSize, EntrySliceSize, EntrySliceBudgetMs, isCurrent, token: token );
		if( !IsDisposed && !token.IsCancellationRequested && generation == Volatile.Read( ref _entriesLoadGeneration ) )
			_changesListsPopulated = true;
	}

	private void ApplyEntryLabels(
		EntryListResult result,
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int modifiedCount,
		int generation,
		bool immediate )
	{
		EntryLabelsSnapshot labels = EntryListRules.FormatLabels( result, localPending.Count, remotePending.Count, modifiedCount );
		EntriesLabel = labels.EntriesLabel;
		EntriesLabelLocal = labels.EntriesLabelLocal;
		EntriesLabelRemote = labels.EntriesLabelRemote;
		EntriesLabelModified = labels.EntriesLabelModified;
		LocalChangesHeader = labels.LocalChangesHeader;
		RemoteChangesHeader = labels.RemoteChangesHeader;
		ChangesTabHeader = labels.ChangesTabHeader;

		_pendingLocalChanges = localPending;
		_pendingRemoteChanges = remotePending;
		_pendingChangesGeneration = generation;
		if( !IsChangesTabSelected ) {
			_changesListsPopulated = false;
			LocalChanges.ClearIfNonEmpty();
			RemoteChanges.ClearIfNonEmpty();
		} else if( immediate ) {
			LocalChanges.ReplaceAll( localPending );
			RemoteChanges.ReplaceAll( remotePending );
			_changesListsPopulated = true;
		}
	}
}