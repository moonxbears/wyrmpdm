using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Contracts;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.State;

namespace HackPDM.Presentation.FileManager;

public sealed record PromptSpec( string Message, string Caption );

/// <summary>
/// Pure-C# confirmation prompts, completion outcome messages, command enablement,
/// checkout-plan decisions, and post-delete verification for File Manager actions.
/// </summary>
public static class ActionRules
{
	public const string DeleteUnmodifiedLocalFilesOptionLabel = "Also delete unmodified local files";

	private static readonly Func<EntryRow, bool> s_isRemoteEntry = static e => e.Id is > 0;
	private static readonly Func<EntryRow, bool> s_hasLocalCopy = static e => e.ReprType is EntryReprType.Local or EntryReprType.Both;

	public static bool GetLatestDirectoryWithDeleted()
	{
		return false;
	}

	public static FileManagerRefresh RefreshScopeForSelectionAction()
	{
		return FileManagerRefresh.All;
	}

	public static PromptSpec? BuildDependencyPrompt( CheckoutPlanDto plan )
	{
		ArgumentNullException.ThrowIfNull( plan );
		return BuildDependencyPromptCore( plan.DependencyEntryIds.Count, checkout: true );
	}

	public static PromptSpec? BuildDependencyPrompt( UnCheckoutPlanDto plan )
	{
		ArgumentNullException.ThrowIfNull( plan );
		return BuildDependencyPromptCore( plan.DependencyEntryIds.Count, checkout: false );
	}

	public static PromptSpec? BuildUncheckoutRevertPrompt( UnCheckoutPlanDto plan )
	{
		ArgumentNullException.ThrowIfNull( plan );
		return BuildUncheckoutRevertPromptCore( plan.ModifiedLocalPaths );
	}

	private static PromptSpec? BuildDependencyPromptCore( int dependencyCount, bool checkout )
	{
		return dependencyCount == 0
			? null
			: new PromptSpec(
				$"The selected file(s) reference {dependencyCount} additional dependency file(s).\n"
				+ $"Include referenced dependencies when you {( checkout ? "check out" : "undo check out of" )}?",
				checkout ? "Include Dependencies on Checkout?" : "Include Dependencies on Undo Checkout?" );
	}

	private static PromptSpec? BuildUncheckoutRevertPromptCore( IReadOnlyList<string> modifiedLocalPaths )
	{
		if( modifiedLocalPaths.Count == 0 ) {
			return null;
		}

		int count = modifiedLocalPaths.Count;
		string preview = string.Join( Environment.NewLine, modifiedLocalPaths.Take( 6 ).Select( Path.GetFileName ) );
		string suffix = count > 6 ? $"{Environment.NewLine}…and {count - 6} more" : string.Empty;
		return new PromptSpec(
			$"{count} checked-out file(s) have uncommitted local modifications:\n{preview}{suffix}\n\n"
			+ "Revert local changes back to the server version? (Choosing No keeps your local edits writable.)",
			"Revert Uncommitted Local Changes?" );
	}

	public static PromptSpec BuildLogicalDeleteDirectoryPrompt( string directoryName, int count )
	{
		return new PromptSpec( $"Mark {count} remote entry/entries in '{directoryName}' (and subdirectories) as deleted?", "Logical Delete Directory" );
	}

	public static PromptSpec BuildLogicalDeleteSelectedPrompt( int count )
	{
		return new PromptSpec( $"Mark {count} selected remote entry/entries as deleted?", "Logical Delete" );
	}

	public static PromptSpec BuildRestoreSelectedPrompt( int count )
	{
		return new PromptSpec( $"Restore {count} logically deleted entry/entries on the server?", "Restore Entries" );
	}

	public static PromptSpec BuildForceGetLatestPrompt( int count )
	{
		return new PromptSpec(
			$"Overwrite local modifications for {count} selected file(s) with the latest server version?\n"
			+ "Uncommitted local changes will be discarded.",
			"Force Get Latest (Overwrite Local Changes)" );
	}

