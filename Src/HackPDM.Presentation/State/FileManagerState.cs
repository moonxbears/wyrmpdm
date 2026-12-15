using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Presentation.State;

[Flags]
public enum FileManagerRefresh
{
	None = 0,
	Entries = 1,
	Tree = 2,
	All = Entries | Tree,
}

/// <summary>Session-scoped file manager context preserved across page navigation (zero disk I/O, zero Full types).</summary>
public sealed class FileManagerState( Func<string, bool>? directoryExists = null )
{
	public const int MaxCachedEntries = 5000;
	public const int MaxCachedFolders = 16;
	public const string DefaultEntriesTabId = "kernel.fm.tab.entries";
	public const string DefaultChangesTabId = "kernel.fm.tab.changes";

	private sealed record PendingLocateRequest( IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure );
	private readonly record struct EntriesCacheKey( string? Path, bool IncludeDeleted );
	private sealed record class EntriesCacheEntry( EntriesCacheKey Key, string? OriginalPath, EntryListResult Result );

	private sealed class EntriesCacheKeyComparer : IEqualityComparer<EntriesCacheKey>
	{
		public static EntriesCacheKeyComparer Instance { get; } = new();

		public bool Equals( EntriesCacheKey x, EntriesCacheKey y )
			=> x.IncludeDeleted == y.IncludeDeleted
				&& string.Equals( x.Path, y.Path, StringComparison.OrdinalIgnoreCase );

		public int GetHashCode( EntriesCacheKey obj )
			=> HashCode.Combine(
				obj.Path is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode( obj.Path ),
				obj.IncludeDeleted );
	}

	private readonly Func<string, bool>? _directoryExists = directoryExists;
	private readonly Lock _entriesGate = new();
	private readonly Dictionary<EntriesCacheKey, LinkedListNode<EntriesCacheEntry>> _entriesByKey = new( EntriesCacheKeyComparer.Instance );
	private readonly LinkedList<EntriesCacheEntry> _entriesLru = new();
	private FolderTreeSnapshot? _treeSnapshot;
	private string? _selectedPath;
	private FileManagerRefresh _stale;
	private string? _activeEntriesPath;
	private int _staleVersion;
	private int _livePages;
	private PendingLocateRequest? _pendingLocate;

	public ISessionStateBag Extensions { get; } = new SessionStateBag();
	public TreeSnapshotStore SnapshotStore { get; } = new();
	public Lock TreeGate { get; } = new();

	public FolderTreeSnapshot? TreeSnapshot {
		get => Volatile.Read( ref this._treeSnapshot );
		set => Volatile.Write( ref this._treeSnapshot, value );
	}

	public DirectoryRef? SelectedDirectory { get; set; }

	public string? SelectedPath {
		get {
			lock( this._entriesGate ) {
				return this._selectedPath;
			}
		}
		set {
			lock( this._entriesGate ) {
				this._selectedPath = value;
			}
		}
	}

	public HashSet<string> ExpandedPaths { get; } = new( StringComparer.OrdinalIgnoreCase );

	public bool HasExpandedPaths {
		get {
			lock( this._entriesGate ) {
				return this.ExpandedPaths.Count > 0;
			}
		}
	}
	public IReadOnlyList<string> SelectedEntryNames { get; set; } = [];
	public string ActiveWorkspaceTabId { get; set; } = DefaultEntriesTabId;
	public string? SelectedDetailTab { get; set; }
	public bool ShowInactive { get; set; }
	public bool IsGroupingEnabled { get; set; }
	public string? GroupField { get; set; }
	public (string Field, bool Descending)? Sort { get; set; }

	public FileManagerRefresh Stale {
		get {
			lock( this._entriesGate ) {
				return this._stale;
			}
		}
		private set {
			lock( this._entriesGate ) {
				this._stale = value;
			}
		}
	}

	public int StaleVersion => Volatile.Read( ref this._staleVersion );

	public int LivePages {
		get => Volatile.Read( ref this._livePages );
		set => Volatile.Write( ref this._livePages, value );
	}

	public event Func<IReadOnlyList<string>, string?, Task>? LocateRequested;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateWithOptionsRequested;

	public (IReadOnlyList<string> Segments, string? FileName)? PendingLocate =>
		Volatile.Read( ref this._pendingLocate ) is { } pending ? (pending.Segments, pending.FileName) : null;

