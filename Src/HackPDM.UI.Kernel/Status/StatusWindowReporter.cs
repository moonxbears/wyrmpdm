using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

namespace HackPDM.Status;

/// <summary>Reports PDM operation logs, progress, and cancellation to <see cref="StatusDialogViewModel"/>.</summary>
public sealed class StatusWindowReporter( IDialogService dialogs, IDockablePanelService panels, Func<StatusDialogViewModel?> status ) : IOperationReporter, IOperationReporterEvents
{
	private readonly Lock _gate = new();
	private readonly List<OperationState> _activeOps = [];
	private readonly AsyncLocal<OperationState?> _currentOp = new();
	private readonly AsyncLocal<OperationScope?> _currentScope = new();
	private long _nextToken;

	/// <summary>Tracks per-operation cancellation and error state across nested or multi-stage PDM workflows.</summary>
	public sealed class OperationScope : IOperationTrackingScope
	{
		private const int FlagError = 1;
		private const int FlagCancelled = 2;
		private const int FlagCompletionDialog = 4;
		private const int FlagCancelDialog = 8;
		private const int FlagDisposed = 16;

		private readonly AsyncLocal<OperationScope?> _slot;
		private readonly OperationScope? _previous;
		private readonly Func<StatusDialogViewModel?> _status;
		private int _flags;

		internal OperationScope( AsyncLocal<OperationScope?> slot, Func<StatusDialogViewModel?> status )
		{
			this._slot = slot;
			this._status = status;
			this._previous = slot.Value;
			slot.Value = this;
			status()?.BeginOuterScope();
		}

		public bool HasErrors => ( Volatile.Read( ref this._flags ) & FlagError ) != 0;
		public bool WasCancelled => ( Volatile.Read( ref this._flags ) & FlagCancelled ) != 0;
		public bool CompletedWithoutErrors => !this.WasCancelled && !this.HasErrors;

		internal void RecordError()
		{
			Interlocked.Or( ref this._flags, FlagError );
		}

		internal void RecordCancelled()
		{
			Interlocked.Or( ref this._flags, FlagCancelled );
		}

		internal bool TryClaimCompletionDialog()
		{
			return this.TrySetFlag( FlagCompletionDialog );
		}

		internal bool TryClaimCancelDialog()
		{
			return this.TrySetFlag( FlagCancelDialog );
		}

		public void Dispose()
		{
			if( !this.TrySetFlag( FlagDisposed ) ) {
				return;
			}
			this._slot.Value = this._previous;
			this._status()?.EndOuterScope( this.WasCancelled, this.HasErrors );
		}

		private bool TrySetFlag( int bit )
		{
			return ( Interlocked.Or( ref this._flags, bit ) & bit ) == 0;
		}
	}

	private sealed class OperationState( long token, OperationScope? scope, OperationPauseController? pause )
	{
		public readonly long Token = token;
		public readonly OperationScope? Scope = scope;
		public readonly OperationPauseController? Pause = pause;
		public readonly CancellationTokenSource Cts = new();
		public Action<OperationPauseState>? PauseHandler;
		public CancellationTokenRegistration CancelRegistration;
		public bool HasCompleted;
		public bool WasCancelled;
		public bool IsActive => !this.HasCompleted && !this.WasCancelled;
	}

	public event Action<StatusMessage, string>? Logged;

	public OperationScope BeginTrackingScope()
	{
		return new OperationScope( this._currentScope, status );
	}

	IOperationTrackingScope IOperationReporterEvents.BeginTrackingScope()
	{
		return this.BeginTrackingScope();
	}

	public OperationPauseController? PauseController => this._currentOp.Value?.Pause;

	private long? CurrentOpToken => this._currentOp.Value?.Token;

