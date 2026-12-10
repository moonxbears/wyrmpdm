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
	public const string DefaultEntriesTabId = "kernel.fm.tab.entries";
	public const string DefaultChangesTabId = "kernel.fm.tab.changes";

	private sealed record PendingLocateRequest( IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure );

	private readonly Func<string, bool>? _directoryExists = directoryExists;
	private EntryListResult? _entries;
	private string? _entriesPath;
	private bool _entriesIncludeDeleted;
	private int _staleVersion;
	private PendingLocateRequest? _pendingLocate;

	public ISessionStateBag Extensions { get; } = new SessionStateBag();

	public DirectoryNode? Tree { get; set; }
	public DirectoryRef? SelectedDirectory { get; set; }
	public string? SelectedPath { get; set; }
	public HashSet<string> ExpandedPaths { get; } = new( StringComparer.OrdinalIgnoreCase );
	public IReadOnlyList<string> SelectedEntryNames { get; set; } = [];
	public string ActiveWorkspaceTabId { get; set; } = DefaultEntriesTabId;
	public string? SelectedDetailTab { get; set; }
	public bool ShowInactive { get; set; }
	public bool IsGroupingEnabled { get; set; }
	public string? GroupField { get; set; }
	public (string Field, bool Descending)? Sort { get; set; }
	public FileManagerRefresh Stale { get; private set; }
	public int StaleVersion => Volatile.Read( ref this._staleVersion );
	public int LivePages { get; set; }

	public event Func<IReadOnlyList<string>, string?, Task>? LocateRequested;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateWithOptionsRequested;

	public (IReadOnlyList<string> Segments, string? FileName)? PendingLocate =>
		Volatile.Read( ref this._pendingLocate ) is { } pending ? (pending.Segments, pending.FileName) : null;

	public void RememberEntries( string? treePath, bool includeDeleted, EntryListResult result )
	{
		ArgumentNullException.ThrowIfNull( result );
		bool small = result.Rows.Count <= MaxCachedEntries;
		this._entries = small ? result : null;
		this._entriesPath = small ? treePath : null;
		this._entriesIncludeDeleted = includeDeleted;
		this.Stale &= ~FileManagerRefresh.Entries;
	}

	public bool TryGetEntries( string? treePath, bool includeDeleted, [MaybeNullWhen( false )] out EntryListResult result )
	{
		result = this._entries;
		return this._entries is not null
			&& ( this.Stale & FileManagerRefresh.Entries ) == 0
			&& this._entriesIncludeDeleted == includeDeleted
			&& PwaPaths.SameTreePath( this._entriesPath, treePath );
	}

	public void MarkStale( FileManagerRefresh what )
	{
		if( what != FileManagerRefresh.None ) {
			Interlocked.Increment( ref this._staleVersion );
		}
		this.Stale |= what;
		if( ( what & FileManagerRefresh.Entries ) != 0 ) {
			this._entries = null;
		}
		if( what != FileManagerRefresh.None ) {
			this.Extensions.NotifyStale();
		}
	}

	public void TreeRefreshed( DirectoryNode tree )
	{
		ArgumentNullException.ThrowIfNull( tree );
		this.Tree = tree;
		this.Stale &= ~FileManagerRefresh.Tree;
	}

	public void LocalFilesChanged( IReadOnlyList<LocalFileChange>? changes, Func<string, bool>? directoryExists = null )
	{
		if( this.LivePages > 0 ) {
			return;
		}
		if( changes is null || changes.Count > 250 ) {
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
				|| ( change.Kind == LocalChangeKind.Deleted && this.Tree is not null
					&& PwaPaths.Segments( itemPath ) is { Length: > 0 } segs && this.Tree.FindBySegments( segs ) is not null );

			if( isDir ) {
				what |= FileManagerRefresh.Tree;
				if( this._entriesPath is not null && PwaPaths.IsSameOrAncestorTreePath( itemPath, this._entriesPath ) ) {
					what |= FileManagerRefresh.Entries;
				}
			} else if( this._entriesPath is not null
				&& PwaPaths.SameTreePath( PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) ), this._entriesPath ) ) {
				what |= FileManagerRefresh.Entries;
			}
			if( what == FileManagerRefresh.All ) {
				break;
			}
		}

		if( what != FileManagerRefresh.None ) {
			this.MarkStale( what );
		}
	}

	public void Reset()
	{
		this.Tree = null;
		this.SelectedDirectory = null;
		this.SelectedPath = null;
		this.ExpandedPaths.Clear();
		this._entries = null;
		this._entriesPath = null;
		this.SelectedEntryNames = [];
		this.ActiveWorkspaceTabId = DefaultEntriesTabId;
		Interlocked.Exchange( ref this._pendingLocate, null );
		this.Extensions.ClearAll();
		this.Stale = FileManagerRefresh.None;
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