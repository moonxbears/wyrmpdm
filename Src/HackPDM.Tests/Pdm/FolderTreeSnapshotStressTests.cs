using System.Collections.Concurrent;
using System.Diagnostics;

namespace HackPDM.Tests.Pdm;

[Collection( SharedStateCollection.Name )]
public sealed class FolderTreeSnapshotStressTests
{
	private static readonly string[] s_lohFilterSequence =
	[
		"f",
		"fo",
		"fol",
		"",
		"f",
		"fo",
		"fol",
		"fol_0",
		"fol_00",
		"",
	];

	private static FolderTreeSnapshot BuildDepthChainSnapshot( int levelsBelowRoot )
	{
		FlatRemoteDirectory[] rows = new FlatRemoteDirectory[ levelsBelowRoot + 1 ];
		rows[ 0 ] = new FlatRemoteDirectory( Id: 1, ParentId: 0, Name: "root", IsDeleted: false );
		for( int i = 1; i <= levelsBelowRoot; i++ ) {
			rows[ i ] = new FlatRemoteDirectory( Id: i + 1, ParentId: i, Name: $"level_{i}", IsDeleted: false );
		}

		return FolderTreeSnapshotBuilder.Build(
			rootId: 1,
			remoteRootName: "root",
			rootDeletedFallback: false,
			includeDeleted: false,
			remoteChunks: [ rows ],
			localDirs: new PagedLocalDirList(),
			rootExists: true,
			version: 1 );
	}

	private static FolderTreeSnapshot BuildBalancedTreeSnapshot( int totalNodes, int fanout )
	{
		FlatRemoteDirectory[] rows = new FlatRemoteDirectory[ totalNodes ];
		rows[ 0 ] = new FlatRemoteDirectory( Id: 1, ParentId: 0, Name: "root", IsDeleted: false );

		Queue<int> parentQueue = new();
		parentQueue.Enqueue( 1 );
		int nextId = 2;

		while( nextId <= totalNodes && parentQueue.Count > 0 ) {
			int parentId = parentQueue.Dequeue();
			for( int child = 0; child < fanout && nextId <= totalNodes; child++ ) {
				int id = nextId++;
				rows[ id - 1 ] = new FlatRemoteDirectory(
					Id: id,
					ParentId: parentId,
					Name: $"fol_{id:D6}",
					IsDeleted: false );
				parentQueue.Enqueue( id );
			}
		}

		return FolderTreeSnapshotBuilder.Build(
			rootId: 1,
			remoteRootName: "root",
			rootDeletedFallback: false,
			includeDeleted: false,
			remoteChunks: [ rows ],
			localDirs: new PagedLocalDirList(),
			rootExists: true,
			version: 1 );
	}

	private static FolderTreeSnapshot BuildFlatWideSnapshot( int childCount )
	{
		FlatRemoteDirectory[] rows = new FlatRemoteDirectory[ childCount + 1 ];
		rows[ 0 ] = new FlatRemoteDirectory( Id: 1, ParentId: 0, Name: "root", IsDeleted: false );
		for( int i = 0; i < childCount; i++ ) {
			int reversed = childCount - 1 - i;
			rows[ i + 1 ] = new FlatRemoteDirectory(
				Id: reversed + 2,
				ParentId: 1,
				Name: $"folder_{reversed:D5}",
				IsDeleted: false );
		}

		return FolderTreeSnapshotBuilder.Build(
			rootId: 1,
			remoteRootName: "root",
			rootDeletedFallback: false,
			includeDeleted: false,
			remoteChunks: [ rows ],
			localDirs: new PagedLocalDirList(),
			rootExists: true,
			version: 1 );
	}

	private static void AssertSortedSiblingsIterative( FolderTreeSnapshot snapshot )
	{
		Stack<int> stack = new();
		stack.Push( 0 );

		while( stack.Count > 0 ) {
			int parentIdx = stack.Pop();
			int prevChildIdx = -1;
			int childIdx = snapshot.GetRecord( parentIdx ).FirstChild;

			while( childIdx >= 0 ) {
				TreeNodeRecord childRec = snapshot.GetRecord( childIdx );
				if( !childRec.IsTombstoned ) {
					if( prevChildIdx >= 0 ) {
						string prevName = snapshot.GetName( prevChildIdx );
						string currName = snapshot.GetName( childIdx );
						int cmp = StringComparer.OrdinalIgnoreCase.Compare( prevName, currName );
						if( cmp == 0 ) {
							cmp = StringComparer.Ordinal.Compare( prevName, currName );
						}
						Assert.True( cmp <= 0, $"Out-of-order siblings: '{prevName}' before '{currName}'." );
					}
					prevChildIdx = childIdx;
					if( childRec.FirstChild >= 0 ) {
						stack.Push( childIdx );
					}
				}
				childIdx = childRec.NextSibling;
			}
		}
	}

