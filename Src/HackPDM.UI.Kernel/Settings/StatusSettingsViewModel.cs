using System;
using System.ComponentModel;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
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

	public StatusSettingsViewModel(
		StatusDialogViewModel statusLog,
		IDialogService dialogs,
		LoginSession? session = null,
		IPdmWorkflowService? workflow = null,
		IPdmReadClient? reads = null,
		IPdmOperationLock? operationLock = null )
		: base( operationLock ?? workflow?.OperationLock )
	{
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

	private bool IsOperationActive => _statusLog.IsInProcess || IsOperationLocked;
	private bool CanMutate() => !IsOperationActive;
	private bool CanClearSavedDownload() => HasSavedDownload && !IsOperationActive;

	protected override void OnAttached()
	{
		_statusLog.PropertyChanged += OnStatusLogPropertyChanged;
		NotifyOperationCommands();
		_ = RefreshSavedDownloadStateAsync();
	}

	protected override void OnDetached() => _statusLog.PropertyChanged -= OnStatusLogPropertyChanged;

	protected override void OnOperationLockChanged()
	{
		NotifyOperationCommands();
		if( !IsOperationActive )
			_ = RefreshSavedDownloadStateAsync();
	}

	private void NotifyOperationCommands()
	{
		ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		ClearLogsCommand.NotifyCanExecuteChanged();
		SubmitCommand.NotifyCanExecuteChanged();
	}

	private void OnStatusLogPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is not ( null or "" or nameof( StatusDialogViewModel.IsInProcess ) or nameof( StatusDialogViewModel.HasResumableDownload ) ) )
			return;
		UiDispatcher.RunOrPost( () => {
			if( !LockGate.IsAttached )
				return;
			NotifyOperationCommands();
			if( !_statusLog.IsInProcess )
				_ = RefreshSavedDownloadStateAsync();
		} );
	}

	[RelayCommand( CanExecute = nameof( CanMutate ) )]
	private async Task SubmitAsync()
	{
		if( !await EnsureIdleAsync( "Save Status Settings", "Cannot change status settings while an operation is in progress." ) )
			return;
		if( !int.TryParse( HistoryLengthText, out int historyLength ) || historyLength < MinHistoryLength || historyLength > MaxHistoryLength ) {
			_session?.LogError(
				ProfileStatusCategory.Settings,
				$"Invalid Status History Length '{HistoryLengthText}': must be between 10 and 1,000,000." );
			await _dialogs.ShowMessageAsync( "History Length must be a whole number between 10 and 1,000,000." );
			return;
		}
		bool autoClose = AutoClose;
		bool persist = PersistDownloadResume;
		bool saved = await this.RunWithLockAsync( this._dialogs, "Save Status Settings", async () =>
		{
			this._statusLog.AutoClose = autoClose;
			await Task.Run( () =>
			{
				this._statusLog.SetHistoryLength( historyLength );
				HackDefaults.Instance.PersistDownloadResume = persist;
			} );
			if( !persist )
				await this.ClearStoredDownloadAsync();
		} );
		if( !saved )
			return;

		if( !persist )
			await RefreshDownloadCheckpointAsync();
		_session?.LogInfo(
			ProfileStatusCategory.Settings,
			$"Saved Status settings (history length: {historyLength}, auto-close: {( autoClose ? "on" : "off" )}, persist download resume: {( persist ? "on" : "off" )})." );
		await _dialogs.ShowMessageAsync( "Status settings saved" );
	}

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private async Task ClearSavedDownloadAsync()
	{
		if( !await EnsureIdleAsync(
			"Clear Saved Download",
			"Could not clear saved download state while an operation is in progress.",
			"Cannot clear saved download state while an operation is in progress." ) )
			return;
		if( !await this.RunWithLockAsync( this._dialogs, "Clear Saved Download", this.ClearStoredDownloadAsync ) )
			return;
		await RefreshDownloadCheckpointAsync();
		_session?.LogInfo( ProfileStatusCategory.Settings, "Cleared saved download resume state." );
		await _dialogs.ShowMessageAsync( "Saved download state cleared" );
	}

	[RelayCommand( CanExecute = nameof( CanMutate ) )]
	private async Task ClearLogsAsync()
	{
		if( !await EnsureIdleAsync(
			"Clear Status Logs",
			"Could not clear status logs while an operation is in progress.",
			"Cannot clear logs while an operation is in progress." ) )
			return;
		_statusLog.ClearLogs();
		_session?.LogInfo( ProfileStatusCategory.Settings, "Cleared Status Log history." );
		await _dialogs.ShowMessageAsync( "Status logs cleared" );
	}

	private async Task<bool> EnsureIdleAsync( string actionName, string logMessage, string? dialogMessage = null )
	{
		if( !IsOperationActive )
			return true;
		string msg = LockGate.Lock is { IsLocked: true } opLock ? opLock.FormatBusyMessage( actionName ) : ( dialogMessage ?? logMessage );
		_session?.LogWarning( ProfileStatusCategory.Settings, LockGate.Lock is { IsLocked: true } ? msg : logMessage );
		await _dialogs.ShowMessageAsync( msg, "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
		return false;
	}

	private Task RefreshDownloadCheckpointAsync()
	{
		_statusLog.RefreshResumableDownloadState();
		return RefreshSavedDownloadStateAsync();
	}

	private async Task ClearStoredDownloadAsync()
	{
		if( this._workflow is not null )
			_ = await this._workflow.ClearResumableDownloadAsync().ConfigureAwait( false );
	}

	private async Task RefreshSavedDownloadStateAsync()
	{
		try {
			PdmResult<DownloadResumeDto?> result = this._reads is not null
				? await this._reads.GetResumableDownloadAsync().ConfigureAwait( false )
				: PdmResult<DownloadResumeDto?>.Success( null );
			DownloadResumeDto? saved = result.IsSuccess ? result.Value : null;
			bool hasSaved = saved is { IsValid: true };
			string summary = hasSaved
				? ( !string.IsNullOrWhiteSpace( saved!.Summary )
					? saved.Summary!
					: $"{saved.OperationName}: {saved.RemainingVersionIds.Count} file(s) remaining" )
				: "No unfinished download checkpoint is currently saved.";
			UiDispatcher.RunOrPost( () => {
				this.HasSavedDownload = hasSaved;
				this.SavedDownloadStatusText = summary;
			} );
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusSettings", $"Could not inspect saved download checkpoint: {ex.Message}", ex );
		}
	}
}