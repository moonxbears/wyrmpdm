using System;
using System.Collections.Generic;
using System.IO;

using HackPDM.Core.Application;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Presentation.FileManager;

public sealed record ClassifiedWatcherBatch(
	List<LocalFileChange> Here,
	List<LocalFileChange> Pending,
	Dictionary<string, LocalChangeKind> Elsewhere,
	bool TreeChanged,
	bool ReloadCurrentEntries,
	string? FallbackSelectedPath );

/// <summary>Pure-C# watcher queue merging, folder/entry classification, and case-aware live-batch rules (zero direct disk I/O).</summary>
public static class WatcherRules
{
	public static void MergeQueuedChange( Dictionary<string, LocalFileChange> queue, LocalFileChange incoming )
	{
		ArgumentNullException.ThrowIfNull( queue );
		ArgumentNullException.ThrowIfNull( incoming );

		if( !queue.TryGetValue( incoming.FullPath, out LocalFileChange? existing ) ) {
			queue[ incoming.FullPath ] = incoming;
			return;
		}

		if( LocalChangeBatcher.Merge( existing.Kind, incoming.Kind ) is { } kind ) {
			queue[ incoming.FullPath ] = new LocalFileChange( incoming.FullPath, kind, existing.IsDirectory || incoming.IsDirectory );
		} else {
			queue.Remove( incoming.FullPath );
		}
	}

	public static void MergeElsewhere( Dictionary<string, LocalChangeKind> map, string folder, LocalChangeKind kind )
	{
		ArgumentNullException.ThrowIfNull( map );
		map[ folder ] = map.TryGetValue( folder, out LocalChangeKind prev ) && prev != kind ? LocalChangeKind.Updated : kind;
	}

	public static Dictionary<string, int> BuildNameIndex( IReadOnlyList<EntryRow> entries )
	{
		ArgumentNullException.ThrowIfNull( entries );
		Dictionary<string, int> indexByName = new( entries.Count, PwaPaths.PathComparer );
		for( int i = 0; i < entries.Count; i++ ) {
			if( entries[ i ].Name is { } name ) {
				indexByName.TryAdd( name, i );
			}
		}
		return indexByName;
	}

	public static ClassifiedWatcherBatch ClassifyChanges(
		IReadOnlyList<LocalFileChange> batch,
		string? listed,
		string? activeFolder,
		FolderTreeSnapshot? treeSnapshot,
		bool entriesLoading,
		out FolderTreeSnapshot? updatedSnapshot,
		Func<string, bool>? directoryExists = null )
	{
		ArgumentNullException.ThrowIfNull( batch );

		List<LocalFileChange> here = [];
		List<LocalFileChange> pending = [];
		Dictionary<string, LocalChangeKind> elsewhere = new( PwaPaths.PathComparer );
		FolderTreeSnapshot? currentSnapshot = treeSnapshot;
		bool treeChanged = false;
		bool reloadCurrentEntries = false;

		for( int i = 0; i < batch.Count; i++ ) {
			LocalFileChange change = batch[ i ];
			string? itemServerPath = PwaPaths.ToServerName( change.FullPath );
			string? parentFolder = PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) );
			if( itemServerPath is null && parentFolder is null ) {
				continue;
			}

			string[]? itemSegments = null;
			bool isDirectory = change.IsDirectory
				|| ( change.Kind != LocalChangeKind.Deleted && directoryExists is not null && directoryExists( change.FullPath ) );
			if( !isDirectory && change.Kind == LocalChangeKind.Deleted && currentSnapshot is not null ) {
				itemSegments = PwaPaths.Segments( itemServerPath );
				if( itemSegments.Length > 0 ) {
					isDirectory = currentSnapshot.TryFindBySegments( itemSegments, out _ );
				}
			}

			if( isDirectory ) {
				itemSegments ??= PwaPaths.Segments( itemServerPath );
				if( itemSegments.Length > 0 && currentSnapshot is not null ) {
					if( change.Kind == LocalChangeKind.Created ) {
						currentSnapshot = currentSnapshot.ApplyLocalDelta( itemSegments, created: true, out _, out bool createdChanged );
						treeChanged |= createdChanged;
					} else if( change.Kind == LocalChangeKind.Deleted ) {
						currentSnapshot = currentSnapshot.ApplyLocalDelta( itemSegments, created: false, out _, out bool deletedChanged );
						treeChanged |= deletedChanged;
						if( activeFolder is not null && PwaPaths.IsSameOrAncestorTreePath( itemServerPath, activeFolder ) ) {
							reloadCurrentEntries = true;
						}
					}
				}
				if( parentFolder is not null && ( listed is null || !PwaPaths.SameTreePath( parentFolder, listed ) ) ) {
					MergeElsewhere( elsewhere, parentFolder, change.Kind );
				}
				continue;
			}

			ClassifyFileChange( change, parentFolder, listed, activeFolder, entriesLoading, here, pending, elsewhere );
		}

		string? fallbackSelectedPath = null;
		if( treeChanged && currentSnapshot is not null && activeFolder is not null ) {
			string[] selectedSegments = PwaPaths.Segments( activeFolder );
			if( !currentSnapshot.TryFindBySegments( selectedSegments, out _ ) ) {
				int len = selectedSegments.Length - 1;
				while( len > 0 && !currentSnapshot.TryFindBySegments( selectedSegments.AsSpan( 0, len ), out _ ) ) {
					len--;
				}
				string rootName = currentSnapshot.GetName( 0 );
				fallbackSelectedPath = len == 0
					? rootName
					: string.Join( PwaPaths.NameSeparator, [ rootName, .. selectedSegments[ ..len ] ] );
				reloadCurrentEntries = true;
			}
		}

		updatedSnapshot = currentSnapshot;
		return new ClassifiedWatcherBatch( here, pending, elsewhere, treeChanged, reloadCurrentEntries, fallbackSelectedPath );
	}

	private static void ClassifyFileChange(
		LocalFileChange change,
		string? parentFolder,
		string? listed,
		string? activeFolder,
		bool entriesLoading,
		List<LocalFileChange> here,
		List<LocalFileChange> pending,
		Dictionary<string, LocalChangeKind> elsewhere )
	{
		if( parentFolder is null ) {
			return;
		}
		if( listed is not null && PwaPaths.SameTreePath( parentFolder, listed ) ) {
			here.Add( change );
		} else if( entriesLoading && PwaPaths.SameTreePath( parentFolder, activeFolder ) ) {
			pending.Add( change );
		} else {
			MergeElsewhere( elsewhere, parentFolder, change.Kind );
		}
	}
}