	private static List<string> CollectProjectedNames( FolderTreeProjection projection )
	{
		List<string> names = new( projection.VisibleCount );
		for( int row = 0; row < projection.VisibleCount; row++ ) {
			names.Add( projection.GetSlot( row ).Name );
		}
		return names;
	}

	[Fact]
	public void Suite1_Depth500Chain_PreservesInvariantsAcrossSnapshotProjectionCompactionAndBadges()
	{
		const int ChainDepth = 500;

		FolderTreeSnapshot snapshot = BuildDepthChainSnapshot( ChainDepth );
		Assert.Equal( ChainDepth + 1, snapshot.Count );
		Assert.Equal( ChainDepth + 1, snapshot.LiveCount );
		Assert.True( snapshot.IsCanonical );
		Assert.Equal( ChainDepth + 1, snapshot.GetRecord( 0 ).SubtreeSize );
		Assert.Equal( ( ushort )ChainDepth, snapshot.GetRecord( ChainDepth ).Depth );

		string fullPath = snapshot.MaterializeFullPath( ChainDepth );
		Assert.StartsWith( "root\\level_1\\", fullPath, StringComparison.Ordinal );
		Assert.EndsWith( $"\\level_{ChainDepth}", fullPath, StringComparison.Ordinal );

		string[] segments = new string[ ChainDepth ];
		for( int i = 0; i < ChainDepth; i++ ) {
			segments[ i ] = $"level_{i + 1}";
		}
		Assert.True( snapshot.TryFindBySegments( segments, out FolderNodeId leafId ) );
		Assert.Equal( ChainDepth, leafId.Index );
		Assert.True( snapshot.TryFindByPath( fullPath, out FolderNodeId leafByPath ) );
		Assert.Equal( ChainDepth, leafByPath.Index );

		// Round-trip through DirectoryNode iteratively (zero recursion / StackOverflowException).
		DirectoryNode materializedTree = snapshot.ToDirectoryNode();
		materializedTree.SortRecursive();
		FolderTreeSnapshot rebuiltFromDirNode = FolderTreeSnapshot.FromDirectoryNode( materializedTree );
		Assert.Equal( ChainDepth + 1, rebuiltFromDirNode.Count );
		Assert.Equal( fullPath, rebuiltFromDirNode.MaterializeFullPath( ChainDepth ) );

		FolderTreeProjection projection = new( snapshot, FolderExpansionIntent.CreateAllExpanded() );
		Assert.True( projection.IsIdentityMode );
		Assert.Equal( ChainDepth + 1, projection.VisibleCount );
		Assert.Equal( ChainDepth, projection.GetSlot( ChainDepth ).Depth );
		Assert.True( projection.TryResolveAncestorAtDepth( leafId, 250, out FolderNodeId midAncestor ) );
		Assert.Equal( 250, midAncestor.Index );

		// Filtering to deepest node reveals the entire 501-node ancestor chain.
		projection.ApplyFilter( $"level_{ChainDepth}" );
		Assert.False( projection.IsIdentityMode );
		Assert.Equal( 1, projection.DirectMatchCount );
		Assert.Equal( ChainDepth + 1, projection.ShownCount );
		Assert.Equal( ChainDepth + 1, projection.VisibleCount );
		Assert.True( projection.GetSlot( ChainDepth ).IsDirectMatch );
		Assert.True( projection.GetSlot( 250 ).IsExpanded );

		// Clearing filter and collapsing to depth 0 keeps only root visible; badge bubbles up to root.
		projection.ApplyFilter( null );
		projection.CollapseAll( baseExpandDepth: 0 );
		Assert.Equal( 1, projection.VisibleCount );

		FolderBadgeStore badgeStore = new();
		Assert.True( badgeStore.RecordChange( fullPath, LocalChangeKind.Created, projection, nowTickMs: 100 ) );
		Assert.True( badgeStore.TryGetEntry( "root", out FolderBadgeEntry rootBadge ) );
		Assert.Equal( FolderNodeId.Root, rootBadge.TargetNodeId );
		Assert.Equal( 1, rootBadge.Count );

		// Expanding everything except depth 250 causes badges at depth 500 to bubble up to depth 250.
		projection.ExpandAll();
		projection.SetExpanded( midAncestor, expanded: false );
		Assert.Equal( 251, projection.VisibleCount );
		Assert.True( badgeStore.RecordChange( fullPath, LocalChangeKind.Updated, projection, nowTickMs: 400 ) );
		string midPath = snapshot.MaterializeFullPath( midAncestor.Index );
		Assert.True( badgeStore.TryGetEntry( midPath, out FolderBadgeEntry midBadge ) );
		Assert.Equal( midAncestor, midBadge.TargetNodeId );

		FolderNodeId resolvedViaDelegate = FolderBadgeStore.ResolveVisibleTarget(
			snapshot,
			fullPath,
			static id => id.Index != 250 );
		Assert.Equal( midAncestor, resolvedViaDelegate );

		// Mutate deep tail and compact back to canonical without recursion.
		string[] deepNewSegments = [ .. segments, "deep_local_leaf" ];
		FolderTreeSnapshot withTail = snapshot.ApplyLocalDelta( deepNewSegments, created: true, out FolderNodeId addedId, out bool addedChanged );
		Assert.True( addedChanged );
		Assert.False( withTail.IsCanonical );
		Assert.Equal( ChainDepth + 2, withTail.LiveCount );
		Assert.True( withTail.TryFindBySegments( deepNewSegments, out FolderNodeId foundAdded ) );
		Assert.Equal( addedId, foundAdded );

		FolderTreeSnapshot afterDelete = withTail.ApplyLocalDelta( deepNewSegments, created: false, out _, out bool deletedChanged );
		Assert.True( deletedChanged );
		Assert.Equal( 1, afterDelete.TombstoneCount );

		FolderTreeSnapshot compacted = afterDelete.Compact();
		Assert.True( compacted.IsCanonical );
		Assert.Equal( ChainDepth + 1, compacted.Count );
		Assert.Equal( ChainDepth + 1, compacted.GetRecord( 0 ).SubtreeSize );
		Assert.Equal( fullPath, compacted.MaterializeFullPath( ChainDepth ) );
	}

