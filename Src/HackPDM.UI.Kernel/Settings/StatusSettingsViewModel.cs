using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Status;

namespace HackPDM.Settings;

/// <summary>Configures status log retention, auto-close behavior, download persistence, and log clearing.</summary>
[Microsoft.UI.Xaml.Data.Bindable]
public sealed partial class StatusSettingsViewModel : OperationLockedViewModelBase
{
	private const int MinHistoryLength = 10;
	private const int MaxHistoryLength = 1_000_000;

	private readonly StatusDialogViewModel _statusLog;
	private readonly IDialogService _dialogs;
	private readonly LoginSession? _session;
	private readonly IPdmWorkflowService? _workflow;
	private readonly IPdmReadClient? _reads;
	private CancellationTokenSource? _refreshCts;
	private long _refreshVersion;

	public StatusSettingsViewModel(
		StatusDialogViewModel statusLog,
		IDialogService dialogs,
		LoginSession? session = null,
		IPdmWorkflowService? workflow = null,
		IPdmReadClient? reads = null,
		IPdmOperationLock? operationLock = null )
		: base( operationLock ?? workflow?.OperationLock )
	{
		ArgumentNullException.ThrowIfNull( statusLog );
		ArgumentNullException.ThrowIfNull( dialogs );
		this._statusLog = statusLog;
		this._dialogs = dialogs;
		this._session = session;
		this._workflow = workflow;
		this._reads = reads;
		this.HistoryLengthText = StatusDialogViewModel.HistoryLength.ToString();
		this.AutoClose = statusLog.AutoClose;
		this.Attach();
	}