	public static PromptSpec? BuildGetLatestOverwritePrompt( IReadOnlyList<string> modifiedLocalPaths )
	{
		ArgumentNullException.ThrowIfNull( modifiedLocalPaths );
		if( modifiedLocalPaths.Count == 0 ) {
			return null;
		}

		int count = modifiedLocalPaths.Count;
		string preview = string.Join( Environment.NewLine, modifiedLocalPaths.Take( 6 ).Select( Path.GetFileName ) );
		string suffix = count > 6 ? $"{Environment.NewLine}…and {count - 6} more" : string.Empty;
		return new PromptSpec(
			$"{count} file(s) have uncommitted local modifications:\n{preview}{suffix}\n\n"
			+ "Overwrite local modifications with the latest server version? (Choosing No keeps your local edits intact.)",
			"Overwrite Modified Local Files?" );
	}

	public static PromptSpec BuildForceUndoOtherMachinePrompt( IReadOnlyList<EntryRow> entries )
	{
		ArgumentNullException.ThrowIfNull( entries );
		int count = entries.Count;
		string[] machines = [ .. entries
			.Select( static e => !string.IsNullOrWhiteSpace( e.CheckoutNodeName )
				? e.CheckoutNodeName.Trim()
				: e.CheckoutNodeId is int nid and > 0 ? $"node #{nid}" : "another machine" )
			.Distinct( StringComparer.OrdinalIgnoreCase ) ];
		string machineSummary = machines.Length > 0 ? string.Join( ", ", machines ) : "another machine";
		return new PromptSpec(
			$"Force undo checkout for {count} file(s) currently checked out by you on {machineSummary}?\n\n"
			+ "Any uncommitted edits on that workstation will remain stranded and will not be uploaded automatically.",
			"Force Undo Checkout (Other Machine)" );
	}

	public static string? BuildOperationOutcomeMessage( bool wasCancelled, bool hasErrors, string successMessage = "Completed!" )
	{
		return wasCancelled || hasErrors ? null : successMessage;
	}

	public static string? BuildPermanentDeleteErrorMessage( bool wasCancelled, bool deleted )
	{
		return wasCancelled || deleted ? null : "Was unable to delete entries.";
	}

	/// <summary>Returns paths that still exist according to the caller-supplied existence predicate (zero direct disk I/O).</summary>
	public static IReadOnlyList<string> FindRemainingFiles( IEnumerable<string> paths, Func<string, bool> fileExists )
	{
		ArgumentNullException.ThrowIfNull( paths );
		ArgumentNullException.ThrowIfNull( fileExists );
		return [ .. paths.Where( p => !string.IsNullOrEmpty( p ) && fileExists( p ) ) ];
	}

	public static bool CanRunRemoteDirectoryOp( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return !isOperationBusy && dir is { DirectoryId: > 0 };
	}

	public static bool CanCommitDirectory( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return IsLocalDirectoryIdle( dir, isOperationBusy );
	}

	public static bool CanOpenDirectory( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return IsLocalDirectoryIdle( dir, isOperationBusy );
	}

	public static bool CanLocalDeleteDirectory( DirectoryRef? dir, bool isOperationBusy = false )
	{
		return IsLocalDirectoryIdle( dir, isOperationBusy );
	}

	public static bool IsCheckedOutByMeOnOtherNode(
		EntryRow entry,
		int? currentUserId = null,
		int? currentNodeId = null )
	{
		ArgumentNullException.ThrowIfNull( entry );
		if( entry.Id is not > 0 ) {
			return false;
		}
		if( entry.IsCheckedOutByMeOnOtherNode ) {
			return true;
		}
		if( entry.Checkout?.id is not int ownerId || ownerId <= 0 ) {
			return false;
		}
		if( currentUserId is not int uid || uid <= 0 || ownerId != uid ) {
			return false;
		}
		return entry.CheckoutNodeId is int nodeId and > 0
			&& currentNodeId is int myNodeId and > 0
			&& nodeId != myNodeId;
	}

