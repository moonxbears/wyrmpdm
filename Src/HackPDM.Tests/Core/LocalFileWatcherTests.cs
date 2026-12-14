using System.Collections.Concurrent;

namespace HackPDM.Tests.Core;

/// <summary>The working-folder watcher behind the file manager's live row updates and tree badges.</summary>
public class LocalFileWatcherTests
{
	private static readonly DateTime T0 = new( 2026, 1, 1, 0, 0, 0, DateTimeKind.Utc );

	private sealed class WatcherHarness : IDisposable
	{
		private int _overflows;
		public TempDir Root { get; }
		public LocalFileWatcher Watcher { get; } = new();
		public ConcurrentQueue<LocalFileChange> Seen { get; } = new();
		public int Overflows => Volatile.Read( ref _overflows );

		public WatcherHarness( string prefix = "watch", bool autoWatch = true )
		{
			Root = new TempDir( prefix, create: false );
			Watcher.Changed += batch =>
			{
				foreach( LocalFileChange change in batch )
					Seen.Enqueue( change );
			};
			Watcher.Overflowed += () => Interlocked.Increment( ref _overflows );
			if( autoWatch )
				Watcher.Watch( Root.Path );
		}

		public async Task WriteAndWaitAsync( string path, string text, LocalChangeKind kind = LocalChangeKind.Created )
		{
			await File.WriteAllTextAsync( path, text );
			await WaitForAsync( path, kind );
		}

		public async Task WaitForAsync( string path, LocalChangeKind kind )
		{
			bool found = await AsyncHelper.WaitUntil( () => Seen.Any( c => c.FullPath == path && c.Kind == kind ), 100, 5000 );
			if( !found )
			{
				string saw = string.Join( ", ", Seen.Select( c => $"{c.Kind} {Path.GetFileName( c.FullPath )}" ) );
				Assert.Fail( $"no {kind} for {path}; saw: {saw}" );
			}
		}

		public void Dispose()
		{
			Watcher.Dispose();
			Root.Dispose();
		}
	}

