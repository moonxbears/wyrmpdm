using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.FileManager;

namespace HackPDM.Tests.Client;

public sealed class M4_2CollectionBatchCoordinatorTests
{
	[Fact]
	public void MutationEpoch_AdvancesAndSupersedesPreviousEpochs()
	{
		MutationEpoch epoch = new();
		long initial = epoch.Current;
		Assert.Equal( 0L, initial );
		Assert.True( epoch.IsCurrent( initial ) );

		long e1 = epoch.Advance();
		Assert.Equal( 1L, e1 );
		Assert.False( epoch.IsCurrent( initial ) );
		Assert.True( epoch.IsCurrent( e1 ) );

		long e2 = epoch.Advance();
		Assert.Equal( 2L, e2 );
		Assert.False( epoch.IsCurrent( e1 ) );
		Assert.True( epoch.IsCurrent( e2 ) );
	}

	[Fact]
	public async Task MutationEpoch_ConcurrentAdvancesProduceUniqueMonotonicValues()
	{
		MutationEpoch epoch = new();
		const int threads = 8;
		const int perThread = 250;
		long[][] seen = new long[ threads ][];
		Task[] tasks = new Task[ threads ];
		for( int t = 0; t < threads; t++ )
		{
			int idx = t;
			seen[ idx ] = new long[ perThread ];
			tasks[ idx ] = Task.Run( () =>
			{
				for( int i = 0; i < perThread; i++ )
					seen[ idx ][ i ] = epoch.Advance();
			} );
		}
		await Task.WhenAll( tasks );

		HashSet<long> unique = [];
		for( int t = 0; t < threads; t++ )
		{
			for( int i = 0; i < perThread; i++ )
				Assert.True( unique.Add( seen[ t ][ i ] ) );
		}
		Assert.Equal( threads * perThread, unique.Count );
		Assert.Equal( threads * perThread, epoch.Current );
		Assert.True( epoch.IsCurrent( threads * perThread ) );
		Assert.False( epoch.IsCurrent( threads * perThread - 1 ) );
	}

	[Fact]
	public void SuppressionCounter_OverlappingOutOfOrderAndDoubleDispose_StayBalanced()
	{
		List<bool> transitions = [];
		SuppressionCounter counter = new( transitions.Add );

		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );

