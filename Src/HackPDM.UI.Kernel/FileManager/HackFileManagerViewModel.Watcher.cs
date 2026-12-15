using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.FileManager;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.State;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private const int MaxSingleRowUpdates = 25;
	private const int BulkReloadChangeThreshold = 200;
	private const int TreeUpdateCooldownMs = 50;
	private const int OverflowRefreshCooldownMs = 500;

	private readonly SemaphoreSlim _localChangesGate = new( 1, 1 );
	private readonly Lock _watcherQueueGate = new();
	private readonly Dictionary<string, LocalFileChange> _queuedWatcherChanges = new( PwaPaths.PathComparer );
	private readonly List<LocalFileChange> _pendingChangesDuringLoad = [];
	private Timer _watcherCooldownTimer = null!;

	private bool _watcherSubscribed;
	private bool _queuedWatcherOverflow;
	private bool _watcherDrainScheduled;
	private bool _watcherScheduledForOverflow;
	private bool _watcherDrainRunning;
	private long _lastTreePushTick = long.MinValue / 2;
	private Task? _watchStartTask;

	private void InitializeWatcher()
	{
		this._watcherCooldownTimer = new Timer(
			static s => UiDispatcher.Post( () => _ = ( ( HackFileManagerViewModel )s! ).DrainWatcherQueueAsync() ),
			this,
			Timeout.Infinite,
			Timeout.Infinite );
	}

	private void StartWatchingVault( string vaultPath )
	{
		if( !this._watcherSubscribed && !this.IsDisposed ) {
			this._watcherSubscribed = true;
			this._localFiles.Changed += this.OnLocalFilesChanged;
			this._localFiles.Overflowed += this.OnLocalChangesLost;
		}
		CancellationToken token = this._pageCancellation.Token;
		this._watchStartTask = Task.Run( () => {
			try {
				if( !token.IsCancellationRequested && !this.IsDisposed ) {
					this._localFiles.Watch( vaultPath );
				}
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			} catch( Exception ex ) {
				HackLogger.Warn( "FileManager", $"Starting local vault watcher for '{vaultPath}' failed: {ex.Message}", ex );
			}
		}, token );
	}

	private void DisposeWatcher()
	{
		if( this._watcherSubscribed ) {
			this._watcherSubscribed = false;
			this._localFiles.Changed -= this.OnLocalFilesChanged;
			this._localFiles.Overflowed -= this.OnLocalChangesLost;
		}
		lock( this._watcherQueueGate ) {
			this._queuedWatcherChanges.Clear();
			this._queuedWatcherOverflow = this._watcherDrainScheduled = this._watcherScheduledForOverflow = false;
			this._watcherCooldownTimer.Dispose();
		}
		this._localChangesGate.Dispose();
	}

	private void ReplayPendingDuringLoadIfAny()
	{
		if( this._pendingChangesDuringLoad.Count == 0 ) {
			return;
		}
		List<LocalFileChange> replay = [ .. this._pendingChangesDuringLoad ];
		this._pendingChangesDuringLoad.Clear();
		_ = this.ApplyLocalChangesAsync( replay );
	}

	private void OnLocalFilesChanged( IReadOnlyList<LocalFileChange> batch )
	{
		if( this.IsDisposed || batch.Count == 0 ) {
			return;
		}
		lock( this._watcherQueueGate ) {
			if( this.IsDisposed ) {
				return;
			}
			if( !this._queuedWatcherOverflow ) {
				if( batch.Count > BulkReloadChangeThreshold || this._queuedWatcherChanges.Count + batch.Count > BulkReloadChangeThreshold ) {
					this.MarkOverflowLocked();
				} else {
					for( int i = 0; i < batch.Count; i++ ) {
						WatcherRules.MergeQueuedChange( this._queuedWatcherChanges, batch[ i ] );
					}
				}
			}
			this.ScheduleWatcherDrainLocked();
		}
	}

	private void OnLocalChangesLost()
	{
		if( this.IsDisposed ) {
			return;
		}
		lock( this._watcherQueueGate ) {
			if( this.IsDisposed ) {
				return;
			}
			this.MarkOverflowLocked();
			this.ScheduleWatcherDrainLocked();
		}
	}

	private void MarkOverflowLocked()
	{
		this._queuedWatcherChanges.Clear();
		this._queuedWatcherOverflow = true;
	}

	private bool TryArmCooldownLocked( bool overflow )
	{
		if( UiDispatcher.Current is InlineUiDispatcher ) {
			return false;
		}
		long remainingMs = ( overflow ? OverflowRefreshCooldownMs : TreeUpdateCooldownMs ) - ( Environment.TickCount64 - this._lastTreePushTick );
		if( remainingMs <= 0 ) {
			return false;
		}
		this._watcherDrainScheduled = true;
		this._watcherScheduledForOverflow = overflow;
		this._watcherCooldownTimer.Change( ( int )remainingMs, Timeout.Infinite );
		return true;
	}

	private void ScheduleWatcherDrainLocked()
	{
		if( this._watcherDrainRunning || ( !this._queuedWatcherOverflow && this._queuedWatcherChanges.Count == 0 ) ) {
			return;
		}
		if( this._watcherDrainScheduled ) {
			if( this._queuedWatcherOverflow && !this._watcherScheduledForOverflow ) {
				this._watcherScheduledForOverflow = true;
				_ = this.TryArmCooldownLocked( overflow: true );
			}
			return;
		}
		if( this.TryArmCooldownLocked( this._queuedWatcherOverflow ) ) {
			return;
		}

		this._watcherDrainScheduled = true;
		this._watcherScheduledForOverflow = this._queuedWatcherOverflow;
		UiDispatcher.Post( () => _ = this.DrainWatcherQueueAsync() );
	}

	private async Task DrainWatcherQueueAsync()
	{
		if( this.IsDisposed ) {
			return;
		}

		bool overflow;
		List<LocalFileChange>? batch = null;
		lock( this._watcherQueueGate ) {
			if( this.IsDisposed || this._watcherDrainRunning ) {
				this._watcherDrainScheduled = this._watcherScheduledForOverflow = false;
				return;
			}
			overflow = this._queuedWatcherOverflow;
			if( overflow && this.TryArmCooldownLocked( overflow: true ) ) {
				return;
			}

			this._watcherDrainScheduled = this._watcherScheduledForOverflow = this._queuedWatcherOverflow = false;
			if( !overflow && this._queuedWatcherChanges.Count > 0 ) {
				batch = [ .. this._queuedWatcherChanges.Values ];
				this._queuedWatcherChanges.Clear();
			}
			if( !overflow && batch is null ) {
				return;
			}
			this._watcherDrainRunning = true;
		}

		try {
			if( overflow ) {
				await this.ResyncLocalTreeAfterBurstAsync();
			} else if( batch is not null ) {
				await this.ApplyLocalChangesAsync( batch );
			}
		} catch( Exception ex ) {
			HackLogger.Error( "FileManager", $"Draining local file changes failed: {ex.Message}", ex );
		} finally {
			lock( this._watcherQueueGate ) {
				this._lastTreePushTick = Environment.TickCount64;
				this._watcherDrainRunning = false;
				if( !this.IsDisposed && ( this._queuedWatcherOverflow || this._queuedWatcherChanges.Count > 0 ) ) {
					this.ScheduleWatcherDrainLocked();
				}
			}
		}
	}

	public async Task ApplyLocalChangesAsync( IReadOnlyList<LocalFileChange> batch )
	{
		if( this.IsDisposed || batch.Count == 0 ) {
			return;
		}

		UiEventEnvelope<LocalFileBatchClassifyingEventPayload> batchEnvelope = await this._eventBus.PublishAsync(
			new LocalFileBatchClassifyingEventPayload( batch, this.LastSelectedNodePath ),
			this._pageCancellation.Token );
		if( batchEnvelope.IsCancelled || this.IsDisposed ) {
			return;
		}
		IReadOnlyList<LocalFileChange> effectiveBatch = batchEnvelope.Payload.Changes;
		if( effectiveBatch.Count == 0 ) {
			return;
		}
		if( effectiveBatch.Count > BulkReloadChangeThreshold ) {
			await this.ResyncLocalTreeAfterBurstAsync();
			return;
		}

		bool entered = false;
		try {
			await this._localChangesGate.WaitAsync( this._pageCancellation.Token );
			entered = true;
			if( this.IsDisposed ) {
				return;
			}

			string? activeFolder = this.LastSelectedNodePath;
			string? listed = this.IsListLoaded ? activeFolder : null;
			bool entriesLoading = !this.IsListLoaded && activeFolder is not null;
			FolderTreeSnapshot? treeSnapshot = this._state.TreeSnapshot;

			(ClassifiedWatcherBatch classified, FolderTreeSnapshot? updatedSnapshot) = await Task.Run(
				() => {
					ClassifiedWatcherBatch batchResult = WatcherRules.ClassifyChanges(
						effectiveBatch, listed, activeFolder, treeSnapshot, entriesLoading, out FolderTreeSnapshot? nextSnapshot, Directory.Exists );
					return (batchResult, nextSnapshot);
				},
				this._pageCancellation.Token );
			if( this.IsDisposed ) {
				return;
			}

			if( classified.Pending.Count > 0 ) {
				if( this.IsListLoaded && PwaPaths.SameTreePath( this.LastSelectedNodePath, activeFolder ) ) {
					listed ??= this.LastSelectedNodePath;
					classified.Here.AddRange( classified.Pending );
				} else if( !this.IsListLoaded ) {
					this._pendingChangesDuringLoad.AddRange( classified.Pending );
				}
			}

			if( classified.FallbackSelectedPath is not null ) {
				this.LastSelectedNodePath = classified.FallbackSelectedPath;
			}
			if( classified.TreeChanged && updatedSnapshot is not null ) {
				this._state.SnapshotRefreshed( updatedSnapshot );
				if( !this.IsDisposed && this.TreeLoaded is { } onTreeLoaded ) {
					await onTreeLoaded( updatedSnapshot );
				}
			}
			foreach( KeyValuePair<string, LocalChangeKind> pair in classified.Elsewhere ) {
				this.FolderChanged?.Invoke( pair.Key, pair.Value );
			}

			if( classified.ReloadCurrentEntries || classified.Here.Count > MaxSingleRowUpdates ) {
				this.RequestRefresh( FileManagerRefresh.Entries );
				return;
			}
			if( classified.Here.Count == 0 || listed is null ) {
				return;
			}

			Dictionary<string, string> uniquePathsByName = new( PwaPaths.PathComparer );
			foreach( LocalFileChange change in classified.Here ) {
				uniquePathsByName[ Path.GetFileName( change.FullPath ) ] = change.FullPath;
			}

			int generation = Volatile.Read( ref this._entriesLoadGeneration );
			List<EntryRow> currentEntries = [ .. this.Entries ];
			(string Field, bool Descending)? sort = this._state.Sort;

			LiveBatchUpdate? update = await Task.Run(
				() => this.BuildLiveBatchAsync( currentEntries, uniquePathsByName, sort, listed, this._pageCancellation.Token ),
				this._pageCancellation.Token );

			if( update is { } live && !this.IsDisposed && this.IsListLoaded
				&& PwaPaths.SameTreePath( this.LastSelectedNodePath, listed )
				&& generation == Volatile.Read( ref this._entriesLoadGeneration ) ) {
				this.ApplyLiveBatchResult( live.Result, live.LocalPending, live.RemotePending, live.ModifiedCount, live.Replacements, generation );
			}
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception e ) {
			HackLogger.Error( "FileManager", $"Live file update failed: {e.Message}", e );
		} finally {
			if( entered ) {
				try {
					this._localChangesGate.Release();
				} catch( ObjectDisposedException ) {
				}
			}
		}
	}

	private async Task ResyncLocalTreeAfterBurstAsync()
	{
		if( this.IsDisposed ) {
			return;
		}

		bool entered = false;
		try {
			await this._localChangesGate.WaitAsync( this._pageCancellation.Token );
			entered = true;
			if( this.IsDisposed ) {
				return;
			}

			FolderTreeSnapshot? currentSnapshot = this._state.TreeSnapshot;
			string vaultRoot = this.ResolveVaultRoot();
			if( currentSnapshot is null || string.IsNullOrWhiteSpace( vaultRoot ) ) {
				this.RequestRefresh( FileManagerRefresh.All );
				return;
			}

			CancellationToken token = this._pageCancellation.Token;
			FolderTreeSnapshot? resynced = await Task.Run(
				() => QueryTree.ResyncLocalOverlay( currentSnapshot, vaultRoot, token ),
				token );
			if( this.IsDisposed || token.IsCancellationRequested ) {
				return;
			}

			if( resynced is not null ) {
				if( this._state.SnapshotStore.TryApplyResyncOverlay( currentSnapshot.IncludeDeleted, currentSnapshot, resynced ) ) {
					this._state.SnapshotRefreshed( resynced, publishToStore: false );
				} else if( this._state.SnapshotStore.GetSnapshot( currentSnapshot.IncludeDeleted ) is { } latest ) {
					resynced = latest;
					this._state.SnapshotRefreshed( resynced, publishToStore: false );
				} else {
					this._state.SnapshotRefreshed( resynced, publishToStore: true );
				}

				if( ResolveFallbackSelectedPath( resynced, this.LastSelectedNodePath ) is { } fallbackPath ) {
					this.LastSelectedNodePath = fallbackPath;
				}
				if( this.TreeLoaded is { } onTreeLoaded ) {
					await onTreeLoaded( resynced );
				}
			}

			this.RequestRefresh( FileManagerRefresh.Entries );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Error( "FileManager", $"Resyncing local directory tree after burst failed: {ex.Message}", ex );
		} finally {
			if( entered ) {
				try {
					this._localChangesGate.Release();
				} catch( ObjectDisposedException ) {
				}
			}
		}
	}

	private static string? ResolveFallbackSelectedPath( FolderTreeSnapshot treeSnapshot, string? activeFolder )
	{
		if( string.IsNullOrEmpty( activeFolder ) || treeSnapshot.Count == 0 || treeSnapshot.IsTombstoned( 0 ) ) {
			return null;
		}
		string[] selectedSegments = PwaPaths.Segments( activeFolder );
		if( treeSnapshot.TryFindBySegments( selectedSegments, out _ ) ) {
			return null;
		}
		int len = selectedSegments.Length - 1;
		while( len > 0 && !treeSnapshot.TryFindBySegments( selectedSegments.AsSpan( 0, len ), out _ ) ) {
			len--;
		}
		string rootName = treeSnapshot.GetName( 0 );
		return len == 0
			? rootName
			: string.Join( PwaPaths.NameSeparator, [ rootName, .. selectedSegments[ ..len ] ] );
	}

	private void ApplyLiveBatchResult(
		EntryListResult result,
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int modifiedCount,
		IReadOnlyDictionary<EntryRow, EntryRow?> replacements,
		int generation )
	{
		this.LiveBatchApplying?.Invoke( true );
		try {
			this.Entries.ReplaceAll( result.Rows );
#if !WINDOWS
			if( !this.IsGroupingEnabled ) {
				this.FlatEntries.ReplaceAll( result.Rows );
			}
#endif
			this._state.RememberEntries( this.LastSelectedNodePath, this.ShowInactive, result );
			this.ApplyEntryLabels( result, localPending, remotePending, modifiedCount, generation, immediate: true );
			this.IsEmptyDirectory = this.IsListLoaded && this.SelectedDirectory is not null && result.Rows.Count == 0;
			this.RowsReplaced?.Invoke( replacements );
			if( this.IsGroupingEnabled ) {
				this.GroupingChanged?.Invoke();
			}
		} finally {
			this.LiveBatchApplying?.Invoke( false );
		}
	}

	private readonly record struct LiveBatchUpdate(
		EntryListResult Result,
		List<EntryRow> LocalPending,
		List<EntryRow> RemotePending,
		int ModifiedCount,
		Dictionary<EntryRow, EntryRow?> Replacements );

	private async Task<LiveBatchUpdate?> BuildLiveBatchAsync(
		List<EntryRow> currentEntries,
		Dictionary<string, string> uniquePathsByName,
		(string Field, bool Descending)? sort,
		string folderPath,
		CancellationToken token )
	{
		Dictionary<string, int> indexByName = WatcherRules.BuildNameIndex( currentEntries );
		(int ExistingIndex, EntryRow? OldRow, string LocalPath)[] workItems =
		[
			.. uniquePathsByName.Select( kv =>
			{
				int idx = indexByName.TryGetValue( kv.Key, out int foundIdx ) ? foundIdx : -1;
				return (idx, idx >= 0 ? currentEntries[ idx ] : null, kv.Value);
			} )
		];

		EntryRow?[] refreshedRows = new EntryRow?[ workItems.Length ];
		await Parallel.ForEachAsync(
			Enumerable.Range( 0, workItems.Length ),
			new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp( workItems.Length, 1, 8 ), CancellationToken = token },
			async ( i, ct ) => {
				refreshedRows[ i ] = await this._entryList.RefreshRowAsync(
					workItems[ i ].OldRow, workItems[ i ].LocalPath, filterUnknownTypes: true, ct ).ConfigureAwait( false );
			} );
		token.ThrowIfCancellationRequested();

		Dictionary<EntryRow, EntryRow?> replacements = [];
		HashSet<int> removedIndices = [];
		List<EntryRow> addedRows = [];
		bool changed = false;

		for( int i = 0; i < workItems.Length; i++ ) {
			(int idx, EntryRow? oldRow, string _) = workItems[ i ];
			EntryRow? nextRow = refreshedRows[ i ];
			if( nextRow is null ) {
				if( idx < 0 ) {
					continue;
				}
				removedIndices.Add( idx );
				replacements[ oldRow! ] = null;
			} else if( idx >= 0 ) {
				currentEntries[ idx ] = nextRow;
				replacements[ oldRow! ] = nextRow;
			} else {
				addedRows.Add( nextRow );
			}
			changed = true;
		}
		if( !changed ) {
			return null;
		}

		IReadOnlyList<EntryRow> combined = [ .. currentEntries.Where( ( _, i ) => !removedIndices.Contains( i ) ), .. addedRows ];
		IReadOnlyList<EntryRow> filtered = this._entryFilters.Apply(
			combined,
			new EntryFilterContext( folderPath, this.ShowInactive, SearchText: null ) );
		List<EntryRow> updatedRows = filtered as List<EntryRow> ?? [ .. filtered ];
		if( sort is (string field, bool descending ) && this._entryColumns.TryGetSortKey( field, out Func<EntryRow, IComparable?>? sortKey ) ) {
			updatedRows = EntryListRules.SortRows( updatedRows, sortKey!, descending );
		}

		await this._entryEnrichers.EnrichAsync( updatedRows, token ).ConfigureAwait( false );

		int remoteCount = 0;
		int localOnlyCount = 0;
		int localAndRemoteCount = 0;
		foreach( EntryRow r in updatedRows ) {
			if( r.Id is > 0 ) {
				remoteCount++;
			}
			if( r.ReprType == EntryReprType.Local ) {
				localOnlyCount++;
			} else if( r.ReprType == EntryReprType.Both ) {
				localAndRemoteCount++;
			}
		}

		EntryListResult result = new( updatedRows, remoteCount, localOnlyCount, localAndRemoteCount );
		(List<EntryRow> localPending, List<EntryRow> remotePending, int modifiedCount) =
			EntryListRules.CollectChangeBuckets( updatedRows, this._changeClassifiers );
		return new LiveBatchUpdate( result, localPending, remotePending, modifiedCount, replacements );
	}
}