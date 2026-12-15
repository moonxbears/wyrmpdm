using System;
using System.Collections.Generic;

using HackPDM.Core.Application;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Presentation.FileManager;

/// <summary>Model-driven folder change badge snapshot keyed by normalized folder path.</summary>
public readonly record struct FolderBadgeEntry(
	string NormalizedPath,
	FolderNodeId TargetNodeId,
	LocalChangeKind Kind,
	int Count,
	long FadeStartTickMs,
	long LastUpdatedTickMs )
{
	public string DisplayText => FolderBadgeStore.FormatDisplayText( this.Kind, this.Count );
}

/// <summary>
/// Bounded (&lt;= 64 entries) folder change badge store supporting rate-limiting via
/// <see cref="FolderBadgeRules"/>, collapsed-ancestor bubble-up, burst rollups, and deterministic fade opacity.
/// </summary>
public sealed class FolderBadgeStore
{
	public const int MaxEntries = 64;
	public const long FadeInMs = 200;
	public const long HoldUntilMs = 2_400;
	public const long TotalDurationMs = 3_200;

	private sealed class BadgeBucket
	{
		public FolderBadgeEntry Entry;
		public LinkedListNode<string> OrderNode = null!;
	}

	private readonly Dictionary<string, BadgeBucket> _byPath = new( PwaPaths.PathComparer );
	private readonly LinkedList<string> _lruOrder = new();
	private long _windowStartTick;
	private int _badgesInWindow;

	public int Count => this._byPath.Count;

	public static string NormalizePath( string? path )
	{
		if( string.IsNullOrWhiteSpace( path ) ) {
			return string.Empty;
		}
		string normalized = path.Trim()
			.Replace( PwaPaths.DirectorySeparator, "\\", StringComparison.Ordinal )
			.Replace( '/', '\\' );
		return normalized.Trim( '\\' );
	}

	public static string FormatDisplayText( LocalChangeKind kind, int count )
	{
		if( count <= 1 ) {
			return kind switch {
				LocalChangeKind.Created => "( + ) created",
				LocalChangeKind.Deleted => "( - ) deleted",
				_ => "( . ) updated",
			};
		}

		string prefix = kind switch {
			LocalChangeKind.Created => "( + )",
			LocalChangeKind.Deleted => "( - )",
			_ => "( . )",
		};
		return $"{prefix} +{count}";
	}