	public void RememberEntries( string? treePath, bool includeDeleted, EntryListResult result )
	{
		ArgumentNullException.ThrowIfNull( result );
		EntriesCacheKey key = CreateEntriesCacheKey( treePath, includeDeleted );
		lock( this._entriesGate ) {
			this._activeEntriesPath = treePath;
			if( result.Rows.Count > MaxCachedEntries ) {
				this.RemoveCachedEntryLocked( key );
			} else if( this._entriesByKey.TryGetValue( key, out LinkedListNode<EntriesCacheEntry>? existing ) ) {
				existing.Value = new EntriesCacheEntry( key, treePath, result );
				this._entriesLru.Remove( existing );
				this._entriesLru.AddFirst( existing );
			} else {
				LinkedListNode<EntriesCacheEntry> node = new( new EntriesCacheEntry( key, treePath, result ) );
				this._entriesLru.AddFirst( node );
				this._entriesByKey[ key ] = node;
				while( this._entriesByKey.Count > MaxCachedFolders && this._entriesLru.Last is { } oldest ) {
					this._entriesLru.RemoveLast();
					this._entriesByKey.Remove( oldest.Value.Key );
				}
			}
			this._stale &= ~FileManagerRefresh.Entries;
		}
	}

	public bool TryGetEntries( string? treePath, bool includeDeleted, [MaybeNullWhen( false )] out EntryListResult result )
	{
		EntriesCacheKey key = CreateEntriesCacheKey( treePath, includeDeleted );
		lock( this._entriesGate ) {
			if( ( this._stale & FileManagerRefresh.Entries ) == 0
				&& this._entriesByKey.TryGetValue( key, out LinkedListNode<EntriesCacheEntry>? node ) ) {
				this._entriesLru.Remove( node );
				this._entriesLru.AddFirst( node );
				this._activeEntriesPath = treePath;
				result = node.Value.Result;
				return true;
			}
			result = null;
			return false;
		}
	}

	public void MarkStale( FileManagerRefresh what )
	{
		if( what == FileManagerRefresh.None ) {
			return;
		}

		Interlocked.Increment( ref this._staleVersion );
		lock( this._entriesGate ) {
			this._stale |= what;
			if( ( what & FileManagerRefresh.Entries ) != 0 ) {
				this.ClearEntriesCacheLocked();
			}
		}

		this.Extensions.NotifyStale();
	}

	public void SnapshotRefreshed( FolderTreeSnapshot snapshot, bool publishToStore = true )
	{
		ArgumentNullException.ThrowIfNull( snapshot );
		if( publishToStore ) {
			this.SnapshotStore.PublishSnapshot( snapshot.IncludeDeleted, snapshot );
		}
		Volatile.Write( ref this._treeSnapshot, snapshot );
		lock( this._entriesGate ) {
			this._stale &= ~FileManagerRefresh.Tree;
		}
	}

	public HashSet<string> SnapshotExpandedPaths()
	{
		lock( this._entriesGate ) {
			return new HashSet<string>( this.ExpandedPaths, StringComparer.OrdinalIgnoreCase );
		}
	}

	public bool AddExpandedPath( string path )
	{
		ArgumentNullException.ThrowIfNull( path );
		lock( this._entriesGate ) {
			return this.ExpandedPaths.Add( path );
		}
	}

	public bool RemoveExpandedPath( string path )
	{
		ArgumentNullException.ThrowIfNull( path );
		lock( this._entriesGate ) {
			return this.ExpandedPaths.Remove( path );
		}
	}

	public void ReplaceExpandedPaths( IEnumerable<string> paths )
	{
		ArgumentNullException.ThrowIfNull( paths );
		lock( this._entriesGate ) {
			this.ExpandedPaths.Clear();
			foreach( string path in paths ) {
				if( !string.IsNullOrWhiteSpace( path ) ) {
					this.ExpandedPaths.Add( path );
				}
			}
		}
	}

