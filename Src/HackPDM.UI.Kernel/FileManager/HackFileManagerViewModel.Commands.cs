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
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.State;
using HackPDM.UI.Contracts;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private static int[] RemoteIds( IEnumerable<EntryRow> rows )
	{
		return RemoteIds( rows.Select( static r => r.Id ) );
	}

	private static void NotifyAll( params IRelayCommand[] commands )
	{
		for( int i = 0; i < commands.Length; i++ ) {
			commands[ i ].NotifyCanExecuteChanged();
		}
	}

	private void NotifyDirectoryCommandsChanged()
	{
		NotifyAll(
			this.GetLatestDirectoryCommand, this.GetLatestDirectoryTopCommand, this.CheckoutDirectoryCommand,
			this.UndoCheckoutDirectoryCommand, this.LogicalDeleteDirectoryCommand, this.RestoreDirectoryCommand,
			this.RestoreDirectoryRecursiveCommand, this.CommitDirectoryCommand, this.OpenDirectoryCommand, this.LocalDeleteDirectoryCommand );
	}

	private void NotifySelectionCommandsChanged()
	{
		NotifyAll(
			this.GetLatestSelectedCommand, this.ForceGetLatestCommand, this.CheckoutSelectedCommand, this.UndoCheckoutSelectedCommand,
			this.ForceUndoOtherMachineCommand, this.LogicalDeleteSelectedCommand, this.RestoreSelectedCommand,
			this.CommitSelectedCommand, this.OpenSelectedCommand, this.OpenSelectedLatestRemoteCommand, this.OpenSelectedLatestLocalCommand,
			this.CopySelectedRelativePathCommand, this.CopySelectedAbsolutePathCommand,
			this.OpenSelectedFoldersCommand, this.LocalDeleteSelectedCommand, this.PermanentDeleteSelectedCommand, this.UploadPreviewImageCommand );
	}

	private void NotifyDownloadCommandsChanged()
	{
		NotifyAll( this.ResumeSavedDownloadCommand, this.ClearSavedDownloadCommand );
	}

	private void NotifyBusyCommandsChanged()
	{
		this.NotifyDirectoryCommandsChanged();
		this.NotifySelectionCommandsChanged();
		this.NotifyDownloadCommandsChanged();
		NotifyAll(
			this.DownloadHistoryCommand, this.DownloadHistoryToTempCommand, this.DownloadHistoryOverwriteCommand,
			this.OpenHistoryFromTempCommand, this.OpenHistoryOverwriteCommand, this.MoveHistoryToTempCommand,
			this.MoveHistoryToWorkingCommand, this.DownloadHistoryWithDependenciesCommand );
	}

	private bool CanRunRemoteDirectoryOp()
	{
		return ActionRules.CanRunRemoteDirectoryOp( this.SelectedDirectory, this.IsOperationBusy );
	}

	private bool CanRunLocalDirectoryOp()
	{
		return ActionRules.CanCommitDirectory( this.SelectedDirectory, this.IsOperationBusy );
	}

	private bool CanRunRemoteSelectionOp()
	{
		return ActionRules.CanGetLatestSelected( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanForceGetLatest()
	{
		return ActionRules.CanForceGetLatest( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanRunLocalSelectionOp()
	{
		return ActionRules.CanOpenSelectedLatestLocal( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanCheckoutSelected()
	{
		return ActionRules.CanCheckoutSelected( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanUndoCheckoutSelected()
	{
		return ActionRules.CanUndoCheckoutSelected( this.SelectedEntries, this._session.Current.UserId, this.IsOperationBusy, this._session.Current.NodeId );
	}

	private bool CanForceUndoOtherMachine()
	{
		return ActionRules.CanForceUndoOtherMachine( this.SelectedEntries, this._session.Current.UserId, this._session.Current.NodeId, this.IsOperationBusy );
	}

	private bool CanCommitSelected()
	{
		return ActionRules.CanCommitSelected( this.SelectedEntries, this.IsOperationBusy, this._session.Current.UserId, this._session.Current.NodeId );
	}

	private bool CanLogicalDeleteSelected()
	{
		return ActionRules.CanLogicalDeleteSelected( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanRestoreSelected()
	{
		return ActionRules.CanRestoreSelected( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanPermanentDeleteSelected()
	{
		return ActionRules.CanPermanentDeleteSelected( this.SelectedEntries, this.IsOperationBusy, this.IsCurrentUserPdmAdmin );
	}

	private bool CanOpenSelected()
	{
		return ActionRules.CanOpenSelected( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanCopySelectedRelativePath()
	{
		return ActionRules.CanCopySelectedRelativePath( this.SelectedEntries, this.LastSelectedNodePath, this.ResolveVaultRoot() );
	}

	private bool CanCopySelectedAbsolutePath()
	{
		return ActionRules.CanCopySelectedAbsolutePath( this.SelectedEntries, this.LastSelectedNodePath, this.ResolveVaultRoot() );
	}

	public bool CanCopySelectedPath => this.CanCopySelectedRelativePath() || this.CanCopySelectedAbsolutePath();

	internal void RefreshCopyPathCommandState()
	{
		this.OnPropertyChanged( nameof( this.CanCopySelectedPath ) );
		NotifyAll( this.CopySelectedRelativePathCommand, this.CopySelectedAbsolutePathCommand );
	}

	private bool CanLocalDeleteSelected()
	{
		return ActionRules.CanLocalDeleteSelected( this.SelectedEntries, this.IsOperationBusy );
	}

	private bool CanUploadPreview()
	{
		return ActionRules.CanUploadPreview( this.SelectedEntries, this.SelectedHistory?.Version, this.IsOperationBusy );
	}

	private bool CanUseSavedDownload()
	{
		return ActionRules.CanResumeSavedDownload( this.HasResumableDownload, this.IsOperationBusy );
	}

	private bool CanRunHistoryAction()
	{
		return ActionRules.CanRunHistoryAction( this.IsOperationBusy ) && this.SelectedHistory?.Version is > 0;
	}

	private async Task<bool> RunSerializedOperationAsync( string operationName, Func<Task> work )
	{
		return !this.IsDisposed && await this.RunWithLockAsync( operationName, () => {
			this.SyncOperationLockState();
			return work();
		} );
	}

	private void RefreshOrMarkStale( FileManagerRefresh scope )
	{
		if( scope == FileManagerRefresh.None ) {
			return;
		}
		if( !this.IsDisposed ) {
			this.RequestRefresh( scope );
		} else {
			this._state.MarkStale( scope );
		}
	}

	private async Task<bool> RunTrackedSerializedAsync(
		string operationName,
		Func<CancellationToken, Task> work,
		bool suspendWatcher = false,
		FileManagerRefresh refresh = FileManagerRefresh.None,
		string? successMessage = null,
		Func<bool, bool, (string Message, string? Caption, MessageBoxIcon Icon)?>? buildOutcome = null )
	{
		if( this.IsDisposed ) {
			return false;
		}
		bool cancelled = false;
		bool hasErrors = false;
		(string Message, string? Caption, MessageBoxIcon Icon)? errorDialog = null;

		bool ran = await this.RunSerializedOperationAsync( operationName, async () =>
		{
			using IOperationTrackingScope? scope = ( this.Reporter as IOperationReporterEvents )?.BeginTrackingScope();
			this.Reporter.ShowWindow();
			try {
				using( suspendWatcher ? this._localFiles.Suspend() : null ) {
					await work( CancellationToken.None );
				}
				this.RefreshOrMarkStale( refresh );
			} catch( PdmOperationInProgressException ex ) {
				HackLogger.Info( "Operation", ex.Message );
				this.Reporter.Log( StatusMessage.INFO, ex.Message );
				errorDialog = (ex.Message, "Operation In Progress", MessageBoxIcon.Information);
			} catch( OperationCanceledException ) {
				HackLogger.Info( "Operation", "Cancelled." );
				this.Reporter.Log( StatusMessage.INFO, "Operation: cancelled." );
			} catch( ObjectDisposedException ) when( this.IsDisposed ) {
			} catch( Exception ex ) {
				HackLogger.Error( "Operation", $"Operation failed: {ex.Message}", ex );
				this.Reporter.Log( StatusMessage.ERROR, $"Operation failed: {ex.Message}" );
				errorDialog = ($"Operation failed: {ex.Message}", "Error", MessageBoxIcon.Error);
			}
			cancelled = scope?.WasCancelled ?? false;
			hasErrors = scope?.HasErrors ?? false;
		} );
		if( !ran ) {
			return false;
		}

		(string Message, string? Caption, MessageBoxIcon Icon)? outcome = errorDialog
			?? ( buildOutcome is not null
				? buildOutcome( cancelled, hasErrors )
				: ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty ) is { Length: > 0 } msg
					? (msg, "Status", MessageBoxIcon.Information)
					: null );
		if( outcome is { } dialog ) {
			await this.ShowSafelyAsync( dialog.Message, dialog.Caption, dialog.Icon );
		}
		return errorDialog is null && !cancelled && !hasErrors;
	}

	private Task GuardUnlockedAsync( string actionName, string lockName, Func<Task> body )
	{
		return this.GuardAsync( actionName, async () => {
			if( await this.EnsureNotLockedAsync( lockName ) ) {
				await body();
			}
		} );
	}

	private async Task<TPlan?> PlanOrShowErrorAsync<TPlan>( Task<PdmResult<TPlan>> planTask )
	{
		PdmResult<TPlan> res = await planTask;
		if( res.IsSuccess && res.Value is { } plan ) {
			return plan;
		}
		if( res.Error is { } err && err.Code != PdmErrorCode.Cancelled ) {
			await this.Dialogs.ShowErrorAsync( err );
		}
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
		await this.RunTrackedSerializedAsync(
			operationName,
			async token => {
				PdmResult<TOutcome> res = await execute( token );
				result = res;
				if( !res.IsSuccess && res.Error is { } err ) {
					if( err.Code == PdmErrorCode.Cancelled ) {
						throw new OperationCanceledException( err.Message );
					}
					if( err.Code == PdmErrorCode.OperationInProgress ) {
						throw PdmOperationInProgressException.FromMessage( err.Message );
					}
					this.Reporter.Log( StatusMessage.ERROR, err.Message );
				}
			},
			suspendWatcher: suspendWatcher,
			refresh: refresh,
			successMessage: successMessage,
			buildOutcome: ( cancelled, hasErrors ) => {
				if( buildOutcome is not null ) {
					return buildOutcome( cancelled, hasErrors, result );
				}
				if( result is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled ) {
					return (err.Message, "Error", MessageBoxIcon.Error);
				}
				return ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty ) is { Length: > 0 } msg
					? (msg, "Status", MessageBoxIcon.Information)
					: null;
			} );
		return result;
	}

	private async Task CommitPathsWithPlanAsync( IReadOnlyList<string> localPaths, FileManagerRefresh refreshScope )
	{
		if( localPaths.Count == 0 || !await this.EnsureNotLockedAsync( "Commit" ) ) {
			return;
		}
		CommitPlanDto? plan = await this.PlanOrShowErrorAsync(
			this._workflow.PlanCommitAsync( new PlanCommitRequest( LocalPaths: localPaths ), ct: this._pageCancellation.Token ) );
		if( plan is null ) {
			return;
		}

		bool skipBroken = false;
		if( plan.BrokenDependencies.Count > 0 ) {
			string preview = string.Join( Environment.NewLine, plan.BrokenDependencies.Take( 6 ) );
			string suffix = plan.BrokenDependencies.Count > 6
				? $"{Environment.NewLine}…and {plan.BrokenDependencies.Count - 6} more"
				: string.Empty;
			skipBroken = await this.Dialogs.ConfirmAsync(
				$"{plan.BrokenDependencies.Count} broken SolidWorks dependency reference(s) were found:\n{preview}{suffix}\n\n"
				+ "Skip broken dependencies and commit the remaining files?",
				"Broken Dependencies Found",
				MessageBoxIcon.Warning );
			if( !skipBroken ) {
				return;
			}
		}
		if( plan.LocalPaths.Count == 0 ) {
			return;
		}

		_ = await this.RunWorkflowExecuteAsync(
			"Commit",
			token => this._workflow.ExecuteCommitAsync(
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
		if( this.SelectedDirectory is { DirectoryId: > 0 } dir ) {
			return dir;
		}
		await this.Dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
		return null;
	}

	private async Task<(DirectoryRef Dir, IReadOnlyList<int> EntryIds)?> TryGetRemoteDirectoryEntryIdsAsync( string operationName )
	{
		if( !await this.EnsureNotLockedAsync( operationName ) || await this.TryGetRemoteDirectoryAsync() is not { } dir ) {
			return null;
		}
		PdmResult<IReadOnlyList<int>> entryIdsResult = await this._reads.GetDirectoryEntryIdsAsync(
			new DirectoryEntryIdsQuery( dir.DirectoryId, Recursive: true ),
			this._pageCancellation.Token );
		if( !entryIdsResult.IsSuccess ) {
			if( entryIdsResult.Error is { } err && err.Code != PdmErrorCode.Cancelled ) {
				await this.Dialogs.ShowErrorAsync( err );
			}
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
		ConfirmWithOptionResult confirm = await this.Dialogs.ConfirmWithOptionAsync(
			prompt.Message,
			prompt.Caption,
			ActionRules.DeleteUnmodifiedLocalFilesOptionLabel,
			defaultOptionChecked: false,
			icon: MessageBoxIcon.Warning );
		if( !confirm.Confirmed ) {
			return;
		}

		DeletePlanDto? plan = await this.PlanOrShowErrorAsync(
			this._workflow.PlanLogicalDeleteAsync(
				new PlanLogicalDeleteRequest( ids, DeleteUnmodifiedLocalFiles: confirm.OptionChecked ),
				this._pageCancellation.Token ) );
		if( plan is null ) {
			return;
		}

		_ = await this.RunWorkflowExecuteAsync(
			"Logical Delete",
			token => this._workflow.ExecuteLogicalDeleteAsync(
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
		CheckoutDecisionFlow flow = new( this._workflow, this.Dialogs );
		CheckoutExecutionChoice? choice = checkout
			? await flow.ResolveCheckoutAsync( ids, this._pageCancellation.Token )
			: await flow.ResolveUnCheckoutAsync( ids, forceOtherMachine, this._pageCancellation.Token );
		if( choice is null ) {
			return;
		}

		if( checkout ) {
			_ = await this.RunWorkflowExecuteAsync(
				"Checkout",
				ct => this._workflow.ExecuteCheckoutAsync(
					new ExecuteCheckoutCommand(
						EntryIds: ids,
						DownloadLatestFirst: true,
						IncludeDependencies: choice.IncludeDependencies,
						ExpectedPlanDigest: choice.ExpectedPlanDigest ),
					ct: ct ),
				suspendWatcher: true,
				refresh: refreshScope );
		} else {
			_ = await this.RunWorkflowExecuteAsync(
				forceOtherMachine ? "Force Undo Checkout" : "Undo Checkout",
				ct => this._workflow.ExecuteUnCheckoutAsync(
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
		if( !await this.EnsureNotLockedAsync( "Get Latest" ) || await this.TryGetRemoteDirectoryAsync() is not { } dir ) {
			return;
		}
		GetLatestPlanDto? plan = await this.PlanOrShowErrorAsync(
			this._workflow.PlanGetLatestAsync(
				new PlanGetLatestRequest( DirectoryId: dir.DirectoryId, Recursive: withSubdirectories, OverwriteLocalModified: false ),
				this._pageCancellation.Token ) );
		if( plan is null ) {
			return;
		}
		if( plan.TargetEntryIds.Count == 0 ) {
			await this.Dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return;
		}
		_ = await this.RunWorkflowExecuteAsync(
			"Get Latest",
			token => this._workflow.ExecuteGetLatestAsync(
				new ExecuteGetLatestCommand(
					DirectoryId: dir.DirectoryId,
					Recursive: withSubdirectories,
					OverwriteLocalModified: false,
					ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.All );
	}

	private Task RunGetLatestSelectedCoreAsync( bool overwriteLocalModified )
	{
		return this.GuardUnlockedAsync(
			overwriteLocalModified ? "Force get latest selected" : "Get latest selected",
			overwriteLocalModified ? "Force Get Latest" : "Get Latest",
			async () => {
				IEnumerable<EntryRow> candidates = overwriteLocalModified
					? this.SelectedEntries.Where( static e => e.Id is > 0 && e.Status != FileStatus.Dt )
					: this.SelectedEntries;
				int[] ids = RemoteIds( candidates );
				if( ids.Length == 0 ) {
					return;
				}

				if( overwriteLocalModified ) {
					PromptSpec prompt = ActionRules.BuildForceGetLatestPrompt( ids.Length );
					if( !await this.Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) ) {
						return;
					}
				}

				GetLatestPlanDto? plan = await this.PlanOrShowErrorAsync(
					this._workflow.PlanGetLatestAsync(
						new PlanGetLatestRequest( EntryIds: ids, OverwriteLocalModified: overwriteLocalModified ),
						this._pageCancellation.Token ) );
				if( plan is null ) {
					return;
				}

				_ = await this.RunWorkflowExecuteAsync(
					overwriteLocalModified ? "Force Get Latest" : "Get Latest",
					token => this._workflow.ExecuteGetLatestAsync(
						new ExecuteGetLatestCommand(
							EntryIds: ids,
							OverwriteLocalModified: overwriteLocalModified,
							ExpectedPlanDigest: plan.PlanDigest ),
						ct: token ),
					suspendWatcher: true,
					refresh: FileManagerRefresh.All );
			} );
	}

	private Task CheckoutDirectoryCoreAsync( bool checkout )
	{
		return this.GuardAsync( checkout ? "Checkout directory" : "Undo checkout directory", async () => {
			if( await this.TryGetRemoteDirectoryEntryIdsAsync( checkout ? "Checkout" : "Undo Checkout" ) is { } target ) {
				await this.ExecuteCheckoutAsync( target.EntryIds, checkout, FileManagerRefresh.All );
			}
		} );
	}

	private Task CheckoutSelectedCoreAsync( bool checkout )
	{
		return this.GuardUnlockedAsync(
			checkout ? "Checkout selected" : "Undo checkout selected",
			checkout ? "Checkout" : "Undo Checkout",
			async () => {
				int currentUserId = this._session.Current.UserId;
				int? currentNodeId = this._session.Current.NodeId;
				int[] ids = RemoteIds( this.SelectedEntries.Where( e => checkout
					? e.Checkout is null
					: e.Checkout is not null
						&& e.Status != FileStatus.Co
						&& !ActionRules.IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId ) ) );
				if( ids.Length > 0 ) {
					await this.ExecuteCheckoutAsync( ids, checkout, ActionRules.RefreshScopeForSelectionAction() );
				}
			} );
	}

	private async Task RestoreDirectoryCoreAsync( bool withSubdirectories )
	{
		if( !await this.EnsureNotLockedAsync( "Restore" ) || await this.TryGetRemoteDirectoryAsync() is not { } dir ) {
			return;
		}
		RestorePlanDto? plan = await this.PlanOrShowErrorAsync(
			this._workflow.PlanRestoreDeletedAsync(
				new PlanRestoreRequest( DirectoryId: dir.DirectoryId, Recursive: withSubdirectories ),
				this._pageCancellation.Token ) );
		if( plan is null ) {
			return;
		}

		_ = await this.RunWorkflowExecuteAsync(
			"Restore",
			token => this._workflow.ExecuteRestoreDeletedAsync(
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
	{
		return this.GuardUnlockedAsync( "Open", mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open", async () => {
			List<EntryRow> fallbackEntries = [];
			List<string> errors = [];
			string vaultRoot = this.ResolveVaultRoot();

			if( mode != EntryOpenMode.LatestRemote && this._services is not null ) {
				List<EntryRow> selectedSnapshot = [ .. this.SelectedEntries ];
				string? selectedNodePath = this.LastSelectedNodePath;
				CancellationToken ct = this._pageCancellation.Token;
				List<(EntryRow Entry, string? ExistingLocalPath)> resolved = await Task.Run( () => {
					List<(EntryRow Entry, string? ExistingLocalPath)> items = new( selectedSnapshot.Count );
					for( int i = 0; i < selectedSnapshot.Count; i++ ) {
						ct.ThrowIfCancellationRequested();
						EntryRow entry = selectedSnapshot[ i ];
						bool hasLocal = entry.ReprType is EntryReprType.Local or EntryReprType.Both;
						string? localPath = hasLocal
							? PathCopyRules.ResolveEntryAbsolutePath( entry, selectedNodePath, vaultRoot: vaultRoot )
							: null;
						string? existingPath = !string.IsNullOrWhiteSpace( localPath ) && File.Exists( localPath )
							? localPath
							: null;
						items.Add( (entry, existingPath) );
					}
					return items;
				}, ct );

				for( int i = 0; i < resolved.Count; i++ ) {
					(EntryRow entry, string? existingLocalPath) = resolved[ i ];
					if( existingLocalPath is not null ) {
						bool handled = await this._fileOpenHandlers.TryOpenAsync(
							new FileOpenContext( entry, existingLocalPath, IsReadOnlyPreview: false, this._services ),
							ct );
						if( handled ) {
							continue;
						}
					}
					fallbackEntries.Add( entry );
				}
			} else {
				fallbackEntries.AddRange( this.SelectedEntries );
			}

			if( fallbackEntries.Count > 0 ) {
				IReadOnlyList<string> serviceErrors = await Task.Run(
					() => this._files.OpenEntriesAsync( fallbackEntries, mode, this._pageCancellation.Token ),
					this._pageCancellation.Token );
				errors.AddRange( serviceErrors );
			}

			if( errors.Count > 0 ) {
				await this.Dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
			}
		} );
	}

	private async Task OpenLocalPathWithHandlersAsync( EntryRow? entry, string path, bool isReadOnlyPreview, CancellationToken ct )
	{
		if( string.IsNullOrWhiteSpace( path ) ) {
			return;
		}
		if( entry is not null && this._services is not null ) {
			bool handled = await this._fileOpenHandlers.TryOpenAsync(
				new FileOpenContext( entry, path, isReadOnlyPreview, this._services ),
				ct );
			if( handled ) {
				return;
			}
		}
		_ = await Task.Run( () => this._files.OpenFile( path ), ct );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryAsync()
	{
		return this.RunGetLatestOnDirectoryAsync( withSubdirectories: true );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryTopAsync()
	{
		return this.RunGetLatestOnDirectoryAsync( withSubdirectories: false );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task CheckoutDirectoryAsync()
	{
		return this.CheckoutDirectoryCoreAsync( checkout: true );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task UndoCheckoutDirectoryAsync()
	{
		return this.CheckoutDirectoryCoreAsync( checkout: false );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task LogicalDeleteDirectoryAsync()
	{
		return this.GuardAsync( "Logical delete directory", async () => {
			if( await this.TryGetRemoteDirectoryEntryIdsAsync( "Logical Delete" ) is { } target ) {
				PromptSpec prompt = ActionRules.BuildLogicalDeleteDirectoryPrompt( target.Dir.Name, target.EntryIds.Count );
				await this.ConfirmLogicalDeleteAsync( target.EntryIds, prompt );
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryAsync()
	{
		return this.RestoreDirectoryCoreAsync( withSubdirectories: false );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryRecursiveAsync()
	{
		return this.RestoreDirectoryCoreAsync( withSubdirectories: true );
	}

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task CommitDirectoryAsync()
	{
		return this.SelectedDirectory is null || this.SelectedDirectory.IsRemoteOnly || string.IsNullOrWhiteSpace( this.SelectedLocalDirectory )
			? Task.CompletedTask
			: this.GuardAsync( "Commit directory", () => this.CommitPathsWithPlanAsync( [ this.SelectedLocalDirectory! ], FileManagerRefresh.All ) );
	}

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task OpenDirectoryAsync()
	{
		return string.IsNullOrWhiteSpace( this.SelectedLocalDirectory )
			? Task.CompletedTask
			: this.GuardUnlockedAsync( "Open folder", "Open Directory", () => Task.Run( () => this._files.OpenFolder( this.SelectedLocalDirectory! ) ) );
	}

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task LocalDeleteDirectoryAsync()
	{
		return this.GuardUnlockedAsync( "Delete local folder", "Delete Local Directory", async () => {
			string? localDirectory = this.SelectedLocalDirectory;
			string vaultRoot = this.ResolveVaultRoot();
			if( this.SelectedDirectory is null || this.SelectedDirectory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory )
				|| !PwaPaths.IsInsideDirectory( localDirectory, vaultRoot, allowRoot: true ) ) {
				return;
			}
			if( await Task.Run( () => this._files.CountFiles( localDirectory ) ) is not int count ) {
				return;
			}
			bool confirmed = await this.Dialogs.ConfirmAsync(
				$"Are you sure you want to delete this directory and ({count}) files inside?",
				"Delete Directory",
				MessageBoxIcon.Warning );
			if( !confirmed ) {
				return;
			}

			LocalDeletePlanDto? plan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanLocalDeleteAsync( new PlanLocalDeleteRequest( [ localDirectory ] ), this._pageCancellation.Token ) );
			if( plan is null || plan.ValidVaultPaths.Count == 0 ) {
				return;
			}

			PdmResult<LocalDeleteOutcomeDto>? result = await this.RunWorkflowExecuteAsync(
				"Delete Local Directory",
				token => this._workflow.ExecuteLocalDeleteAsync(
					new ExecuteLocalDeleteCommand( plan.ValidVaultPaths, plan.PlanDigest ),
					token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.None,
				buildOutcome: static ( _, _, _ ) => null );

			if( result is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled && err.Code != PdmErrorCode.PartialFailure ) {
				await this.Dialogs.ShowErrorAsync( err );
				this.RefreshOrMarkStale( FileManagerRefresh.All );
				return;
			}

			if( await Task.Run( () => Directory.Exists( localDirectory ) ) ) {
				this.Reporter.Log(
					StatusMessage.ERROR,
					$"Could not delete local folder '{localDirectory}'. Some files may be locked or lack permissions." );
				this.RefreshOrMarkStale( FileManagerRefresh.All );
				await this.Dialogs.ShowMessageAsync(
					$"Could not completely delete '{localDirectory}'. One or more files may be open or read-only.",
					"Delete Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
				return;
			}

			if( !this.IsDisposed ) {
				await this.ApplyLocalChangesAsync( [ new( localDirectory, LocalChangeKind.Deleted, IsDirectory: true ) ] );
			} else {
				this._state.MarkStale( FileManagerRefresh.All );
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteSelectionOp ) )]
	private Task GetLatestSelectedAsync()
	{
		return this.RunGetLatestSelectedCoreAsync( overwriteLocalModified: false );
	}

	[RelayCommand( CanExecute = nameof( CanForceGetLatest ) )]
	private Task ForceGetLatestAsync()
	{
		return this.RunGetLatestSelectedCoreAsync( overwriteLocalModified: true );
	}

	[RelayCommand( CanExecute = nameof( CanCheckoutSelected ) )]
	private Task CheckoutSelectedAsync()
	{
		return this.CheckoutSelectedCoreAsync( checkout: true );
	}

	[RelayCommand( CanExecute = nameof( CanUndoCheckoutSelected ) )]
	private Task UndoCheckoutSelectedAsync()
	{
		return this.CheckoutSelectedCoreAsync( checkout: false );
	}

	[RelayCommand( CanExecute = nameof( CanForceUndoOtherMachine ) )]
	private Task ForceUndoOtherMachineAsync()
	{
		return this.GuardUnlockedAsync(
			"Force undo checkout (other machine)",
			"Force Undo Checkout",
			async () => {
				int currentUserId = this._session.Current.UserId;
				int? currentNodeId = this._session.Current.NodeId;
				EntryRow[] targets = [ .. this.SelectedEntries.Where( e =>
					ActionRules.IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId ) ) ];
				int[] ids = RemoteIds( targets );
				if( ids.Length == 0 ) {
					return;
				}

				PromptSpec prompt = ActionRules.BuildForceUndoOtherMachinePrompt( targets );
				if( !await this.Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) ) {
					return;
				}
				await this.ExecuteCheckoutAsync( ids, checkout: false, ActionRules.RefreshScopeForSelectionAction(), forceOtherMachine: true );
			} );
	}

	[RelayCommand( CanExecute = nameof( CanLogicalDeleteSelected ) )]
	private Task LogicalDeleteSelectedAsync()
	{
		return this.GuardUnlockedAsync( "Logical delete selected", "Logical Delete", async () => {
			if( RemoteIds( this.SelectedEntries.Where( static e => e.Status != FileStatus.Dt ) ) is { Length: > 0 } ids ) {
				await this.ConfirmLogicalDeleteAsync( ids, ActionRules.BuildLogicalDeleteSelectedPrompt( ids.Length ) );
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRestoreSelected ) )]
	private Task RestoreSelectedAsync()
	{
		return this.GuardUnlockedAsync( "Restore selected", "Restore", async () => {
			int[] ids = RemoteIds( this.SelectedEntries.Where( static e => e.Status == FileStatus.Dt ) );
			if( ids.Length == 0 ) {
				return;
			}
			PromptSpec prompt = ActionRules.BuildRestoreSelectedPrompt( ids.Length );
			if( !await this.Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Question ) ) {
				return;
			}

			RestorePlanDto? plan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanRestoreDeletedAsync( new PlanRestoreRequest( EntryIds: ids ), this._pageCancellation.Token ) );
			if( plan is null ) {
				return;
			}

			_ = await this.RunWorkflowExecuteAsync(
				"Restore",
				token => this._workflow.ExecuteRestoreDeletedAsync(
					new ExecuteRestoreCommand( EntryIds: ids, ExpectedPlanDigest: plan.PlanDigest ),
					ct: token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.All,
				successMessage: "Completed!" );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanCommitSelected ) )]
	private Task CommitSelectedAsync()
	{
		return this.GuardAsync( "Commit selected", async () => {
			int currentUserId = this._session.Current.UserId;
			int? currentNodeId = this._session.Current.NodeId;
			List<string> paths = [];
			foreach( EntryRow entry in this.SelectedEntries ) {
				if( ActionRules.IsCheckedOutByMeOnOtherNode( entry, currentUserId, currentNodeId )
					|| entry.Status is not ( FileStatus.Lo or FileStatus.Lm or FileStatus.Cm ) ) {
					continue;
				}
				string? localPath = entry.LocalFile?.FullName
					?? ( entry.ReprType == EntryReprType.Local ? entry.FullName : PwaPaths.ToAbsolute( entry.FullName ) );
				if( !string.IsNullOrWhiteSpace( localPath ) ) {
					paths.Add( localPath );
				}
			}
			if( paths.Count > 0 ) {
				await this.CommitPathsWithPlanAsync( paths, ActionRules.RefreshScopeForSelectionAction() );
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanUseSavedDownload ) )]
	private Task ResumeSavedDownloadAsync()
	{
		return this.RunWorkflowExecuteAsync(
			"Resume Download",
			async token => {
				PdmResult<DownloadOutcomeDto> res = await this._workflow.ExecuteResumeDownloadAsync( ct: token );
				if( !this.IsDisposed ) {
					this.RefreshResumableDownload();
				}
				return res;
			},
			suspendWatcher: true,
			refresh: FileManagerRefresh.All );
	}

	[RelayCommand( CanExecute = nameof( CanUseSavedDownload ) )]
	private Task ClearSavedDownloadAsync()
	{
		return this.GuardUnlockedAsync( "Clear saved download", "Clear Saved Download", async () => {
			PdmResult res = await this._workflow.ClearResumableDownloadAsync( this._pageCancellation.Token );
			if( !res.IsSuccess && res.Error is { } err && err.Code != PdmErrorCode.Cancelled ) {
				await this.Dialogs.ShowErrorAsync( err );
			}
			if( !this.IsDisposed ) {
				this.RefreshResumableDownload();
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanOpenSelected ) )]
	private Task OpenSelectedAsync()
	{
		return this.OpenSelectedCoreAsync( EntryOpenMode.Open );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteSelectionOp ) )]
	private Task OpenSelectedLatestRemoteAsync()
	{
		return this.OpenSelectedCoreAsync( EntryOpenMode.LatestRemote );
	}

	[RelayCommand( CanExecute = nameof( CanRunLocalSelectionOp ) )]
	private Task OpenSelectedLatestLocalAsync()
	{
		return this.OpenSelectedCoreAsync( EntryOpenMode.LatestLocal );
	}

	[RelayCommand( CanExecute = nameof( CanCopySelectedRelativePath ) )]
	private void CopySelectedRelativePath()
	{
		this.CopySelectedEntryPaths( absolute: false );
	}

	[RelayCommand( CanExecute = nameof( CanCopySelectedAbsolutePath ) )]
	private void CopySelectedAbsolutePath()
	{
		this.CopySelectedEntryPaths( absolute: true );
	}

	private void CopySelectedEntryPaths( bool absolute )
	{
		string? text = PathCopyRules.FormatEntryPaths(
			this.SelectedEntries,
			absolute,
			this.LastSelectedNodePath,
			vaultRoot: this.ResolveVaultRoot() );
		if( !string.IsNullOrWhiteSpace( text ) ) {
			_ = this._clipboard.TrySetText( text, "FileManager" );
		}
	}

	[RelayCommand( CanExecute = nameof( CanRunLocalSelectionOp ) )]
	private Task OpenSelectedFoldersAsync()
	{
		return this.GuardUnlockedAsync(
			"Open containing folder",
			"Open Containing Folder",
			() => Task.Run( () => this._files.OpenContainingFolders( this.SelectedEntries ) ) );
	}

	[RelayCommand( CanExecute = nameof( CanLocalDeleteSelected ) )]
	private Task LocalDeleteSelectedAsync()
	{
		return this.GuardUnlockedAsync( "Delete local files", "Delete Local Files", async () => {
			string? localDirectory = this.SelectedLocalDirectory;
			if( string.IsNullOrWhiteSpace( localDirectory ) ) {
				return;
			}
			List<FileInfo> foundFiles = await Task.Run( () => this._files.FindLocalFiles( localDirectory, this.SelectedEntries ) );
			if( foundFiles.Count == 0 ) {
				return;
			}

			string message = foundFiles.Count > 10
				? $"Are you sure you want to delete ({foundFiles.Count}) files?"
				: "Are you sure you want to delete these files?\n"
					+ string.Join( Environment.NewLine, foundFiles.Select( static f => f.FullName ) );
			if( !await this.Dialogs.ConfirmAsync( message, "Delete Files", MessageBoxIcon.Warning ) ) {
				return;
			}

			string[] targetPaths = [ .. foundFiles.Select( static f => f.FullName ) ];
			LocalDeletePlanDto? plan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanLocalDeleteAsync( new PlanLocalDeleteRequest( targetPaths ), this._pageCancellation.Token ) );
			if( plan is null || plan.ValidVaultPaths.Count == 0 ) {
				return;
			}

			PdmResult<LocalDeleteOutcomeDto>? result = await this.RunWorkflowExecuteAsync(
				"Delete Local Files",
				token => this._workflow.ExecuteLocalDeleteAsync(
					new ExecuteLocalDeleteCommand( plan.ValidVaultPaths, plan.PlanDigest ),
					token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.Entries,
				buildOutcome: static ( _, _, _ ) => null );

			if( result is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled && err.Code != PdmErrorCode.PartialFailure ) {
				await this.Dialogs.ShowErrorAsync( err );
				return;
			}

			IReadOnlyList<string> remaining = await Task.Run( () => ActionRules.FindRemainingFiles( plan.ValidVaultPaths, File.Exists ) );
			if( remaining.Count > 0 ) {
				string failedList = string.Join( Environment.NewLine, remaining.Take( 6 ) );
				this.Reporter.Log( StatusMessage.ERROR, $"Failed to delete {remaining.Count} local file(s): {failedList}" );
				string suffix = remaining.Count > 6 ? $"{Environment.NewLine}…and {remaining.Count - 6} more" : string.Empty;
				await this.Dialogs.ShowMessageAsync(
					$"Could not delete {remaining.Count} file(s):\n{failedList}{suffix}",
					"Delete Failed",
					MessageBoxButtons.OK,
					MessageBoxIcon.Error );
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanPermanentDeleteSelected ) )]
	private Task PermanentDeleteSelectedAsync()
	{
		return this.GuardUnlockedAsync( "Permanent delete", "Permanent Delete", async () => {
			IReadOnlyList<int> ids = RemoteIds( this.SelectedEntries );
			if( ids.Count == 0 ) {
				await this.Dialogs.ShowMessageAsync( "No entries to delete." );
				return;
			}
			PermanentDeletePlanDto? plan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanPermanentDeleteAsync( new PlanPermanentDeleteRequest( ids ), this._pageCancellation.Token ) );
			if( plan is null ) {
				return;
			}
			if( !plan.CurrentUserIsAdmin ) {
				await this.Dialogs.ShowMessageAsync(
					"Permanent delete requires PDM Administrator permissions.",
					"Permission Denied",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning );
				return;
			}
			bool confirmed = await this.Dialogs.ConfirmAsync(
				$"Permanently delete {ids.Count} entries from the database?\n"
				+ "This will permanently delete all versions, properties, and relationships.",
				"Permanent Delete",
				MessageBoxIcon.Warning );
			if( !confirmed ) {
				return;
			}

			_ = await this.RunWorkflowExecuteAsync(
				"Permanent Delete",
				token => this._workflow.ExecutePermanentDeleteAsync(
					new ExecutePermanentDeleteCommand(
						ids,
						ConfirmPermanentDeletion: true,
						ExpectedPlanDigest: plan.PlanDigest ),
					ct: token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.All,
				buildOutcome: ( cancelled, _, res ) => {
					if( res is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled ) {
						return (err.Message, "Error", MessageBoxIcon.Error);
					}
					bool deleted = res is { IsSuccess: true, Value.DeletedEntryIds.Count: > 0 };
					return ActionRules.BuildPermanentDeleteErrorMessage( cancelled, deleted ) is { } errMsg
						? (errMsg, "Error", MessageBoxIcon.Error)
						: deleted
							? ("Completed!", null, MessageBoxIcon.Information)
							: null;
				} );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanUploadPreview ) )]
	private Task UploadPreviewImageAsync()
	{
		return this.GuardAsync( "Upload preview image", this.UploadPreviewImageCoreAsync );
	}

	private Task WithHistoryVersionAsync( Func<HpVersion, Task> act )
	{
		return this.GuardUnlockedAsync( "Version history", "Version History Action", async () => {
			if( this.SelectedHistory?.Version is not > 0 ) {
				return;
			}
			if( await Task.Run( () => this._files.GetVersionAsync( this.SelectedHistory.Version ), this._pageCancellation.Token ) is { } version ) {
				await act( version );
			}
		} );
	}

	private async Task RunHistoryWorkflowDownloadAsync(
		int versionId,
		string? versionName,
		DownloadTargetKind target,
		FileConflictResolution conflictResolution,
		bool open,
		VersionDownloadPlanDto? existingPlan = null )
	{
		VersionDownloadPlanDto? plan = existingPlan ?? await this.PlanOrShowErrorAsync(
			this._workflow.PlanVersionDownloadAsync(
				new PlanVersionDownloadRequest( [ versionId ], target ),
				this._pageCancellation.Token ) );
		if( plan is null ) {
			return;
		}

		PdmResult<DownloadOutcomeDto>? res = await this.RunWorkflowExecuteAsync(
			open ? "Open Version" : "Download Version",
			token => this._workflow.ExecuteDownloadVersionsAsync(
				new ExecuteDownloadVersionsCommand(
					[ versionId ],
					target,
					conflictResolution,
					ExpectedPlanDigest: plan.PlanDigest ),
				ct: token ),
			suspendWatcher: true,
			refresh: target == DownloadTargetKind.TempFolder ? FileManagerRefresh.None : FileManagerRefresh.Entries );

		if( open && res is { IsSuccess: true } ) {
			string? targetPath = plan.TargetPaths.FirstOrDefault( p =>
				!string.IsNullOrWhiteSpace( p )
				&& ( string.IsNullOrWhiteSpace( versionName )
					|| string.Equals( Path.GetFileName( p ), versionName, StringComparison.OrdinalIgnoreCase ) ) )
				?? plan.TargetPaths.FirstOrDefault( static p => !string.IsNullOrWhiteSpace( p ) );
			if( !string.IsNullOrWhiteSpace( targetPath ) ) {
				EntryRow? entry = this.SelectedEntries.Count == 1 ? this.SelectedEntries[ 0 ] : null;
				await this.OpenLocalPathWithHandlersAsync(
					entry,
					targetPath,
					isReadOnlyPreview: target == DownloadTargetKind.TempFolder,
					this._pageCancellation.Token );
			}
		}
	}

	private async Task RunHistoryOverwriteAsync( int versionId, string? versionName, bool open )
	{
		VersionDownloadPlanDto? plan = await this.PlanOrShowErrorAsync(
			this._workflow.PlanVersionDownloadAsync(
				new PlanVersionDownloadRequest( [ versionId ], DownloadTargetKind.WorkingFolder ),
				this._pageCancellation.Token ) );
		if( plan is null ) {
			return;
		}
		string actionSuffix = open ? " and open" : string.Empty;
		if( plan.ExistingConflicts.Count > 0 && !await this.Dialogs.ConfirmAsync(
			$"A different local copy of '{versionName ?? $"version {versionId}"}' exists. Overwrite it with version {versionId}{actionSuffix}?",
			"Overwrite Local File", MessageBoxIcon.Warning ) ) {
			return;
		}
		await this.RunHistoryWorkflowDownloadAsync(
			versionId,
			versionName,
			DownloadTargetKind.WorkingFolder,
			FileConflictResolution.Overwrite,
			open,
			plan );
	}

	private async Task MoveHistoryCoreAsync( HpVersion version, bool toTemp )
	{
		(VersionMovePlan plan, bool fromExists, bool toExists) = await Task.Run( () => {
			VersionMovePlan movePlan = this._files.PlanMove( version, toTemp );
			return (movePlan, movePlan.From.Exists, movePlan.To.Exists);
		}, this._pageCancellation.Token );

		string target = toTemp ? "temporary" : "current";
		string prefix = fromExists ? string.Empty : $"File doesn't exist in {plan.From.DirectoryName}.\n";
		string verb = fromExists ? "move" : "download";
		string overwriteNote = toExists ? " and overwrite that version" : string.Empty;
		string message = $"{prefix}Would you like to {verb} this version to {target}{overwriteNote}?";
		string caption = ( fromExists ? "Move" : "Download" ) + ( toExists ? " & Overwrite" : string.Empty );

		if( !await this.Dialogs.ConfirmAsync( message, caption, toExists ? MessageBoxIcon.Warning : MessageBoxIcon.Question ) ) {
			return;
		}

		if( !fromExists && version.id is int versionId and > 0 ) {
			await this.RunHistoryWorkflowDownloadAsync(
				versionId,
				version.name,
				toTemp ? DownloadTargetKind.TempFolder : DownloadTargetKind.WorkingFolder,
				toExists ? FileConflictResolution.Overwrite : FileConflictResolution.Fail,
				open: false );
			return;
		}

		_ = await this.RunTrackedSerializedAsync(
			"Move Version",
			_ => Task.Run( () => this._files.ExecuteMoveAsync( version, plan, overwriteConflict: toExists ) ),
			suspendWatcher: true,
			refresh: FileManagerRefresh.Entries );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryAsync()
	{
		return this.GuardUnlockedAsync( "Version history", "Download Version", async () => {
			if( this.SelectedHistory is not { Version: > 0 } row ) {
				return;
			}
			VersionDownloadPlanDto? plan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanVersionDownloadAsync(
					new PlanVersionDownloadRequest( [ row.Version ], DownloadTargetKind.WorkingFolder ),
					this._pageCancellation.Token ) );
			if( plan is null ) {
				return;
			}
			if( plan.ExistingConflicts.Count == 0 ) {
				await this.RunHistoryWorkflowDownloadAsync(
					row.Version,
					this.SelectedEntries.FirstOrDefault()?.Name,
					DownloadTargetKind.WorkingFolder,
					FileConflictResolution.Fail,
					open: false,
					plan );
				return;
			}

			DialogResult answer = await this.Dialogs.ShowMessageAsync(
				"File exists as a different version.\nRetry:\tDownload to Temporary Folder\nIgnore:\tOverwrite current version\nAbort:\tCancel",
				"File Version Conflict", MessageBoxButtons.AbortRetryIgnore, MessageBoxIcon.Warning );
			if( answer == DialogResult.Retry ) {
				await this.RunHistoryWorkflowDownloadAsync(
					row.Version,
					this.SelectedEntries.FirstOrDefault()?.Name,
					DownloadTargetKind.TempFolder,
					FileConflictResolution.Overwrite,
					open: false );
			} else if( answer == DialogResult.Ignore ) {
				await this.RunHistoryWorkflowDownloadAsync(
					row.Version,
					this.SelectedEntries.FirstOrDefault()?.Name,
					DownloadTargetKind.WorkingFolder,
					FileConflictResolution.Overwrite,
					open: false,
					plan );
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryToTempAsync()
	{
		return this.GuardUnlockedAsync( "Version history", "Download Version", async () => {
			if( this.SelectedHistory is not { Version: > 0 } row ) {
				return;
			}
			await this.RunHistoryWorkflowDownloadAsync(
				row.Version,
				this.SelectedEntries.FirstOrDefault()?.Name,
				DownloadTargetKind.TempFolder,
				FileConflictResolution.Overwrite,
				open: false );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryOverwriteAsync()
	{
		return this.GuardUnlockedAsync( "Version history", "Download Version", async () => {
			if( this.SelectedHistory is not { Version: > 0 } row ) {
				return;
			}
			await this.RunHistoryOverwriteAsync( row.Version, this.SelectedEntries.FirstOrDefault()?.Name, open: false );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryFromTempAsync()
	{
		return this.GuardUnlockedAsync( "Version history", "Open Version", async () => {
			if( this.SelectedHistory is not { Version: > 0 } row ) {
				return;
			}
			await this.RunHistoryWorkflowDownloadAsync(
				row.Version,
				this.SelectedEntries.FirstOrDefault()?.Name,
				DownloadTargetKind.TempFolder,
				FileConflictResolution.Overwrite,
				open: true );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryOverwriteAsync()
	{
		return this.GuardUnlockedAsync( "Version history", "Open Version", async () => {
			if( this.SelectedHistory is not { Version: > 0 } row ) {
				return;
			}
			await this.RunHistoryOverwriteAsync( row.Version, this.SelectedEntries.FirstOrDefault()?.Name, open: true );
		} );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToTempAsync()
	{
		return this.WithHistoryVersionAsync( v => this.MoveHistoryCoreAsync( v, toTemp: true ) );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToWorkingAsync()
	{
		return this.WithHistoryVersionAsync( v => this.MoveHistoryCoreAsync( v, toTemp: false ) );
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryWithDependenciesAsync()
	{
		return this.GuardUnlockedAsync( "Download version with dependencies", "Download Version", async () => {
			if( this.SelectedHistory is not { Version: not 0 } row ) {
				return;
			}
			HpVersion? v = await Task.Run( () => this._files.GetVersionAsync( row.Version ), this._pageCancellation.Token );
			if( v is null ) {
				return;
			}
			VersionDownloadPlanDto? dtoPlan = await this.PlanOrShowErrorAsync(
				this._workflow.PlanVersionDownloadAsync(
					new PlanVersionDownloadRequest( [ row.Version ], DownloadTargetKind.WorkingFolder ),
					this._pageCancellation.Token ) );
			if( dtoPlan is null ) {
				return;
			}

			bool isLatest = this.SelectedEntries.FirstOrDefault()?.LatestId == row.Version;
			string intro = isLatest
				? "You are trying to download the latest version and dependencies. Continue?"
				: "You are trying to download a previous version and dependencies. Continue?";
			string message = $"{intro}\nVersion IDs: {string.Join( ", ", dtoPlan.VersionIds )}\nversion:\n"
				+ $"\tName = {v.name}\n\tID = {v.id}\n\tSize = {v.file_size}\n\tChecksum = {v.checksum}\n"
				+ $"\tMod Date = {v.file_modify_stamp}\n\tWin DL Path = {v.WinPathway}";

			DialogResult choice = await this.Dialogs.ShowMessageAsync( message, "Version Download", MessageBoxButtons.YesNoCancel );
			if( choice != DialogResult.Yes ) {
				return;
			}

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
			if( result is { Value.FailedVersionIds: { Count: > 0 } failed } ) {
				await this.Dialogs.ShowMessageAsync( $"Failed to download version IDs: {string.Join( ", ", failed )}" );
			} else if( result is { IsSuccess: false, Error: { } err } && err.Code != PdmErrorCode.Cancelled ) {
				await this.Dialogs.ShowErrorAsync( err );
			}
		} );
	}
}