	[Theory]
	[InlineData( null, LocalChangeKind.Created, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Created, LocalChangeKind.Updated, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Created, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Created, LocalChangeKind.Deleted, null )]
	[InlineData( LocalChangeKind.Deleted, LocalChangeKind.Created, LocalChangeKind.Updated )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Deleted, LocalChangeKind.Deleted )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Updated, LocalChangeKind.Updated )]
	public void Merge_TurnsSeveralEventsIntoTheChangeTheyAddUpTo(
		LocalChangeKind? earlier, LocalChangeKind later, LocalChangeKind? expected )
		=> Assert.Equal( expected, LocalChangeBatcher.Merge( earlier, later ) );

	[Fact]
	public void Batcher_HandsOutAPathOnlyOnceItIsQuiet()
	{
		LocalChangeBatcher batcher = new( TimeSpan.FromMilliseconds( 400 ) );
		batcher.Add( "/v/a.txt", LocalChangeKind.Deleted, T0 );
		batcher.Add( "/v/a.txt", LocalChangeKind.Created, T0.AddMilliseconds( 100 ) );
		batcher.Add( "/v/b.txt", LocalChangeKind.Created, T0.AddMilliseconds( 100 ) );
		batcher.Add( "/v/b.txt", LocalChangeKind.Deleted, T0.AddMilliseconds( 200 ) );

		Assert.Empty( batcher.TakeDue( T0.AddMilliseconds( 450 ) ) );
		Assert.Equal( [ new LocalFileChange( "/v/a.txt", LocalChangeKind.Updated ) ], batcher.TakeDue( T0.AddMilliseconds( 700 ) ) );
		Assert.Equal( 0, batcher.PendingCount );
	}

	[Theory]
	[InlineData( "~$part.SLDPRT", true )]
	[InlineData( ".~lock.notes.odt#", true )]
	[InlineData( "draft.tmp", true )]
	[InlineData( "notes.txt~", true )]
	[InlineData( "part.SLDPRT", false )]
	public void LockAndTemporaryFiles_AreIgnored( string name, bool noise )
		=> Assert.Equal( noise, LocalFileWatcher.IsNoise( Path.Combine( "vault", name ) ) );

	[Fact]
	public async Task Watcher_ReportsCreatedUpdatedAndDeletedFiles_InSubfolders()
	{
		using WatcherHarness h = new( autoWatch: false );
		string sub = h.Root.SubDir( "Projects", "Parts" );
		h.Watcher.Watch( h.Root.Path );
		string file = Path.Combine( sub, "bracket.txt" );

		await h.WriteAndWaitAsync( file, "v1" );
		await File.AppendAllTextAsync( file, " v2" );
		await h.WaitForAsync( file, LocalChangeKind.Updated );

		File.Delete( file );
		await h.WaitForAsync( file, LocalChangeKind.Deleted );

		await File.WriteAllTextAsync( Path.Combine( sub, "~$bracket.txt" ), "lock" );
		await h.WriteAndWaitAsync( Path.Combine( sub, "sentinel.txt" ), "ok" );
		Assert.DoesNotContain( h.Seen, c => c.FullPath.EndsWith( "~$bracket.txt" ) );
	}

	[Fact]
	public async Task Watcher_CreatesAMissingFolder_AndReportsFilesWrittenRightAfterTheirFolderIsMade()
	{
		using WatcherHarness h = new();
		Assert.True( Directory.Exists( h.Root.Path ) );
		await h.WriteAndWaitAsync( Path.Combine( h.Root.SubDir( "Projects", "Parts" ), "bracket.txt" ), "v1" );
	}

	[Fact]
	public async Task Watcher_ReportsCreatedRenamedAndDeletedFolders_AndFilesInsideRenamedFolder()
	{
		using WatcherHarness h = new( "watch-dir" );
		string originalDir = h.Root.SubDir( "NewFolder" );
		await h.WaitForAsync( originalDir, LocalChangeKind.Created );
		await h.WriteAndWaitAsync( Path.Combine( originalDir, "part.txt" ), "data" );

		string renamedDir = h.Root.Combine( "RenamedFolder" );
		Directory.Move( originalDir, renamedDir );
		await h.WaitForAsync( originalDir, LocalChangeKind.Deleted );
		await h.WaitForAsync( renamedDir, LocalChangeKind.Created );
		await h.WaitForAsync( Path.Combine( renamedDir, "part.txt" ), LocalChangeKind.Created );

		Directory.Delete( renamedDir, recursive: true );
		await h.WaitForAsync( renamedDir, LocalChangeKind.Deleted );
	}

	[Fact]
	public async Task Watcher_Suspend_PausesOsEventsDuringBulkWrites_AndResumesCleanly()
	{
		using WatcherHarness h = new( "watch-suspend" );
		using( h.Watcher.Suspend() )
		{
			for( int d = 0; d < 10; d++ )
			{
				string dir = h.Root.SubDir( $"Dir_{d}" );
				for( int f = 0; f < 20; f++ )
					await File.WriteAllTextAsync( Path.Combine( dir, $"part_{f}.txt" ), "downloaded" );
			}
			h.Watcher.TriggerFlushForTest();
		}
		Assert.Empty( h.Seen );
		Assert.Equal( 0, h.Overflows );
		string afterResume = h.Root.Combine( "after-resume.txt" );
		await h.WriteAndWaitAsync( afterResume, "live" );
		Assert.All( h.Seen, c => Assert.Equal( afterResume, c.FullPath ) );
	}

	[Fact]
	public async Task Watcher_LargeDeleteBurst_CoalescesIntoBoundedOverflowsAndRecovers()
	{
		using WatcherHarness h = new( "watch-burst" );
		using ManualResetEventSlim trailingOverflow = new( false );
		h.Watcher.Overflowed += () =>
		{
			if( h.Overflows >= 2 )
				trailingOverflow.Set();
		};
		for( int i = 0; i < 5_000; i++ )
			h.Watcher.SimulateChangeForTest( h.Root.Combine( "Bulk", $"f_{i:D5}.sldprt" ), LocalChangeKind.Deleted );
		Assert.Equal( 1, h.Overflows );
		Assert.Empty( h.Seen );

		Assert.True( trailingOverflow.Wait( TestKit.Timeout ), "Expected trailing overflow after burst settled." );
		Assert.Equal( 2, h.Overflows );
		await h.WriteAndWaitAsync( h.Root.Combine( "after-burst.txt" ), "ok" );
	}

	[Fact]
	public async Task Watcher_Suspend_PreservesPreSuspendBufferedEvents_AndEmitsOnResume()
	{
		using WatcherHarness h = new( "watch-preserve" );
		string prePath = h.Root.Combine( "pre-suspend.txt" );
		string duringPath = h.Root.Combine( "during-suspend.txt" );

		h.Watcher.SimulateChangeForTest( prePath, LocalChangeKind.Updated );
		using( h.Watcher.Suspend() )
		{
			h.Watcher.SimulateChangeForTest( duringPath, LocalChangeKind.Created );
			h.Watcher.TriggerFlushForTest();
			Assert.Empty( h.Seen );
		}

		await h.WaitForAsync( prePath, LocalChangeKind.Updated );
		Assert.DoesNotContain( h.Seen, c => string.Equals( c.FullPath, duringPath, PwaPaths.PathComparison ) );
	}

	[Fact]
	public async Task Watcher_Suspend_WaitsForInFlightFlushDispatchToFinishBeforeReturning()
	{
		using TempDir root = new( "watch-flush-race" );
		using LocalFileWatcher watcher = new();
		using ManualResetEventSlim enteredChanged = new( false );
		using ManualResetEventSlim releaseChanged = new( false );
		bool changedFinished = false;

		watcher.Changed += _ =>
		{
			enteredChanged.Set();
			releaseChanged.Wait( TimeSpan.FromSeconds( 5 ) );
			Volatile.Write( ref changedFinished, true );
		};

		watcher.Watch( root.Path );
		try
		{
			watcher.SimulateChangeForTest( root.Combine( "part.sldprt" ), LocalChangeKind.Updated );
			Assert.True( enteredChanged.Wait( TimeSpan.FromSeconds( 5 ) ), "Flush did not invoke Changed within timeout." );

			using ManualResetEventSlim suspendStarting = new( false );
			Task<IDisposable> suspendTask = Task.Run( () =>
			{
				suspendStarting.Set();
				return watcher.Suspend();
			} );
			Assert.True( suspendStarting.Wait( TestKit.Timeout ), "Suspend task did not start within timeout." );
			await Task.Yield();
			Assert.False( suspendTask.IsCompleted );

			releaseChanged.Set();
			using IDisposable guard = await suspendTask.Wait5s();
			Assert.True( Volatile.Read( ref changedFinished ) );
		}
		finally
		{
			releaseChanged.Set();
		}
	}

	[Fact]
	public async Task Watcher_FailedStartCleansUpWatchCts_AndNewSubfolderScanReportsFiles()
	{
		using TempDir root = new( "watch-failed-start" );
		using LocalFileWatcher watcher = new();
		watcher.OnWatcherInitForTest = static () => throw new IOException( "simulated watcher init failure" );

		watcher.Watch( root.Path );
		Assert.False( watcher.HasActiveWatchCtsForTest );

		watcher.OnWatcherInitForTest = null;
		ConcurrentQueue<LocalFileChange> seen = new();
		watcher.Changed += batch => {
			foreach( LocalFileChange change in batch )
				seen.Enqueue( change );
		};
		watcher.Watch( root.Path );
		Assert.True( watcher.HasActiveWatchCtsForTest );

		string nestedDir = root.SubDir( "Nested" );
		string nestedFile = Path.Combine( nestedDir, "scanned.txt" );
		await File.WriteAllTextAsync( nestedFile, "data" );

		bool found = await AsyncHelper.WaitUntil(
			() => seen.Any( c => string.Equals( c.FullPath, nestedFile, PwaPaths.PathComparison ) ),
			pollingMs: 50,
			msTimeout: 5000 );
		Assert.True( found );
	}
}