	public void Log( StatusMessage statusMessage, string message )
	{
		try {
			this.Logged?.Invoke( statusMessage, message );
		} catch( Exception ex ) {
			HackLogger.Debug( "StatusReporter", $"Status log subscriber threw: {ex.Message}", ex );
		}
		if( statusMessage == StatusMessage.ERROR ) {
			( this._currentOp.Value?.Scope ?? this._currentScope.Value )?.RecordError();
		}
		status()?.AddLog( new BasicStatusMessage { Status = statusMessage, Message = message } );
	}

	public void ShowWindow()
	{
		panels.Show( DockPanelId.Status );
	}

	public CancellationTokenSource BeginOperation()
	{
		return this.BeginOperation( canPause: false );
	}

	public CancellationTokenSource BeginOperation( bool canPause )
	{
		OperationPauseController? pause = canPause ? new OperationPauseController() : null;
		OperationState op;
		lock( this._gate ) {
			long token = ++this._nextToken;
			op = new OperationState( token, this._currentScope.Value, pause );
			if( pause is not null ) {
				op.PauseHandler = state => status()?.SetPauseState( canPause: true, state, token );
				pause.StateChanged += op.PauseHandler;
			}
			op.CancelRegistration = op.Cts.Token.Register( static s => {
				(StatusWindowReporter reporter, OperationState operation) = ( (StatusWindowReporter, OperationState) )s!;
				reporter.OnOperationCancelled( operation );
			}, (this, op) );
			this._activeOps.Add( op );
		}
		this._currentOp.Value = op;
		StatusDialogViewModel? vm = status();
		vm?.SetInProcess( true, op.Token );
		SyncPauseState( vm, op );
		return op.Cts;
	}

	public void TogglePause()
	{
		foreach( OperationState op in this.SnapshotOps( static o => o.IsActive && o.Pause is not null ) ) {
			op.Pause!.TogglePause();
		}
	}

	public void Cancel()
	{
		this.CancelCore();
	}

	public void CancelSilent()
	{
		this.CancelCore();
	}

	public void SetTotal( int total )
	{
		status()?.ResetProgress( total, this.CurrentOpToken );
	}

	public void Advance( int processed, int skipped = 0 )
	{
		status()?.Advance( processed, skipped, this.CurrentOpToken );
	}

	public void SetProcessed( int processed )
	{
		status()?.SetProcessed( processed, this.CurrentOpToken );
	}

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
	{
		status()?.RestoreProgress( total, processed, skipped, downloadedBytes, this.CurrentOpToken );
	}

	public void AddDownloadedBytes( long bytes )
	{
		status()?.AddDownloadedBytes( bytes, this.CurrentOpToken );
	}

	public void AddUploadedBytes( long bytes )
	{
		status()?.AddUploadedBytes( bytes, this.CurrentOpToken );
	}

	public void BeginDownloadTransfer()
	{
		status()?.BeginDownloadTransfer( this.CurrentOpToken );
	}

	public void EndDownloadTransfer()
	{
		status()?.EndDownloadTransfer( this.CurrentOpToken );
	}

	public void BeginUploadTransfer()
	{
		status()?.BeginUploadTransfer( this.CurrentOpToken );
	}

	public void EndUploadTransfer()
	{
		status()?.EndUploadTransfer( this.CurrentOpToken );
	}

	public void Complete()
	{
		OperationState? op = this._currentOp.Value;
		OperationState? nextActiveOp;
		bool wasCancelled;
		bool hasErrors;
		CancellationTokenRegistration registration;
		lock( this._gate ) {
			op ??= this._activeOps.Count > 0 ? this._activeOps[ ^1 ] : null;
			if( op is null || op.HasCompleted ) {
				return;
			}

			op.HasCompleted = true;
			if( op.Cts.IsCancellationRequested && !op.WasCancelled ) {
				MarkCancelledLocked( op );
			}
			wasCancelled = op.WasCancelled || ( op.Scope?.WasCancelled ?? false );
			hasErrors = op.Scope?.HasErrors ?? false;
			registration = op.CancelRegistration;
			op.CancelRegistration = default;
			this._activeOps.Remove( op );
			nextActiveOp = this.FindLatestActiveOpLocked();
		}

		if( ReferenceEquals( this._currentOp.Value, op ) ) {
			this._currentOp.Value = null;
		}
		CleanupPause( op );
		registration.Dispose();
		op.Cts.Dispose();

		StatusDialogViewModel? vm = status();
		vm?.CompleteProgress( op.Token, wasCancelled, hasErrors );
		if( nextActiveOp is not null ) {
			SyncPauseState( vm, nextActiveOp );
		}
	}

