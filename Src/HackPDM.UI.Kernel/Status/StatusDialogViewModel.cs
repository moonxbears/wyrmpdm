using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Status;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Status;

/// <summary>Tracks operation log entries, transfer counters, and progress with coalesced UI-thread updates.</summary>
[Bindable]
public sealed partial class StatusDialogViewModel : OperationLockedViewModelBase
{
	private const string HistoryLengthSettingKey = "StatusHistoryLength";
	private const string AutoCloseSettingKey = "StatusAutoClose";
	private const int DefaultHistoryLength = 1000;
	private const int MinHistoryLength = 10;
	private const int MaxHistoryLength = 1_000_000;
	private const int UiFlushIntervalMs = 75;
	private const int RateRefreshIntervalMs = 1000;

	private static readonly Lock s_settingsSaveLock = new();
	private static readonly DebouncedSetting<int> s_historySetting = new( HistoryLengthSettingKey );
	private static readonly string[] s_summaryPropertyNames =
	[
		nameof( InfoCount ), nameof( WarningCount ), nameof( ErrorCount ),
		nameof( InfoSummaryText ), nameof( WarningSummaryText ), nameof( ErrorSummaryText ),
	];
	private static int s_cachedHistoryLength = -1;

	private readonly LogDrainBuffer _logBuffer = new();
	private readonly TransferProgressModel _progress = new();
	private readonly Action _cancelOperation;
	private readonly Action _cancelSilentOperation;
	private readonly Action? _togglePauseOperation;
	private readonly Func<Task>? _resumeSavedDownload;
	private readonly Func<Task>? _clearSavedDownload;
	private readonly Func<Task<DownloadResumeDto?>>? _getResumableDownload;
	private readonly IDialogService _dialogs;
	private readonly IDesktopShellService? _shell;
	private readonly ISettingsProvider? _settings;
	private readonly IPdmSessionContext? _session;
	private readonly UiFlushScheduler _uiFlush;
	private readonly Timer _rateRefreshTimer;
	private readonly ObservableRingBuffer<BasicStatusMessage>[] _allLogBuffers;
	private readonly DebouncedSetting<bool> _autoCloseSetting;
	private readonly bool _initialized;

	private int _logDirty;
	private int _progressDirty;
	private int _disposed;
	private long _resumableRefreshVersion;
	private bool _isFlushingLogs;
	private UiProgressState _ui = UiProgressState.Initial;

	[ObservableProperty]
	public partial bool AutoClose { get; set; }

