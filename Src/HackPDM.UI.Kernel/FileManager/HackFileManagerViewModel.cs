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
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.FileManager;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.State;
using HackPDM.Status;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.FileManager;

/// <summary>View model for the Hack File Manager page: tree, entries, grouping, sorting, details, preview, and PDM commands.</summary>
[Bindable]
public sealed partial class HackFileManagerViewModel : OperationViewModel
{
	private const int SettingsSaveDebounceMs = 300;
	private const int EntryInitialSeedCount = 64;
	private const int EntrySliceSize = 128;
	private const int EntrySliceBudgetMs = 8;
	private static readonly Func<EntryRow, IComparable?> s_groupByStatus = static row => row.Status;

	private readonly FileManagerState _state;
	private readonly IPdmWorkflowService _workflow;
	private readonly IPdmReadClient _reads;
	private readonly IPdmEventStream _events;
	private readonly IPdmSessionContext _session;
	private readonly IEntryFileService _files;
	private readonly IQueryEntryDetails _details;
	private readonly IQueryTree _directoryTree;
	private readonly IQueryEntryList _entryList;
	private readonly ILocalFileWatcher _localFiles;
	private readonly IFilePickerService? _pickers;
	private readonly IUiConfigStore _configStore;
	private readonly IClipboardService _clipboard;
	private readonly ICommandRegistry _commandRegistry;
	private readonly ICommandDispatcher _commands;
	private readonly IUiSlotReader _slots;
	private readonly IEntryColumnReader _entryColumns;
	private readonly IInspectorTabReader _inspectorTabs;
	private readonly IUiEventBus _eventBus;
	private readonly IEntryFilterPipeline _entryFilters;
	private readonly IFolderFilterPipeline _folderFilters;
	private readonly IEntryRowEnricherPipeline _entryEnrichers;
	private readonly IFileOpenHandlerRegistry _fileOpenHandlers;
	private readonly IChangeBucketClassifierRegistry _changeClassifiers;
	private readonly IEditionServiceProvider? _services;
	private readonly StatusDialogViewModel? _statusLog;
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
	private Func<EntryRow, IComparable?> _groupKey = s_groupByStatus;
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
		IPdmSessionContext session,
		IEntryFileService files,
		IQueryEntryDetails details,
		IDialogService dialogs,
		IOperationReporter reporter,
		IQueryTree directoryTree,
		IQueryEntryList entryList,
		ILocalFileWatcher localFiles,
		IFilePickerService? pickers,
		IUiConfigStore configStore,
		IClipboardService clipboard,
		ICommandRegistry commandRegistry,
		ICommandDispatcher commands,
		IUiSlotReader slots,
		IEntryColumnReader entryColumns,
		IInspectorTabReader inspectorTabs,
		IUiEventBus eventBus,
		IEntryFilterPipeline entryFilters,
		IFolderFilterPipeline folderFilters,
		IEntryRowEnricherPipeline entryEnrichers,
		IFileOpenHandlerRegistry fileOpenHandlers,
		IChangeBucketClassifierRegistry changeClassifiers,
		IEditionServiceProvider? services = null,
		StatusDialogViewModel? statusLog = null ) : base( dialogs, reporter, workflow.OperationLock )
	{
		ArgumentNullException.ThrowIfNull( state );
		ArgumentNullException.ThrowIfNull( workflow );
		ArgumentNullException.ThrowIfNull( reads );
		ArgumentNullException.ThrowIfNull( events );
		ArgumentNullException.ThrowIfNull( session );
		ArgumentNullException.ThrowIfNull( files );
		ArgumentNullException.ThrowIfNull( details );
		ArgumentNullException.ThrowIfNull( directoryTree );
		ArgumentNullException.ThrowIfNull( entryList );
		ArgumentNullException.ThrowIfNull( localFiles );
		ArgumentNullException.ThrowIfNull( configStore );
		ArgumentNullException.ThrowIfNull( clipboard );
		ArgumentNullException.ThrowIfNull( commandRegistry );
		ArgumentNullException.ThrowIfNull( commands );
		ArgumentNullException.ThrowIfNull( slots );
		ArgumentNullException.ThrowIfNull( entryColumns );
		ArgumentNullException.ThrowIfNull( inspectorTabs );
		ArgumentNullException.ThrowIfNull( eventBus );
		ArgumentNullException.ThrowIfNull( entryFilters );
		ArgumentNullException.ThrowIfNull( folderFilters );
		ArgumentNullException.ThrowIfNull( entryEnrichers );
		ArgumentNullException.ThrowIfNull( fileOpenHandlers );
		ArgumentNullException.ThrowIfNull( changeClassifiers );

		this._state = state;
		this._workflow = workflow;
		this._reads = reads;
		this._events = events;
		this._session = session;
		this._files = files;
		this._details = details;
		this._directoryTree = directoryTree;
		this._entryList = entryList;
		this._localFiles = localFiles;
		this._pickers = pickers;
		this._configStore = configStore;
		this._clipboard = clipboard;
		this._commandRegistry = commandRegistry;
		this._commands = commands;
		this._slots = slots;
		this._entryColumns = entryColumns;
		this._inspectorTabs = inspectorTabs;
		this._eventBus = eventBus;
		this._entryFilters = entryFilters;
		this._folderFilters = folderFilters;
		this._entryEnrichers = entryEnrichers;
		this._fileOpenHandlers = fileOpenHandlers;
		this._changeClassifiers = changeClassifiers;
		this._services = services;
		this._statusLog = statusLog;
		this.DetailStore = new EntryDetailStore( details );

		this._settingsSaveTimer = new Timer(
			static s => UiDispatcher.Post( ( ( HackFileManagerViewModel )s! ).FlushPendingSettingsSave ),
			this,
			Timeout.Infinite,
			Timeout.Infinite );
		this.InitializeWatcher();

		this._restoring = true;
		if( state.GroupField is null ) {
			state.IsGroupingEnabled = this._configStore.GlobalData.ColumnsSettings.GroupingEnabled;
			string? configuredGroup = this._configStore.GlobalData.ColumnsSettings.GroupBy?.FieldName;
			state.GroupField = !string.IsNullOrWhiteSpace( configuredGroup ) && this._entryColumns.TryGetGroupKey( configuredGroup, out _ )
				? configuredGroup
				: nameof( EntryRow.Status );
		}
		this.ShowInactive = state.ShowInactive;
		this.IsGroupingEnabled = state.IsGroupingEnabled;
		this.GroupField = state.GroupField;
		this.ActiveWorkspaceTabId = string.IsNullOrWhiteSpace( state.ActiveWorkspaceTabId )
			? FileManagerState.DefaultEntriesTabId
			: state.ActiveWorkspaceTabId;
		if( this._entryColumns.TryGetGroupKey( state.GroupField, out Func<EntryRow, IComparable?>? groupKey ) ) {
			this._groupKey = groupKey!;
		}
		this._selectionToRestore = state.SelectedEntryNames;
		this._selectionFolder = state.SelectedPath;
		this._restoring = false;

		this.IsOperationBusy = this.LockGate.IsLocked;
		this.ActiveOperationName = this._workflow.OperationLock.ActiveOperation;
	}

	public event Action<FileManagerRefresh>? RefreshRequested;
	public event Action? GroupingChanged;
	public event Func<FolderTreeSnapshot, Task>? TreeLoaded;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateRequested;
	public event Action<string, LocalChangeKind>? FolderChanged;
	public event Action<bool>? LiveBatchApplying;
	public event Action<IReadOnlyDictionary<EntryRow, EntryRow?>>? RowsReplaced;

	public bool IsDisposed { get; private set; }
	public bool IsCurrentUserPdmAdmin => this._session.Current.IsPdmAdmin;
	public FolderBadgeStore BadgeStore { get; } = new();
	internal IFolderFilterPipeline FolderFilters => this._folderFilters;

	public ICommandRegistry CommandRegistry => this._commandRegistry;
	public ICommandDispatcher Commands => this._commands;
	public IUiSlotReader Slots => this._slots;
	public IEntryColumnReader EntryColumns => this._entryColumns;
	public IInspectorTabReader InspectorTabs => this._inspectorTabs;
	public IUiEventBus EventBus => this._eventBus;
	public IEntryRowEnricherPipeline EntryEnrichers => this._entryEnrichers;

	protected override bool IsShuttingDown => this.IsDisposed;
	public bool HasKeptTree => this._state.TreeSnapshot is not null && ( this._state.Stale & FileManagerRefresh.Tree ) == 0;
	public bool IsEntriesStale => ( this._state.Stale & FileManagerRefresh.Entries ) != 0;

	[ObservableProperty] public partial bool IsTreeLoaded { get; set; }
	partial void OnIsTreeLoadedChanged( bool value ) => UpdateLoadedTcs( value, ref this._treeLoadedTcs );

	[ObservableProperty] public partial bool IsListLoaded { get; set; }
	partial void OnIsListLoadedChanged( bool value ) => UpdateLoadedTcs( value, ref this._listLoadedTcs );

	[ObservableProperty] public partial bool IsTreeLoading { get; set; }
	[ObservableProperty] public partial string TreeLoadingStatus { get; set; } = "Syncing server & local folders…";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ), nameof( IsEntriesProgressAnimating ) )]
	public partial bool IsEntriesLoading { get; set; }

	[ObservableProperty] public partial string EntriesLoadingStatus { get; set; } = "Loading folder contents…";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsEntriesProgressAnimating ) )]
	public partial bool IsEntriesProgressIndeterminate { get; set; } = true;

	public bool IsEntriesProgressAnimating => this.IsEntriesLoading && this.IsEntriesProgressIndeterminate;

	[ObservableProperty] public partial double EntriesLoadingPercent { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool IsEmptyDirectory { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool HasLoadError { get; set; }

	[ObservableProperty] public partial string LoadErrorMessage { get; set; } = string.Empty;

	public bool ShowEmptyState => !this.IsEntriesLoading && !this.HasLoadError && this.IsEmptyDirectory;
	[ObservableProperty] public partial bool IsDetailsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNotOperationBusy ) )]
	public partial bool IsOperationBusy { get; private set; }
	partial void OnIsOperationBusyChanged( bool value ) => this.NotifyBusyCommandsChanged();

	public bool IsNotOperationBusy => !this.IsOperationBusy;

	[ObservableProperty] public partial string? ActiveOperationName { get; private set; }

	[ObservableProperty] public partial bool HasResumableDownload { get; private set; }
	partial void OnHasResumableDownloadChanged( bool value ) => this.NotifyDownloadCommandsChanged();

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
			this.HasPreviewImage = false;
			this.IsPreviewDecoding = false;
		}
	}

	public bool IsPreviewVisible => !this.IsPreviewLoading && !this.IsPreviewDecoding && this.Preview is not null && this.HasPreviewImage;
	public bool IsNoPreviewVisible => !this.IsPreviewVisible;
	public bool IsPreviewBusy => this.IsPreviewLoading || this.IsPreviewDecoding;
	public string PreviewStatusText => this.IsPreviewBusy ? "Loading preview…" : "No preview";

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

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsChangesTabSelected ) )]
	public partial string ActiveWorkspaceTabId { get; set; } = FileManagerState.DefaultEntriesTabId;

	partial void OnActiveWorkspaceTabIdChanged( string value )
	{
		if( !this._restoring && !string.IsNullOrWhiteSpace( value ) ) {
			this._state.ActiveWorkspaceTabId = value;
		}
	}

	public bool IsChangesTabSelected =>
		string.Equals( this.ActiveWorkspaceTabId, FileManagerState.DefaultChangesTabId, StringComparison.OrdinalIgnoreCase );

	public int LocalChangesCount =>
		this._changesListsPopulated ? this.LocalChanges.Count : ( this._pendingLocalChanges?.Count ?? this.LocalChanges.Count );
	public int RemoteChangesCount =>
		this._changesListsPopulated ? this.RemoteChanges.Count : ( this._pendingRemoteChanges?.Count ?? this.RemoteChanges.Count );

	[ObservableProperty] public partial bool ShowInactive { get; set; }
	partial void OnShowInactiveChanged( bool value )
	{
		if( this._restoring ) {
			return;
		}
		this._state.ShowInactive = value;
		this.RequestRefresh( FileManagerRefresh.All );
	}

	[ObservableProperty] public partial bool IsGroupingEnabled { get; set; }
	partial void OnIsGroupingEnabledChanged( bool value )
	{
		if( this._restoring ) {
			return;
		}
		this._state.IsGroupingEnabled = value;
		this._configStore.GlobalData.ColumnsSettings.GroupingEnabled = value;
		this.ScheduleSettingsSave();
		this.GroupingChanged?.Invoke();
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ActiveGroupFieldName ), nameof( GroupedByLabelText ) )]
	public partial string? GroupField { get; set; }

	partial void OnGroupFieldChanged( string? value )
	{
		if( this._restoring ) {
			return;
		}
		this._state.GroupField = value;
		if( !string.IsNullOrWhiteSpace( value ) ) {
			this._configStore.GlobalData.ColumnsSettings.GroupBy.FieldName = value;
			this.ScheduleSettingsSave();
		}
	}

	public RangeObservableCollection<EntryRow> Entries { get; } = [];
	public RangeObservableCollection<EntryRow> FlatEntries { get; } = [];
	public RangeObservableCollection<EntryRow> LocalChanges { get; } = [];
	public RangeObservableCollection<EntryRow> RemoteChanges { get; } = [];
	public EntryDetailStore DetailStore { get; }
	public RangeObservableCollection<HistoryRow> OHistories => this.DetailStore.History;
	public RangeObservableCollection<ParentRow> OParents => this.DetailStore.Parents;
	public RangeObservableCollection<ChildrenRow> OChildren => this.DetailStore.Children;
	public RangeObservableCollection<PropertiesRow> OProperties => this.DetailStore.Properties;
	public RangeObservableCollection<VersionRow> OVersions => this.DetailStore.Versions;

	public Func<EntryRow, IComparable?>? ActiveGroupKey => this.IsGroupingEnabled ? this._groupKey : null;
	public string ActiveGroupFieldName => this.GroupField ?? nameof( EntryRow.Status );
	public string GroupedByLabelText => $"Grouped by {this.ActiveGroupFieldName}";
	public bool HasExpandedPaths => this._state.HasExpandedPaths;
	public IReadOnlySet<string> ExpandedPaths => this._state.SnapshotExpandedPaths();
	public (string Field, bool Descending)? EntrySort => this._state.Sort;

	public HistoryRow? SelectedHistory {
		get;
		set {
			field = value;
			this.UploadPreviewImageCommand.NotifyCanExecuteChanged();
		}
	}

	public DirectoryRef? SelectedDirectory {
		get => this._state.SelectedDirectory;
		set {
			this._state.SelectedDirectory = value;
			this.LastSelectedNodePath = value?.TreePath;
			this.NotifyDirectoryCommandsChanged();
			this.RefreshCopyPathCommandState();
		}
	}

	public string? LastSelectedNodePath {
		get => this._state.SelectedPath;
		set => this._state.SelectedPath = value;
	}

	public string? SelectedDetailTab {
		get => this._state.SelectedDetailTab;
		set => this._state.SelectedDetailTab = value;
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( CanCopySelectedPath ) )]
	public partial IReadOnlyList<EntryRow> SelectedEntries { get; set; } = [];

	partial void OnSelectedEntriesChanged( IReadOnlyList<EntryRow> value )
	{
		this.NotifySelectionCommandsChanged();
		if( this.IsListLoaded && !this.IsDisposed ) {
			this._state.SelectedEntryNames = [ .. value.Select( static r => r.Name ).OfType<string>() ];
		}
		this.SelectionLabel = EntryListRules.FormatSelectionLabel( value );
		if( !this.IsDisposed ) {
			Task publishTask = this._eventBus.PublishAsync(
				new SelectionChangedEventPayload( this.LastSelectedNodePath, value ),
				this._pageCancellation.Token );
			if( publishTask.IsCompleted ) {
				if( publishTask.IsFaulted && publishTask.Exception is { } ex ) {
					HackLogger.Warn( "FileManager", $"Publishing selection changed event failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			} else {
				_ = publishTask.ContinueWith(
					static t => {
						if( t.Exception is { } ex ) {
							HackLogger.Warn( "FileManager", $"Publishing selection changed event failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
						}
					},
					CancellationToken.None,
					TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default );
			}
		}
	}

	private string? SelectedLocalDirectory => this._files.ResolveLocalDirectory( this.LastSelectedNodePath );

	internal string ResolveVaultRoot()
	{
		string vault = this._session.Current.VaultRootPath;
		return !string.IsNullOrWhiteSpace( vault ) ? vault : PwaPaths.Vault;
	}

	public Task WaitForTreeLoadedAsync( CancellationToken token = default )
	{
		return this.IsTreeLoaded ? Task.CompletedTask : this._treeLoadedTcs.Task.WaitAsync( token );
	}

	public Task WaitForListLoadedAsync( CancellationToken token = default )
	{
		return this.IsListLoaded ? Task.CompletedTask : this._listLoadedTcs.Task.WaitAsync( token );
	}

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? Activate()
	{
		if( !this._active && !this.IsDisposed ) {
			this.SetActiveSubscriptions( true );
			this.StartWatchingVault( this.ResolveVaultRoot() );
		}
		this.RefreshResumableDownload();
		return this._state.TakePendingLocateWithOptions();
	}

	public void RefreshResumableDownload()
	{
		if( this.IsDisposed ) {
			return;
		}
		_ = RunGuardedAsync( async ct => {
			PdmResult<DownloadResumeDto?> result = await this._reads.GetResumableDownloadAsync( ct );
			if( this.IsDisposed || ct.IsCancellationRequested ) {
				return;
			}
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
		if( this.IsDisposed ) {
			return;
		}
		Interlocked.Exchange( ref this._settingsSaveDirty, 1 );
		try {
			this._settingsSaveTimer.Change( SettingsSaveDebounceMs, Timeout.Infinite );
		} catch( ObjectDisposedException ) {
		}
	}

	internal void FlushPendingSettingsSave()
	{
		try {
			this._settingsSaveTimer.Change( Timeout.Infinite, Timeout.Infinite );
		} catch( ObjectDisposedException ) {
		}
		if( Interlocked.Exchange( ref this._settingsSaveDirty, 0 ) != 0 ) {
			this._configStore.SaveSafe();
		}
	}

	public override void Dispose()
	{
		if( this.IsDisposed ) {
			return;
		}
		this.FlushPendingSettingsSave();
		this.IsDisposed = true;
		if( this._active ) {
			this.SetActiveSubscriptions( false );
		}
		CtsHelper.CancelAndDispose( ref this._eventsSubscriptionCancellation );
		CtsHelper.CancelAndDispose( this._pageCancellation );
		this._settingsSaveTimer.Dispose();
		this._treeLoadedTcs.TrySetCanceled();
		this._listLoadedTcs.TrySetCanceled();
		CtsHelper.CancelAndDispose( ref this._treeLoadCancellation );
		CtsHelper.CancelAndDispose( ref this._sortCancellation );
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
		this.DisposeInspector();
		this.DisposeWatcher();
		base.Dispose();
	}

	public void RefreshFromServer()
	{
		_ = this.RefreshFromServerAsync();
	}

	public async Task RefreshFromServerAsync()
	{
		if( this.IsDisposed ) {
			return;
		}
		this.ClearLoadError();
		await RunGuardedAsync( async token => {
			if( this._session.Current.IsAuthenticated ) {
				PdmResult<LookupTablesDto> refreshed = await this._reads.GetLookupTablesAsync(
					new LookupTablesQuery( ForceReload: true ), token );
				if( !refreshed.IsSuccess ) {
					HackLogger.Warn( "FileManager", $"Refreshing Odoo lookup tables failed: {refreshed.Error?.Message}" );
				}
			}
		}, this._pageCancellation.Token, "Refreshing Odoo lookup tables" );
		if( this.IsDisposed ) {
			return;
		}
		this.NotifySelectionCommandsChanged();
		this.RequestRefresh( FileManagerRefresh.All );
	}

	[RelayCommand]
	private void RetryLoad()
	{
		this.RefreshFromServer();
	}

	internal void RequestRefresh( FileManagerRefresh what )
	{
		this._state.MarkStale( what );
		this._dispatchedStaleVersion = this._state.StaleVersion;
		this.RefreshRequested?.Invoke( what );
	}

	public void SetExpanded( string? treePath, bool expanded )
	{
		if( string.IsNullOrEmpty( treePath ) || this.IsDisposed ) {
			return;
		}
		if( expanded ) {
			_ = this._state.AddExpandedPath( treePath );
		} else {
			_ = this._state.RemoveExpandedPath( treePath );
		}
	}

	public void ReplaceExpandedPaths( IEnumerable<string> paths )
	{
		ArgumentNullException.ThrowIfNull( paths );
		if( this.IsDisposed ) {
			return;
		}
		this._state.ReplaceExpandedPaths( paths );
	}

	public IReadOnlyList<EntryRow> TakeSelectionToRestore()
	{
		IReadOnlyList<string> names = this._selectionToRestore;
		this._selectionToRestore = [];
		return EntryListRules.MatchSelectionToRestore( names, this._selectionFolder, this.LastSelectedNodePath, this.Entries );
	}

	internal Task NotifyLocateFailedAsync( string message )
	{
		return this.Dialogs.ShowMessageAsync( message, "Locate Entry", MessageBoxButtons.OK, MessageBoxIcon.Warning );
	}

	public async Task LoadDirectoryTreeAsync( bool fromServer = false )
	{
		if( this.IsDisposed ) {
			return;
		}
		if( this._isTreeLoadRunning ) {
			this._pendingTreeReload = true;
			this._pendingTreeReloadFromServer |= fromServer;
			CtsHelper.CancelAndDispose( ref this._treeLoadCancellation );
			return;
		}

		this._isTreeLoadRunning = true;
		bool loadedSuccessfully = false;
		try {
			bool nextFromServer = fromServer;
			while( !this.IsDisposed ) {
				this._pendingTreeReload = false;
				this._pendingTreeReloadFromServer = false;
				loadedSuccessfully = false;
				this.IsTreeLoaded = false;
				this.IsTreeLoading = true;
				this.ClearLoadError();
				this.TreeLoadingStatus = !nextFromServer && this.HasKeptTree ? "Restoring folder tree…" : "Fetching folder structure from Odoo…";

				CancellationTokenSource iterCts = CtsHelper.Replace( ref this._treeLoadCancellation );
				await this.RunLinkedLoadAsync( iterCts.Token, async token => {
					IProgress<string> progress = new UiThreadProgress<string>( status =>
					{
						if( !this.IsDisposed && this.IsTreeLoading ) {
							this.TreeLoadingStatus = status;
						}
					} );
					bool includeDeleted = this.ShowInactive;
					if( nextFromServer ) {
						this._state.SnapshotStore.Invalidate( includeDeleted );
					}

					FolderTreeSnapshot? snapshot = !nextFromServer && this.HasKeptTree
						? this._state.TreeSnapshot
						: token.IsCancellationRequested
							? null
							: await this._state.SnapshotStore.GetOrLoadSnapshotAsync(
								includeDeleted,
								ct => Task.Run(
									() => this._directoryTree.LoadSnapshotAsync( progress, includeDeleted, ct ),
									ct ),
								token );
					if( token.IsCancellationRequested ) {
						return;
					}
					if( snapshot is not null && this._state.SnapshotStore.NeedsOverlayResync( includeDeleted ) ) {
						string vaultRoot = this.ResolveVaultRoot();
						if( !string.IsNullOrWhiteSpace( vaultRoot ) ) {
							FolderTreeSnapshot? resynced = await Task.Run(
								() => QueryTree.ResyncLocalOverlay( snapshot, vaultRoot, token ),
								token );
							if( resynced is not null && this._state.SnapshotStore.TryApplyResyncOverlay( includeDeleted, snapshot, resynced ) ) {
								snapshot = resynced;
							} else if( this._state.SnapshotStore.GetSnapshot( includeDeleted ) is { } latest ) {
								snapshot = latest;
							}
						}
					}
					if( snapshot is not null && !ReferenceEquals( snapshot, this._state.TreeSnapshot ) ) {
						this._state.SnapshotRefreshed( snapshot, publishToStore: false );
					}
					if( snapshot is not null ) {
						loadedSuccessfully = true;
						if( !this.IsDisposed && this.TreeLoaded is { } handler ) {
							await handler( snapshot );
						}
					}
				}, ex => this.SetLoadError( "Loading directory tree", ex, "Failed to load folder tree" ) );

				if( !this._pendingTreeReload || this._pageCancellation.IsCancellationRequested ) {
					break;
				}
				nextFromServer = this._pendingTreeReloadFromServer;
			}
		} finally {
			CtsHelper.CancelAndDispose( ref this._treeLoadCancellation );
			if( !this.IsDisposed ) {
				this.IsTreeLoading = false;
				if( loadedSuccessfully || this._state.TreeSnapshot is not null ) {
					this.IsTreeLoaded = true;
				}
			}
			this._isTreeLoadRunning = false;
		}
	}

	public async Task LoadEntriesAsync( CancellationToken token = default )
	{
		if( this.IsDisposed ) {
			return;
		}
		this.IsListLoaded = false;
		CtsHelper.CancelAndDispose( ref this._sortCancellation );
		int generation = Interlocked.Increment( ref this._entriesLoadGeneration );
		this._pendingChangesDuringLoad.Clear();
		this.ClearLoadError();

		if( this.SelectedDirectory is { } target && !this._state.TryGetEntries( target.TreePath, this.ShowInactive, out _ ) ) {
			this.BeginEntriesLoadingBanner( $"Opening {target.Name}…", resetPercent: true );
		}

		bool wasCancelled = true;
		try {
			wasCancelled = await this.RunLinkedLoadAsync(
				token,
				linkedToken => this.LoadEntriesCoreAsync( generation, linkedToken ),
				ex => {
					if( generation == Volatile.Read( ref this._entriesLoadGeneration ) ) {
						this.SetLoadError( "Loading entries", ex, "Could not load folder entries" );
					}
				} );
		} finally {
			if( !this.IsDisposed ) {
				bool currentGen = generation == Volatile.Read( ref this._entriesLoadGeneration );
				if( currentGen ) {
					this.IsEntriesLoading = false;
				}
				if( !wasCancelled ) {
					this.IsListLoaded = true;
					this.ReplayPendingDuringLoadIfAny();
				} else if( currentGen ) {
					this._pendingChangesDuringLoad.Clear();
				}
			}
		}
	}

	private async Task LoadEntriesCoreAsync( int generation, CancellationToken linkedToken )
	{
		if( this.SelectedDirectory is null ) {
			await this.WaitForTreeLoadedAsync( linkedToken );
		}
		if( this.SelectedDirectory is not { } directory ) {
			this.Entries.ClearIfNonEmpty();
			this.SelectedEntries = [];
			this.ClearDetails();
			this.Preview = null;
			this.IsDetailsLoading = false;
			this.IsPreviewLoading = false;
			this.IsEmptyDirectory = false;
			return;
		}

		bool includeDeleted = this.ShowInactive;
		if( !this._state.TryGetEntries( directory.TreePath, includeDeleted, out EntryListResult? result ) ) {
			this.Entries.ClearIfNonEmpty();
			this.BeginEntriesLoadingBanner( $"Fetching {directory.Name}…", resetPercent: false );

			IProgress<EntryLoadProgress> progress = new UiThreadProgress<EntryLoadProgress>( p =>
			{
				if( this.IsDisposed || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
					return;
				}
				this.EntriesLoadingStatus = p.Phase;
				this.IsEntriesProgressIndeterminate = p.Total <= 0;
				if( p.Total > 0 ) {
					this.EntriesLoadingPercent = Math.Clamp( p.Completed * 100.0 / p.Total, 0, 100 );
				}
			} );

			result = await Task.Run<EntryListResult?>( async () =>
				linkedToken.IsCancellationRequested
					? null
					: await this._entryList.LoadAsync(
						directory.DirectoryId, directory.TreePath, includeDeleted,
						filterUnknownTypes: true, progress, linkedToken ).ConfigureAwait( false ) );
			if( result is null || linkedToken.IsCancellationRequested ) {
				return;
			}
			this._state.RememberEntries( directory.TreePath, includeDeleted, result );
		}

		(string Field, bool Descending)? sort = this._state.Sort;
		EntryFilterContext filterContext = new( directory.TreePath, includeDeleted, SearchText: null );
		PreparedEntriesPresentation? prepared = await Task.Run( () =>
			linkedToken.IsCancellationRequested
				? null
				: EntryListRules.PreparePresentation(
					result,
					sort,
					this._entryColumns,
					this._changeClassifiers,
					this._entryFilters,
					filterContext ) );
		if( prepared is null || linkedToken.IsCancellationRequested || this.IsDisposed || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
			return;
		}

		await this._entryEnrichers.EnrichAsync( prepared.Rows, linkedToken );
		if( linkedToken.IsCancellationRequested || this.IsDisposed || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
			return;
		}

		await this.ApplyEntriesSlicedAsync( prepared.Rows, generation, linkedToken );
		if( this.IsDisposed || linkedToken.IsCancellationRequested || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
			return;
		}

		this.IsEmptyDirectory = this.Entries.Count == 0;
		this.ApplyEntryLabels( result, prepared.LocalPending, prepared.RemotePending, prepared.ModifiedCount, generation, immediate: false );
		this.GroupingChanged?.Invoke();

		if( this.IsChangesTabSelected ) {
			await this.PopulateChangesListsSlicedAsync( prepared.LocalPending, prepared.RemotePending, generation, linkedToken );
		}
	}

	public async Task EnsureChangesListsPopulatedAsync()
	{
		if( this.IsDisposed || this._changesListsPopulated || !this.IsChangesTabSelected ) {
			return;
		}
		if( this._pendingLocalChanges is not { } local || this._pendingRemoteChanges is not { } remote
			|| this._pendingChangesGeneration != Volatile.Read( ref this._entriesLoadGeneration ) ) {
			return;
		}
		await RunGuardedAsync(
			ct => this.PopulateChangesListsSlicedAsync( local, remote, this._pendingChangesGeneration, ct ),
			this._pageCancellation.Token );
	}

	public void ClearFlatEntries()
	{
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
		this.FlatEntries.ClearIfNonEmpty();
	}

	public Task SyncFlatEntriesSlicedAsync()
	{
		if( this.IsDisposed || this.IsGroupingEnabled ) {
			return Task.CompletedTask;
		}
		List<EntryRow> snapshot = [ .. this.Entries ];
		return this.RunSlotLoadAsync( ref this._flatSyncCancellation, token => this.FlatEntries.ReplaceSlicedAsync(
			snapshot, EntryInitialSeedCount, EntrySliceSize, EntrySliceBudgetMs,
			shouldContinue: () => !this.IsDisposed && !this.IsGroupingEnabled, token: token ) );
	}

	[RelayCommand]
	private void GroupBy( string? propertyName )
	{
		if( !this._entryColumns.TryGetGroupKey( propertyName, out Func<EntryRow, IComparable?>? key ) ) {
			return;
		}
		if( this.IsGroupingEnabled && string.Equals( this.GroupField, propertyName, StringComparison.Ordinal ) ) {
			return;
		}
		this._groupKey = key!;
		this.GroupField = propertyName;
		if( !this.IsGroupingEnabled ) {
			this.IsGroupingEnabled = true;
		} else {
			this.GroupingChanged?.Invoke();
		}
	}

	public Task SortEntriesAsync( string? fieldName, bool descending )
	{
		if( this.IsDisposed || !this._entryColumns.TryGetSortKey( fieldName, out Func<EntryRow, IComparable?>? key ) ) {
			return Task.CompletedTask;
		}

		this._state.Sort = (fieldName!, descending);
		int generation = Volatile.Read( ref this._entriesLoadGeneration );
		List<EntryRow> snapshot = [ .. this.Entries ];

		return this.RunSlotLoadAsync( ref this._sortCancellation, async token => {
			List<EntryRow>? sorted = await Task.Run( () =>
				token.IsCancellationRequested ? null : EntryListRules.SortRows( snapshot, key!, descending ) );
			if( sorted is null || this.IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
				return;
			}

			this.LiveBatchApplying?.Invoke( true );
			try {
				await this.ApplyEntriesSlicedAsync( sorted, generation, token );
				if( this.IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
					return;
				}
				if( this.SelectedEntries.Count > 0 ) {
					this.RowsReplaced?.Invoke( new Dictionary<EntryRow, EntryRow?>() );
				}
				if( this.IsGroupingEnabled ) {
					this.GroupingChanged?.Invoke();
				}
			} finally {
				this.LiveBatchApplying?.Invoke( false );
			}
		}, $"Sorting entries by '{fieldName}'" );
	}

	private void SetActiveSubscriptions( bool attach )
	{
		this._active = attach;
		this._state.LivePages += attach ? 1 : -1;
		if( attach ) {
			this._state.LocateWithOptionsRequested += this.ForwardLocateAsync;
			this.StartEventStreamSubscription();
			this._session.Changed += this.OnSessionChanged;
			this._entryFilters.Changed += this.OnEntryPipelineChanged;
			this._folderFilters.Changed += this.OnFolderPipelineChanged;
			this._entryEnrichers.Changed += this.OnEntryPipelineChanged;
			this._changeClassifiers.Changed += this.OnEntryPipelineChanged;
			if( this._statusLog is not null ) {
				this._statusLog.OperationCompleted += this.OnStatusOperationCompleted;
			}
		} else {
			this._state.LocateWithOptionsRequested -= this.ForwardLocateAsync;
			CtsHelper.CancelAndDispose( ref this._eventsSubscriptionCancellation );
			this._session.Changed -= this.OnSessionChanged;
			this._entryFilters.Changed -= this.OnEntryPipelineChanged;
			this._folderFilters.Changed -= this.OnFolderPipelineChanged;
			this._entryEnrichers.Changed -= this.OnEntryPipelineChanged;
			this._changeClassifiers.Changed -= this.OnEntryPipelineChanged;
			if( this._statusLog is not null ) {
				this._statusLog.OperationCompleted -= this.OnStatusOperationCompleted;
			}
		}
	}

	private void OnEntryPipelineChanged()
	{
		if( !this.IsDisposed && this._active ) {
			UiDispatcher.RunOrPost( () => this.RequestRefresh( FileManagerRefresh.Entries ) );
		}
	}

	private void OnFolderPipelineChanged()
	{
		if( !this.IsDisposed && this._active ) {
			UiDispatcher.RunOrPost( () => this.RequestRefresh( FileManagerRefresh.Tree ) );
		}
	}

	private void StartEventStreamSubscription()
	{
		CancellationToken ct = CtsHelper.Replace( ref this._eventsSubscriptionCancellation ).Token;
		_ = Task.Run( async () => {
			try {
				PdmEventFilter filter = new( Kinds: new HashSet<PdmDomainEventKind> { PdmDomainEventKind.ResumableDownloadChanged } );
				await foreach( PdmDomainEvent _ in this._events.SubscribeAsync( filter, ct ).ConfigureAwait( false ) ) {
					this.OnWorkflowResumableDownloadChanged();
				}
			} catch( OperationCanceledException ) {
			} catch( Exception ex ) {
				HackLogger.Warn( "FileManager", $"Event stream subscription terminated: {ex.Message}", ex );
			}
		}, ct );
	}

	private void OnSessionChanged( PdmSessionSnapshot _ )
	{
		if( !this.IsDisposed ) {
			UiDispatcher.RunOrPost( () => {
				if( !this.IsDisposed ) {
					this.NotifySelectionCommandsChanged();
				}
			} );
		}
	}

	private static void UpdateLoadedTcs( bool value, ref TaskCompletionSource tcs )
	{
		if( value ) {
			tcs.TrySetResult();
		} else if( tcs.Task.IsCompleted ) {
			tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		}
	}

	private async Task ForwardLocateAsync( IReadOnlyList<string> segments, string? fileName, bool notifyOnFailure )
	{
		UiEventEnvelope<LocateRequestEventPayload> envelope = await this._eventBus.PublishAsync(
			new LocateRequestEventPayload( segments, fileName, notifyOnFailure ),
			this._pageCancellation.Token );
		if( envelope.IsCancelled || this.IsDisposed ) {
			return;
		}
		LocateRequestEventPayload payload = envelope.Payload;
		if( this.LocateRequested is { } handler ) {
			await handler( payload.Segments, payload.FileName, payload.NotifyOnFailure );
		}
	}

	private void OnWorkflowResumableDownloadChanged()
	{
		if( !this.IsDisposed ) {
			UiDispatcher.RunOrPost( this.RefreshResumableDownload );
		}
	}

	private void OnStatusOperationCompleted()
	{
		if( !this.IsDisposed && this._active ) {
			UiDispatcher.Post( this.DispatchPendingStaleRefresh );
		}
	}

	protected override void OnOperationLockChanged()
	{
		this.SyncOperationLockState();
	}

	private void SyncOperationLockState()
	{
		if( this.IsDisposed ) {
			return;
		}
		bool wasBusy = this.IsOperationBusy;
		this.ActiveOperationName = this._workflow.OperationLock.ActiveOperation;
		this.IsOperationBusy = this._workflow.OperationLock.IsLocked;
		if( wasBusy && !this.IsOperationBusy ) {
			this.DispatchPendingStaleRefresh();
		}
	}

	private void DispatchPendingStaleRefresh()
	{
		if( !this.IsDisposed && this._active && this._state.Stale != FileManagerRefresh.None && this._state.StaleVersion != this._dispatchedStaleVersion ) {
			this._dispatchedStaleVersion = this._state.StaleVersion;
			this.RefreshRequested?.Invoke( this._state.Stale );
		}
	}

	private void BeginEntriesLoadingBanner( string status, bool resetPercent )
	{
		this.EntriesLoadingStatus = status;
		this.IsEntriesProgressIndeterminate = true;
		if( resetPercent ) {
			this.EntriesLoadingPercent = 0;
		}
		this.IsEmptyDirectory = false;
		this.IsEntriesLoading = true;
	}

	private void ClearLoadError()
	{
		this.HasLoadError = false;
		this.LoadErrorMessage = string.Empty;
	}

	private void SetLoadError( string logPrefix, Exception ex, string userPrefix )
	{
		HackLogger.Error( "FileManager", $"{logPrefix} failed: {ex.Message}", ex );
		if( !this.IsDisposed ) {
			this.HasLoadError = true;
			this.LoadErrorMessage = $"{userPrefix}: {ex.Message}";
		}
	}

	private Task RunSlotLoadAsync( ref CancellationTokenSource? slot, Func<CancellationToken, Task> work, string? warnContext = null )
	{
		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) = CtsHelper.BeginLinked( ref slot, this._pageCancellation );
		return RunOwnedLinkedAsync( linked, token, work, warnContext );
	}

	private static async Task RunOwnedLinkedAsync(
		CancellationTokenSource? linked,
		CancellationToken token,
		Func<CancellationToken, Task> work,
		string? warnContext )
	{
		using CancellationTokenSource? guard = linked;
		if( !token.IsCancellationRequested ) {
			await RunGuardedAsync( work, token, warnContext );
		}
	}

	private static async Task RunGuardedAsync(
		Func<CancellationToken, Task> work,
		CancellationToken token,
		string? warnContext = null,
		Action<Exception>? onError = null )
	{
		try {
			await work( token );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) when( onError is not null || warnContext is not null ) {
			if( onError is not null ) {
				onError( ex );
			} else {
				HackLogger.Warn( "FileManager", $"{warnContext} failed: {ex.Message}", ex );
			}
		}
	}

	private async Task<bool> RunLinkedLoadAsync( CancellationToken token, Func<CancellationToken, Task> work, Action<Exception> onError )
	{
		CancellationTokenSource? linked = CtsHelper.TryLink( token, this._pageCancellation );
		if( linked is null ) {
			return true;
		}
		using CancellationTokenSource guard = linked;
		await RunGuardedAsync( work, linked.Token, onError: onError );
		return linked.IsCancellationRequested;
	}

	private Task ApplyEntriesSlicedAsync( List<EntryRow> rows, int generation, CancellationToken token )
	{
#if WINDOWS
		token.ThrowIfCancellationRequested();
		if( this.IsDisposed || generation != Volatile.Read( ref this._entriesLoadGeneration ) ) {
			return Task.CompletedTask;
		}
		this.Entries.ReplaceAll( rows );
		return Task.CompletedTask;
#else
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
		this.Entries.ReplaceAll( rows );
		if( this.IsGroupingEnabled ) {
			this.FlatEntries.ClearIfNonEmpty();
			return Task.CompletedTask;
		}
		if( rows.Count == 0 ) {
			this.FlatEntries.ClearIfNonEmpty();
			return Task.CompletedTask;
		}
		return this.FlatEntries.ReplaceSlicedAsync(
			rows, EntryInitialSeedCount, EntrySliceSize, EntrySliceBudgetMs,
			shouldContinue: () => !this.IsDisposed && !this.IsGroupingEnabled && generation == Volatile.Read( ref this._entriesLoadGeneration ),
			token: token );
#endif
	}

	private async Task PopulateChangesListsSlicedAsync(
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int generation,
		CancellationToken token )
	{
		if( ( localPending.Count + remotePending.Count > 512 ) && !await UiDispatcher.TryYieldSliceAsync( token ) ) {
			return;
		}
		Func<bool> isCurrent = () => !this.IsDisposed && generation == Volatile.Read( ref this._entriesLoadGeneration );
		bool localDone = await this.LocalChanges.ReplaceSlicedAsync(
			localPending, EntrySliceSize, EntrySliceSize, EntrySliceBudgetMs, isCurrent, token: token );
		if( !localDone ) {
			return;
		}
		await this.RemoteChanges.ReplaceSlicedAsync(
			remotePending, EntrySliceSize, EntrySliceSize, EntrySliceBudgetMs, isCurrent, token: token );
		if( !this.IsDisposed && !token.IsCancellationRequested && generation == Volatile.Read( ref this._entriesLoadGeneration ) ) {
			this._changesListsPopulated = true;
		}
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
		this.EntriesLabel = labels.EntriesLabel;
		this.EntriesLabelLocal = labels.EntriesLabelLocal;
		this.EntriesLabelRemote = labels.EntriesLabelRemote;
		this.EntriesLabelModified = labels.EntriesLabelModified;
		this.LocalChangesHeader = labels.LocalChangesHeader;
		this.RemoteChangesHeader = labels.RemoteChangesHeader;
		this.ChangesTabHeader = labels.ChangesTabHeader;

		this._pendingLocalChanges = localPending;
		this._pendingRemoteChanges = remotePending;
		this._pendingChangesGeneration = generation;
		if( !this.IsChangesTabSelected ) {
			this._changesListsPopulated = false;
			this.LocalChanges.ClearIfNonEmpty();
			this.RemoteChanges.ClearIfNonEmpty();
		} else if( immediate ) {
			this.LocalChanges.ReplaceAll( localPending );
			this.RemoteChanges.ReplaceAll( remotePending );
			this._changesListsPopulated = true;
		}
	}
}