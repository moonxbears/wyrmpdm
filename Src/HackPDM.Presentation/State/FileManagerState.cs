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
	private DirectoryNode? _tree;
	private string? _selectedPath;
	private FileManagerRefresh _stale;
	private string? _activeEntriesPath;
	private int _staleVersion;
	private int _livePages;
	private PendingLocateRequest? _pendingLocate;

	public ISessionStateBag Extensions { get; } = new SessionStateBag();

	public DirectoryNode? Tree
	{
		get
		{
			lock( this._entriesGate ) {
				return this._tree;
			}
		}
		set
		{
			lock( this._entriesGate ) {
				this._tree = value;
			}
		}
	}

	public DirectoryRef? SelectedDirectory { get; set; }

	public string? SelectedPath
	{
		get
		{
			lock( this._entriesGate ) {
				return this._selectedPath;
			}
		}
		set
		{
			lock( this._entriesGate ) {
				this._selectedPath = value;
			}
		}
	}

	public HashSet<string> ExpandedPaths { get; } = new( StringComparer.OrdinalIgnoreCase );
	public IReadOnlyList<string> SelectedEntryNames { get; set; } = [];
	public string ActiveWorkspaceTabId { get; set; } = DefaultEntriesTabId;
	public string? SelectedDetailTab { get; set; }
	public bool ShowInactive { get; set; }
	public bool IsGroupingEnabled { get; set; }
	public string? GroupField { get; set; }
	public (string Field, bool Descending)? Sort { get; set; }

	public FileManagerRefresh Stale
	{
		get
		{
			lock( this._entriesGate ) {
				return this._stale;
			}
		}
		private set
		{
			lock( this._entriesGate ) {
				this._stale = value;
			}
		}
	}

	public int StaleVersion => Volatile.Read( ref this._staleVersion );

	public int LivePages
	{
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

	public void TreeRefreshed( DirectoryNode tree )
	{
		ArgumentNullException.ThrowIfNull( tree );
		lock( this._entriesGate ) {
			this._tree = tree;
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

	public void LocalFilesChanged( IReadOnlyList<LocalFileChange>? changes, Func<string, bool>? directoryExists = null )
	{
		bool live = this.LivePages > 0;
		(DirectoryNode? treeSnapshot, string? activePath) = this.CaptureTreeAndActivePath();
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
				|| ( change.Kind != LocalChangeKind.Deleted && checkDirectory is not null && checkDirectory( change.FullPath ) )
				|| ( change.Kind == LocalChangeKind.Deleted && treeSnapshot is not null
					&& PwaPaths.Segments( itemPath ) is { Length: > 0 } segs && treeSnapshot.FindBySegments( segs ) is not null );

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
			this._tree = null;
			this.SelectedDirectory = null;
			this._selectedPath = null;
			this.ExpandedPaths.Clear();
			this.ClearEntriesCacheLocked();
			this.SelectedEntryNames = [];
			this.ActiveWorkspaceTabId = DefaultEntriesTabId;
			this._stale = FileManagerRefresh.None;
		}
		Interlocked.Exchange( ref this._pendingLocate, null );
		this.Extensions.ClearAll();
	}

	private static EntriesCacheKey CreateEntriesCacheKey( string? treePath, bool includeDeleted )
	{
		string? normalized = treePath is null ? null : treePath.Trim().Replace( '/', '\\' ).Trim( '\\' );
		return new EntriesCacheKey( normalized, includeDeleted );
	}

	private (DirectoryNode? Tree, string? ActivePath) CaptureTreeAndActivePath()
	{
		lock( this._entriesGate ) {
			return (this._tree, this._selectedPath ?? this._activeEntriesPath);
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