	[ObservableProperty]
	public partial string LatestProcessingMessage { get; private set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowResumableDownloadBanner ) )]
	[NotifyCanExecuteChangedFor( nameof( ResumeSavedDownloadCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( ClearSavedDownloadCommand ) )]
	public partial bool HasResumableDownload { get; private set; }

	[ObservableProperty]
	public partial string ResumableDownloadSummary { get; private set; } = string.Empty;

	public event Action? OperationCompleted;

	public static int HistoryLength {
		get {
			int cached = Volatile.Read( ref s_cachedHistoryLength );
			if( cached >= 0 ) {
				return cached;
			}
			int saved = HackDefaults.Instance.SettingsProvider?.Get( HistoryLengthSettingKey, DefaultHistoryLength )
				?? DefaultHistoryLength;
			int clamped = Math.Clamp( saved, MinHistoryLength, MaxHistoryLength );
			Volatile.Write( ref s_cachedHistoryLength, clamped );
			return clamped;
		}
		private set => Volatile.Write( ref s_cachedHistoryLength, Math.Clamp( value, MinHistoryLength, MaxHistoryLength ) );
	}

	public StatusDialogViewModel(
		IDialogService dialogs,
		Action cancelOperation,
		Action? cancelSilentOperation = null,
		Action? togglePauseOperation = null,
		Func<Task>? resumeSavedDownload = null,
		Func<Task>? clearSavedDownload = null,
		Func<Task<DownloadResumeDto?>>? getResumableDownload = null,
		IPdmOperationLock? operationLock = null,
		IDesktopShellService? shell = null,
		ISettingsProvider? settings = null,
		IPdmSessionContext? session = null )
		: base( operationLock, attachImmediately: true )
	{
		ArgumentNullException.ThrowIfNull( dialogs );
		ArgumentNullException.ThrowIfNull( cancelOperation );
		this._dialogs = dialogs;
		this._cancelOperation = cancelOperation;
		this._cancelSilentOperation = cancelSilentOperation ?? cancelOperation;
		this._togglePauseOperation = togglePauseOperation;
		this._resumeSavedDownload = resumeSavedDownload;
		this._clearSavedDownload = clearSavedDownload;
		this._getResumableDownload = getResumableDownload;
		this._shell = shell;
		this._settings = settings;
		this._session = session;
		this._autoCloseSetting = new DebouncedSetting<bool>( AutoCloseSettingKey, settings );

		ISettingsProvider? effectiveSettings = settings ?? HackDefaults.Instance.SettingsProvider;
		this.AutoClose = effectiveSettings?.Get( AutoCloseSettingKey, false ) ?? false;
		this.LatestProcessingMessage = "Idle";
		this._initialized = true;

		int cap = HistoryLength;
		this.OStatus = new( cap, newestFirst: true );
		this.OInfo = new( cap, newestFirst: true );
		this.OError = new( cap, newestFirst: true );
		this.OWarnings = new( cap, newestFirst: true );
		this.OErrorsOnly = new( cap, newestFirst: true );
		this._allLogBuffers = [ this.OStatus, this.OInfo, this.OError, this.OWarnings, this.OErrorsOnly ];

		this._uiFlush = new UiFlushScheduler( UiFlushIntervalMs, this.RunUiFlush, this.HasPendingUiWork );
		this._rateRefreshTimer = new Timer(
			static s => ( ( StatusDialogViewModel )s! ).RefreshRatesIfActive(),
			this, Timeout.Infinite, Timeout.Infinite );
	}

	public ObservableRingBuffer<BasicStatusMessage> OStatus { get; }
	public ObservableRingBuffer<BasicStatusMessage> OInfo { get; }
	public ObservableRingBuffer<BasicStatusMessage> OError { get; }
	public ObservableRingBuffer<BasicStatusMessage> OWarnings { get; }
	public ObservableRingBuffer<BasicStatusMessage> OErrorsOnly { get; }

	public bool IsInProcess => this._progress.IsInProcess;
	public bool CanAutoClose => this._progress.CanAutoClose( this.AutoClose );
	public bool CanSortLogColumns => !this._ui.IsInProcess;
	public bool CanPause => this._ui.Snapshot.CanPause;
	public OperationPauseState PauseState => this._ui.Snapshot.PauseState;
	public bool IsPausing => this._ui.IsInProcess && this.PauseState == OperationPauseState.Pausing;
	public bool IsPaused => this._ui.IsInProcess && this.PauseState == OperationPauseState.Paused;
	public bool IsActivelyRunning => this._ui.IsInProcess && this.PauseState != OperationPauseState.Paused;
	public bool ShowPauseButton => this._ui.IsInProcess && this.CanPause;
	public bool CanTogglePause => this._ui.IsInProcess && this.CanPause && this.PauseState != OperationPauseState.Pausing;
	public string PauseButtonText => this.PauseState switch {
		OperationPauseState.Pausing => "Pausing…",
		OperationPauseState.Paused => "Resume",
		_ => "Pause",
	};
	public override bool IsOperationLocked => this.LockGate.Lock?.IsLocked ?? false;
	public bool ShowResumableDownloadBanner => !this._ui.IsInProcess && !this.IsOperationLocked && this.HasResumableDownload;
	public bool IsIndeterminate => this._ui.IsIndeterminate;
	public int MaxCount => this._ui.Snapshot.MaxCount;
	public int TotalProcessed => this._ui.Snapshot.TotalProcessed;
	public int SkipCounter => this._ui.Snapshot.SkipCounter;
	public long DownloadedBytes => this._ui.Snapshot.Download.OpBytes;
	public long SessionDownloadedBytes => this._ui.Snapshot.Download.SessionBytes;
	public long UploadedBytes => this._ui.Snapshot.Upload.OpBytes;
	public long SessionUploadedBytes => this._ui.Snapshot.Upload.SessionBytes;

	public int InfoCount => this._progress.TotalInfoCount;
	public int WarningCount => this._progress.TotalWarningCount;
	public int ErrorCount => this._progress.TotalErrorCount;

	public int GetTotalCount( StatusMessage kind )
	{
		return kind switch {
			StatusMessage.ERROR => this.ErrorCount,
			StatusMessage.INFO => this.InfoCount,
			_ => this.WarningCount,
		};
	}

	public string ProcessingSummaryText => this._ui.ProcessingSummaryText;
	public string InfoSummaryText => this.InfoCount == 1 ? "1 info" : $"{this.InfoCount} info";
	public string WarningSummaryText => this.WarningCount == 1 ? "1 warning" : $"{this.WarningCount} warnings";
	public string ErrorSummaryText => this.ErrorCount == 1 ? "1 error" : $"{this.ErrorCount} errors";

	public string CompactProgressText => this._ui.CompactProgressText;
	public string ProgressText {
		get {
			float pct = this.MaxCount > 0 ? Math.Clamp( this.TotalProcessed / (float)this.MaxCount * 100f, 0f, 100f ) : 0f;
			return $"({pct:f2}%)\n{this.TotalProcessed} / {this.MaxCount}";
		}
	}
	public string EtaText => this._ui.EtaText;
	public bool HasEta => this._ui.EtaText.Length > 0;
	public string SkippedText => $"({this.SkipCounter}) Skipped";
	public string DownloadedText => this._ui.DownloadedText;
	public string SessionDownloadedText => $"Session Downloaded: {ByteSize.Format( this.SessionDownloadedBytes )}";
	public string UploadedText => this._ui.UploadedText;
	public string SessionUploadedText => $"Session Uploaded: {ByteSize.Format( this.SessionUploadedBytes )}";

	private bool IsDisposed => Volatile.Read( ref this._disposed ) != 0;
	private bool CanAllowRateTimer => !this.IsDisposed && UiDispatcher.Current is not InlineUiDispatcher;
	private bool CanActOnSavedDownload => !this.IsInProcess && !this.IsOperationLocked && this.HasResumableDownload;

	private bool CanResumeSavedDownload()
	{
		return this.CanActOnSavedDownload && this._resumeSavedDownload is not null;
	}

	private bool CanClearSavedDownload()
	{
		return this.CanActOnSavedDownload && this._clearSavedDownload is not null;
	}

	partial void OnAutoCloseChanged( bool value )
	{
		if( this._initialized ) {
			this._autoCloseSetting.Queue( value );
		}
	}

	public void SetHistoryLength( int length )
	{
		int clamped = Math.Clamp( length, MinHistoryLength, MaxHistoryLength );
		HistoryLength = clamped;
		s_historySetting.Queue( clamped, this._settings );

		UiDispatcher.RunOrPost( () => {
			foreach( ObservableRingBuffer<BasicStatusMessage> buffer in this._allLogBuffers ) {
				buffer.Resize( clamped );
			}
			this.SyncProgressFromGate();
			this.Notify( s_summaryPropertyNames );
		} );
	}

	internal void BeginOuterScope()
	{
		this._progress.BeginOuterScope();
	}

	internal void EndOuterScope( bool wasCancelled, bool hasErrors )
	{
		if( !this._progress.EndOuterScope( wasCancelled, hasErrors ) ) {
			return;
		}
		UiDispatcher.RunOrPost( () => {
			if( this.IsDisposed ) {
				return;
			}
			this.FlushAllPendingLogsCore();
			this.SyncProgressFromGate();
			if( !this._progress.IsInProcess && this._progress.OuterScopeDepth == 0 ) {
				this.OperationCompleted?.Invoke();
			}
		} );
	}

	public void AddLog( BasicStatusMessage message )
	{
		if( this.IsDisposed ) {
			return;
		}
		this._progress.RecordLogOutcome( message.Status );
		this._logBuffer.Enqueue( message, HistoryLength );
		Volatile.Write( ref this._logDirty, 1 );
		this._uiFlush.Schedule();
	}

	[RelayCommand( CanExecute = nameof( IsInProcess ) )]
	private void Cancel()
	{
		this._cancelOperation();
	}

	[RelayCommand( CanExecute = nameof( CanTogglePause ) )]
	private void TogglePause()
	{
		this._togglePauseOperation?.Invoke();
	}

	[RelayCommand( CanExecute = nameof( CanResumeSavedDownload ) )]
	private async Task ResumeSavedDownloadAsync()
	{
		if( !await this.LockGate.EnsureNotLockedAsync( this._dialogs, "Resume Download" )
			|| this._resumeSavedDownload is not { } resume ) {
			return;
		}
		try {
			await resume();
			if( !this.IsDisposed ) {
				UiDispatcher.RunOrPost( () => this.OperationCompleted?.Invoke() );
			}
		} catch( PdmOperationInProgressException ex ) {
			await this._dialogs.ShowMessageAsync(
				ex.Message, "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Resuming saved download failed: {ex.Message}", ex );
			await this._dialogs.ShowMessageAsync(
				$"Could not resume saved download: {ex.Message}", "Resume Download", MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
	}

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private async Task ClearSavedDownloadAsync()
	{
		using( IDisposable? lease = this.LockGate.Lock?.TryAcquire( "Clear Saved Download" ) ) {
			if( this.LockGate.Lock is not null && lease is null ) {
				return;
			}
			if( this._clearSavedDownload is { } clear ) {
				await clear();
			}
		}
		this.RefreshResumableDownloadState();
	}

	public void RefreshResumableDownloadState()
	{
		if( this.IsDisposed || this._getResumableDownload is null ) {
			return;
		}
		Task refreshTask = this.RefreshResumableDownloadStateAsync();
		if( refreshTask.IsCompleted ) {
			if( refreshTask.IsFaulted && refreshTask.Exception is { } ex ) {
				HackLogger.Warn( "StatusDialog", $"Could not check resumable download state: {ex.GetBaseException().Message}", ex.GetBaseException() );
			}
			return;
		}
		_ = refreshTask.ContinueWith(
			static t => {
				if( t.Exception is { } ex ) {
					HackLogger.Warn( "StatusDialog", $"Could not check resumable download state: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			},
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default );
	}

	[RelayCommand]
	private async Task OpenLogsFolderAsync()
	{
		string dir = HackLogger.LogDirectory;
		try {
			await Task.Run( () => {
				Directory.CreateDirectory( dir );
				if( this._shell is not null ) {
					this._shell.OpenFolder( dir );
				} else {
					ShellLauncher.OpenFolder( dir );
				}
			} );
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Could not open logs folder '{dir}'", ex );
		}
	}

	internal void SetPauseState( bool canPause, OperationPauseState state, long token )
	{
		(bool changed, bool stopRate, bool startRate) = this._progress.SetPauseState( canPause, state, token, this.CanAllowRateTimer );
		this.ApplyProgress( changed, startRate, stopRate, immediate: true );
	}

	internal void TryClearInProcess( long expectedToken )
	{
		(bool changed, bool stopRate) = this._progress.TryClearInProcess( expectedToken, cancelled: true );
		this.ApplyProgress( changed, stopRate: stopRate, immediate: true );
	}

	internal void RecordCancelled( long? expectedToken )
	{
		this._progress.RecordCancelled( expectedToken );
	}

	public void SetInProcess( bool inProcess, long? token = null )
	{
		(bool changed, bool stopRate) = this._progress.SetInProcess( inProcess, token );
		this.ApplyProgress( changed, stopRate: stopRate, immediate: true );
	}

	public void ClearLogs()
	{
		(bool cleared, bool stopTimer) = this._progress.TryClearForLogClear();
		if( !cleared ) {
			return;
		}
		this.UpdateRateTimer( false, stopTimer );
		this.CancelPendingUiFlush();

		UiDispatcher.RunOrPost( () => {
			if( this.IsInProcess ) {
				return;
			}
			this.CancelPendingUiFlush();
			foreach( ObservableRingBuffer<BasicStatusMessage> buffer in this._allLogBuffers ) {
				buffer.Clear();
			}
			this.LatestProcessingMessage = "Idle";
			this.SyncProgressFromGate();
			this.Notify( s_summaryPropertyNames );
		} );
	}

	public async Task<bool> ConfirmCloseAsync()
	{
		if( !this.IsInProcess ) {
			return true;
		}
		bool close = DialogResult.OK == await this._dialogs.ShowMessageAsync(
			"There are items still processing.\nCancel the running operation and close this window?",
			"Cancel Operation?",
			MessageBoxButtons.OKCancel,
			MessageBoxIcon.Warning );
		if( close ) {
			this._cancelSilentOperation();
			this.SetInProcess( false );
		}
		return close;
	}

	public void ResetProgress( int total, long? token = null )
	{
		this.ApplyProgress( true, stopRate: this._progress.ResetProgress( total, token ) );
	}

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes, long? token = null )
	{
		this.ApplyProgress( true, stopRate: this._progress.RestoreProgress( total, processed, skipped, downloadedBytes, token ) );
	}

	public void BeginDownloadTransfer( long? token = null )
	{
		this.ApplyProgress( true, startRate: this._progress.SetTransferActive( false, true, this.CanAllowRateTimer, token ) );
	}

	public void EndDownloadTransfer( long? token = null )
	{
		this.ApplyProgress( true, stopRate: this._progress.SetTransferActive( false, false, false, token ) );
	}

	public void BeginUploadTransfer( long? token = null )
	{
		this.ApplyProgress( true, startRate: this._progress.SetTransferActive( true, true, this.CanAllowRateTimer, token ) );
	}

	public void EndUploadTransfer( long? token = null )
	{
		this.ApplyProgress( true, stopRate: this._progress.SetTransferActive( true, false, false, token ) );
	}

	public void AddDownloadedBytes( long bytes, long? token = null )
	{
		this.AddTransferBytes( false, bytes, token );
	}

	public void AddUploadedBytes( long bytes, long? token = null )
	{
		this.AddTransferBytes( true, bytes, token );
	}

	public void Advance( int processed, int skipped, long? token = null )
	{
		this.ApplyProgress( this._progress.Advance( processed, skipped, token ) );
	}

	public void SetProcessed( int processed, long? token = null )
	{
		this.ApplyProgress( this._progress.SetProcessed( processed, token ) );
	}

	public void CompleteProgress( long? expectedToken = null, bool wasCancelled = false, bool hasErrors = false )
	{
		(bool applied, bool wasInProcess, long completedToken, bool stopTimer) =
			this._progress.CompleteProgress( expectedToken, wasCancelled, hasErrors );
		if( !applied ) {
			return;
		}
		this.UpdateRateTimer( false, stopTimer );
		if( !this._progress.IsInProcess ) {
			this._uiFlush.Cancel();
		}

		UiDispatcher.RunOrPost( () => {
			if( this.IsDisposed ) {
				return;
			}
			if( !this._progress.IsInProcess ) {
				this._uiFlush.StopTimer();
			}
			Volatile.Write( ref this._progressDirty, 0 );
			this.FlushAllPendingLogsCore();
			this.SyncProgressFromGate();

			if( wasInProcess && this._progress.IsStillCompleted( completedToken ) && this._progress.OuterScopeDepth == 0 ) {
				this.OperationCompleted?.Invoke();
			}
		} );
	}

	public string BuildDiagnosticSummary()
	{
		PdmSessionSnapshot? snap = this._session?.Current;
		string? url = snap?.OdooUrl ?? OdooDefaults.Instance.OdooUrl;
		string? db = snap?.Database ?? OdooDefaults.Instance.OdooDb;
		return HackLogger.BuildDiagnosticSummary(
			clientVersion: ClientUpdate.CurrentText,
			odooUrl: url,
			odooDb: db );
	}

	public override void Dispose()
	{
		if( Interlocked.Exchange( ref this._disposed, 1 ) != 0 ) {
			return;
		}
		base.Dispose();
		this._uiFlush.Dispose();
		this._rateRefreshTimer.Dispose();
	}

	private void AddTransferBytes( bool isUpload, long bytes, long? token )
	{
		(bool accepted, bool startRate) = this._progress.AddTransferBytes( isUpload, bytes, this.CanAllowRateTimer, token );
		this.ApplyProgress( accepted, startRate: startRate );
	}

	protected override void OnOperationLockChanged()
	{
		if( this.IsDisposed ) {
			return;
		}
		this.OnPropertyChanged( nameof( this.ShowResumableDownloadBanner ) );
		this.ResumeSavedDownloadCommand.NotifyCanExecuteChanged();
		this.ClearSavedDownloadCommand.NotifyCanExecuteChanged();
	}

	private async Task RefreshResumableDownloadStateAsync()
	{
		long version = Interlocked.Increment( ref this._resumableRefreshVersion );
		try {
			DownloadResumeDto? state = this._getResumableDownload is { } getter
				? await getter().ConfigureAwait( false )
				: null;
			if( this.IsDisposed || version != Volatile.Read( ref this._resumableRefreshVersion ) ) {
				return;
			}
			bool has = state is { IsValid: true };
			string summary = has
				? ( !string.IsNullOrWhiteSpace( state!.Summary )
					? state.Summary!
					: $"{state.OperationName}: {state.RemainingVersionIds.Count} file(s) remaining" )
				: string.Empty;
			UiDispatcher.RunOrPost( () => {
				if( this.IsDisposed || version != Volatile.Read( ref this._resumableRefreshVersion ) ) {
					return;
				}
				this.HasResumableDownload = has;
				this.ResumableDownloadSummary = summary;
			} );
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Could not check resumable download state: {ex.Message}", ex );
		}
	}

	private bool HasPendingUiWork()
	{
		return Volatile.Read( ref this._logDirty ) != 0
			|| Volatile.Read( ref this._progressDirty ) != 0
			|| this._logBuffer.HasPending;
	}

	private void RunUiFlush()
	{
		this.FlushPendingLogsCore();
		if( Interlocked.Exchange( ref this._progressDirty, 0 ) != 0 ) {
			this.SyncProgressFromGate();
		} else {
			this.SyncProcessingSummaryIfChanged();
		}
	}

	internal void FlushPendingLogs()
	{
		if( !this.IsDisposed && !this._isFlushingLogs && this._logBuffer.HasPending ) {
			this.FlushPendingLogsCore( drainAllPriority: true );
		}
	}

	private void FlushAllPendingLogsCore()
	{
		do {
			this.FlushPendingLogsCore( drainAllPriority: true );
		} while( this._logBuffer.HasPending );
	}

	private void FlushPendingLogsCore( bool drainAllPriority = false )
	{
		if( this._isFlushingLogs ) {
			return;
		}
		this._isFlushingLogs = true;
		bool statusAdded;
		bool infoAdded;
		bool warningsAdded;
		bool errorsAdded;
		string latestProcessing;
		try {
			Volatile.Write( ref this._logDirty, 0 );
			if( !this._logBuffer.Drain( this.LatestProcessingMessage, out LogDrainBatch batch, drainAllPriority: drainAllPriority ) ) {
				return;
			}

			statusAdded = batch.Status.Count > 0;
			infoAdded = batch.Info.Count > 0;
			warningsAdded = batch.Warnings.Count > 0;
			errorsAdded = batch.ErrorsOnly.Count > 0;
			latestProcessing = batch.LatestProcessingMessage;

			if( statusAdded ) {
				this.OStatus.AddRange( batch.Status );
			}
			if( infoAdded ) {
				this.OInfo.AddRange( batch.Info );
			}
			if( batch.Error.Count > 0 ) {
				this.OError.AddRange( batch.Error );
			}
			if( warningsAdded ) {
				this.OWarnings.AddRange( batch.Warnings );
			}
			if( errorsAdded ) {
				this.OErrorsOnly.AddRange( batch.ErrorsOnly );
			}
			this._logBuffer.ResetBatchScratch();
		} finally {
			this._isFlushingLogs = false;
		}

		if( infoAdded ) {
			this.Notify( nameof( this.InfoCount ), nameof( this.InfoSummaryText ) );
		}
		if( warningsAdded ) {
			this.Notify( nameof( this.WarningCount ), nameof( this.WarningSummaryText ) );
		}
		if( errorsAdded ) {
			this.Notify( nameof( this.ErrorCount ), nameof( this.ErrorSummaryText ) );
		}

		this.LatestProcessingMessage = latestProcessing;
		if( statusAdded ) {
			this.SyncProcessingSummaryIfChanged();
		}
	}

	private void CancelPendingUiFlush()
	{
		this._uiFlush.Cancel();
		this._logBuffer.Clear();
		Volatile.Write( ref this._logDirty, 0 );
		Volatile.Write( ref this._progressDirty, 0 );
	}

	private void ApplyProgress( bool refresh, bool startRate = false, bool stopRate = false, bool immediate = false )
	{
		this.UpdateRateTimer( startRate, stopRate );
		if( !refresh || this.IsDisposed ) {
			return;
		}
		if( immediate ) {
			UiDispatcher.RunOrPost( this.SyncProgressFromGate );
			return;
		}
		Volatile.Write( ref this._progressDirty, 1 );
		this._uiFlush.Schedule();
	}

	private void UpdateRateTimer( bool start, bool stop )
	{
		if( this.IsDisposed || ( !start && !stop ) ) {
			return;
		}
		try {
			if( stop ) {
				this._rateRefreshTimer.Change( Timeout.Infinite, Timeout.Infinite );
			}
			if( start ) {
				this._rateRefreshTimer.Change( RateRefreshIntervalMs, RateRefreshIntervalMs );
			}
		} catch( ObjectDisposedException ) {
		}
	}

	private void RefreshRatesIfActive()
	{
		if( this.IsDisposed ) {
			return;
		}
		if( this._progress.IsAnyTransferActive() ) {
			this.ApplyProgress( refresh: true );
		} else {
			this.UpdateRateTimer( false, true );
		}
	}

	private void SyncProgressFromGate()
	{
		ProgressSnapshot snap = this._progress.CaptureSnapshot();
		UiProgressState prev = this._ui;
		UiProgressState next = TransferProgressModel.BuildUiState( in snap, this.OStatus.Count );
		this._ui = next;
		if( prev != next ) {
			this.PublishUiDiffs( in prev, in next );
		}
	}

	private void SyncProcessingSummaryIfChanged()
	{
		string nextSummary = TransferProgressModel.FormatProcessingSummary(
			this._ui.IsInProcess, this.PauseState, this.MaxCount, this.TotalProcessed, this.OStatus.Count, this._progress.LastOutcome );
		if( string.Equals( nextSummary, this._ui.ProcessingSummaryText, StringComparison.Ordinal ) ) {
			return;
		}
		this._ui = this._ui with { ProcessingSummaryText = nextSummary };
		this.OnPropertyChanged( nameof( this.ProcessingSummaryText ) );
	}

	private void PublishUiDiffs( in UiProgressState prev, in UiProgressState next )
	{
		ProgressSnapshot ps = prev.Snapshot;
		ProgressSnapshot ns = next.Snapshot;
		bool inProc = this.NotifyIf( ps.IsInProcess, ns.IsInProcess,
			nameof( this.IsInProcess ), nameof( this.CanSortLogColumns ), nameof( this.ShowResumableDownloadBanner ) );
		if( inProc ) {
			this.CancelCommand.NotifyCanExecuteChanged();
			this.ResumeSavedDownloadCommand.NotifyCanExecuteChanged();
			this.ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		}
		bool pauseChg = this.NotifyIf( ps.PauseState, ns.PauseState, nameof( this.PauseState ), nameof( this.PauseButtonText ) );
		if( inProc | this.NotifyIf( ps.CanPause, ns.CanPause, nameof( this.CanPause ) ) | pauseChg ) {
			this.Notify( nameof( this.IsActivelyRunning ), nameof( this.ShowPauseButton ),
				nameof( this.CanTogglePause ), nameof( this.IsPausing ), nameof( this.IsPaused ) );
			this.TogglePauseCommand.NotifyCanExecuteChanged();
		}

		this.NotifyIf( prev.IsIndeterminate, next.IsIndeterminate, nameof( this.IsIndeterminate ) );
		if( this.NotifyIf( ps.MaxCount, ns.MaxCount, nameof( this.MaxCount ) )
			| this.NotifyIf( ps.TotalProcessed, ns.TotalProcessed, nameof( this.TotalProcessed ) ) ) {
			this.OnPropertyChanged( nameof( this.ProgressText ) );
		}
		this.NotifyIf( ps.SkipCounter, ns.SkipCounter, nameof( this.SkipCounter ), nameof( this.SkippedText ) );
		this.NotifyIf( ps.Download.OpBytes, ns.Download.OpBytes, nameof( this.DownloadedBytes ) );
		this.NotifyIf( ps.Download.SessionBytes, ns.Download.SessionBytes,
			nameof( this.SessionDownloadedBytes ), nameof( this.SessionDownloadedText ) );
		this.NotifyIf( ps.Upload.OpBytes, ns.Upload.OpBytes, nameof( this.UploadedBytes ) );
		this.NotifyIf( ps.Upload.SessionBytes, ns.Upload.SessionBytes,
			nameof( this.SessionUploadedBytes ), nameof( this.SessionUploadedText ) );
		this.NotifyIf( prev.EtaText, next.EtaText, nameof( this.EtaText ), nameof( this.HasEta ) );
		this.NotifyIf( prev.CompactProgressText, next.CompactProgressText, nameof( this.CompactProgressText ) );
		this.NotifyIf( prev.DownloadedText, next.DownloadedText, nameof( this.DownloadedText ) );
		this.NotifyIf( prev.UploadedText, next.UploadedText, nameof( this.UploadedText ) );
		this.NotifyIf( prev.ProcessingSummaryText, next.ProcessingSummaryText, nameof( this.ProcessingSummaryText ) );
	}

	private bool NotifyIf<T>( T prev, T next, params ReadOnlySpan<string> names )
	{
		if( EqualityComparer<T>.Default.Equals( prev, next ) ) {
			return false;
		}
		this.Notify( names );
		return true;
	}

	private void Notify( params ReadOnlySpan<string> names )
	{
		foreach( string name in names ) {
			this.OnPropertyChanged( name );
		}
	}

	private sealed class DebouncedSetting<T>( string key, ISettingsProvider? settings = null )
	{
		private int _scheduled;
		private object? _latestBox;

		public void Queue( T value, ISettingsProvider? overrideSettings = null )
		{
			Volatile.Write( ref this._latestBox, value );
			if( Interlocked.CompareExchange( ref this._scheduled, 1, 0 ) != 0 ) {
				return;
			}
			ISettingsProvider? targetSettings = overrideSettings ?? settings;
			_ = Task.Run( () => {
				try {
					lock( s_settingsSaveLock ) {
						Volatile.Write( ref this._scheduled, 0 );
						if( Volatile.Read( ref this._latestBox ) is T toSave ) {
							( targetSettings ?? HackDefaults.Instance.SettingsProvider )?.Set( key, toSave );
						}
					}
				} catch( Exception ex ) {
					Volatile.Write( ref this._scheduled, 0 );
					HackLogger.Warn( "StatusDialog", $"Could not persist {key}: {ex.Message}", ex );
				}
			} );
		}
	}
}