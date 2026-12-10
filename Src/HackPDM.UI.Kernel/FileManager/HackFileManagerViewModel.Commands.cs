using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.Status;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private static int[] RemoteIds( IEnumerable<EntryRow> rows )
		=> RemoteIds( rows.Select( static r => r.Id ) );

	private static void NotifyAll( params IRelayCommand[] commands )
	{
		for( int i = 0; i < commands.Length; i++ )
			commands[ i ].NotifyCanExecuteChanged();
	}

	private void NotifyDirectoryCommandsChanged() => NotifyAll(
		GetLatestDirectoryCommand, GetLatestDirectoryTopCommand, CheckoutDirectoryCommand,
		UndoCheckoutDirectoryCommand, LogicalDeleteDirectoryCommand, RestoreDirectoryCommand,
		RestoreDirectoryRecursiveCommand, CommitDirectoryCommand, OpenDirectoryCommand, LocalDeleteDirectoryCommand );

	private void NotifySelectionCommandsChanged() => NotifyAll(
		GetLatestSelectedCommand, ForceGetLatestCommand, CheckoutSelectedCommand, UndoCheckoutSelectedCommand,
		ForceUndoOtherMachineCommand, LogicalDeleteSelectedCommand, RestoreSelectedCommand,
		CommitSelectedCommand, OpenSelectedCommand, OpenSelectedLatestRemoteCommand, OpenSelectedLatestLocalCommand,
		CopySelectedRelativePathCommand, CopySelectedAbsolutePathCommand,
		OpenSelectedFoldersCommand, LocalDeleteSelectedCommand, PermanentDeleteSelectedCommand, UploadPreviewImageCommand );

	private void NotifyDownloadCommandsChanged() => NotifyAll( ResumeSavedDownloadCommand, ClearSavedDownloadCommand );

	private void NotifyBusyCommandsChanged()
	{
		NotifyDirectoryCommandsChanged();
		NotifySelectionCommandsChanged();
		NotifyDownloadCommandsChanged();
		NotifyAll(
			DownloadHistoryCommand, DownloadHistoryToTempCommand, DownloadHistoryOverwriteCommand,
			OpenHistoryFromTempCommand, OpenHistoryOverwriteCommand, MoveHistoryToTempCommand,
			MoveHistoryToWorkingCommand, DownloadHistoryWithDependenciesCommand );
	}

	private bool CanRunRemoteDirectoryOp() => ActionRules.CanRunRemoteDirectoryOp( SelectedDirectory, IsOperationBusy );
	private bool CanRunLocalDirectoryOp() => ActionRules.CanCommitDirectory( SelectedDirectory, IsOperationBusy );
	private bool CanRunRemoteSelectionOp() => ActionRules.CanGetLatestSelected( SelectedEntries, IsOperationBusy );
	private bool CanForceGetLatest() => ActionRules.CanForceGetLatest( SelectedEntries, IsOperationBusy );
	private bool CanRunLocalSelectionOp() => ActionRules.CanOpenSelectedLatestLocal( SelectedEntries, IsOperationBusy );
	private bool CanCheckoutSelected() => ActionRules.CanCheckoutSelected( SelectedEntries, IsOperationBusy );
	private bool CanUndoCheckoutSelected()
		=> ActionRules.CanUndoCheckoutSelected( SelectedEntries, _session.Current.UserId, IsOperationBusy, _session.Current.NodeId );
	private bool CanForceUndoOtherMachine()
		=> ActionRules.CanForceUndoOtherMachine( SelectedEntries, _session.Current.UserId, _session.Current.NodeId, IsOperationBusy );
	private bool CanCommitSelected()
		=> ActionRules.CanCommitSelected( SelectedEntries, IsOperationBusy, _session.Current.UserId, _session.Current.NodeId );
	private bool CanLogicalDeleteSelected() => ActionRules.CanLogicalDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanRestoreSelected() => ActionRules.CanRestoreSelected( SelectedEntries, IsOperationBusy );
	private bool CanPermanentDeleteSelected()
		=> ActionRules.CanPermanentDeleteSelected( SelectedEntries, IsOperationBusy, IsCurrentUserPdmAdmin );
	private bool CanOpenSelected() => ActionRules.CanOpenSelected( SelectedEntries, IsOperationBusy );
	private bool CanCopySelectedRelativePath() => ActionRules.CanCopySelectedRelativePath( SelectedEntries, LastSelectedNodePath );
	private bool CanCopySelectedAbsolutePath() => ActionRules.CanCopySelectedAbsolutePath( SelectedEntries, LastSelectedNodePath );
	public bool CanCopySelectedPath => CanCopySelectedRelativePath() || CanCopySelectedAbsolutePath();

	internal void RefreshCopyPathCommandState()
	{
		OnPropertyChanged( nameof( CanCopySelectedPath ) );
		NotifyAll( CopySelectedRelativePathCommand, CopySelectedAbsolutePathCommand );
	}
	private bool CanLocalDeleteSelected() => ActionRules.CanLocalDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanUploadPreview() => ActionRules.CanUploadPreview( SelectedEntries, SelectedHistory?.Version, IsOperationBusy );
	private bool CanUseSavedDownload() => ActionRules.CanResumeSavedDownload( HasResumableDownload, IsOperationBusy );
	private bool CanRunHistoryAction() => ActionRules.CanRunHistoryAction( IsOperationBusy );

	private async Task<bool> RunSerializedOperationAsync( string operationName, Func<Task> work )
		=> !IsDisposed && await RunWithLockAsync( operationName, () => {
			SyncOperationLockState();
			return work();
		} );

	private void RefreshOrMarkStale( FileManagerRefresh scope )
	{
		if( scope == FileManagerRefresh.None )
			return;
		if( !IsDisposed )
			RequestRefresh( scope );
		else
			_state.MarkStale( scope );
	}

	private async Task<bool> RunTrackedSerializedAsync(
		string operationName,
		Func<CancellationToken, Task> work,
		bool suspendWatcher = false,
		FileManagerRefresh refresh = FileManagerRefresh.None,
		string? successMessage = null,
		Func<bool, bool, (string Message, string? Caption, MessageBoxIcon Icon)?>? buildOutcome = null )
	{
		if( IsDisposed )
			return false;
		bool cancelled = false;
		bool hasErrors = false;
		(string Message, string? Caption, MessageBoxIcon Icon)? errorDialog = null;

		bool ran = await RunSerializedOperationAsync( operationName, async () =>
		{
			using StatusWindowReporter.OperationScope? scope = ( Reporter as StatusWindowReporter )?.BeginTrackingScope();
			Reporter.ShowWindow();
			try
			{
				using( suspendWatcher ? _localFiles.Suspend() : null )
					await work( CancellationToken.None );
				RefreshOrMarkStale( refresh );
			}
			catch( PdmOperationInProgressException ex )
			{
				HackLogger.Info( "Operation", ex.Message );
				Reporter.Log( StatusMessage.INFO, ex.Message );
				errorDialog = (ex.Message, "Operation In Progress", MessageBoxIcon.Information);
			}
			catch( OperationCanceledException )
			{
				HackLogger.Info( "Operation", "Cancelled." );
				Reporter.Log( StatusMessage.INFO, "Operation: cancelled." );
			}
			catch( ObjectDisposedException ) when( IsDisposed ) { }
			catch( Exception ex )
			{
				HackLogger.Error( "Operation", $"Operation failed: {ex.Message}", ex );
				Reporter.Log( StatusMessage.ERROR, $"Operation failed: {ex.Message}" );
				errorDialog = ($"Operation failed: {ex.Message}", "Error", MessageBoxIcon.Error);
			}
			cancelled = scope?.WasCancelled ?? false;
			hasErrors = scope?.HasErrors ?? false;
		} );
		if( !ran )
			return false;

		(string Message, string? Caption, MessageBoxIcon Icon)? outcome = errorDialog
			?? ( buildOutcome is not null
				? buildOutcome( cancelled, hasErrors )
				: ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty ) is { Length: > 0 } msg
					? (msg, "Status", MessageBoxIcon.Information)
					: null );
		if( outcome is { } dialog )
			await ShowSafelyAsync( dialog.Message, dialog.Caption, dialog.Icon );
		return errorDialog is null && !cancelled && !hasErrors;
	}

	private Task GuardUnlockedAsync( string actionName, string lockName, Func<Task> body )
		=> GuardAsync( actionName, async () => {
			if( await EnsureNotLockedAsync( lockName ) )
				await body();
		} );

	private async Task<TPlan?> PlanOrShowErrorAsync<TPlan>( Task<PdmResult<TPlan>> planTask )
	{
		PdmResult<TPlan> res = await planTask;
		if( res.IsSuccess && res.Value is { } plan )
			return plan;
		if( res.Error is { } err && err.Code != PdmErrorCode.Cancelled )
			await Dialogs.ShowErrorAsync( err );
		return default;
	}

	private async Task<PdmResult<TOutcome>?> RunWorkflowExecuteAsync<TOutcome>(
		string operationName,
		Func<CancellationToken, Task<PdmResult<TOutcome>>> execute,
		bool suspendWatcher = true,
		FileManagerRefresh refresh = FileManagerRefresh.All,
		string? successMessage = null,
		Func<bool, bool, PdmResult<TOutcome>?, (string Message, string? Caption, MessageBoxIcon Icon)?>? buildOutcome = null )
	{
		PdmResult<TOutcome>? result = null;
		await RunTrackedSerializedAsync(
			operationName,
			async token => {
				PdmResult<TOutcome> res = await execute( token );
				result = res;
				if( !res.IsSuccess && res.Error is { } err ) {
					if( err.Code == PdmErrorCode.Cancelled )
						throw new OperationCanceledException( err.Message );
					if( err.Code == PdmErrorCode.OperationInProgress )
						throw new PdmOperationInProgressException( err.Message );
					Reporter.Log( StatusMessage.ERROR, err.Message );
				}
			},
			suspendWatcher: suspendWatcher,
			refresh: refresh,
			successMessage: successMessage,
			buildOutcome: ( cancelled, hasErrors ) => {
				if( buildOutcome is not null )
					return buildOutcome( cancelled, hasErrors, result );
				if( result is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled )
					return (err.Message, "Error", MessageBoxIcon.Error);
				return ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty ) is { Length: > 0 } msg
					? (msg, "Status", MessageBoxIcon.Information)
					: null;
			} );
		return result;
	}

	private async Task CommitPathsWithPlanAsync( IReadOnlyList<string> localPaths, FileManagerRefresh refreshScope )
	{
		if( localPaths.Count == 0 || !await EnsureNotLockedAsync( "Commit" ) )
			return;
		CommitPlanDto? plan = await PlanOrShowErrorAsync(
			_workflow.PlanCommitAsync( new PlanCommitRequest( LocalPaths: localPaths ), ct: _pageCancellation.Token ) );
		if( plan is null )
			return;

		bool skipBroken = false;
		if( plan.BrokenDependencies.Count > 0 ) {
			string preview = string.Join( Environment.NewLine, plan.BrokenDependencies.Take( 6 ) );
			string suffix = plan.BrokenDependencies.Count > 6
				? $"{Environment.NewLine}…and {plan.BrokenDependencies.Count - 6} more"
				: string.Empty;
			skipBroken = await Dialogs.ConfirmAsync(
				$"{plan.BrokenDependencies.Count} broken SolidWorks dependency reference(s) were found:\n{preview}{suffix}\n\n"
				+ "Skip broken dependencies and commit the remaining files?",
				"Broken Dependencies Found",
				MessageBoxIcon.Warning );
			if( !skipBroken )
				return;
		}
		if( plan.LocalPaths.Count == 0 )
			return;

		await RunWorkflowExecuteAsync(
			"Commit",
			token => _workflow.ExecuteCommitAsync(
				new ExecuteCommitCommand(
					LocalPaths: localPaths,
					SkipBrokenDependencies: skipBroken,
					ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: refreshScope );
	}

	private async Task<DirectoryRef?> TryGetRemoteDirectoryAsync()
	{
		if( SelectedDirectory is { DirectoryId: > 0 } dir )
			return dir;
		await Dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
		return null;
	}

	private async Task<(DirectoryRef Dir, IReadOnlyList<int> EntryIds)?> TryGetRemoteDirectoryEntryIdsAsync( string operationName )
	{
		if( !await this.EnsureNotLockedAsync( operationName ) || await this.TryGetRemoteDirectoryAsync() is not { } dir )
			return null;
		PdmResult<IReadOnlyList<int>> entryIdsResult = await this._reads.GetDirectoryEntryIdsAsync(
			new DirectoryEntryIdsQuery( dir.DirectoryId, Recursive: true ),
			this._pageCancellation.Token );
		if( !entryIdsResult.IsSuccess ) {
			if( entryIdsResult.Error is { } err && err.Code != PdmErrorCode.Cancelled )
				await this.Dialogs.ShowErrorAsync( err );
			return null;
		}
		IReadOnlyList<int> entryIds = entryIdsResult.Value ?? [];
		if( entryIds.Count == 0 ) {
			await this.Dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return null;
		}
		return (dir, entryIds);
	}

	private async Task ConfirmLogicalDeleteAsync( IReadOnlyList<int> ids, PromptSpec prompt )
	{
		ConfirmWithOptionResult confirm = await Dialogs.ConfirmWithOptionAsync(
			prompt.Message,
			prompt.Caption,
			ActionRules.DeleteUnmodifiedLocalFilesOptionLabel,
			defaultOptionChecked: false,
			icon: MessageBoxIcon.Warning );
		if( !confirm.Confirmed )
			return;

		DeletePlanDto? plan = await PlanOrShowErrorAsync(
			_workflow.PlanLogicalDeleteAsync(
				new PlanLogicalDeleteRequest( ids, DeleteUnmodifiedLocalFiles: confirm.OptionChecked ),
				_pageCancellation.Token ) );
		if( plan is null )
			return;

		await RunWorkflowExecuteAsync(
			"Logical Delete",
			token => _workflow.ExecuteLogicalDeleteAsync(
				new ExecuteLogicalDeleteCommand(
					ids,
					ExpectedPlanDigest: plan.PlanDigest,
					DeleteUnmodifiedLocalFiles: confirm.OptionChecked ),
				ct: token ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.All,
			successMessage: "Completed!" );
	}

	private async Task ExecuteCheckoutAsync(
		IReadOnlyList<int> ids,
		bool checkout,
		FileManagerRefresh refreshScope,
		bool forceOtherMachine = false )
	{
		CheckoutDecisionFlow flow = new( _workflow, Dialogs );
		CheckoutExecutionChoice? choice = checkout
			? await flow.ResolveCheckoutAsync( ids, _pageCancellation.Token )
			: await flow.ResolveUnCheckoutAsync( ids, forceOtherMachine, _pageCancellation.Token );
		if( choice is null )
			return;

		if( checkout ) {
			await RunWorkflowExecuteAsync(
				"Checkout",
				ct => _workflow.ExecuteCheckoutAsync(
					new ExecuteCheckoutCommand(
						EntryIds: ids,
						DownloadLatestFirst: true,
						IncludeDependencies: choice.IncludeDependencies,
						ExpectedPlanDigest: choice.ExpectedPlanDigest ),
					ct: ct ),
				suspendWatcher: true,
				refresh: refreshScope );
		} else {
			await RunWorkflowExecuteAsync(
				forceOtherMachine ? "Force Undo Checkout" : "Undo Checkout",
				ct => _workflow.ExecuteUnCheckoutAsync(
					new ExecuteUnCheckoutCommand(
						EntryIds: ids,
						IncludeDependencies: choice.IncludeDependencies,
						RevertLocalChanges: choice.RevertLocalChanges,
						ExpectedPlanDigest: choice.ExpectedPlanDigest,
						ForceOtherMachine: choice.ForceOtherMachine ),
					ct: ct ),
				suspendWatcher: true,
				refresh: refreshScope );
		}
	}

	private async Task RunGetLatestOnDirectoryAsync( bool withSubdirectories )
	{
		if( !await EnsureNotLockedAsync( "Get Latest" ) || await TryGetRemoteDirectoryAsync() is not { } dir )
			return;
		GetLatestPlanDto? plan = await PlanOrShowErrorAsync(
			_workflow.PlanGetLatestAsync(
				new PlanGetLatestRequest( DirectoryId: dir.DirectoryId, Recursive: withSubdirectories, OverwriteLocalModified: false ),
				_pageCancellation.Token ) );
		if( plan is null )
			return;
		if( plan.TargetEntryIds.Count == 0 ) {
			await Dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return;
		}
		await RunWorkflowExecuteAsync(
			"Get Latest",
			token => _workflow.ExecuteGetLatestAsync(
				new ExecuteGetLatestCommand(
					DirectoryId: dir.DirectoryId,
					Recursive: withSubdirectories,
					OverwriteLocalModified: false,
					ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.All );
	}

	private Task RunGetLatestSelectedCoreAsync( bool overwriteLocalModified ) => GuardUnlockedAsync(
		overwriteLocalModified ? "Force get latest selected" : "Get latest selected",
		overwriteLocalModified ? "Force Get Latest" : "Get Latest",
		async () => {
			IEnumerable<EntryRow> candidates = overwriteLocalModified
				? SelectedEntries.Where( static e => e.Id is > 0 && e.Status != FileStatus.Dt )
				: SelectedEntries;
			int[] ids = RemoteIds( candidates );
			if( ids.Length == 0 )
				return;

			if( overwriteLocalModified ) {
				PromptSpec prompt = ActionRules.BuildForceGetLatestPrompt( ids.Length );
				if( !await Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
					return;
			}

			GetLatestPlanDto? plan = await PlanOrShowErrorAsync(
				_workflow.PlanGetLatestAsync(
					new PlanGetLatestRequest( EntryIds: ids, OverwriteLocalModified: overwriteLocalModified ),
					_pageCancellation.Token ) );
			if( plan is null )
				return;

			await RunWorkflowExecuteAsync(
				overwriteLocalModified ? "Force Get Latest" : "Get Latest",
				token => _workflow.ExecuteGetLatestAsync(
					new ExecuteGetLatestCommand(
						EntryIds: ids,
						OverwriteLocalModified: overwriteLocalModified,
						ExpectedPlanDigest: plan.PlanDigest ),
					ct: token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.All );
		} );

	private Task CheckoutDirectoryCoreAsync( bool checkout )
		=> GuardAsync( checkout ? "Checkout directory" : "Undo checkout directory", async () => {
			if( await TryGetRemoteDirectoryEntryIdsAsync( checkout ? "Checkout" : "Undo Checkout" ) is { } target )
				await ExecuteCheckoutAsync( target.EntryIds, checkout, FileManagerRefresh.All );
		} );

	private Task CheckoutSelectedCoreAsync( bool checkout ) => GuardUnlockedAsync(
		checkout ? "Checkout selected" : "Undo checkout selected",
		checkout ? "Checkout" : "Undo Checkout",
		async () => {
			int currentUserId = _session.Current.UserId;
			int? currentNodeId = _session.Current.NodeId;
			int[] ids = RemoteIds( SelectedEntries.Where( e => checkout
				? e.Checkout is null
				: e.Checkout is not null
					&& e.Status != FileStatus.Co
					&& !ActionRules.IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId ) ) );
			if( ids.Length > 0 )
				await ExecuteCheckoutAsync( ids, checkout, ActionRules.RefreshScopeForSelectionAction() );
		} );

	private async Task RestoreDirectoryCoreAsync( bool withSubdirectories )
	{
		if( !await EnsureNotLockedAsync( "Restore" ) || await TryGetRemoteDirectoryAsync() is not { } dir )
			return;
		RestorePlanDto? plan = await PlanOrShowErrorAsync(
			_workflow.PlanRestoreDeletedAsync(
				new PlanRestoreRequest( DirectoryId: dir.DirectoryId, Recursive: withSubdirectories ),
				_pageCancellation.Token ) );
		if( plan is null )
			return;

		await RunWorkflowExecuteAsync(
			"Restore",
			token => _workflow.ExecuteRestoreDeletedAsync(
				new ExecuteRestoreCommand(
					DirectoryId: dir.DirectoryId,
					Recursive: withSubdirectories,
					ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.All,
			successMessage: "Completed!" );
	}

	private Task OpenSelectedCoreAsync( EntryOpenMode mode )
		=> GuardUnlockedAsync( "Open", mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open", async () => {
			IReadOnlyList<string> errors = await Task.Run(
				() => _files.OpenEntriesAsync( SelectedEntries, mode, _pageCancellation.Token ),
				_pageCancellation.Token );
			if( errors.Count > 0 )
				await Dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
		} );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryAsync() => RunGetLatestOnDirectoryAsync( withSubdirectories: true );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryTopAsync() => RunGetLatestOnDirectoryAsync( withSubdirectories: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task CheckoutDirectoryAsync() => CheckoutDirectoryCoreAsync( checkout: true );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task UndoCheckoutDirectoryAsync() => CheckoutDirectoryCoreAsync( checkout: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task LogicalDeleteDirectoryAsync() => GuardAsync( "Logical delete directory", async () => {
		if( await TryGetRemoteDirectoryEntryIdsAsync( "Logical Delete" ) is { } target ) {
			PromptSpec prompt = ActionRules.BuildLogicalDeleteDirectoryPrompt( target.Dir.Name, target.EntryIds.Count );
			await ConfirmLogicalDeleteAsync( target.EntryIds, prompt );
		}
	} );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryAsync() => RestoreDirectoryCoreAsync( withSubdirectories: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryRecursiveAsync() => RestoreDirectoryCoreAsync( withSubdirectories: true );

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task CommitDirectoryAsync()
		=> SelectedDirectory is null || SelectedDirectory.IsRemoteOnly || string.IsNullOrWhiteSpace( SelectedLocalDirectory )
			? Task.CompletedTask
			: GuardAsync( "Commit directory", () => CommitPathsWithPlanAsync( [ SelectedLocalDirectory! ], FileManagerRefresh.All ) );

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task OpenDirectoryAsync()
		=> string.IsNullOrWhiteSpace( SelectedLocalDirectory )
			? Task.CompletedTask
			: GuardUnlockedAsync( "Open folder", "Open Directory", () => Task.Run( () => _files.OpenFolder( SelectedLocalDirectory! ) ) );

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task LocalDeleteDirectoryAsync() => GuardUnlockedAsync( "Delete local folder", "Delete Local Directory", async () => {
		string? localDirectory = SelectedLocalDirectory;
		if( SelectedDirectory is null || SelectedDirectory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory )
			|| !PwaPaths.IsInsideDirectory( localDirectory, PwaPaths.Vault, allowRoot: true ) )
			return;
		if( await Task.Run( () => _files.CountFiles( localDirectory ) ) is not int count )
			return;
		bool confirmed = await Dialogs.ConfirmAsync(
			$"Are you sure you want to delete this directory and ({count}) files inside?",
			"Delete Directory",
			MessageBoxIcon.Warning );
		if( !confirmed )
			return;

		bool deleteFailed = false;
		await RunSerializedOperationAsync( "Delete Local Directory", async () => {
			using( _localFiles.Suspend() )
				await Task.Run( () => _files.DeleteDirectory( localDirectory ) );

			if( await Task.Run( () => Directory.Exists( localDirectory ) ) ) {
				Reporter.Log(
					StatusMessage.ERROR,
					$"Could not delete local folder '{localDirectory}'. Some files may be locked or lack permissions." );
				deleteFailed = true;
				RefreshOrMarkStale( FileManagerRefresh.All );
				return;
			}
			if( !IsDisposed )
				await ApplyLocalChangesAsync( [ new( localDirectory, LocalChangeKind.Deleted, IsDirectory: true ) ] );
			else
				_state.MarkStale( FileManagerRefresh.All );
		} );
		if( deleteFailed ) {
			await Dialogs.ShowMessageAsync(
				$"Could not completely delete '{localDirectory}'. One or more files may be open or read-only.",
				"Delete Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
	} );

	[RelayCommand( CanExecute = nameof( CanRunRemoteSelectionOp ) )]
	private Task GetLatestSelectedAsync() => RunGetLatestSelectedCoreAsync( overwriteLocalModified: false );

	[RelayCommand( CanExecute = nameof( CanForceGetLatest ) )]
	private Task ForceGetLatestAsync() => RunGetLatestSelectedCoreAsync( overwriteLocalModified: true );

	[RelayCommand( CanExecute = nameof( CanCheckoutSelected ) )]
	private Task CheckoutSelectedAsync() => CheckoutSelectedCoreAsync( checkout: true );

	[RelayCommand( CanExecute = nameof( CanUndoCheckoutSelected ) )]
	private Task UndoCheckoutSelectedAsync() => CheckoutSelectedCoreAsync( checkout: false );

	[RelayCommand( CanExecute = nameof( CanForceUndoOtherMachine ) )]
	private Task ForceUndoOtherMachineAsync() => GuardUnlockedAsync(
		"Force undo checkout (other machine)",
		"Force Undo Checkout",
		async () => {
			int currentUserId = _session.Current.UserId;
			int? currentNodeId = _session.Current.NodeId;
			EntryRow[] targets = [ .. SelectedEntries.Where( e =>
				ActionRules.IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId ) ) ];
			int[] ids = RemoteIds( targets );
			if( ids.Length == 0 )
				return;

			PromptSpec prompt = ActionRules.BuildForceUndoOtherMachinePrompt( targets );
			if( !await Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
				return;
			await ExecuteCheckoutAsync( ids, checkout: false, ActionRules.RefreshScopeForSelectionAction(), forceOtherMachine: true );
		} );

	[RelayCommand( CanExecute = nameof( CanLogicalDeleteSelected ) )]
	private Task LogicalDeleteSelectedAsync() => GuardUnlockedAsync( "Logical delete selected", "Logical Delete", async () => {
		if( RemoteIds( SelectedEntries.Where( static e => e.Status != FileStatus.Dt ) ) is { Length: > 0 } ids )
			await ConfirmLogicalDeleteAsync( ids, ActionRules.BuildLogicalDeleteSelectedPrompt( ids.Length ) );
	} );

	[RelayCommand( CanExecute = nameof( CanRestoreSelected ) )]
	private Task RestoreSelectedAsync() => GuardUnlockedAsync( "Restore selected", "Restore", async () => {
		int[] ids = RemoteIds( SelectedEntries.Where( static e => e.Status == FileStatus.Dt ) );
		if( ids.Length == 0 )
			return;
		PromptSpec prompt = ActionRules.BuildRestoreSelectedPrompt( ids.Length );
		if( !await Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Question ) )
			return;

		RestorePlanDto? plan = await PlanOrShowErrorAsync(
			_workflow.PlanRestoreDeletedAsync( new PlanRestoreRequest( EntryIds: ids ), _pageCancellation.Token ) );
		if( plan is null )
			return;

		await RunWorkflowExecuteAsync(
			"Restore",
			token => _workflow.ExecuteRestoreDeletedAsync(
				new ExecuteRestoreCommand( EntryIds: ids, ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.All,
			successMessage: "Completed!" );
	} );

	[RelayCommand( CanExecute = nameof( CanCommitSelected ) )]
	private Task CommitSelectedAsync() => GuardAsync( "Commit selected", async () => {
		int currentUserId = _session.Current.UserId;
		int? currentNodeId = _session.Current.NodeId;
		List<string> paths = [];
		foreach( EntryRow entry in SelectedEntries ) {
			if( ActionRules.IsCheckedOutByMeOnOtherNode( entry, currentUserId, currentNodeId )
				|| entry.Status is not ( FileStatus.Lo or FileStatus.Lm or FileStatus.Cm ) )
				continue;
			string? localPath = entry.LocalFile?.FullName
				?? ( entry.ReprType == EntryReprType.Local ? entry.FullName : PwaPaths.ToAbsolute( entry.FullName ) );
			if( !string.IsNullOrWhiteSpace( localPath ) )
				paths.Add( localPath );
		}
		if( paths.Count > 0 )
			await CommitPathsWithPlanAsync( paths, ActionRules.RefreshScopeForSelectionAction() );
	} );

	[RelayCommand( CanExecute = nameof( CanUseSavedDownload ) )]
	private Task ResumeSavedDownloadAsync() => RunWorkflowExecuteAsync(
		"Resume Download",
		async token => {
			PdmResult<DownloadOutcomeDto> res = await _workflow.ExecuteResumeDownloadAsync( ct: token );
			if( !IsDisposed )
				RefreshResumableDownload();
			return res;
		},
		suspendWatcher: true,
		refresh: FileManagerRefresh.All );

	[RelayCommand( CanExecute = nameof( CanUseSavedDownload ) )]
	private Task ClearSavedDownloadAsync() => this.GuardUnlockedAsync( "Clear saved download", "Clear Saved Download", async () => {
		PdmResult res = await this._workflow.ClearResumableDownloadAsync( this._pageCancellation.Token );
		if( !res.IsSuccess && res.Error is { } err && err.Code != PdmErrorCode.Cancelled )
			await this.Dialogs.ShowErrorAsync( err );
		if( !this.IsDisposed )
			this.RefreshResumableDownload();
	} );

	[RelayCommand( CanExecute = nameof( CanOpenSelected ) )]
	private Task OpenSelectedAsync() => OpenSelectedCoreAsync( EntryOpenMode.Open );

	[RelayCommand( CanExecute = nameof( CanRunRemoteSelectionOp ) )]
	private Task OpenSelectedLatestRemoteAsync() => OpenSelectedCoreAsync( EntryOpenMode.LatestRemote );

	[RelayCommand( CanExecute = nameof( CanRunLocalSelectionOp ) )]
	private Task OpenSelectedLatestLocalAsync() => OpenSelectedCoreAsync( EntryOpenMode.LatestLocal );

	[RelayCommand( CanExecute = nameof( CanCopySelectedRelativePath ) )]
	private void CopySelectedRelativePath() => CopySelectedEntryPaths( absolute: false );

	[RelayCommand( CanExecute = nameof( CanCopySelectedAbsolutePath ) )]
	private void CopySelectedAbsolutePath() => CopySelectedEntryPaths( absolute: true );

	private void CopySelectedEntryPaths( bool absolute )
	{
		string? text = PathCopyRules.FormatEntryPaths( SelectedEntries, absolute, LastSelectedNodePath );
		if( !string.IsNullOrWhiteSpace( text ) )
			_clipboard.TrySetText( text, "FileManager" );
	}

	[RelayCommand( CanExecute = nameof( CanRunLocalSelectionOp ) )]
	private Task OpenSelectedFoldersAsync()
		=> GuardUnlockedAsync(
			"Open containing folder",
			"Open Containing Folder",
			() => Task.Run( () => _files.OpenContainingFolders( SelectedEntries ) ) );

	[RelayCommand( CanExecute = nameof( CanLocalDeleteSelected ) )]
	private Task LocalDeleteSelectedAsync() => GuardUnlockedAsync( "Delete local files", "Delete Local Files", async () => {
		string? localDirectory = SelectedLocalDirectory;
		if( string.IsNullOrWhiteSpace( localDirectory ) )
			return;
		List<FileInfo> foundFiles = await Task.Run( () => _files.FindLocalFiles( localDirectory, SelectedEntries ) );
		if( foundFiles.Count == 0 )
			return;

		string message = foundFiles.Count > 10
			? $"Are you sure you want to delete ({foundFiles.Count}) files?"
			: "Are you sure you want to delete these files?\n"
				+ string.Join( Environment.NewLine, foundFiles.Select( static f => f.FullName ) );
		if( !await Dialogs.ConfirmAsync( message, "Delete Files", MessageBoxIcon.Warning ) )
			return;

		IReadOnlyList<string> remaining = [];
		await RunSerializedOperationAsync( "Delete Local Files", async () => {
			string[] targetPaths = [ .. foundFiles.Select( static f => f.FullName ) ];
			using( _localFiles.Suspend() )
				await Task.Run( () => _files.DeleteFiles( foundFiles ) );

			remaining = await Task.Run( () => ActionRules.FindRemainingFiles( targetPaths ) );
			if( remaining.Count > 0 ) {
				string failedList = string.Join( Environment.NewLine, remaining.Take( 6 ) );
				Reporter.Log( StatusMessage.ERROR, $"Failed to delete {remaining.Count} local file(s): {failedList}" );
			}
			RefreshOrMarkStale( FileManagerRefresh.Entries );
		} );
		if( remaining.Count > 0 ) {
			string preview = string.Join( Environment.NewLine, remaining.Take( 6 ) );
			string suffix = remaining.Count > 6 ? $"{Environment.NewLine}…and {remaining.Count - 6} more" : string.Empty;
			await Dialogs.ShowMessageAsync(
				$"Could not delete {remaining.Count} file(s):\n{preview}{suffix}",
				"Delete Failed",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
		}
	} );

	[RelayCommand( CanExecute = nameof( CanPermanentDeleteSelected ) )]
	private Task PermanentDeleteSelectedAsync() => GuardUnlockedAsync( "Permanent delete", "Permanent Delete", async () => {
		IReadOnlyList<int> ids = RemoteIds( SelectedEntries );
		if( ids.Count == 0 ) {
			await Dialogs.ShowMessageAsync( "No entries to delete." );
			return;
		}
		PermanentDeletePlanDto? plan = await PlanOrShowErrorAsync(
			_workflow.PlanPermanentDeleteAsync( new PlanPermanentDeleteRequest( ids ), _pageCancellation.Token ) );
		if( plan is null )
			return;
		if( !plan.CurrentUserIsAdmin ) {
			await Dialogs.ShowMessageAsync(
				"Permanent delete requires PDM Administrator permissions.",
				"Permission Denied",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning );
			return;
		}
		bool confirmed = await Dialogs.ConfirmAsync(
			$"Permanently delete {ids.Count} entries from the database?\n"
			+ "This will permanently delete all versions, properties, and relationships.",
			"Permanent Delete",
			MessageBoxIcon.Warning );
		if( !confirmed )
			return;

		await RunWorkflowExecuteAsync(
			"Permanent Delete",
			token => _workflow.ExecutePermanentDeleteAsync(
				new ExecutePermanentDeleteCommand(
					ids,
					ConfirmPermanentDeletion: true,
					ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.All,
			buildOutcome: ( cancelled, _, res ) => {
				if( res is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled )
					return (err.Message, "Error", MessageBoxIcon.Error);
				bool deleted = res is { IsSuccess: true, Value.DeletedEntryIds.Count: > 0 };
				return ActionRules.BuildPermanentDeleteErrorMessage( cancelled, deleted ) is { } errMsg
					? (errMsg, "Error", MessageBoxIcon.Error)
					: deleted
						? ("Completed!", null, MessageBoxIcon.Information)
						: null;
			} );
	} );

	[RelayCommand( CanExecute = nameof( CanUploadPreview ) )]
	private Task UploadPreviewImageAsync() => GuardAsync( "Upload preview image", UploadPreviewImageCoreAsync );

	private Task WithHistoryVersionAsync( Func<HpVersion, Task> act )
		=> GuardUnlockedAsync( "Version history", "Version History Action", async () => {
			if( SelectedHistory?.Version is not > 0 )
				return;
			if( await Task.Run( () => _files.GetVersionAsync( SelectedHistory.Version ), _pageCancellation.Token ) is { } version )
				await act( version );
		} );

	private Task RunHistoryActionAsync( HpVersion version, bool toTemp, bool open )
		=> RunTrackedSerializedAsync(
			open ? "Open Version" : "Download Version",
			async token => {
				string folder = await Task.Run( () => _files.DownloadVersionAsync( version, toTemp, token ), token );
				if( open && !string.IsNullOrEmpty( folder ) && !string.IsNullOrEmpty( version.name ) )
					await Task.Run( () => _files.OpenFile( Path.Combine( folder, version.name ) ), token );
			},
			suspendWatcher: true,
			refresh: toTemp ? FileManagerRefresh.None : FileManagerRefresh.Entries );

	private async Task RunHistoryOverwriteAsync( HpVersion version, bool open )
	{
		bool conflict = await _files.HasConflictingLocalCopyAsync( version, _pageCancellation.Token );
		string actionSuffix = open ? " and open" : string.Empty;
		if( conflict && !await Dialogs.ConfirmAsync(
			$"A different local copy of '{version.name}' exists. Overwrite it with version {version.id}{actionSuffix}?",
			"Overwrite Local File", MessageBoxIcon.Warning ) )
			return;
		await RunHistoryActionAsync( version, toTemp: false, open );
	}

	private async Task MoveHistoryCoreAsync( HpVersion version, bool toTemp )
	{
		(VersionMovePlan plan, bool fromExists, bool toExists) = await Task.Run( () => {
			VersionMovePlan movePlan = _files.PlanMove( version, toTemp );
			return (movePlan, movePlan.From.Exists, movePlan.To.Exists);
		}, _pageCancellation.Token );

		string target = toTemp ? "temporary" : "current";
		string prefix = fromExists ? string.Empty : $"File doesn't exist in {plan.From.DirectoryName}.\n";
		string verb = fromExists ? "move" : "download";
		string overwriteNote = toExists ? " and overwrite that version" : string.Empty;
		string message = $"{prefix}Would you like to {verb} this version to {target}{overwriteNote}?";
		string caption = ( fromExists ? "Move" : "Download" ) + ( toExists ? " & Overwrite" : string.Empty );

		if( await Dialogs.ConfirmAsync( message, caption, toExists ? MessageBoxIcon.Warning : MessageBoxIcon.Question ) )
			await RunTrackedSerializedAsync(
				"Move Version",
				_ => Task.Run( () => _files.ExecuteMoveAsync( version, plan, overwriteConflict: toExists ) ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.Entries );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryAsync() => WithHistoryVersionAsync( async version => {
		if( !await _files.HasConflictingLocalCopyAsync( version, _pageCancellation.Token ) ) {
			await RunHistoryActionAsync( version, toTemp: false, open: false );
			return;
		}
		DialogResult answer = await Dialogs.ShowMessageAsync(
			"File exists as a different version.\nRetry:\tDownload to Temporary Folder\nIgnore:\tOverwrite current version\nAbort:\tCancel",
			"File Version Conflict", MessageBoxButtons.AbortRetryIgnore, MessageBoxIcon.Warning );
		if( answer is DialogResult.Retry or DialogResult.Ignore )
			await RunHistoryActionAsync( version, toTemp: answer is DialogResult.Retry, open: false );
	} );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryToTempAsync() => WithHistoryVersionAsync( v => RunHistoryActionAsync( v, toTemp: true, open: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryOverwriteAsync() => WithHistoryVersionAsync( v => RunHistoryOverwriteAsync( v, open: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryFromTempAsync() => WithHistoryVersionAsync( v => RunHistoryActionAsync( v, toTemp: true, open: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryOverwriteAsync() => WithHistoryVersionAsync( v => RunHistoryOverwriteAsync( v, open: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToTempAsync() => WithHistoryVersionAsync( v => MoveHistoryCoreAsync( v, toTemp: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToWorkingAsync() => WithHistoryVersionAsync( v => MoveHistoryCoreAsync( v, toTemp: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryWithDependenciesAsync()
		=> this.GuardUnlockedAsync( "Download version with dependencies", "Download Version", async () => {
			if( this.SelectedHistory is not { Version: not 0 } row )
				return;
			HpVersion? v = await Task.Run( () => this._files.GetVersionAsync( row.Version ), this._pageCancellation.Token );
			if( v is null )
				return;
			VersionDownloadPlanDto? dtoPlan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanVersionDownloadAsync(
					new PlanVersionDownloadRequest( [ row.Version ], DownloadTargetKind.WorkingFolder ),
					this._pageCancellation.Token ) );
			if( dtoPlan is null )
				return;

			bool isLatest = this.SelectedEntries.FirstOrDefault()?.LatestId == row.Version;
			string intro = isLatest
				? "You are trying to download the latest version and dependencies. Continue?"
				: "You are trying to download a previous version and dependencies. Continue?";
			string message = $"{intro}\nVersion IDs: {string.Join( ", ", dtoPlan.VersionIds )}\nversion:\n"
				+ $"\tName = {v.name}\n\tID = {v.id}\n\tSize = {v.file_size}\n\tChecksum = {v.checksum}\n"
				+ $"\tMod Date = {v.file_modify_stamp}\n\tWin DL Path = {v.WinPathway}";

			DialogResult choice = await this.Dialogs.ShowMessageAsync( message, "Version Download", MessageBoxButtons.YesNoCancel );
			if( choice != DialogResult.Yes )
				return;

			PdmResult<DownloadOutcomeDto>? result = await this.RunWorkflowExecuteAsync(
				"Download Version",
				token => this._workflow.ExecuteDownloadVersionsAsync(
					new ExecuteDownloadVersionsCommand(
						[ row.Version ],
						DownloadTargetKind.WorkingFolder,
						FileConflictResolution.Overwrite,
						ExpectedPlanDigest: dtoPlan.PlanDigest ),
					ct: token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.All,
				buildOutcome: static ( _, _, _ ) => null );
			if( result is { Value.FailedVersionIds: { Count: > 0 } failed } )
				await this.Dialogs.ShowMessageAsync( $"Failed to download version IDs: {string.Join( ", ", failed )}" );
			else if( result is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled )
				await this.Dialogs.ShowErrorAsync( err );
		} );
}