	public static double ComputeFadeOpacity( long elapsedMs, bool animationsEnabled )
	{
		if( elapsedMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( elapsedMs ) );
		}
		if( elapsedMs >= TotalDurationMs ) {
			return 0.0;
		}
		if( !animationsEnabled ) {
			return 1.0;
		}
		if( elapsedMs < FadeInMs ) {
			return ( double )elapsedMs / FadeInMs;
		}
		if( elapsedMs <= HoldUntilMs ) {
			return 1.0;
		}
		return 1.0 - ( ( double )( elapsedMs - HoldUntilMs ) / ( TotalDurationMs - HoldUntilMs ) );
	}

	public static double ComputeOpacity( in FolderBadgeEntry entry, long nowTickMs, bool animationsEnabled )
	{
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}
		long elapsed = Math.Max( 0L, nowTickMs - entry.FadeStartTickMs );
		return ComputeFadeOpacity( elapsed, animationsEnabled );
	}

	public static FolderNodeId ResolveVisibleTarget( FolderTreeProjection projection, string? path )
	{
		ArgumentNullException.ThrowIfNull( projection );
		FolderTreeSnapshot snapshot = projection.Snapshot;
		if( snapshot.Count == 0 || snapshot.IsTombstoned( 0 ) ) {
			return FolderNodeId.None;
		}

		int targetIdx = snapshot.FindNearestAncestor( path );
		if( targetIdx < 0 ) {
			return FolderNodeId.None;
		}

		int cursor = targetIdx;
		int steps = 0;
		int maxSteps = snapshot.Count;
		while( cursor >= 0 && steps <= maxSteps ) {
			FolderNodeId candidate = new( cursor );
			if( projection.IsNodeVisible( candidate ) ) {
				return candidate;
			}
			cursor = snapshot.GetRecord( cursor ).Parent;
			steps++;
		}

		return FolderNodeId.None;
	}

	public static FolderNodeId ResolveVisibleTarget(
		FolderTreeSnapshot snapshot,
		string? path,
		Func<FolderNodeId, bool> isExpanded )
	{
		ArgumentNullException.ThrowIfNull( snapshot );
		ArgumentNullException.ThrowIfNull( isExpanded );
		if( snapshot.Count == 0 || snapshot.IsTombstoned( 0 ) ) {
			return FolderNodeId.None;
		}

		int targetIdx = snapshot.FindNearestAncestor( path );
		if( targetIdx < 0 ) {
			return FolderNodeId.None;
		}

		int visibleCandidate = targetIdx;
		int cursor = targetIdx;
		int steps = 0;
		int maxSteps = snapshot.Count;
		while( cursor > 0 && steps <= maxSteps ) {
			int parentIdx = snapshot.GetRecord( cursor ).Parent;
			if( parentIdx < 0 ) {
				break;
			}
			if( !isExpanded( new FolderNodeId( parentIdx ) ) ) {
				visibleCandidate = parentIdx;
			}
			cursor = parentIdx;
			steps++;
		}

		return new FolderNodeId( visibleCandidate );
	}

	public bool RecordChange( string? path, LocalChangeKind kind, FolderTreeProjection projection, long nowTickMs )
	{
		ArgumentNullException.ThrowIfNull( projection );
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}

		FolderNodeId visibleTarget = ResolveVisibleTarget( projection, path );
		if( !visibleTarget.IsValid ) {
			return false;
		}

		string normalized = NormalizePath( projection.Snapshot.MaterializeFullPath( visibleTarget.Index ) );
		return this.RecordResolvedBadge( visibleTarget, normalized, kind, nowTickMs );
	}

	public bool RecordChange(
		string? path,
		LocalChangeKind kind,
		FolderTreeSnapshot snapshot,
		Func<FolderNodeId, bool> isExpanded,
		long nowTickMs )
	{
		ArgumentNullException.ThrowIfNull( snapshot );
		ArgumentNullException.ThrowIfNull( isExpanded );
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}

		FolderNodeId visibleTarget = ResolveVisibleTarget( snapshot, path, isExpanded );
		if( !visibleTarget.IsValid ) {
			return false;
		}

		string normalized = NormalizePath( snapshot.MaterializeFullPath( visibleTarget.Index ) );
		return this.RecordResolvedBadge( visibleTarget, normalized, kind, nowTickMs );
	}

	public bool RecordDirectChange( string? path, FolderNodeId targetNodeId, LocalChangeKind kind, long nowTickMs )
	{
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}
		string normalized = NormalizePath( path );
		if( normalized.Length == 0 ) {
			return false;
		}
		return this.RecordResolvedBadge( targetNodeId, normalized, kind, nowTickMs );
	}

	public bool TryGetEntry( string? path, out FolderBadgeEntry entry )
	{
		string normalized = NormalizePath( path );
		if( normalized.Length > 0 && this._byPath.TryGetValue( normalized, out BadgeBucket? bucket ) ) {
			entry = bucket.Entry;
			return true;
		}
		entry = default;
		return false;
	}

	public IReadOnlyList<FolderBadgeEntry> SnapshotEntries()
	{
		if( this._byPath.Count == 0 ) {
			return [];
		}
		FolderBadgeEntry[] result = new FolderBadgeEntry[ this._byPath.Count ];
		int i = 0;
		for( LinkedListNode<string>? node = this._lruOrder.First; node is not null; node = node.Next ) {
			if( this._byPath.TryGetValue( node.Value, out BadgeBucket? bucket ) ) {
				result[ i++ ] = bucket.Entry;
			}
		}
		return result;
	}

	public int PruneExpired( long nowTickMs )
	{
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}
		if( this._byPath.Count == 0 ) {
			return 0;
		}

		int removed = 0;
		LinkedListNode<string>? current = this._lruOrder.Last;
		while( current is not null ) {
			LinkedListNode<string>? prev = current.Previous;
			if( this._byPath.TryGetValue( current.Value, out BadgeBucket? bucket )
				&& ( nowTickMs - bucket.Entry.FadeStartTickMs ) >= TotalDurationMs ) {
				this._lruOrder.Remove( current );
				this._byPath.Remove( current.Value );
				removed++;
			}
			current = prev;
		}
		return removed;
	}

	public void Clear()
	{
		this._byPath.Clear();
		this._lruOrder.Clear();
		this._windowStartTick = 0;
		this._badgesInWindow = 0;
	}

	private bool RecordResolvedBadge( FolderNodeId targetNodeId, string normalizedPath, LocalChangeKind kind, long nowTickMs )
	{
		bool hasActive = this._byPath.TryGetValue( normalizedPath, out BadgeBucket? existing )
			&& ( nowTickMs - existing.Entry.FadeStartTickMs ) < TotalDurationMs;

		(long Tick, LocalChangeKind Kind)? recent = hasActive
			? (existing!.Entry.LastUpdatedTickMs, existing.Entry.Kind)
			: null;

		bool shouldShow = FolderBadgeRules.ShouldShowBadge(
			nowTickMs,
			recent,
			kind,
			ref this._windowStartTick,
			ref this._badgesInWindow );

		if( hasActive && existing is not null ) {
			int nextCount = existing.Entry.Count + 1;
			LocalChangeKind nextKind = existing.Entry.Kind == kind ? kind : LocalChangeKind.Updated;
			long nextFadeStart = shouldShow ? nowTickMs : existing.Entry.FadeStartTickMs;
			existing.Entry = new FolderBadgeEntry(
				normalizedPath,
				targetNodeId.IsValid ? targetNodeId : existing.Entry.TargetNodeId,
				nextKind,
				nextCount,
				nextFadeStart,
				nowTickMs );
			this._lruOrder.Remove( existing.OrderNode );
			this._lruOrder.AddFirst( existing.OrderNode );
			return true;
		}

		if( existing is not null ) {
			this._lruOrder.Remove( existing.OrderNode );
			this._byPath.Remove( normalizedPath );
		}

		if( !shouldShow ) {
			return false;
		}

		while( this._byPath.Count >= MaxEntries && this._lruOrder.Last is { } oldest ) {
			this._lruOrder.RemoveLast();
			this._byPath.Remove( oldest.Value );
		}

		LinkedListNode<string> orderNode = new( normalizedPath );
		FolderBadgeEntry created = new( normalizedPath, targetNodeId, kind, 1, nowTickMs, nowTickMs );
		BadgeBucket bucket = new() { Entry = created, OrderNode = orderNode };
		this._lruOrder.AddFirst( orderNode );
		this._byPath[ normalizedPath ] = bucket;
		return true;
	}
}