		IDisposable scopeA = counter.Enter();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 1, counter.Depth );

		IDisposable scopeB = counter.Enter();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 2, counter.Depth );

		// Dispose out of order (B before A) and double-dispose both scopes.
		scopeB.Dispose();
		scopeB.Dispose();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 1, counter.Depth );

		scopeA.Dispose();
		scopeA.Dispose();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );

		// Unbalanced End() calls clamp at 0 and emit no extra callbacks.
		counter.End();
		counter.End();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );
		Assert.Equal( [ true, false ], transitions );
	}

	[Fact]
	public void SuppressionCounter_CallbackReentryMaintainsCausalOrder()
	{
		List<bool> transitions = [];
		SuppressionCounter? counter = null;
		bool reentered = false;
		counter = new SuppressionCounter( active =>
		{
			transitions.Add( active );
			if( active && !reentered )
			{
				reentered = true;
				counter!.End();
			}
		} );

		counter.Begin();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );
		Assert.Equal( [ true, false ], transitions );
	}

	[Fact]
	public async Task InterleavedSortLoadAndGrouping_EpochAndSuppressionPreventClobberAndStaleWrites()
	{
		MutationEpoch loadEpoch = new();
		MutationEpoch applyEpoch = new();
		MutationEpoch flatEpoch = new();
		List<bool> liveBatchEvents = [];
		SuppressionCounter liveBatchSuppression = new( liveBatchEvents.Add );
		List<string> canonical = [ "a", "b", "c", "d", "e", "f" ];
		List<string> entries = [];
		List<string> flat = [];
		bool groupingEnabled = false;

		TaskCompletionSource sortAYield = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource sortAResume = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource sortBYield = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource sortBResume = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource flatYield = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource flatResume = new( TaskCreationOptions.RunContinuationsAsynchronously );

		async Task<bool> RunSliceAsync(
			List<string> rows,
			long expectedLoad,
			long expectedApply,
			long expectedFlat,
			TaskCompletionSource onYield,
			TaskCompletionSource resume )
		{
			entries = [ .. rows.GetRange( 0, 2 ) ];
			if( !groupingEnabled && flatEpoch.IsCurrent( expectedFlat ) )
				flat = [ .. rows.GetRange( 0, 2 ) ];
			onYield.TrySetResult();
			await resume.Task;

			if( !loadEpoch.IsCurrent( expectedLoad ) || !applyEpoch.IsCurrent( expectedApply ) )
				return false;
			for( int i = 2; i < rows.Count; i++ )
			{
				entries.Add( rows[ i ] );
				if( !groupingEnabled && flatEpoch.IsCurrent( expectedFlat ) )
					flat.Add( rows[ i ] );
			}
			return true;
		}

		long load1 = loadEpoch.Advance();
		canonical = [ "a", "b", "c", "d", "e", "f" ];

		// Sort A begins slicing while holding suppression scope.
		Task<bool> sortA = Task.Run( async () =>
		{
			using IDisposable _ = liveBatchSuppression.Enter();
			long myApply = applyEpoch.Advance();
			long myFlat = flatEpoch.Advance();
			return await RunSliceAsync( [ "f", "e", "d", "c", "b", "a" ], load1, myApply, myFlat, sortAYield, sortAResume );
		} );
		await sortAYield.Task;
		Assert.True( liveBatchSuppression.IsSuppressed );

		// Sort B supersedes Sort A before Sort A resumes.
		Task<bool> sortB = Task.Run( async () =>
		{
			using IDisposable _ = liveBatchSuppression.Enter();
			long myApply = applyEpoch.Advance();
			long myFlat = flatEpoch.Advance();
			return await RunSliceAsync( [ "a", "b", "c", "d", "e", "f" ], load1, myApply, myFlat, sortBYield, sortBResume );
		} );
		await sortBYield.Task;
		Assert.Equal( 2, liveBatchSuppression.Depth );

		// Sort A wakes up: stale applyEpoch aborts write, and its exit must NOT drop suppression while Sort B is active.
		sortAResume.SetResult();
		Assert.False( await sortA );
		Assert.True( liveBatchSuppression.IsSuppressed );
		Assert.Equal( 1, liveBatchSuppression.Depth );
		Assert.Equal( [ true ], liveBatchEvents );

		// Grouping toggles off->on->off mid Sort B: flat sync supersedes Sort B's flatEpoch and snapshots canonical.
		groupingEnabled = true;
		flatEpoch.Advance();
		flat.Clear();
		groupingEnabled = false;
		SuppressionCounter flatSyncSuppression = new();
		Task<bool> flatSync = Task.Run( async () =>
		{
			using IDisposable _ = flatSyncSuppression.Enter();
			long myFlat = flatEpoch.Advance();
			List<string> snapshot = [ .. canonical ];
			flat = [ .. snapshot.GetRange( 0, 2 ) ];
			flatYield.TrySetResult();
			await flatResume.Task;
			if( groupingEnabled || !flatEpoch.IsCurrent( myFlat ) )
				return false;
			for( int i = 2; i < snapshot.Count; i++ )
				flat.Add( snapshot[ i ] );
			return true;
		} );
		await flatYield.Task;

		// Sort B finishes Entries without clobbering FlatEntries (its flatEpoch was superseded).
		sortBResume.SetResult();
		Assert.True( await sortB );
		Assert.False( liveBatchSuppression.IsSuppressed );
		Assert.Equal( [ true, false ], liveBatchEvents );
		Assert.Equal( [ "a", "b", "c", "d", "e", "f" ], entries );
		Assert.Equal( [ "a", "b" ], flat );

		// Flat sync finishes from authoritative canonical snapshot.
		flatResume.SetResult();
		Assert.True( await flatSync );
		Assert.False( flatSyncSuppression.IsSuppressed );
		Assert.Equal( canonical, flat );

		// New Load supersedes any in-flight flat sync and clears FlatEntries when ungrouped.
		long load2 = loadEpoch.Advance();
		Assert.False( loadEpoch.IsCurrent( load1 ) );
		Assert.True( loadEpoch.IsCurrent( load2 ) );
		applyEpoch.Advance();
		flatEpoch.Advance();
		canonical = [];
		entries.Clear();
		if( !groupingEnabled )
			flat.Clear();
		Assert.Empty( entries );
		Assert.Empty( flat );
	}
}