	public void LocalFilesChanged( IReadOnlyList<LocalFileChange>? changes, Func<string, bool>? directoryExists = null )
	{
		bool live = this.LivePages > 0;
		(FolderTreeSnapshot? treeSnapshot, string? activePath) = this.CaptureSnapshotAndActivePath();
		if( changes is null || changes.Count > 250 ) {
			if( live ) {
				this.InvalidateBackgroundCachedFolders( activePath, static ( cachedPath, active ) => !PwaPaths.SameTreePath( cachedPath, active ) );
				return;
			}
			this.MarkStale( FileManagerRefresh.All );
			return;
		}

		Func<string, bool>? checkDirectory = directoryExists ?? this._directoryExists;
		FileManagerRefresh what = FileManagerRefresh.None;
		for( int i = 0; i < changes.Count; i++ ) {
			LocalFileChange change = changes[ i ];
			string? itemPath = PwaPaths.ToServerName( change.FullPath );
			bool isDir = change.IsDirectory
				|| ( change.Kind != LocalChangeKind.Deleted && checkDirectory is not null && checkDirectory( change.FullPath ) );
			if( !isDir && change.Kind == LocalChangeKind.Deleted
				&& treeSnapshot is not null
				&& PwaPaths.Segments( itemPath ) is { Length: > 0 } segs ) {
				isDir = treeSnapshot.TryFindBySegments( segs, out _ );
			}

			if( isDir ) {
				what |= FileManagerRefresh.Tree;
				if( itemPath is not null ) {
					this.InvalidateMatchingCachedFolders(
						itemPath,
						live ? activePath : null,
						static ( cachedPath, target ) => PwaPaths.IsSameOrAncestorTreePath( target, cachedPath ) );
					if( activePath is not null && PwaPaths.IsSameOrAncestorTreePath( itemPath, activePath ) ) {
						what |= FileManagerRefresh.Entries;
					}
				}
			} else {
				string? parentPath = PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) );
				if( parentPath is not null ) {
					this.InvalidateMatchingCachedFolders(
						parentPath,
						live ? activePath : null,
						static ( cachedPath, target ) => PwaPaths.SameTreePath( target, cachedPath ) );
					if( activePath is not null && PwaPaths.SameTreePath( parentPath, activePath ) ) {
						what |= FileManagerRefresh.Entries;
					}
				}
			}
		}

		if( !live && what != FileManagerRefresh.None ) {
			this.MarkStale( what );
		}
	}

	public void Reset()
	{
		lock( this._entriesGate ) {
			Volatile.Write( ref this._treeSnapshot, null );
			this.SelectedDirectory = null;
			this._selectedPath = null;
			this.ExpandedPaths.Clear();
			this.ClearEntriesCacheLocked();
			this.SelectedEntryNames = [];
			this.ActiveWorkspaceTabId = DefaultEntriesTabId;
			this._stale = FileManagerRefresh.None;
		}
		this.SnapshotStore.Clear();
		Interlocked.Exchange( ref this._pendingLocate, null );
		this.Extensions.ClearAll();
	}

	private static EntriesCacheKey CreateEntriesCacheKey( string? treePath, bool includeDeleted )
	{
		string? normalized = treePath is null ? null : treePath.Trim().Replace( '/', '\\' ).Trim( '\\' );
		return new EntriesCacheKey( normalized, includeDeleted );
	}

	private (FolderTreeSnapshot? Snapshot, string? ActivePath) CaptureSnapshotAndActivePath()
	{
		FolderTreeSnapshot? snapshot = Volatile.Read( ref this._treeSnapshot );
		lock( this._entriesGate ) {
			return (snapshot, this._selectedPath ?? this._activeEntriesPath);
		}
	}

	private void RemoveCachedEntryLocked( EntriesCacheKey key )
	{
		if( this._entriesByKey.Remove( key, out LinkedListNode<EntriesCacheEntry>? node ) ) {
			this._entriesLru.Remove( node );
		}
	}

	private void ClearEntriesCacheLocked()
	{
		this._entriesByKey.Clear();
		this._entriesLru.Clear();
		this._activeEntriesPath = null;
	}

	private void InvalidateBackgroundCachedFolders( string? preservedActivePath, Func<string?, string?, bool> shouldEvict )
	{
		lock( this._entriesGate ) {
			LinkedListNode<EntriesCacheEntry>? current = this._entriesLru.First;
			while( current is not null ) {
				LinkedListNode<EntriesCacheEntry>? next = current.Next;
				if( shouldEvict( current.Value.OriginalPath, preservedActivePath ) ) {
					this._entriesByKey.Remove( current.Value.Key );
					this._entriesLru.Remove( current );
				}
				current = next;
			}
		}
	}

	private void InvalidateMatchingCachedFolders( string targetPath, string? preservedActivePath, Func<string?, string, bool> isAffected )
	{
		lock( this._entriesGate ) {
			LinkedListNode<EntriesCacheEntry>? current = this._entriesLru.First;
			while( current is not null ) {
				LinkedListNode<EntriesCacheEntry>? next = current.Next;
				string? cachedPath = current.Value.OriginalPath;
				bool skipActive = preservedActivePath is not null && PwaPaths.SameTreePath( cachedPath, preservedActivePath );
				if( !skipActive && cachedPath is not null && isAffected( cachedPath, targetPath ) ) {
					this._entriesByKey.Remove( current.Value.Key );
					this._entriesLru.Remove( current );
				}
				current = next;
			}
		}
	}

	public Task RequestLocateAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		if( this.LocateWithOptionsRequested is { } optionsHandler ) {
			return optionsHandler( segmentsBelowRoot, fileName, notifyOnFailure );
		}
		if( this.LocateRequested is { } handler ) {
			return handler( segmentsBelowRoot, fileName );
		}
		IReadOnlyList<string> segmentsCopy = segmentsBelowRoot is null or { Count: 0 }
			? ImmutableArray<string>.Empty
			: ImmutableArray.CreateRange( segmentsBelowRoot );
		Interlocked.Exchange( ref this._pendingLocate, new PendingLocateRequest( segmentsCopy, fileName, notifyOnFailure ) );
		return Task.CompletedTask;
	}

	public (IReadOnlyList<string> Segments, string? FileName)? TakePendingLocate()
	{
		return this.TakePendingLocateWithOptions() is { } p ? (p.Segments, p.FileName) : null;
	}

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? TakePendingLocateWithOptions()
	{
		return Interlocked.Exchange( ref this._pendingLocate, null ) is { } p
			? (p.Segments, p.FileName, p.NotifyOnFailure)
			: null;
	}
}

