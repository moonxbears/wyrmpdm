namespace HackPDM.Tests.Core;

/// <summary>The file manager's context kept between visits of its page.</summary>
public class FileManagerStateTests
{
	private static EntryListResult Rows( int count )
		=> new( [ .. Enumerable.Range( 1, count ).Select( i => new EntryRow { Name = $"f{i}.txt" } ) ], count, 0, 0 );

	[Fact]
	public void KeptRows_AreReturnedForTheSameFolderAndFilterOnly()
	{
		FileManagerState state = new();
		EntryListResult rows = Rows( 3 );
		state.RememberEntries( @"root\a", includeDeleted: false, rows );

		Assert.True( state.TryGetEntries( @"root\a", false, out var kept ) );
		Assert.Same( rows, kept );
		Assert.True( state.TryGetEntries( @"ROOT\A", false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\b", false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\a", true, out _ ) );
	}

	[Fact]
	public void LargeEntryLists_AreNotKept()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\big", false, Rows( FileManagerState.MaxCachedEntries + 1 ) );
		Assert.False( state.TryGetEntries( @"root\big", false, out _ ) );

		state.RememberEntries( @"root\small", false, Rows( 2 ) );
		Assert.True( state.TryGetEntries( @"root\small", false, out _ ) );
	}

	[Fact]
	public void StaleEntries_AreFetchedAgain_UntilNewRowsAreKept()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\a", false, Rows( 1 ) );
		state.MarkStale( FileManagerRefresh.Entries );
		Assert.False( state.TryGetEntries( @"root\a", false, out _ ) );
		Assert.True( state.Stale.HasFlag( FileManagerRefresh.Entries ) );

		state.RememberEntries( @"root\a", false, Rows( 2 ) );
		Assert.False( state.Stale.HasFlag( FileManagerRefresh.Entries ) );
		Assert.True( state.TryGetEntries( @"root\a", false, out var kept ) );
		Assert.Equal( 2, kept.Rows.Count );
	}

	[Fact]
	public void StaleTree_IsClearedByAFreshTree()
	{
		FileManagerState state = new();
		state.MarkStale( FileManagerRefresh.Tree );
		Assert.True( state.Stale.HasFlag( FileManagerRefresh.Tree ) );

		FolderTreeSnapshot snapshot = FolderTreeSnapshot.FromDirectoryNode( new DirectoryNode( "root", 1 ) );
		state.SnapshotRefreshed( snapshot );
		Assert.Same( snapshot, state.TreeSnapshot );
		Assert.Same( snapshot, state.SnapshotStore.GetSnapshot( includeDeleted: false ) );
		Assert.Equal( FileManagerRefresh.None, state.Stale );
	}

	[Fact]
	public async Task LocateRequests_WaitForThePage_OrGoStraightToIt()
	{
		FileManagerState state = new();
		await state.RequestLocateAsync( [ "Projects", "Parts" ], "bracket.txt" );
		Assert.Equal( "bracket.txt", state.PendingLocate?.FileName );
		Assert.Equal( [ "Projects", "Parts" ], state.TakePendingLocate()?.Segments );
		Assert.Null( state.PendingLocate );

		List<string?> handled = [];
		state.LocateRequested += ( _, file ) => {
			handled.Add( file );
			return Task.CompletedTask;
		};
		await state.RequestLocateAsync( [ "Library" ], "plate.txt" );
		Assert.Equal( [ "plate.txt" ], handled );
		Assert.Null( state.PendingLocate );
	}

	[Fact]
	public void Reset_ForgetsTheContext()
	{
		FolderTreeSnapshot snapshot = FolderTreeSnapshot.FromDirectoryNode( new DirectoryNode( "root", 1 ) );
		FileManagerState state = new() { TreeSnapshot = snapshot, SelectedPath = @"root\a", SelectedEntryNames = [ "x.txt" ] };
		state.SnapshotStore.PublishSnapshot( includeDeleted: false, snapshot );
		state.ExpandedPaths.Add( "root" );
		state.RememberEntries( @"root\a", false, Rows( 1 ) );
		state.Reset();

		Assert.Null( state.TreeSnapshot );
		Assert.Null( state.SnapshotStore.GetSnapshot( includeDeleted: false ) );
		Assert.Null( state.SelectedPath );
		Assert.Empty( state.SelectedEntryNames );
		Assert.Empty( state.ExpandedPaths );
		Assert.False( state.TryGetEntries( @"root\a", false, out _ ) );
	}

	[Fact]
	public void DirectoryNode_EnsureLocalPath_AndMarkLocalDeleted_UpdateTreeInPlace()
	{
		DirectoryNode remoteSub = TestKit.Dir( "Projects", 2 );
		DirectoryNode root = TestKit.Dir( "root", 1, existsLocally: true, remoteSub );

		Assert.True( root.EnsureLocalPath( [ "Projects", "NewSub" ] ) );
		Assert.True( remoteSub.ExistsLocally );
		DirectoryNode? localSub = remoteSub.FindChild( "NewSub" );
		Assert.NotNull( localSub );
		Assert.False( localSub!.IsRemote );
		Assert.True( localSub.ExistsLocally );

		Assert.True( root.MarkLocalDeleted( [ "Projects", "NewSub" ] ) );
		Assert.Null( remoteSub.FindChild( "NewSub" ) );
		Assert.True( remoteSub.ExistsLocally );

		Assert.True( root.MarkLocalDeleted( [ "Projects" ] ) );
		Assert.NotNull( root.FindChild( "Projects" ) );
		Assert.False( remoteSub.ExistsLocally );
	}

	private sealed class FakeExtensionSession
	{
		public int StaleCount { get; set; }
		public int ResetCount { get; set; }
		public string? CachedToken { get; set; }
	}

	[Fact]
	public void Extensions_SessionStateBag_NotifiesOnMarkStale_AndClearsOnReset()
	{
		FileManagerState state = new();
		FakeExtensionSession session = state.Extensions.GetOrCreate(
			"probe",
			static () => new FakeExtensionSession { CachedToken = "cached" },
			onStale: s =>
			{
				s.StaleCount++;
				s.CachedToken = null;
			},
			onReset: s =>
			{
				s.ResetCount++;
				s.CachedToken = null;
			} );

		Assert.True( state.Extensions.TryGet( "probe", out FakeExtensionSession? fetched ) );
		Assert.Same( session, fetched );
		Assert.Equal( "cached", fetched!.CachedToken );

		state.MarkStale( FileManagerRefresh.Entries );
		Assert.Equal( 1, session.StaleCount );
		Assert.Null( session.CachedToken );

		session.CachedToken = "repopulated";
		state.Reset();
		Assert.Equal( 1, session.ResetCount );
		Assert.Null( session.CachedToken );
		Assert.True( state.Extensions.TryGet( "probe", out FakeExtensionSession? afterReset ) );
		Assert.Same( session, afterReset );
	}

	[Fact]
	public async Task RequestLocateAsync_PendingWhenUnsubscribed_PreservesNotifyOnFailureFlag()
	{
		FileManagerState state = new();
		await state.RequestLocateAsync( [ "No", "Such", "Folder" ], "missing.txt", notifyOnFailure: false );

		var pending = state.TakePendingLocateWithOptions();
		Assert.NotNull( pending );
		Assert.Equal( [ "No", "Such", "Folder" ], pending!.Value.Segments );
		Assert.Equal( "missing.txt", pending.Value.FileName );
		Assert.False( pending.Value.NotifyOnFailure );
		Assert.Null( state.TakePendingLocateWithOptions() );
	}

	[Fact]
	public async Task RequestLocateAsync_WhenSubscribed_ForwardsNotifyOnFailureFlag()
	{
		FileManagerState state = new();
		(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? received = null;
		state.LocateWithOptionsRequested += ( segments, fileName, notify ) => {
			received = (segments, fileName, notify);
			return Task.CompletedTask;
		};

		await state.RequestLocateAsync( [ "Projects" ], "part.txt", notifyOnFailure: false );
		Assert.NotNull( received );
		Assert.Equal( [ "Projects" ], received!.Value.Segments );
		Assert.Equal( "part.txt", received.Value.FileName );
		Assert.False( received.Value.NotifyOnFailure );
	}

	[Fact]
	public async Task PendingLocate_ConcurrentRequestAndTake_IsAtomicAndNeverTears()
	{
		FileManagerState state = new();
		int tornCount = 0;
		int doubleTakeCount = 0;

		for( int i = 0; i < 10_000; i++ ) {
			bool even = ( i & 1 ) == 0;
			string[] segments = even ? [ "Even" ] : [ "Odd", "Sub" ];
			Task reqTask = Task.Run( () => state.RequestLocateAsync( segments, even ? "even.txt" : "odd.txt", even ) );
			var take1 = Task.Run( state.TakePendingLocateWithOptions );
			var take2 = Task.Run( state.TakePendingLocateWithOptions );
			await Task.WhenAll( reqTask, take1, take2 );

			var r1 = await take1;
			var r2 = await take2;
			if( r1 is not null && r2 is not null )
				doubleTakeCount++;
			foreach( var r in new[] { r1, r2 } ) {
				if( r is null )
					continue;
				bool validEven = r.Value.FileName == "even.txt" && r.Value.NotifyOnFailure && r.Value.Segments.Count == 1;
				bool validOdd = r.Value.FileName == "odd.txt" && !r.Value.NotifyOnFailure && r.Value.Segments.Count == 2;
				if( !validEven && !validOdd )
					tornCount++;
			}
			state.TakePendingLocateWithOptions();
		}
		Assert.Equal( 0, tornCount );
		Assert.Equal( 0, doubleTakeCount );
	}

	[Fact]
	public void StaleVersion_IncrementsMonotonicallyOnMarkStale_AndSurvivesReset()
	{
		FileManagerState state = new();
		int v = state.StaleVersion;
		state.MarkStale( FileManagerRefresh.None );
		Assert.Equal( v, state.StaleVersion );

		void ExpectAdvanceThenHold( FileManagerRefresh flag, Action? holdOp = null )
		{
			state.MarkStale( flag );
			Assert.True( state.StaleVersion > v );
			v = state.StaleVersion;
			holdOp?.Invoke();
			Assert.Equal( v, state.StaleVersion );
		}

		ExpectAdvanceThenHold( FileManagerRefresh.Entries, () => state.RememberEntries( @"root\a", false, Rows( 1 ) ) );
		FolderTreeSnapshot rootSnapshot = FolderTreeSnapshot.FromDirectoryNode( new DirectoryNode( "root", 1 ) );
		ExpectAdvanceThenHold( FileManagerRefresh.Tree, () => state.SnapshotRefreshed( rootSnapshot ) );
		ExpectAdvanceThenHold( FileManagerRefresh.All, state.Reset );
		ExpectAdvanceThenHold( FileManagerRefresh.Entries );
	}
}