	[Fact]
	public void Suite2_FlatWide50000Siblings_ProjectsIdentityInO1AndResolvesFirstMiddleLast()
	{
		const int SiblingCount = 50_000;

		FolderTreeSnapshot snapshot = BuildFlatWideSnapshot( SiblingCount );
		Assert.Equal( SiblingCount + 1, snapshot.Count );
		Assert.Equal( SiblingCount, snapshot.GetRecord( 0 ).ChildCount );
		Assert.Equal( SiblingCount + 1, snapshot.GetRecord( 0 ).SubtreeSize );
		Assert.True( snapshot.IsCanonical );

		FolderTreeProjection projection = new( snapshot, FolderExpansionIntent.CreateAllExpanded() );
		Assert.True( projection.IsIdentityMode );
		Assert.Equal( SiblingCount + 1, projection.VisibleCount );

		// Collapse root, then measure ExpandAll() restoration to IdentityMode.
		projection.CollapseAll( baseExpandDepth: 0 );
		Assert.Equal( 1, projection.VisibleCount );
		Assert.False( projection.IsIdentityMode );

		Stopwatch sw = Stopwatch.StartNew();
		projection.ExpandAll();
		bool isIdentity = projection.IsIdentityMode;
		sw.Stop();

		Assert.True( isIdentity );
		Assert.Equal( SiblingCount + 1, projection.VisibleCount );
		Assert.True( sw.Elapsed.TotalMilliseconds < 50.0, $"ExpandAll took {sw.Elapsed.TotalMilliseconds:F2} ms." );

		Assert.True( snapshot.TryFindBySegments( [ "folder_00000" ], out FolderNodeId firstId ) );
		Assert.Equal( 1, firstId.Index );
		Assert.Equal( "folder_00000", snapshot.GetName( firstId.Index ) );

		Assert.True( snapshot.TryFindBySegments( [ "folder_25000" ], out FolderNodeId midId ) );
		Assert.Equal( 25_001, midId.Index );
		Assert.Equal( "folder_25000", snapshot.GetName( midId.Index ) );

		Assert.True( snapshot.TryFindBySegments( [ "folder_49999" ], out FolderNodeId lastId ) );
		Assert.Equal( 50_000, lastId.Index );
		Assert.Equal( "folder_49999", snapshot.GetName( lastId.Index ) );

		Assert.False( snapshot.TryFindBySegments( [ "folder_50000" ], out FolderNodeId missingId ) );
		Assert.Equal( FolderNodeId.None, missingId );
	}