/// <summary>
/// Thread-safe snapshot store keyed by <c>includeDeleted</c> with single-flight load coalescing,
/// atomic <see cref="Volatile"/> publication, and a 4,096-entry epoch-journaled watcher delta ring buffer.
/// </summary>
public sealed class TreeSnapshotStore
{
	public const int DeltaRingCapacity = 4_096;

	private readonly record struct WatcherDeltaEntry( long Epoch, string[] SegmentsBelowRoot, bool Created );

	private sealed class SnapshotSlot
	{
		public FolderTreeSnapshot? Snapshot;
		public InFlightLoad? InFlight;
		public long Generation;
		public bool NeedsOverlayResync;
	}

	private sealed class InFlightLoad(
		Lock gate,
		CancellationTokenSource sharedCts,
		long startJournalEpoch,
		long generation )
	{
		private readonly Lock _gate = gate;
		public readonly CancellationTokenSource SharedCts = sharedCts;
		public readonly TaskCompletionSource<FolderTreeSnapshot?> Completion = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public readonly long StartJournalEpoch = startJournalEpoch;
		public readonly long Generation = generation;
		public int WaiterCount = 1;
		public bool Completed;

		public void ReleaseWaiter()
		{
			lock( this._gate ) {
				if( this.WaiterCount > 0 ) {
					this.WaiterCount--;
				}
				if( this.WaiterCount == 0 && !this.Completed ) {
					try {
						this.SharedCts.Cancel();
					} catch( ObjectDisposedException ) {
					}
				}
			}
		}

		public void MarkCompletedAndDispose()
		{
			lock( this._gate ) {
				this.Completed = true;
			}
			this.SharedCts.Dispose();
		}
	}

	private readonly Lock _gate = new();
	private readonly SnapshotSlot _activeSlot = new();
	private readonly SnapshotSlot _withDeletedSlot = new();
	private readonly WatcherDeltaEntry[] _deltaRing = new WatcherDeltaEntry[ DeltaRingCapacity ];
	private int _ringHead;
	private int _ringCount;
	private long _journalEpoch;
	private long _evictedUpToEpoch;

	public long JournalEpoch => Volatile.Read( ref this._journalEpoch );

	public bool TryGetSnapshot( bool includeDeleted, [MaybeNullWhen( false )] out FolderTreeSnapshot snapshot )
	{
		SnapshotSlot slot = this.GetSlot( includeDeleted );
		snapshot = Volatile.Read( ref slot.Snapshot );
		return snapshot is not null;
	}