	public Task NotifyAsync( string message, string caption = "Status" )
	{
		OperationState? op = this._currentOp.Value;
		OperationScope? scope = op?.Scope ?? this._currentScope.Value;
		if( message.StartsWith( "Cancelled", StringComparison.OrdinalIgnoreCase ) ) {
			if( op is not null ) {
				op.WasCancelled = true;
			}
			scope?.RecordCancelled();
			status()?.RecordCancelled( op?.Token );
			if( scope is not null && !scope.TryClaimCancelDialog() ) {
				return Task.CompletedTask;
			}
		} else if( message.StartsWith( "Download failed", StringComparison.OrdinalIgnoreCase )
			  || message.StartsWith( "Commit failed", StringComparison.OrdinalIgnoreCase ) ) {
			scope?.RecordError();
		} else if( message.StartsWith( "Completed!", StringComparison.OrdinalIgnoreCase )
			  && scope is not null
			  && !scope.TryClaimCompletionDialog() ) {
			return Task.CompletedTask;
		}
		return dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.OK );
	}

	private void CancelCore()
	{
		foreach( OperationState op in this.SnapshotOps( static o => !o.HasCompleted && !o.Cts.IsCancellationRequested ) ) {
			CleanupPause( op );
			try {
				op.Cts.Cancel();
			} catch( ObjectDisposedException ) {
			}
		}
	}

	private List<OperationState> SnapshotOps( Func<OperationState, bool> predicate )
	{
		List<OperationState> matches = [];
		lock( this._gate ) {
			foreach( OperationState op in this._activeOps ) {
				if( predicate( op ) ) {
					matches.Add( op );
				}
			}
		}
		return matches;
	}

	private void OnOperationCancelled( OperationState op )
	{
		OperationState? nextActiveOp;
		lock( this._gate ) {
			if( !op.IsActive ) {
				return;
			}
			MarkCancelledLocked( op );
			nextActiveOp = this.FindLatestActiveOpLocked();
		}

		this.Log( StatusMessage.WARNING, "Operation cancelled" );
		status()?.RecordCancelled( op.Token );
		UiDispatcher.RunOrPost( () => {
			if( status() is not { } vm ) {
				return;
			}
			vm.TryClearInProcess( op.Token );
			if( nextActiveOp is not null ) {
				SyncPauseState( vm, nextActiveOp );
			}
		} );
	}

	private static void MarkCancelledLocked( OperationState op )
	{
		op.WasCancelled = true;
		op.Scope?.RecordCancelled();
	}

	private OperationState? FindLatestActiveOpLocked()
	{
		for( int i = this._activeOps.Count - 1; i >= 0; i-- ) {
			if( this._activeOps[ i ].IsActive ) {
				return this._activeOps[ i ];
			}
		}
		return null;
	}

	private static void CleanupPause( OperationState op )
	{
		if( op.Pause is not { } pause ) {
			return;
		}
		if( op.PauseHandler is { } handler ) {
			pause.StateChanged -= handler;
			op.PauseHandler = null;
		}
		pause.ResetForCompletion();
	}

	private static void SyncPauseState( StatusDialogViewModel? vm, OperationState op )
	{
		vm?.SetPauseState( op.Pause is not null, op.Pause?.State ?? OperationPauseState.None, op.Token );
	}
}