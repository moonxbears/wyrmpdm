using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Pipelines;

namespace HackPDM.Tests.Client;

public sealed class PresentationAuditHardeningTests
{
	private sealed class ThrowingOnExecutedInterceptor(
		string interceptorId,
		int priority,
		List<string> trace,
		bool throwInExecuting = false,
		bool throwInExecuted = false ) : ICommandInterceptor
	{
		private readonly List<string> _trace = trace;
		private readonly bool _throwInExecuting = throwInExecuting;
		private readonly bool _throwInExecuted = throwInExecuted;

		public string InterceptorId { get; } = interceptorId;
		public int Priority { get; } = priority;

		public ValueTask<bool> OnExecutingAsync( string commandId, object? parameter, CancellationToken ct )
		{
			_ = commandId;
			_ = parameter;
			_ = ct;
			this._trace.Add( $"before:{this.InterceptorId}" );
			if( this._throwInExecuting ) {
				throw new InvalidOperationException( $"executing-boom:{this.InterceptorId}" );
			}
			return ValueTask.FromResult( true );
		}

		public ValueTask OnExecutedAsync( string commandId, object? parameter, Exception? error, CancellationToken ct )
		{
			_ = commandId;
			_ = parameter;
			_ = ct;
			this._trace.Add( $"after:{this.InterceptorId}:{( error is null ? "ok" : error.GetType().Name )}" );
			if( this._throwInExecuted ) {
				throw new ArgumentException( $"executed-boom:{this.InterceptorId}" );
			}
			return ValueTask.CompletedTask;
		}
	}

	[Fact]
	public async Task FileManagerState_ConcurrentStaleResetTreeAndWatcher_PreservesConsistency()
	{
		FileManagerState state = new();
		FolderTreeSnapshot snapshot = FolderTreeSnapshot.FromDirectoryNode(
			TestKit.Dir( "root", 1, existsLocally: true, TestKit.Dir( "Sub", 2, existsLocally: true ) ) );
		EntryListResult sampleEntries = new( [ new EntryRow { Name = "part.sldprt" } ], 1, 0, 1 );
		IReadOnlyList<LocalFileChange> watcherChanges =
		[
			new LocalFileChange( Path.Combine( "vault", "Sub" ), LocalChangeKind.Deleted, IsDirectory: false ),
			new LocalFileChange( Path.Combine( "vault", "Sub", "part.sldprt" ), LocalChangeKind.Updated, IsDirectory: false ),
		];

		const int WorkerCount = 4;
		using Barrier startBarrier = new( WorkerCount );
		List<Exception> errors = [];
		Lock errorsGate = new();

		Task RunWorker( Action body )
			=> Task.Run( () => {
				try {
					startBarrier.SignalAndWait();
					for( int i = 0; i < 200; i++ ) {
						body();
					}
				} catch( Exception ex ) {
					lock( errorsGate ) {
						errors.Add( ex );
					}
				}
			} );

		Task[] workers =
		[
			RunWorker( () => {
				state.SnapshotRefreshed( snapshot );
				state.SelectedPath = @"root\Sub";
				_ = state.AddExpandedPath( @"root\Sub" );
				_ = state.SnapshotExpandedPaths();
			} ),
			RunWorker( () => {
				state.RememberEntries( @"root\Sub", includeDeleted: false, sampleEntries );
				_ = state.TryGetEntries( @"root\Sub", includeDeleted: false, out _ );
			} ),
			RunWorker( () => state.LocalFilesChanged( watcherChanges, static _ => false ) ),
			RunWorker( () => {
				state.MarkStale( FileManagerRefresh.Entries );
				state.Reset();
			} ),
		];

		await Task.WhenAll( workers );
		Assert.Empty( errors );
	}