	[Theory]
	[InlineData( 100_000, 8 )]
	[InlineData( 250_000, 10 )]
	public void Suite3_LargeBalancedTree_EnforcesZeroLohAllocationAndBoundedPages( int nodeCount, int fanout )
	{
		FolderTreeSnapshot snapshot = BuildBalancedTreeSnapshot( nodeCount, fanout );
		Assert.Equal( nodeCount, snapshot.Count );
		Assert.True( snapshot.IsCanonical );

		FolderTreeProjection projection = new( snapshot, FolderExpansionIntent.CreateDefault( baseExpandDepth: 1 ) );
		Assert.Equal( nodeCount, projection.TotalCount );

		// Warm up both ping-pong PagedIntArray buffers and PagedBitSet pages with filter + expand/collapse passes.
		FolderNodeId firstChild = new( snapshot.GetRecord( 0 ).FirstChild );
		Assert.True( firstChild.IsValid );

		projection.ApplyFilter( "f" );
		Assert.Equal( nodeCount, projection.VisibleCount );
		projection.ApplyFilter( "fo" );
		Assert.Equal( nodeCount, projection.VisibleCount );
		projection.ApplyFilter( string.Empty );
		projection.SetExpanded( firstChild, expanded: true );
		projection.SetExpanded( firstChild, expanded: false );

		int maxExpectedPages = ( nodeCount + FolderTreeProjection.VisibleRowPageSize - 1 ) / FolderTreeProjection.VisibleRowPageSize;
		int warmedPageCount = projection.AllocatedVisiblePageCount;
		Assert.InRange( warmedPageCount, 1, maxExpectedPages );

		// Force full GC before taking baseline per-thread allocation & LOH generation metrics.
		GC.Collect( 2, GCCollectionMode.Forced, blocking: true, compacting: true );
		GC.WaitForPendingFinalizers();
		GC.Collect( 2, GCCollectionMode.Forced, blocking: true, compacting: true );

		GCMemoryInfo gcBefore = GC.GetGCMemoryInfo();
		long lohBefore = gcBefore.GenerationInfo.Length > 3 ? gcBefore.GenerationInfo[ 3 ].SizeAfterBytes : 0L;
		long allocBefore = GC.GetAllocatedBytesForCurrentThread();

		// Execute 10 filter keystrokes + 50 expand/collapse toggles strictly on this thread.
		for( int i = 0; i < s_lohFilterSequence.Length; i++ ) {
			projection.ApplyFilter( s_lohFilterSequence[ i ] );
		}
		for( int i = 0; i < 50; i++ ) {
			projection.ToggleExpanded( firstChild );
		}

		long allocAfter = GC.GetAllocatedBytesForCurrentThread();
		long threadAllocatedBytes = allocAfter - allocBefore;

		// Total thread allocations < 85,000 bytes guarantees zero LOH (>= 85,000 B) arrays allocated on this thread.
		Assert.True(
			threadAllocatedBytes < 85_000L,
			$"Expected < 85,000 bytes allocated across 10 filters + 50 toggles on {nodeCount} nodes, got {threadAllocatedBytes} bytes." );
		Assert.Equal( warmedPageCount, projection.AllocatedVisiblePageCount );
		Assert.True( projection.AllocatedVisiblePageCount <= maxExpectedPages );

		GC.Collect( 2, GCCollectionMode.Forced, blocking: true, compacting: true );
		GCMemoryInfo gcAfter = GC.GetGCMemoryInfo();
		long lohAfter = gcAfter.GenerationInfo.Length > 3 ? gcAfter.GenerationInfo[ 3 ].SizeAfterBytes : 0L;
		Assert.Equal( lohBefore, lohAfter );
	}