	public FolderTreeSnapshot? GetSnapshot( bool includeDeleted )
	{
		return Volatile.Read( ref this.GetSlot( includeDeleted ).Snapshot );
	}

	public bool NeedsOverlayResync( bool includeDeleted )
	{
		lock( this._gate ) {
			return this.GetSlot( includeDeleted ).NeedsOverlayResync;
		}
	}

	public void PublishSnapshot( bool includeDeleted, FolderTreeSnapshot? snapshot )
	{
		SnapshotSlot slot = this.GetSlot( includeDeleted );
		lock( this._gate ) {
			slot.Generation++;
			slot.InFlight = null;
			slot.NeedsOverlayResync = false;
			Volatile.Write( ref slot.Snapshot, snapshot );
		}
	}

	public bool TryCompareExchangeSnapshot(
		bool includeDeleted,
		FolderTreeSnapshot? expected,
		FolderTreeSnapshot? replacement )
	{
		SnapshotSlot slot = this.GetSlot( includeDeleted );
		return ReferenceEquals( Interlocked.CompareExchange( ref slot.Snapshot, replacement, expected ), expected );
	}

	public bool TryApplyResyncOverlay(
		bool includeDeleted,
		FolderTreeSnapshot expectedCurrent,
		FolderTreeSnapshot? resyncedSnapshot )
	{
		ArgumentNullException.ThrowIfNull( expectedCurrent );
		SnapshotSlot slot = this.GetSlot( includeDeleted );
		lock( this._gate ) {
			FolderTreeSnapshot? current = Volatile.Read( ref slot.Snapshot );
			if( !ReferenceEquals( current, expectedCurrent ) ) {
				return false;
			}
			slot.NeedsOverlayResync = false;
			if( resyncedSnapshot is not null ) {
				Volatile.Write( ref slot.Snapshot, resyncedSnapshot );
			}
			return true;
		}
	}

	public async Task<FolderTreeSnapshot?> GetOrLoadSnapshotAsync(
		bool includeDeleted,
		Func<CancellationToken, Task<FolderTreeSnapshot?>> loader,
		CancellationToken cancellationToken = default )
	{
		ArgumentNullException.ThrowIfNull( loader );
		cancellationToken.ThrowIfCancellationRequested();

		SnapshotSlot slot = this.GetSlot( includeDeleted );
		if( Volatile.Read( ref slot.Snapshot ) is { } cached ) {
			return cached;
		}

		InFlightLoad flight;
		bool isLeader;
		lock( this._gate ) {
			if( Volatile.Read( ref slot.Snapshot ) is { } lockedCached ) {
				return lockedCached;
			}
			if( slot.InFlight is { } existing && !existing.SharedCts.IsCancellationRequested ) {
				existing.WaiterCount++;
				flight = existing;
				isLeader = false;
			} else {
				CancellationTokenSource sharedCts = new();
				flight = new InFlightLoad( this._gate, sharedCts, this._journalEpoch, slot.Generation );
				slot.InFlight = flight;
				isLeader = true;
			}
		}

		if( isLeader ) {
			_ = this.DriveSingleFlightLoadAsync( slot, flight, loader );
		}

		try {
			return await flight.Completion.Task.WaitAsync( cancellationToken ).ConfigureAwait( false );
		} finally {
			flight.ReleaseWaiter();
		}
	}

	public bool ApplyLocalDelta( ReadOnlySpan<string> segmentsBelowRoot, bool created )
	{
		for( int i = 0; i < segmentsBelowRoot.Length; i++ ) {
			if( string.IsNullOrEmpty( segmentsBelowRoot[ i ] ) ) {
				return false;
			}
		}

		string[] copy = segmentsBelowRoot.IsEmpty ? [] : segmentsBelowRoot.ToArray();
		bool anyChanged = false;
		lock( this._gate ) {
			long epoch = Interlocked.Increment( ref this._journalEpoch );
			this.AppendJournalEntryLocked( new WatcherDeltaEntry( epoch, copy, created ) );

			anyChanged |= ApplyDeltaToSlotLocked( this._activeSlot, copy, created );
			anyChanged |= ApplyDeltaToSlotLocked( this._withDeletedSlot, copy, created );
		}
		return anyChanged;
	}