	[Theory]
	[InlineData( double.NaN )]
	[InlineData( double.PositiveInfinity )]
	[InlineData( double.NegativeInfinity )]
	[InlineData( 0.0 )]
	[InlineData( -1.5 )]
	public void WindowPresetRules_InvalidScale_ThrowsArgumentOutOfRangeException( double badScale )
	{
		Assert.Throws<ArgumentOutOfRangeException>( () => WindowPresetRules.DipToPhysical( 100, badScale ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => WindowPresetRules.PhysicalToDip( 100, badScale ) );
	}

	[Theory]
	[InlineData( 0L )]
	[InlineData( -1000L )]
	public void TransferProgressModel_NonPositiveFrequency_ThrowsArgumentOutOfRangeException( long badFrequency )
	{
		Assert.Throws<ArgumentOutOfRangeException>( () => new TransferProgressModel( timestampFrequency: badFrequency ) );
	}

	[Fact]
	public async Task CommandRegistry_OnExecutedIsolation_RunsAllCleanupHooksAndPreservesFailure()
	{
		CommandRegistry registry = new();
		registry.Add( new CommandDescriptor(
			"test.cmd",
			"Test",
			static _ => true,
			static ( _, _ ) => Task.CompletedTask ) );

		List<string> trace = [];
		registry.AddInterceptor( "test.*", new ThrowingOnExecutedInterceptor( "outer", 1, trace ) );
		registry.AddInterceptor( "test.*", new ThrowingOnExecutedInterceptor( "inner", 2, trace, throwInExecuted: true ) );

		ArgumentException singleCleanup = await Assert.ThrowsAsync<ArgumentException>( () => registry.ExecuteAsync( "test.cmd" ) );
		Assert.Contains( "executed-boom:inner", singleCleanup.Message );
		Assert.Equal( [ "before:outer", "before:inner", "after:inner:ok", "after:outer:ok" ], trace );

		// When OnExecutingAsync of inner throws, outer still runs OnExecutedAsync with the error.
		trace.Clear();
		registry.RemoveInterceptor( "inner" );
		registry.AddInterceptor( "test.*", new ThrowingOnExecutedInterceptor( "inner", 2, trace, throwInExecuting: true ) );
		InvalidOperationException executingErr = await Assert.ThrowsAsync<InvalidOperationException>( () => registry.ExecuteAsync( "test.cmd" ) );
		Assert.Contains( "executing-boom:inner", executingErr.Message );
		Assert.Equal( [ "before:outer", "before:inner", "after:outer:InvalidOperationException" ], trace );

		// When command fails AND cleanup throws, AggregateException retains both exceptions.
		trace.Clear();
		registry.RemoveInterceptor( "inner" );
		registry.AddInterceptor( "test.*", new ThrowingOnExecutedInterceptor( "inner", 2, trace, throwInExecuted: true ) );
		registry.Replace( "test.cmd", new CommandDescriptor(
			"test.cmd",
			"Failing",
			static _ => true,
			static ( _, _ ) => Task.FromException( new InvalidOperationException( "cmd-boom" ) ) ) );

		AggregateException agg = await Assert.ThrowsAsync<AggregateException>( () => registry.ExecuteAsync( "test.cmd" ) );
		Assert.Equal( 2, agg.InnerExceptions.Count );
		Assert.IsType<InvalidOperationException>( agg.InnerExceptions[ 0 ] );
		Assert.IsType<ArgumentException>( agg.InnerExceptions[ 1 ] );
		Assert.Equal( [ "before:outer", "before:inner", "after:inner:InvalidOperationException", "after:outer:InvalidOperationException" ], trace );
	}

	[Fact]
	public async Task AppSettingsBackend_ReloadAsyncAndDisposal_AreIdempotentAndSafe()
	{
		using TempDir temp = new( "audit-settings" );
		string settingsPath = temp.Combine( "settings.json" );
		AppSettingsBackend backend = new(
			settingsPath,
			static () => true,
			static () => true,
			static ( action, _ ) => {
				action();
				return Task.CompletedTask;
			},
			debounceMs: 5_000 );

		await backend.PreloadAsync();
		AppUiConfig initial = new();
		initial.WorkspaceLayout.FoldersPaneWidth = 312;
		backend.SaveUiConfig( initial );

		Assert.True( await backend.ReloadAsync() );
		Assert.Equal( 312, backend.GlobalData.WorkspaceLayout.FoldersPaneWidth );

		backend.QueueSaveUiConfig( new AppUiConfig() );
		await backend.DisposeAsync();
		await backend.DisposeAsync();
		backend.Dispose();
		await Assert.ThrowsAsync<ObjectDisposedException>( () => backend.ReloadAsync() );
	}

	[Fact]
	public async Task AppSettingsBackend_ConcurrentCallersAndQueuedSaveDuringDispose_DoNotThrowObjectDisposed()
	{
		using TempDir temp = new( "audit-settings-dispose-race" );
		string settingsPath = temp.Combine( "settings.json" );
		using ManualResetEventSlim uiDispatchEntered = new( false );
		using ManualResetEventSlim releaseUiDispatch = new( false );

		AppSettingsBackend gatedBackend = new(
			settingsPath,
			static () => true,
			static () => false,
			( action, _ ) => Task.Run( () => {
				uiDispatchEntered.Set();
				releaseUiDispatch.Wait( TimeSpan.FromSeconds( 5 ) );
				action();
			} ),
			debounceMs: 10 );

		gatedBackend.QueueSaveUiConfig( new AppUiConfig() );
		Assert.True( uiDispatchEntered.Wait( TestKit.Timeout ) );
		gatedBackend.Dispose();
		releaseUiDispatch.Set();
		await gatedBackend.DisposeAsync().AsTask().Wait5s();

		for( int round = 0; round < 20; round++ ) {
			AppSettingsBackend backend = new(
				settingsPath,
				static () => true,
				static () => true,
				static ( action, _ ) => {
					action();
					return Task.CompletedTask;
				},
				debounceMs: 5 );

			using Barrier start = new( 5 );
			List<Exception> unexpected = [];
			Lock gate = new();

			void RecordIfUnexpected( Exception ex )
			{
				if( ex is OperationCanceledException ) {
					return;
				}
				if( ex is ObjectDisposedException ode && string.Equals( ode.ObjectName, typeof( AppSettingsBackend ).FullName, StringComparison.Ordinal ) ) {
					return;
				}
				lock( gate ) {
					unexpected.Add( ex );
				}
			}

			Task[] tasks =
			[
				Task.Run( () => {
					start.SignalAndWait();
					try {
						backend.StartPreload();
						_ = backend.Reload();
					} catch( Exception ex ) {
						RecordIfUnexpected( ex );
					}
				} ),
				Task.Run( async () => {
					start.SignalAndWait();
					try {
						_ = await backend.ReloadAsync().ConfigureAwait( false );
					} catch( Exception ex ) {
						RecordIfUnexpected( ex );
					}
				} ),
				Task.Run( async () => {
					start.SignalAndWait();
					try {
						AppUiConfig cfg = new();
						cfg.WorkspaceLayout.FoldersPaneWidth = 300 + round;
						backend.SaveUiConfig( cfg );
						await backend.FlushUiConfigAsync( cfg ).ConfigureAwait( false );
					} catch( Exception ex ) {
						RecordIfUnexpected( ex );
					}
				} ),
				Task.Run( async () => {
					start.SignalAndWait();
					try {
						AppUiConfig cfg = new();
						backend.QueueSaveUiConfig( cfg );
						await backend.BeginFlushFromUiThread( cfg ).ConfigureAwait( false );
					} catch( Exception ex ) {
						RecordIfUnexpected( ex );
					}
				} ),
				Task.Run( () => {
					start.SignalAndWait();
					backend.Dispose();
				} ),
			];

			await Task.WhenAll( tasks ).Wait5s();
			await backend.DisposeAsync().AsTask().Wait5s();
			Assert.Empty( unexpected );
		}
	}

	[Fact]
	public void HackSettingsRules_DoesNotSwallowUnexpectedProbeExceptions()
	{
		PathLinkProbe throwingProbe = new(
			static _ => true,
			static _ => throw new InvalidOperationException( "unexpected-bug" ) );

		string root = Path.GetPathRoot( Environment.CurrentDirectory ) ?? "/";
		string candidate = Path.Combine( root, "vault", "sub" );
		Assert.Throws<InvalidOperationException>( () => HackSettingsRules.NormalizeDirectoryPath( candidate, throwingProbe ) );
	}

	[Fact]
	public void SearchQueryContributionContext_HasNoUntypedExtraParameters_AndEntrySelectionRulesWorksTyped()
	{
		Assert.Null( typeof( SearchQueryContributionContext ).GetProperty( "ExtraParameters" ) );

		EntryRow a = new() { Name = "A.sldprt" };
		EntryRow b = new() { Name = "B.sldprt" };
		EntryRow c = new() { Name = "C.sldprt" };
		(List<EntryRow> target, int anchor) = EntrySelectionRules.ComputeExtendedSelection(
			[ a, b, c ],
			[ a ],
			anchorIndex: 0,
			clickedIndex: 2,
			clickedItem: c,
			ctrl: false,
			shift: true );
		Assert.Equal( 0, anchor );
		Assert.Equal( [ a, b, c ], target );
		Assert.True( EntrySelectionRules.SelectionMatches( [ c, a, b ], target ) );
	}
}