	[Fact]
	public void Suite4_StrictIdentityModeGuard_CowAppendTailAndCompact_PreserveSemantics()
	{
		DirectoryNode subA = TestKit.Dir( "SubA", id: 3, existsLocally: true );
		DirectoryNode alpha = TestKit.Dir( "Alpha", id: 2, existsLocally: true, subA );
		DirectoryNode beta = TestKit.Dir( "Beta", id: 4, existsLocally: false );
		DirectoryNode root = TestKit.Dir( "root", id: 1, existsLocally: true, alpha, beta );

		FolderTreeSnapshot canonical = FolderTreeSnapshot.FromDirectoryNode( root );
		Assert.True( canonical.IsCanonical );
		Assert.Equal( 4, canonical.Count );
		Assert.Equal( 4, canonical.GetRecord( 0 ).SubtreeSize );

		FolderTreeProjection projection = new( canonical, FolderExpansionIntent.CreateAllExpanded() );
		Assert.True( projection.IsIdentityMode );
		Assert.Equal( [ "root", "Alpha", "SubA", "Beta" ], CollectProjectedNames( projection ) );

		// Filter or partial collapse disables IdentityMode; clearing & ExpandAll restores it.
		projection.ApplyFilter( "Alpha" );
		Assert.False( projection.IsIdentityMode );
		projection.ApplyFilter( null );
		Assert.True( projection.IsIdentityMode );

		// CoW append-tail insert keeps SubtreeSize untouched on ancestors and disables IdentityMode.
		FolderTreeSnapshot afterInsert = canonical.ApplyLocalDelta( [ "Alpha", "AaNew" ], created: true, out FolderNodeId insertedId, out bool inserted );
		Assert.True( inserted );
		Assert.True( insertedId.IsValid );
		Assert.False( afterInsert.IsCanonical );
		Assert.Equal( 1, afterInsert.AppendTailCount );
		Assert.Equal( 0, afterInsert.TombstoneCount );
		Assert.Equal( 5, afterInsert.LiveCount );
		Assert.Equal( 4, afterInsert.GetRecord( 0 ).SubtreeSize );
		Assert.Equal( 2, afterInsert.GetRecord( 1 ).SubtreeSize );

		projection.UpdateSnapshot( afterInsert );
		Assert.False( projection.IsIdentityMode );
		Assert.Equal( [ "root", "Alpha", "AaNew", "SubA", "Beta" ], CollectProjectedNames( projection ) );

		// CoW local-only delete tombstones node and preserves remaining sorted order.
		FolderTreeSnapshot afterDelete = afterInsert.ApplyLocalDelta( [ "Alpha", "AaNew" ], created: false, out FolderNodeId deletedId, out bool deleted );
		Assert.True( deleted );
		Assert.Equal( insertedId, deletedId );
		Assert.True( afterDelete.IsTombstoned( insertedId.Index ) );
		Assert.False( afterDelete.IsCanonical );
		Assert.Equal( 1, afterDelete.AppendTailCount );
		Assert.Equal( 1, afterDelete.TombstoneCount );
		Assert.Equal( 4, afterDelete.LiveCount );
		Assert.False( afterDelete.TryFindBySegments( [ "Alpha", "AaNew" ], out _ ) );

		projection.UpdateSnapshot( afterDelete );
		Assert.False( projection.IsIdentityMode );
		Assert.Equal( [ "root", "Alpha", "SubA", "Beta" ], CollectProjectedNames( projection ) );

		// Add another branch in tail, then Compact() restores IsCanonical, SubtreeSize, and IdentityMode.
		FolderTreeSnapshot withGamma = afterDelete.ApplyLocalDelta( [ "Gamma", "Leaf" ], created: true, out _, out bool gammaAdded );
		Assert.True( gammaAdded );
		Assert.Equal( 3, withGamma.AppendTailCount );
		Assert.Equal( 1, withGamma.TombstoneCount );
		Assert.Equal( 6, withGamma.LiveCount );

		FolderTreeSnapshot compacted = withGamma.Compact();
		Assert.True( compacted.IsCanonical );
		Assert.Equal( 0, compacted.AppendTailCount );
		Assert.Equal( 0, compacted.TombstoneCount );
		Assert.Equal( 6, compacted.Count );
		Assert.Equal( 6, compacted.LiveCount );
		Assert.Equal( 6, compacted.GetRecord( 0 ).SubtreeSize );
		Assert.True( compacted.TryFindBySegments( [ "Gamma" ], out FolderNodeId gammaId ) );
		Assert.Equal( 2, compacted.GetRecord( gammaId.Index ).SubtreeSize );

		projection.UpdateSnapshot( compacted );
		Assert.True( projection.IsIdentityMode );
		Assert.Equal( [ "root", "Alpha", "SubA", "Beta", "Gamma", "Leaf" ], CollectProjectedNames( projection ) );
		for( int row = 0; row < projection.VisibleCount; row++ ) {
			Assert.Equal( row, projection.GetSlot( row ).NodeId.Index );
		}
	}

