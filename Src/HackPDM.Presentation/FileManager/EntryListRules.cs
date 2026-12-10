using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.Pipelines;

namespace HackPDM.Presentation.FileManager;

public sealed record EntryLabelsSnapshot(
	string EntriesLabel,
	string EntriesLabelLocal,
	string EntriesLabelRemote,
	string EntriesLabelModified,
	string LocalChangesHeader,
	string RemoteChangesHeader,
	string ChangesTabHeader );

public sealed record PreparedEntriesPresentation(
	List<EntryRow> Rows,
	List<EntryRow> LocalPending,
	List<EntryRow> RemotePending,
	int ModifiedCount );

/// <summary>Pure-C# sorting, filtering, change-bucket partitioning, label formatting, and selection-restoration rules.</summary>
public static class EntryListRules
{
	public static PreparedEntriesPresentation PreparePresentation(
		EntryListResult result,
		(string Field, bool Descending)? sort,
		IEntryColumnReader? columns = null,
		IChangeBucketClassifierRegistry? classifiers = null,
		IEntryFilterPipeline? filters = null,
		EntryFilterContext? filterContext = null )
	{
		ArgumentNullException.ThrowIfNull( result );
		IReadOnlyList<EntryRow> filtered = filters is not null && filterContext is not null
			? filters.Apply( result.Rows, filterContext )
			: result.Rows;

		List<EntryRow> rows = sort is (string field, bool descending)
			&& TryResolveSortKey( field, columns, out Func<EntryRow, IComparable?> sortKey )
			? SortRows( filtered, sortKey, descending )
			: filtered as List<EntryRow> ?? [ .. filtered ];

		(List<EntryRow> localPending, List<EntryRow> remotePending, int modifiedCount) = CollectChangeBuckets( rows, classifiers );
		return new PreparedEntriesPresentation( rows, localPending, remotePending, modifiedCount );
	}

	public static (List<EntryRow> LocalPending, List<EntryRow> RemotePending, int ModifiedCount) CollectChangeBuckets(
		IReadOnlyList<EntryRow> rows,
		IChangeBucketClassifierRegistry? classifiers = null )
	{
		ArgumentNullException.ThrowIfNull( rows );
		List<EntryRow> localPending = [];
		List<EntryRow> remotePending = [];
		int modifiedCount = 0;

		for( int i = 0; i < rows.Count; i++ ) {
			EntryRow r = rows[ i ];
			if( classifiers is not null ) {
				ChangeBucketClassification classified = classifiers.Classify( r );
				if( classified.Bucket == ChangeBucketKind.LocalPending ) {
					localPending.Add( r );
				} else if( classified.Bucket == ChangeBucketKind.RemotePending ) {
					remotePending.Add( r );
				}
				if( classified.CountAsModified ) {
					modifiedCount++;
				}
				continue;
			}

			switch( r.Status ) {
				case FileStatus.Lo:
				localPending.Add( r );
				break;
				case FileStatus.Lm or FileStatus.Cm:
				localPending.Add( r );
				modifiedCount++;
				break;
				case FileStatus.Ro or FileStatus.Nv or FileStatus.Co:
				remotePending.Add( r );
				break;
			}
		}
		return (localPending, remotePending, modifiedCount);
	}

	public static List<EntryRow> SortRows( IEnumerable<EntryRow> rows, Func<EntryRow, IComparable?> keySelector, bool descending )
	{
		ArgumentNullException.ThrowIfNull( rows );
		ArgumentNullException.ThrowIfNull( keySelector );
		return descending
			? [ .. rows.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. rows.OrderBy( keySelector, SafeComparableComparer.Instance ) ];
	}

	public static EntryLabelsSnapshot FormatLabels(
		EntryListResult result,
		int localPendingCount,
		int remotePendingCount,
		int modifiedCount )
	{
		ArgumentNullException.ThrowIfNull( result );
		int total = result.RemoteCount + result.LocalOnlyCount;
		int remoteOnly = Math.Max( 0, result.RemoteCount - result.LocalAndRemoteCount );
		int pendingCount = localPendingCount + remotePendingCount;

		return new EntryLabelsSnapshot(
			EntriesLabel: $"Entries: {total}",
			EntriesLabelLocal: $"Local Only: {result.LocalOnlyCount}",
			EntriesLabelRemote: $"Remote Only: {remoteOnly}",
			EntriesLabelModified: $"Modified / Checked Out: {modifiedCount}",
			LocalChangesHeader: $"Local Changes ({localPendingCount})",
			RemoteChangesHeader: $"Server Updates ({remotePendingCount})",
			ChangesTabHeader: pendingCount > 0 ? $"Changes ({pendingCount})" : "Changes" );
	}

	public static string FormatSelectionLabel( IReadOnlyList<EntryRow> selected )
	{
		ArgumentNullException.ThrowIfNull( selected );
		if( selected.Count == 0 ) {
			return string.Empty;
		}
		long totalBytes = 0;
		for( int i = 0; i < selected.Count; i++ ) {
			totalBytes += selected[ i ].Size ?? 0L;
		}
		string sizeText = totalBytes > 0 ? $" ({ByteSize.Format( totalBytes, " " )})" : string.Empty;
		return selected.Count == 1
			? $"1 selected · {selected[ 0 ].Name}{sizeText}"
			: $"{selected.Count} selected{sizeText}";
	}

	public static IReadOnlyList<EntryRow> MatchSelectionToRestore(
		IReadOnlyList<string> names,
		string? selectionFolder,
		string? currentFolder,
		IReadOnlyList<EntryRow> entries )
	{
		ArgumentNullException.ThrowIfNull( names );
		ArgumentNullException.ThrowIfNull( entries );
		if( names.Count == 0 || !PwaPaths.SameTreePath( currentFolder, selectionFolder ) ) {
			return [];
		}
		HashSet<string> nameSet = new( names, PwaPaths.PathComparer );
		return [ .. entries.Where( e => e.Name is { } name && nameSet.Contains( name ) ) ];
	}

	private static bool TryResolveSortKey(
		string field,
		IEntryColumnReader? columns,
		out Func<EntryRow, IComparable?> sortKey )
	{
		if( columns is not null && columns.TryGetSortKey( field, out sortKey ) ) {
			return true;
		}
		return EntryRowKeys.TryGetSortKey( field, out sortKey );
	}
}

/// <summary>Null-safe, heterogeneous-type-safe comparer shared by sorting and grouping.</summary>
public sealed class SafeComparableComparer : IComparer, IComparer<IComparable?>
{
	public static readonly SafeComparableComparer Instance = new();

	public int Compare( object? x, object? y )
	{
		if( ReferenceEquals( x, y ) ) {
			return 0;
		}
		if( x is null ) {
			return -1;
		}
		if( y is null ) {
			return 1;
		}
		return x.GetType() == y.GetType() && x is IComparable cx
			? cx.CompareTo( y )
			: string.CompareOrdinal( x.ToString(), y.ToString() );
	}

	public int Compare( IComparable? x, IComparable? y )
	{
		return this.Compare( ( object? )x, ( object? )y );
	}
}