	public void Invalidate( bool? includeDeleted = null )
	{
		lock( this._gate ) {
			if( includeDeleted is null or false ) {
				InvalidateSlotLocked( this._activeSlot );
			}
			if( includeDeleted is null or true ) {
				InvalidateSlotLocked( this._withDeletedSlot );
			}
		}
	}

	public void Clear()
	{
		lock( this._gate ) {
			InvalidateSlotLocked( this._activeSlot );
			InvalidateSlotLocked( this._withDeletedSlot );
			Array.Clear( this._deltaRing );
			this._ringHead = 0;
			this._ringCount = 0;
			this._evictedUpToEpoch = this._journalEpoch;
		}
	}

	private async Task DriveSingleFlightLoadAsync(
		SnapshotSlot slot,
		InFlightLoad flight,
		Func<CancellationToken, Task<FolderTreeSnapshot?>> loader )
	{
		try {
			FolderTreeSnapshot? loaded = await loader( flight.SharedCts.Token ).ConfigureAwait( false );
			FolderTreeSnapshot? result;
			lock( this._gate ) {
				if( ReferenceEquals( slot.InFlight, flight ) ) {
					slot.InFlight = null;
				}
				if( slot.Generation != flight.Generation ) {
					result = Volatile.Read( ref slot.Snapshot );
				} else if( loaded is not null ) {
					if( flight.StartJournalEpoch < this._evictedUpToEpoch ) {
						slot.NeedsOverlayResync = true;
					}
					loaded = this.ReplayJournalDeltasLocked( loaded, flight.StartJournalEpoch );
					Volatile.Write( ref slot.Snapshot, loaded );
					result = loaded;
				} else {
					result = null;
				}
			}
			flight.Completion.TrySetResult( result );
		} catch( OperationCanceledException oce ) {
			lock( this._gate ) {
				if( ReferenceEquals( slot.InFlight, flight ) ) {
					slot.InFlight = null;
				}
			}
			flight.Completion.TrySetCanceled( oce.CancellationToken );
		} catch( Exception ex ) {
			lock( this._gate ) {
				if( ReferenceEquals( slot.InFlight, flight ) ) {
					slot.InFlight = null;
				}
			}
			flight.Completion.TrySetException( ex );
		} finally {
			flight.MarkCompletedAndDispose();
		}
	}

	private void AppendJournalEntryLocked( WatcherDeltaEntry entry )
	{
		int writeIdx;
		if( this._ringCount == DeltaRingCapacity ) {
			writeIdx = this._ringHead;
			this._evictedUpToEpoch = this._deltaRing[ this._ringHead ].Epoch;
			this._ringHead = ( this._ringHead + 1 ) % DeltaRingCapacity;
		} else {
			writeIdx = ( this._ringHead + this._ringCount ) % DeltaRingCapacity;
			this._ringCount++;
		}
		this._deltaRing[ writeIdx ] = entry;
	}

	private FolderTreeSnapshot ReplayJournalDeltasLocked( FolderTreeSnapshot snapshot, long afterEpoch )
	{
		FolderTreeSnapshot current = snapshot;
		for( int i = 0; i < this._ringCount; i++ ) {
			int idx = ( this._ringHead + i ) % DeltaRingCapacity;
			WatcherDeltaEntry entry = this._deltaRing[ idx ];
			if( entry.Epoch > afterEpoch ) {
				current = current.ApplyLocalDelta( entry.SegmentsBelowRoot, entry.Created, out _, out _ );
			}
		}
		return current;
	}

	private static bool ApplyDeltaToSlotLocked( SnapshotSlot slot, ReadOnlySpan<string> segments, bool created )
	{
		FolderTreeSnapshot? current = Volatile.Read( ref slot.Snapshot );
		if( current is null ) {
			return false;
		}
		FolderTreeSnapshot updated = current.ApplyLocalDelta( segments, created, out _, out bool changed );
		if( changed ) {
			Volatile.Write( ref slot.Snapshot, updated );
		}
		return changed;
	}

	private static void InvalidateSlotLocked( SnapshotSlot slot )
	{
		slot.Generation++;
		slot.InFlight = null;
		slot.NeedsOverlayResync = false;
		Volatile.Write( ref slot.Snapshot, null );
	}

	private SnapshotSlot GetSlot( bool includeDeleted )
	{
		return includeDeleted ? this._withDeletedSlot : this._activeSlot;
	}
}