	[Fact]
	public async Task Suite5_PartsCaseDeterminism_And8ThreadConcurrencyFuzz_RemainConsistent()
	{
		// Verify OrdinalIgnoreCase + Ordinal tie-break puts "Parts" before "parts" regardless of input order.
		FlatRemoteDirectory[] remoteDirs =
		[
			new FlatRemoteDirectory( 1, 0, "root", false ),
			new FlatRemoteDirectory( 10, 1, "parts", false ),
			new FlatRemoteDirectory( 11, 1, "Parts", false ),
			new FlatRemoteDirectory( 12, 1, "beta", false ),
			new FlatRemoteDirectory( 13, 1, "alpha", false ),
			new FlatRemoteDirectory( 14, 1, "Alpha", false ),
		];
		FolderTreeSnapshot caseSnapshot = FolderTreeSnapshotBuilder.Build(
			rootId: 1,
			remoteRootName: "root",
			rootDeletedFallback: false,
			includeDeleted: false,
			remoteChunks: [ remoteDirs ],
			localDirs: new PagedLocalDirList(),
			rootExists: true,
			version: 1 );

		AssertSortedSiblingsIterative( caseSnapshot );
		FolderTreeProjection caseProjection = new( caseSnapshot, FolderExpansionIntent.CreateAllExpanded() );
		Assert.Equal( [ "root", "Alpha", "alpha", "beta", "Parts", "parts" ], CollectProjectedNames( caseProjection ) );

		Assert.True( caseSnapshot.TryFindBySegments( [ "Parts" ], out FolderNodeId upperPartsId ) );
		Assert.Equal( 11, caseSnapshot.GetRecord( upperPartsId.Index ).DirectoryId );
		Assert.True( caseSnapshot.TryFindBySegments( [ "parts" ], out FolderNodeId lowerPartsId ) );
		if( OperatingSystem.IsWindows() ) {
			Assert.Equal( 11, caseSnapshot.GetRecord( lowerPartsId.Index ).DirectoryId );
		} else {
			Assert.Equal( 10, caseSnapshot.GetRecord( lowerPartsId.Index ).DirectoryId );
			Assert.True( caseSnapshot.TryFindBySegments( [ "PARTS" ], out FolderNodeId fallbackId ) );
			Assert.Equal( 11, caseSnapshot.GetRecord( fallbackId.Index ).DirectoryId );
		}

		// Verify JournalEpoch replay during single-flight load on TreeSnapshotStore.
		TreeSnapshotStore store = new();
		TaskCompletionSource<FolderTreeSnapshot?> loaderGate = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Task<FolderTreeSnapshot?> inFlight = store.GetOrLoadSnapshotAsync(
			includeDeleted: false,
			async ct => {
				ct.ThrowIfCancellationRequested();
				return await loaderGate.Task.ConfigureAwait( false );
			} );

		Assert.True( store.ApplyLocalDelta( [ "DeltaDuringLoad", "Inner" ], created: true ) || store.JournalEpoch == 1 );
		long epochBeforeComplete = store.JournalEpoch;
		Assert.Equal( 1, epochBeforeComplete );
		loaderGate.SetResult( caseSnapshot );

		FolderTreeSnapshot? loaded = await inFlight.Wait5s();
		Assert.NotNull( loaded );
		Assert.True( loaded!.TryFindBySegments( [ "DeltaDuringLoad", "Inner" ], out _ ) );

		// 8-thread concurrency fuzz: 4 mutator threads + 4 reader threads.
		const int MutatorThreads = 4;
		const int ReaderThreads = 4;
		const int MutatorIterations = 150;

		using ManualResetEventSlim startGate = new( initialState: false );
		int mutatorsCompleted = 0;
		ConcurrentQueue<Exception> failures = new();
		int[] readerPasses = new int[ ReaderThreads ];

		Task[] mutators = new Task[ MutatorThreads ];
		for( int m = 0; m < MutatorThreads; m++ ) {
			int mutatorId = m;
			mutators[ m ] = Task.Run( () => {
				startGate.Wait();
				try {
					for( int iter = 0; iter < MutatorIterations; iter++ ) {
						string leaf = $"Leaf_{iter & 7}";
						string[] segs = [ $"Branch_{mutatorId}", leaf ];
						bool created = ( iter & 1 ) == 0;
						_ = store.ApplyLocalDelta( segs, created );

						FolderTreeSnapshot? snap = store.GetSnapshot( includeDeleted: false );
						if( snap is not null ) {
							LocalFileChange[] batch =
							[
								new LocalFileChange(
									Path.Combine( "C:\\vault", $"Branch_{mutatorId}", leaf ),
									created ? LocalChangeKind.Created : LocalChangeKind.Deleted,
									IsDirectory: true ),
							];
							_ = WatcherRules.ClassifyChanges(
								batch,
								listed: "root",
								activeFolder: "root",
								treeSnapshot: snap,
								entriesLoading: false,
								out FolderTreeSnapshot? updated );
							Assert.NotNull( updated );

							if( iter % 40 == 39 ) {
								FolderTreeSnapshot compacted = snap.Compact();
								_ = store.TryApplyResyncOverlay( includeDeleted: false, snap, compacted );
							}
						}
					}
				} catch( Exception ex ) {
					failures.Enqueue( ex );
				} finally {
					Interlocked.Increment( ref mutatorsCompleted );
				}
			} );
		}

		Task[] readers = new Task[ ReaderThreads ];
		for( int r = 0; r < ReaderThreads; r++ ) {
			int readerId = r;
			readers[ r ] = Task.Run( () => {
				startGate.Wait();
				try {
					int passes = 0;
					while( Volatile.Read( ref mutatorsCompleted ) < MutatorThreads || passes < MutatorIterations ) {
						FolderTreeSnapshot? snap = store.GetSnapshot( includeDeleted: false );
						if( snap is not null ) {
							Assert.True( snap.Count >= snap.LiveCount );
							Assert.True( snap.LiveCount >= 1 );
							_ = snap.TryFindBySegments( [ "Parts" ], out _ );
							int probeIdx = Math.Min( passes % snap.Count, snap.Count - 1 );
							string materialized = snap.MaterializeFullPath( probeIdx );
							Assert.False( string.IsNullOrEmpty( materialized ) );

							if( ( passes & 15 ) == 0 ) {
								FolderTreeProjection localProj = new( snap, FolderExpansionIntent.CreateDefault( 1 ) );
								localProj.ApplyFilter( "part" );
								for( int row = 0; row < localProj.VisibleCount; row++ ) {
									_ = localProj.GetSlot( row );
								}
							}
						}
						passes++;
					}
					readerPasses[ readerId ] = passes;
				} catch( Exception ex ) {
					failures.Enqueue( ex );
				}
			} );
		}

		startGate.Set();
		await Task.WhenAll( [ .. mutators, .. readers ] ).WaitAsync( TimeSpan.FromSeconds( 30 ) );

		Assert.Empty( failures );
		for( int r = 0; r < ReaderThreads; r++ ) {
			Assert.True( readerPasses[ r ] >= MutatorIterations );
		}
		Assert.True( store.JournalEpoch >= epochBeforeComplete + ( MutatorThreads * MutatorIterations ) );

		FolderTreeSnapshot? finalSnap = store.GetSnapshot( includeDeleted: false );
		Assert.NotNull( finalSnap );
		FolderTreeSnapshot finalCompacted = finalSnap!.Compact();
		Assert.True( finalCompacted.IsCanonical );
		AssertSortedSiblingsIterative( finalCompacted );
		Assert.True( finalCompacted.TryFindBySegments( [ "Parts" ], out _ ) );
	}

