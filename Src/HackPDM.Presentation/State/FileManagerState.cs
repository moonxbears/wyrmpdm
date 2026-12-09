using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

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

/// <summary>Session-scoped file manager context preserved across page navigation (zero Graph/Full types).</summary>
public sealed class FileManagerState
{
	public const int MaxCachedEntries = 5000;

	private sealed record PendingLocateRequest( IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure );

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
	public string? SelectedDetailTab { get; set; }
	public bool ShowInactive { get; set; }
	public bool IsGroupingEnabled { get; set; }
	public string? GroupField { get; set; }
	public (string Field, bool Descending)? Sort { get; set; }
	public FileManagerRefresh Stale { get; private set; }
	public int StaleVersion => Volatile.Read( ref _staleVersion );
	public int LivePages { get; set; }

	public event Func<IReadOnlyList<string>, string?, Task>? LocateRequested;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateWithOptionsRequested;

	public (IReadOnlyList<string> Segments, string? FileName)? PendingLocate
		=> Volatile.Read( ref _pendingLocate ) is { } pending ? ( pending.Segments, pending.FileName ) : null;

	public void RememberEntries( string? treePath, bool includeDeleted, EntryListResult result )
	{
		bool small = result.Rows.Count <= MaxCachedEntries;
		_entries = small ? result : null;
		_entriesPath = small ? treePath : null;
		_entriesIncludeDeleted = includeDeleted;
		Stale &= ~FileManagerRefresh.Entries;
	}

	public bool TryGetEntries( string? treePath, bool includeDeleted, [MaybeNullWhen( false )] out EntryListResult result )
	{
		result = _entries;
		return _entries is not null
			&& ( Stale & FileManagerRefresh.Entries ) == 0
			&& _entriesIncludeDeleted == includeDeleted
			&& PwaPaths.SameTreePath( _entriesPath, treePath );
	}

	public void MarkStale( FileManagerRefresh what )
	{
		if( what != FileManagerRefresh.None )
			Interlocked.Increment( ref _staleVersion );
		Stale |= what;
		if( ( what & FileManagerRefresh.Entries ) != 0 )
			_entries = null;
		if( what != FileManagerRefresh.None )
			Extensions.NotifyStale();
	}

	public void TreeRefreshed( DirectoryNode tree )
	{
		Tree = tree;
		Stale &= ~FileManagerRefresh.Tree;
	}

	public void LocalFilesChanged( IReadOnlyList<LocalFileChange>? changes )
	{
		if( LivePages > 0 )
			return;
		if( changes is null || changes.Count > 250 )
		{
			MarkStale( FileManagerRefresh.All );
			return;
		}

		FileManagerRefresh what = FileManagerRefresh.None;
		foreach( LocalFileChange change in changes )
		{
			string? itemPath = PwaPaths.ToServerName( change.FullPath );
			bool isDir = change.IsDirectory
				|| ( change.Kind != LocalChangeKind.Deleted && Directory.Exists( change.FullPath ) )
				|| ( change.Kind == LocalChangeKind.Deleted && Tree is not null
					&& PwaPaths.Segments( itemPath ) is { Length: > 0 } segs && Tree.FindBySegments( segs ) is not null );

			if( isDir )
			{
				what |= FileManagerRefresh.Tree;
				if( _entriesPath is not null && PwaPaths.IsSameOrAncestorTreePath( itemPath, _entriesPath ) )
					what |= FileManagerRefresh.Entries;
			}
			else if( _entriesPath is not null
				&& PwaPaths.SameTreePath( PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) ), _entriesPath ) )
			{
				what |= FileManagerRefresh.Entries;
			}
			if( what == FileManagerRefresh.All )
				break;
		}
		if( what != FileManagerRefresh.None )
			MarkStale( what );
	}

	public void Reset()
	{
		Tree = null;
		SelectedDirectory = null;
		SelectedPath = null;
		ExpandedPaths.Clear();
		_entries = null;
		_entriesPath = null;
		SelectedEntryNames = [];
		Interlocked.Exchange( ref _pendingLocate, null );
		Extensions.ClearAll();
		Stale = FileManagerRefresh.None;
	}

	public Task RequestLocateAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		if( LocateWithOptionsRequested is { } optionsHandler )
			return optionsHandler( segmentsBelowRoot, fileName, notifyOnFailure );
		if( LocateRequested is { } handler )
			return handler( segmentsBelowRoot, fileName );
		IReadOnlyList<string> segmentsCopy = segmentsBelowRoot is null or { Count: 0 }
			? ImmutableArray<string>.Empty
			: ImmutableArray.CreateRange( segmentsBelowRoot );
		Interlocked.Exchange( ref _pendingLocate, new PendingLocateRequest( segmentsCopy, fileName, notifyOnFailure ) );
		return Task.CompletedTask;
	}

	public (IReadOnlyList<string> Segments, string? FileName)? TakePendingLocate()
		=> TakePendingLocateWithOptions() is { } p ? ( p.Segments, p.FileName ) : null;

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? TakePendingLocateWithOptions()
		=> Interlocked.Exchange( ref _pendingLocate, null ) is { } p ? ( p.Segments, p.FileName, p.NotifyOnFailure ) : null;
}