	public static bool CanGetLatestSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, s_isRemoteEntry );
	}

	public static bool CanForceGetLatest( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, static e =>
			e.Id is > 0
			&& e.Status != FileStatus.Dt
			&& ( e.Status is FileStatus.Lm or FileStatus.Cm || s_hasLocalCopy( e ) ) );
	}

	public static bool CanCheckoutSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, static e => e.Id is > 0 && e.Checkout is null );
	}

	public static bool CanUndoCheckoutSelected(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		bool isOperationBusy = false,
		int? currentNodeId = null )
	{
		return AnyIdle( selected, isOperationBusy, e =>
			e.Id is > 0
			&& e.Checkout is not null
			&& !IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId )
			&& e.Status != FileStatus.Co
			&& ( currentUserId is null or <= 0 || e.Checkout.id is null or <= 0 || e.Checkout.id == currentUserId ) );
	}

	public static bool CanForceUndoOtherMachine(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		int? currentNodeId = null,
		bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, e => IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId ) );
	}

	public static bool CanCommitSelected(
		IReadOnlyList<EntryRow> selected,
		bool isOperationBusy = false,
		int? currentUserId = null,
		int? currentNodeId = null )
	{
		return AnyIdle( selected, isOperationBusy, e =>
			!IsCheckedOutByMeOnOtherNode( e, currentUserId, currentNodeId )
			&& e.Status is FileStatus.Lo or FileStatus.Lm or FileStatus.Cm );
	}

	public static bool CanLogicalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, static e => e.Id is > 0 && e.Status != FileStatus.Dt );
	}

	public static bool CanRestoreSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, static e => e.Id is > 0 && e.Status == FileStatus.Dt );
	}

	public static bool CanPermanentDeleteSelected(
		IReadOnlyList<EntryRow> selected,
		bool isOperationBusy = false,
		bool isPdmAdmin = true )
	{
		return isPdmAdmin && AnyIdle( selected, isOperationBusy, s_isRemoteEntry );
	}

	public static bool CanLocalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, static e => s_hasLocalCopy( e ) || e.Status is not FileStatus.Ro and not FileStatus.Dt );
	}

	public static bool CanOpenSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return !isOperationBusy && selected.Count > 0;
	}

	public static bool CanOpenSelectedLatestLocal( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, s_hasLocalCopy );
	}

	public static bool CanOpenSelectedLatestRemote( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, s_isRemoteEntry );
	}

	public static bool CanOpenSelectedFolders( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
	{
		return AnyIdle( selected, isOperationBusy, s_hasLocalCopy );
	}

	public static bool CanCopySelectedRelativePath(
		IReadOnlyList<EntryRow> selected,
		string? currentFolderTreePath = null,
		string? vaultRoot = null )
	{
		return PathCopyRules.CanCopyEntryPaths( selected, absolute: false, currentFolderTreePath, vaultRoot: vaultRoot );
	}

	public static bool CanCopySelectedAbsolutePath(
		IReadOnlyList<EntryRow> selected,
		string? currentFolderTreePath = null,
		string? vaultRoot = null )
	{
		return PathCopyRules.CanCopyEntryPaths( selected, absolute: true, currentFolderTreePath, vaultRoot: vaultRoot );
	}

	public static bool CanUploadPreview(
		IReadOnlyList<EntryRow> selected,
		int? selectedHistoryVersionId = null,
		bool isOperationBusy = false )
	{
		return !isOperationBusy
			&& selected.Count == 1
			&& selected[ 0 ].Status != FileStatus.Dt
			&& ( selected[ 0 ].LatestId is > 0 || selectedHistoryVersionId is > 0 );
	}

	public static bool CanRunHistoryAction( bool isOperationBusy = false )
	{
		return !isOperationBusy;
	}

	public static bool CanResumeSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
	{
		return !isOperationBusy && hasResumableDownload;
	}

	public static bool CanClearSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
	{
		return !isOperationBusy && hasResumableDownload;
	}

	private static bool IsLocalDirectoryIdle( DirectoryRef? dir, bool isOperationBusy )
	{
		return !isOperationBusy && dir is { IsRemoteOnly: false };
	}

	private static bool AnyIdle( IReadOnlyList<EntryRow> rows, bool isOperationBusy, Func<EntryRow, bool> predicate )
	{
		if( isOperationBusy ) {
			return false;
		}
		for( int i = 0; i < rows.Count; i++ ) {
			if( predicate( rows[ i ] ) ) {
				return true;
			}
		}
		return false;
	}
}