	[ObservableProperty] public partial string HistoryLengthText { get; set; } = string.Empty;
	[ObservableProperty] public partial bool AutoClose { get; set; }
	[ObservableProperty] public partial bool PersistDownloadResume { get; set; } = HackDefaults.Instance.PersistDownloadResume;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ClearSavedDownloadCommand ) )]
	public partial bool HasSavedDownload { get; private set; }

	[ObservableProperty] public partial string SavedDownloadStatusText { get; private set; } = string.Empty;

	private bool IsOperationActive => this._statusLog.IsInProcess || this.IsOperationLocked;

	private bool CanMutate()
	{
		return !this.IsOperationActive;
	}

	private bool CanClearSavedDownload()
	{
		return this.HasSavedDownload && !this.IsOperationActive;
	}

	protected override void OnAttached()
	{
		this._statusLog.PropertyChanged += this.OnStatusLogPropertyChanged;
		this.NotifyOperationCommands();
		this.ScheduleRefreshSavedDownloadState();
	}

	protected override void OnDetached()
	{
		this._statusLog.PropertyChanged -= this.OnStatusLogPropertyChanged;
		Interlocked.Increment( ref this._refreshVersion );
		CtsHelper.CancelAndDispose( ref this._refreshCts );
	}

	protected override void OnOperationLockChanged()
	{
		this.NotifyOperationCommands();
		if( !this.IsOperationActive ) {
			this.ScheduleRefreshSavedDownloadState();
		}
	}

	private void NotifyOperationCommands()
	{
		this.ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		this.ClearLogsCommand.NotifyCanExecuteChanged();
		this.SubmitCommand.NotifyCanExecuteChanged();
	}

	private void OnStatusLogPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is not ( null or "" or nameof( StatusDialogViewModel.IsInProcess ) or nameof( StatusDialogViewModel.HasResumableDownload ) ) ) {
			return;
		}
		UiDispatcher.RunOrPost( () => {
			if( !this.LockGate.IsAttached ) {
				return;
			}
			this.NotifyOperationCommands();
			if( !this._statusLog.IsInProcess ) {
				this.ScheduleRefreshSavedDownloadState();
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanMutate ) )]
	private async Task SubmitAsync()
	{
		if( !await this.EnsureIdleAsync( "Save Status Settings", "Cannot change status settings while an operation is in progress." ) ) {
			return;
		}
		if( !int.TryParse( this.HistoryLengthText, out int historyLength ) || historyLength < MinHistoryLength || historyLength > MaxHistoryLength ) {
			this._session?.LogError(
				ProfileStatusCategory.Settings,
				$"Invalid Status History Length '{this.HistoryLengthText}': must be between 10 and 1,000,000." );
			await this._dialogs.ShowMessageAsync( "History Length must be a whole number between 10 and 1,000,000." );
			return;
		}
		bool autoClose = this.AutoClose;
		bool persist = this.PersistDownloadResume;
		bool saved = await this.RunWithLockAsync( this._dialogs, "Save Status Settings", async () => {
			this._statusLog.AutoClose = autoClose;
			await Task.Run( () => {
				this._statusLog.SetHistoryLength( historyLength );
				HackDefaults.Instance.PersistDownloadResume = persist;
			} );
			if( !persist ) {
				await this.ClearStoredDownloadAsync();
			}
		} );
		if( !saved ) {
			return;
		}

		if( !persist ) {
			await this.RefreshDownloadCheckpointAsync();
		}
		this._session?.LogInfo(
			ProfileStatusCategory.Settings,
			$"Saved Status settings (history length: {historyLength}, auto-close: {( autoClose ? "on" : "off" )}, persist download resume: {( persist ? "on" : "off" )})." );
		await this._dialogs.ShowMessageAsync( "Status settings saved" );
	}

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private async Task ClearSavedDownloadAsync()
	{
		if( !await this.EnsureIdleAsync(
			"Clear Saved Download",
			"Could not clear saved download state while an operation is in progress.",
			"Cannot clear saved download state while an operation is in progress." ) ) {
			return;
		}
		if( !await this.RunWithLockAsync( this._dialogs, "Clear Saved Download", this.ClearStoredDownloadAsync ) ) {
			return;
		}
		await this.RefreshDownloadCheckpointAsync();
		this._session?.LogInfo( ProfileStatusCategory.Settings, "Cleared saved download resume state." );
		await this._dialogs.ShowMessageAsync( "Saved download state cleared" );
	}

	[RelayCommand( CanExecute = nameof( CanMutate ) )]
	private async Task ClearLogsAsync()
	{
		if( !await this.EnsureIdleAsync(
			"Clear Status Logs",
			"Could not clear status logs while an operation is in progress.",
			"Cannot clear logs while an operation is in progress." ) ) {
			return;
		}
		this._statusLog.ClearLogs();
		this._session?.LogInfo( ProfileStatusCategory.Settings, "Cleared Status Log history." );
		await this._dialogs.ShowMessageAsync( "Status logs cleared" );
	}

	private async Task<bool> EnsureIdleAsync( string actionName, string logMessage, string? dialogMessage = null )
	{
		if( !this.IsOperationActive ) {
			return true;
		}
		string msg = this.LockGate.Lock is { IsLocked: true } opLock ? opLock.FormatBusyMessage( actionName ) : ( dialogMessage ?? logMessage );
		this._session?.LogWarning( ProfileStatusCategory.Settings, this.LockGate.Lock is { IsLocked: true } ? msg : logMessage );
		await this._dialogs.ShowMessageAsync( msg, "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
		return false;
	}

	private Task RefreshDownloadCheckpointAsync()
	{
		this._statusLog.RefreshResumableDownloadState();
		return this.RefreshSavedDownloadStateAsync();
	}

	private async Task ClearStoredDownloadAsync()
	{
		if( this._workflow is not null ) {
			_ = await this._workflow.ClearResumableDownloadAsync().ConfigureAwait( false );
		}
	}

	private void ScheduleRefreshSavedDownloadState()
	{
		Task refreshTask = this.RefreshSavedDownloadStateAsync();
		if( refreshTask.IsCompleted ) {
			if( refreshTask.IsFaulted && refreshTask.Exception is { } ex ) {
				HackLogger.Warn( "StatusSettings", $"Could not inspect saved download checkpoint: {ex.GetBaseException().Message}", ex.GetBaseException() );
			}
			return;
		}
		_ = refreshTask.ContinueWith(
			static t => {
				if( t.Exception is { } ex ) {
					HackLogger.Warn( "StatusSettings", $"Could not inspect saved download checkpoint: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			},
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default );
	}

	private async Task RefreshSavedDownloadStateAsync()
	{
		long version = Interlocked.Increment( ref this._refreshVersion );
		CancellationTokenSource cts = CtsHelper.Replace( ref this._refreshCts );
		CancellationToken token = cts.Token;
		try {
			PdmResult<DownloadResumeDto?> result = this._reads is not null
				? await this._reads.GetResumableDownloadAsync( token ).ConfigureAwait( false )
				: PdmResult<DownloadResumeDto?>.Success( null );
			if( token.IsCancellationRequested || version != Volatile.Read( ref this._refreshVersion ) ) {
				return;
			}
			DownloadResumeDto? saved = result.IsSuccess ? result.Value : null;
			bool hasSaved = saved is { IsValid: true };
			string summary = hasSaved
				? ( !string.IsNullOrWhiteSpace( saved!.Summary )
					? saved.Summary!
					: $"{saved.OperationName}: {saved.RemainingVersionIds.Count} file(s) remaining" )
				: "No unfinished download checkpoint is currently saved.";
			UiDispatcher.RunOrPost( () => {
				if( !this.LockGate.IsAttached
					|| token.IsCancellationRequested
					|| version != Volatile.Read( ref this._refreshVersion ) ) {
					return;
				}
				this.HasSavedDownload = hasSaved;
				this.SavedDownloadStatusText = summary;
			} );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusSettings", $"Could not inspect saved download checkpoint: {ex.Message}", ex );
		}
	}
}