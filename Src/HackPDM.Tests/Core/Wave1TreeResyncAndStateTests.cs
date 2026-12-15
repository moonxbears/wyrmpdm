using System.Collections.Concurrent;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class Wave1TreeResyncAndStateTests
{
	private static readonly Comparison<DirectoryNode> s_byNameDeterministic = static ( DirectoryNode a, DirectoryNode b ) =>
	{
		int cmp = StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name );
		return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( a.Name, b.Name );
	};

	[Fact]
	public void ResyncLocalDirectories_ValidatesArgumentsAndCancellation()
	{
		DirectoryNode root = new( "root", 1 );
		Lock gate = new();
		using TempDir pwa = new( "resync-args" );

		Assert.Throws<ArgumentNullException>( () => QueryTree.ResyncLocalDirectories( null!, pwa.Path, gate ) );
		Assert.Throws<ArgumentNullException>( () => QueryTree.ResyncLocalDirectories( root, null!, gate ) );
		Assert.Throws<ArgumentException>( () => QueryTree.ResyncLocalDirectories( root, string.Empty, gate ) );
		Assert.Throws<ArgumentException>( () => QueryTree.ResyncLocalDirectories( root, "   ", gate ) );
		Assert.Throws<ArgumentNullException>( () => QueryTree.ResyncLocalDirectories( root, pwa.Path, null! ) );
		Assert.Throws<OperationCanceledException>( () => QueryTree.ResyncLocalDirectories( root, pwa.Path, gate, TestKit.Canceled ) );
	}

	[Fact]
	public void ResyncLocalDirectories_AddsNestedLocalFolders_SortedDeterministically_AndIsIdempotent()
	{
		using TempDir pwa = new( "resync-add" );
		pwa.SubDir( "Zeta" );
		pwa.SubDir( "alpha" );
		pwa.SubDir( "Beta", "subB", "leaf" );
		pwa.SubDir( "gamma" );

		DirectoryNode root = new( "root", 1 ) { ExistsLocally = false };
		Lock gate = new();

		bool firstChanged = QueryTree.ResyncLocalDirectories( root, pwa.Path, gate );
		Assert.True( firstChanged );
		Assert.True( root.ExistsLocally );

		// OrdinalIgnoreCase orders alpha, Beta, gamma, Zeta (unlike pure Ordinal which puts Beta, Zeta first).
		string[] expectedTopOrder = [ "alpha", "Beta", "gamma", "Zeta" ];
		Assert.Equal( expectedTopOrder, root.Children.Select( static c => c.Name ).ToArray() );
		foreach( DirectoryNode child in root.Children ) {
			Assert.True( child.ExistsLocally );
			Assert.False( child.IsRemote );
			Assert.Equal( 0, child.DirectoryId );
		}

		DirectoryNode? leaf = root.FindBySegments( [ "Beta", "subB", "leaf" ] );
		Assert.NotNull( leaf );
		Assert.True( leaf!.ExistsLocally );
		Assert.False( leaf.IsRemote );
		Assert.Equal( 0, leaf.DirectoryId );
		Assert.Same( leaf, root.FindChild( "Beta" )?.FindChild( "subB" )?.FindChild( "leaf" ) );

		// Second resync with unchanged filesystem returns false.
		bool secondChanged = QueryTree.ResyncLocalDirectories( root, pwa.Path, gate );
		Assert.False( secondChanged );
		Assert.Equal( expectedTopOrder, root.Children.Select( static c => c.Name ).ToArray() );
	}

	[Fact]
	public void ResyncLocalDirectories_AddsIntoPopulatedParent_OverAndUnder16Children_AndRemovesDeletedLocalFolders()
	{
		using TempDir pwa = new( "resync-remove" );
		List<string> expectedNames = new( 20 );
		for( int i = 0; i < 18; i++ ) {
			string name = $"Folder_{i:D2}";
			pwa.SubDir( name );
			expectedNames.Add( name );
		}

		DirectoryNode root = new( "root", 1 ) { ExistsLocally = true };
		Lock gate = new();
		Assert.True( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );
		Assert.Equal( 18, root.Children.Count );

		// Add a local-only folder when existingCount > 16 (exactMap path) and nested subfolder.
		pwa.SubDir( "aaa_New" );
		pwa.SubDir( "Folder_05", "NestedLocal" );
		expectedNames.Add( "aaa_New" );
		expectedNames.Sort( StringComparer.OrdinalIgnoreCase );

		Assert.True( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );
		Assert.Equal( expectedNames, root.Children.Select( static c => c.Name ).ToArray() );
		DirectoryNode? nested = root.FindBySegments( [ "Folder_05", "NestedLocal" ] );
		Assert.NotNull( nested );
		Assert.True( nested!.ExistsLocally );
		Assert.False( nested.IsRemote );

		// Delete a top-level local-only folder and a nested local-only folder.
		Directory.Delete( pwa.Combine( "aaa_New" ), recursive: true );
		Directory.Delete( pwa.Combine( "Folder_05", "NestedLocal" ), recursive: true );
		expectedNames.Remove( "aaa_New" );

		Assert.True( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );
		Assert.Null( root.FindChild( "aaa_New" ) );
		Assert.Null( root.FindBySegments( [ "Folder_05", "NestedLocal" ] ) );
		Assert.Equal( expectedNames, root.Children.Select( static c => c.Name ).ToArray() );
		Assert.False( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );
	}

	[Fact]
	public void ResyncLocalDirectories_FlipsExistsLocallyOnRemoteNodes_WithoutDeletingRemoteNodes()
	{
		using TempDir pwa = new( "resync-remote" );
		DirectoryNode remoteLeaf = TestKit.Dir( "RemoteLeaf", id: 12, existsLocally: false );
		DirectoryNode remoteParent = TestKit.Dir( "RemoteParent", id: 11, existsLocally: false, remoteLeaf );
		DirectoryNode remoteSibling = TestKit.Dir( "RemoteSibling", id: 13, existsLocally: true );
		DirectoryNode root = TestKit.Dir( "root", id: 1, existsLocally: true, remoteParent, remoteSibling );
		Lock gate = new();

		// Local matches RemoteParent + RemoteLeaf + a local-only child, while RemoteSibling is absent locally.
		pwa.SubDir( "RemoteParent", "RemoteLeaf" );
		pwa.SubDir( "RemoteParent", "LocalOnlyUnderRemote" );

		bool changedToLocal = QueryTree.ResyncLocalDirectories( root, pwa.Path, gate );
		Assert.True( changedToLocal );
		Assert.True( remoteParent.ExistsLocally );
		Assert.True( remoteLeaf.ExistsLocally );
		Assert.False( remoteSibling.ExistsLocally );
		Assert.Same( remoteSibling, root.FindChild( "RemoteSibling" ) );
		Assert.True( remoteSibling.IsRemote );
		Assert.Equal( 13, remoteSibling.DirectoryId );

		DirectoryNode? localChild = remoteParent.FindChild( "LocalOnlyUnderRemote" );
		Assert.NotNull( localChild );
		Assert.False( localChild!.IsRemote );
		Assert.True( localChild.ExistsLocally );
		Assert.False( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );

		// Deleting RemoteParent on disk flips both RemoteParent and RemoteLeaf back to false,
		// removes LocalOnlyUnderRemote, and retains both remote nodes.
		Directory.Delete( pwa.Combine( "RemoteParent" ), recursive: true );
		bool changedToRemoteOnly = QueryTree.ResyncLocalDirectories( root, pwa.Path, gate );
		Assert.True( changedToRemoteOnly );
		Assert.Same( remoteParent, root.FindChild( "RemoteParent" ) );
		Assert.Same( remoteLeaf, remoteParent.FindChild( "RemoteLeaf" ) );
		Assert.False( remoteParent.ExistsLocally );
		Assert.False( remoteLeaf.ExistsLocally );
		Assert.Null( remoteParent.FindChild( "LocalOnlyUnderRemote" ) );
		Assert.False( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );

		// Deleting pwaPath itself flips root.ExistsLocally to false and keeps remote nodes.
		Directory.Delete( pwa.Path, recursive: true );
		Assert.True( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );
		Assert.False( root.ExistsLocally );
		Assert.Same( remoteParent, root.FindChild( "RemoteParent" ) );
		Assert.False( QueryTree.ResyncLocalDirectories( root, pwa.Path, gate ) );
	}

	[Fact]
	public void FileManagerState_HasExpandedPaths_AndReplaceExpandedPaths_TransitionAndValidateCorrectly()
	{
		FileManagerState state = new();
		Assert.False( state.HasExpandedPaths );
		Assert.Throws<ArgumentNullException>( () => state.ReplaceExpandedPaths( null! ) );

		state.ReplaceExpandedPaths( [ "root", "root\\Projects", null!, "", "   ", "\t", "ROOT\\projects" ] );
		Assert.True( state.HasExpandedPaths );
		HashSet<string> snapshot1 = state.SnapshotExpandedPaths();
		Assert.Equal( 2, snapshot1.Count );
		Assert.Contains( "root", snapshot1 );
		Assert.Contains( "root\\Projects", snapshot1 );

		state.ReplaceExpandedPaths( [ "root\\Library" ] );
		Assert.True( state.HasExpandedPaths );
		HashSet<string> snapshot2 = state.SnapshotExpandedPaths();
		Assert.Single( snapshot2 );
		Assert.Contains( "root\\Library", snapshot2 );
		Assert.DoesNotContain( "root", snapshot2 );

		state.ReplaceExpandedPaths( [ "", "   " ] );
		Assert.False( state.HasExpandedPaths );
		Assert.Empty( state.SnapshotExpandedPaths() );

		Assert.True( state.AddExpandedPath( "root\\Temp" ) );
		Assert.True( state.HasExpandedPaths );
		Assert.True( state.RemoveExpandedPath( "root\\Temp" ) );
		Assert.False( state.HasExpandedPaths );

		state.ReplaceExpandedPaths( [ "root\\Keep" ] );
		Assert.True( state.HasExpandedPaths );
		state.Reset();
		Assert.False( state.HasExpandedPaths );
	}

	[Fact]
	public async Task TreeGate_AndReplaceExpandedPaths_RemainConsistentUnderConcurrentReadersAndMutator()
	{
		const int MutatorIterations = 600;
		using PwaScope pwa = new( create: true );
		string remoteDirPath = Directory.CreateDirectory( Path.Combine( pwa.Absolute, "RemoteDir" ) ).FullName;
		Directory.CreateDirectory( Path.Combine( remoteDirPath, "RemoteChild" ) );

		DirectoryNode remoteChild = TestKit.Dir( "RemoteChild", id: 21, existsLocally: true );
		DirectoryNode remoteDir = TestKit.Dir( "RemoteDir", id: 20, existsLocally: true, remoteChild );
		DirectoryNode root = TestKit.Dir( "root", id: 1, existsLocally: true, remoteDir );

		FolderTreeSnapshot initialSnapshot = FolderTreeSnapshot.FromDirectoryNode( root );
		FileManagerState state = new();
		state.SnapshotRefreshed( initialSnapshot );

		string[][] pathSets =
		[
			[ "root", "root\\RemoteDir", "root\\ScratchA" ],
			[ "root", "root\\ScratchB" ],
			[],
		];

		using ManualResetEventSlim startGate = new( initialState: false );
		int mutatorDone = 0;
		int[] readerIterations = new int[ 4 ];
		ConcurrentQueue<Exception> failures = new();

		Task mutator = Task.Run( () =>
		{
			startGate.Wait();
			try {
				for( int i = 0; i < MutatorIterations; i++ ) {
					string scratchPath = Path.Combine( pwa.Absolute, $"Scratch_{i & 3}" );
					if( ( i & 1 ) == 0 ) {
						Directory.CreateDirectory( Path.Combine( scratchPath, "Inner" ) );
						Directory.CreateDirectory( Path.Combine( remoteDirPath, "LocalSub" ) );
					} else {
						if( Directory.Exists( scratchPath ) ) {
							Directory.Delete( scratchPath, recursive: true );
						}
						string localSub = Path.Combine( remoteDirPath, "LocalSub" );
						if( Directory.Exists( localSub ) ) {
							Directory.Delete( localSub, recursive: true );
						}
					}

					QueryTree.ResyncLocalDirectories( root, pwa.Absolute, state.TreeGate );
					FolderTreeSnapshot updatedSnapshot;
					lock( state.TreeGate ) {
						updatedSnapshot = FolderTreeSnapshot.FromDirectoryNode( root );
					}
					state.SnapshotRefreshed( updatedSnapshot );
					state.ReplaceExpandedPaths( pathSets[ i % pathSets.Length ] );
				}
			} catch( Exception ex ) {
				failures.Enqueue( ex );
			} finally {
				Volatile.Write( ref mutatorDone, 1 );
			}
		} );

		Task[] readers = new Task[ 4 ];
		for( int r = 0; r < readers.Length; r++ ) {
			int readerIdx = r;
			readers[ r ] = Task.Run( () => {
				startGate.Wait();
				try {
					int count = 0;
					while( Volatile.Read( ref mutatorDone ) == 0 || count < MutatorIterations ) {
						lock( state.TreeGate ) {
							DirectoryNode? foundRemote = root.FindBySegments( [ "RemoteDir", "RemoteChild" ] );
							Assert.NotNull( foundRemote );
							Assert.Equal( 21, foundRemote!.DirectoryId );
							AssertSortedChildren( root );
						}

						if( ( readerIdx & 1 ) == 0 ) {
							string deletedTarget = Path.Combine( pwa.Absolute, "RemoteDir", "LocalSub" );
							state.LocalFilesChanged( [ new LocalFileChange( deletedTarget, LocalChangeKind.Deleted, IsDirectory: false ) ] );
						} else {
							_ = state.HasExpandedPaths;
							HashSet<string> expanded = state.SnapshotExpandedPaths();
							foreach( string item in expanded ) {
								Assert.False( string.IsNullOrWhiteSpace( item ) );
							}
						}

						count++;
					}

					readerIterations[ readerIdx ] = count;
				} catch( Exception ex ) {
					failures.Enqueue( ex );
				}
			} );
		}

		startGate.Set();
		await Task.WhenAll( [ mutator, .. readers ] ).WaitAsync( TimeSpan.FromSeconds( 30 ) );

		Assert.Empty( failures );
		for( int r = 0; r < readers.Length; r++ ) {
			Assert.True( readerIterations[ r ] >= MutatorIterations );
		}

		// Final resync and deterministic post-condition check.
		QueryTree.ResyncLocalDirectories( root, pwa.Absolute, state.TreeGate );
		state.ReplaceExpandedPaths( [ "root", "root\\RemoteDir" ] );

		Assert.True( state.HasExpandedPaths );
		Assert.Equal( 2, state.SnapshotExpandedPaths().Count );
		lock( state.TreeGate ) {
			AssertSortedChildren( root );
			Assert.NotNull( root.FindBySegments( [ "RemoteDir", "RemoteChild" ] ) );
		}
		Assert.False( QueryTree.ResyncLocalDirectories( root, pwa.Absolute, state.TreeGate ) );
	}

	private static void AssertSortedChildren( DirectoryNode node )
	{
		for( int i = 1; i < node.Children.Count; i++ ) {
			Assert.True( s_byNameDeterministic( node.Children[ i - 1 ], node.Children[ i ] ) <= 0 );
		}
		for( int i = 0; i < node.Children.Count; i++ ) {
			AssertSortedChildren( node.Children[ i ] );
		}
	}
}