	[Fact]
	public void Suite6_ScrollRulesTouchpadLatchAndFolderBadgeStore_ValidateContractsAndBoundaries()
	{
		// 1. TouchpadSessionLatch & wheel delta classification.
		Assert.False( FolderTreeScrollRules.IsTouchpadWheelDelta( 0 ) );
		Assert.False( FolderTreeScrollRules.IsTouchpadWheelDelta( 120 ) );
		Assert.False( FolderTreeScrollRules.IsTouchpadWheelDelta( -120 ) );
		Assert.False( FolderTreeScrollRules.IsTouchpadWheelDelta( 240 ) );
		Assert.True( FolderTreeScrollRules.IsTouchpadWheelDelta( 15 ) );
		Assert.True( FolderTreeScrollRules.IsTouchpadWheelDelta( -42 ) );
		Assert.True( FolderTreeScrollRules.IsTouchpadWheelDelta( 121 ) );
		Assert.True( FolderTreeScrollRules.IsTouchpadWheelDelta( int.MinValue ) );

		TouchpadSessionLatch latch = new();
		Assert.False( latch.RecordWheelEvent( 120, nowTickMs: 0 ) );
		Assert.False( latch.IsLatched( 0 ) );

		Assert.True( latch.RecordWheelEvent( 18, nowTickMs: 100 ) );
		Assert.True( latch.IsLatched( 100 ) );
		Assert.True( latch.RecordWheelEvent( 120, nowTickMs: 300 ) );
		Assert.True( latch.IsLatched( 400 ) );
		Assert.True( latch.IsLatched( 599 ) );
		Assert.False( latch.IsLatched( 600 ) );
		Assert.False( latch.RecordWheelEvent( 120, nowTickMs: 600 ) );

		Assert.True( latch.RecordWheelEvent( -25, nowTickMs: 700 ) );
		Assert.True( latch.IsLatched( 700 ) );
		latch.Reset();
		Assert.False( latch.IsLatched( 700 ) );

		Assert.Throws<ArgumentOutOfRangeException>( static () => new TouchpadSessionLatch( 0 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => latch.IsLatched( -1 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => latch.RecordWheelEvent( 12, -1 ) );

		// 2. Pool size, physical pixel snapping, scroll bounds, and row-height anchor remapping.
		Assert.Equal( 92, FolderTreeScrollRules.ComputePoolSize( 2160.0, 24.0 ) );
		Assert.Equal( 0, FolderTreeScrollRules.ComputePoolSize( 0.0, 24.0 ) );
		Assert.Equal( 4, FolderTreeScrollRules.ComputePoolSize( 25.0, 24.0 ) );

		double[] scales = [ 1.0, 1.25, 1.5, 1.75, 2.0 ];
		foreach( double scale in scales ) {
			double snapped = FolderTreeScrollRules.SnapToPhysicalPixel( 12.37, scale );
			double physical = snapped * scale;
			Assert.Equal( Math.Round( physical ), physical, precision: 9 );
		}
		Assert.Equal( 11.0, FolderTreeScrollRules.SnapToPhysicalPixel( 10.5, 1.0 ), precision: 9 );

		double remapped = FolderTreeScrollRules.RemapScrollOffsetForRowHeightChange(
			currentOffset: 2400.0,
			oldRowHeight: 24.0,
			newRowHeight: 32.0,
			viewportHeight: 480.0,
			totalRowCount: 1000 );
		Assert.Equal( 3200.0, remapped, precision: 9 );

		double clampedRemap = FolderTreeScrollRules.RemapScrollOffsetForRowHeightChange(
			currentOffset: 400.0,
			oldRowHeight: 40.0,
			newRowHeight: 24.0,
			viewportHeight: 400.0,
			totalRowCount: 20 );
		Assert.Equal( 80.0, clampedRemap, precision: 9 );

		Assert.Equal( (0, 0), FolderTreeScrollRules.ComputeVisibleWindow( 0.0, 0.0, 24.0, 100 ) );
		Assert.Equal( (4, 12), FolderTreeScrollRules.ComputeVisibleWindow( 120.0, 240.0, 24.0, 100, overscanRows: 1 ) );

		Assert.Throws<ArgumentOutOfRangeException>( static () => FolderTreeScrollRules.ComputePoolSize( double.NaN, 24.0 ) );
		Assert.Throws<ArgumentOutOfRangeException>( static () => FolderTreeScrollRules.ComputePoolSize( 100.0, 0.0 ) );
		Assert.Throws<ArgumentOutOfRangeException>( static () => FolderTreeScrollRules.SnapToPhysicalPixel( double.PositiveInfinity, 1.0 ) );

		// 3. FolderBadgeStore bounded capacity, burst rollup, collapsed-ancestor bubble-up, and fade opacity.
		FolderBadgeStore badgeStore = new();
		for( int i = 0; i < 80; i++ ) {
			long tick = i * 200L;
			Assert.True( badgeStore.RecordDirectChange( $"root\\Folder_{i:D3}", new FolderNodeId( i + 1 ), LocalChangeKind.Created, tick ) );
		}
		Assert.Equal( FolderBadgeStore.MaxEntries, badgeStore.Count );
		Assert.False( badgeStore.TryGetEntry( "root\\Folder_000", out _ ) );
		Assert.True( badgeStore.TryGetEntry( "root\\Folder_079", out _ ) );

		badgeStore.Clear();
		Assert.Equal( "( + ) created", FolderBadgeStore.FormatDisplayText( LocalChangeKind.Created, 1 ) );
		Assert.Equal( "( - ) deleted", FolderBadgeStore.FormatDisplayText( LocalChangeKind.Deleted, 1 ) );
		Assert.Equal( "( . ) updated", FolderBadgeStore.FormatDisplayText( LocalChangeKind.Updated, 1 ) );

		for( int i = 0; i < 14; i++ ) {
			Assert.True( badgeStore.RecordDirectChange( "root\\Burst", new FolderNodeId( 5 ), LocalChangeKind.Created, nowTickMs: i * 10L ) );
		}
		Assert.True( badgeStore.TryGetEntry( "root\\Burst", out FolderBadgeEntry burstEntry ) );
		Assert.Equal( 14, burstEntry.Count );
		Assert.Equal( "( + ) +14", burstEntry.DisplayText );

		// Collapsed ancestor bubble-up.
		DirectoryNode bracket = TestKit.Dir( "Bracket", id: 4, existsLocally: true );
		DirectoryNode assemblies = TestKit.Dir( "Assemblies", id: 3, existsLocally: true, bracket );
		DirectoryNode projects = TestKit.Dir( "Projects", id: 2, existsLocally: true, assemblies );
		DirectoryNode root = TestKit.Dir( "root", id: 1, existsLocally: true, projects );
		FolderTreeSnapshot treeSnap = FolderTreeSnapshot.FromDirectoryNode( root );
		FolderTreeProjection treeProj = new( treeSnap, FolderExpansionIntent.CreateDefault( baseExpandDepth: 1 ) );

		Assert.True( badgeStore.RecordChange( "root\\Projects\\Assemblies\\Bracket", LocalChangeKind.Created, treeProj, nowTickMs: 5_000 ) );
		Assert.True( badgeStore.TryGetEntry( "root\\Projects", out FolderBadgeEntry bubbled ) );
		Assert.Equal( new FolderNodeId( 1 ), bubbled.TargetNodeId );

		// Fade opacity with animationsEnabled: true vs false.
		Assert.Equal( 0.0, FolderBadgeStore.ComputeFadeOpacity( 0, animationsEnabled: true ), precision: 6 );
		Assert.Equal( 0.5, FolderBadgeStore.ComputeFadeOpacity( 100, animationsEnabled: true ), precision: 6 );
		Assert.Equal( 1.0, FolderBadgeStore.ComputeFadeOpacity( 200, animationsEnabled: true ), precision: 6 );
		Assert.Equal( 1.0, FolderBadgeStore.ComputeFadeOpacity( 2400, animationsEnabled: true ), precision: 6 );
		Assert.Equal( 0.5, FolderBadgeStore.ComputeFadeOpacity( 2800, animationsEnabled: true ), precision: 6 );
		Assert.Equal( 0.0, FolderBadgeStore.ComputeFadeOpacity( 3200, animationsEnabled: true ), precision: 6 );

		Assert.Equal( 1.0, FolderBadgeStore.ComputeFadeOpacity( 0, animationsEnabled: false ), precision: 6 );
		Assert.Equal( 1.0, FolderBadgeStore.ComputeFadeOpacity( 100, animationsEnabled: false ), precision: 6 );
		Assert.Equal( 1.0, FolderBadgeStore.ComputeFadeOpacity( 3199, animationsEnabled: false ), precision: 6 );
		Assert.Equal( 0.0, FolderBadgeStore.ComputeFadeOpacity( 3200, animationsEnabled: false ), precision: 6 );
		Assert.Throws<ArgumentOutOfRangeException>( static () => FolderBadgeStore.ComputeFadeOpacity( -1, animationsEnabled: true ) );

		int pruned = badgeStore.PruneExpired( nowTickMs: 5_000 );
		Assert.Equal( 1, pruned );
		Assert.True( badgeStore.TryGetEntry( "root\\Projects", out _ ) );
	}
}