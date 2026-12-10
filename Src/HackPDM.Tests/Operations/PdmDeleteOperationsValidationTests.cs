namespace HackPDM.Tests.Operations;

public class DeleteOperationsValidationTests
{
	public static TheoryData<string> Operations =>
		[ nameof( OpDelete.PermanentDeleteEntry ), "LogicalDeleteEntries", "LogicalUnDeleteEntries" ];

	private static Task<bool> Invoke( string operation, bool useNull, MockStatusLogger logger ) => operation switch
	{
		nameof( OpDelete.PermanentDeleteEntry ) => OpDelete.PermanentDeleteEntry( useNull ? null : [], logger ),
		"LogicalDeleteEntries" => OpDelete.SetDeletedAsync( useNull ? null : [], true, logger ),
		"LogicalUnDeleteEntries" => OpDelete.SetDeletedAsync( useNull ? null : [], false, logger ),
		_ => throw new ArgumentOutOfRangeException( nameof( operation ), operation, null ),
	};

	[Theory]
	[MemberData( nameof( Operations ) )]
	public async Task NullOrEmptyIds_ReturnsFalseImmediately( string operation )
	{
		MockStatusLogger logger = new();
		Assert.False( await Invoke( operation, true, logger ) );
		Assert.False( await Invoke( operation, false, logger ) );
		Assert.Equal( 0, logger.Count );
	}
}

[Collection( SharedStateCollection.Name )]
public sealed class PdmDeleteOperationsValidationTests
{
	[Fact]
	public async Task PermanentDeleteEntry_WhenServerRefuses_LogsErrorAndReturnsFalse()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "permanent_delete", "AccessError", "Admin rights required." )
			.Default( false ).Host();
		MockStatusLogger logger = new();
		Assert.False( await OpDelete.PermanentDeleteEntry( [ 101, 102 ], logger ) );
		Assert.True( logger.HasMessageContaining( "Admin rights required" ) );
	}

	[Fact]
	public async Task SetDeletedAsync_WhenBatchFails_FallsBackPerEntryAndSetsLastErrorOnlyOnFailures()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", call => call.IntArrayArg( 5 ) is var ids && ( ids.Length > 1 || ids.Contains( 202 ) )
				? JsonRpc.Error( "UserError", "Directory has been deleted." ) : true )
			.Default( false ).Host();
		MockStatusLogger logger = new();
		HpEntry okEntry = new() { id = 201, name = "ok.txt", deleted = true };
		HpEntry badEntry = new() { id = 202, name = "orphaned.txt", deleted = true };

		Assert.False( await OpDelete.SetDeletedAsync( [ okEntry, badEntry ], deleted: false, logger ) );
		Assert.False( okEntry.deleted );
		Assert.Null( okEntry.LastError );
		Assert.True( badEntry.deleted );
		Assert.Contains( "Directory has been deleted", badEntry.LastError );
		Assert.True( logger.HasMessageContaining( "orphaned.txt" ) );
	}

	[Fact]
	public async Task SetDeletedAsync_EntriesWithoutPositiveIds_ReturnsTrueWithoutRpc()
	{
		await using OdooTestHost host = OdooMock.Create()
			.Default( _ => throw new InvalidOperationException( "No RPC expected" ) ).Host();
		bool result = await OpDelete.SetDeletedAsync(
			[ new HpEntry { id = 0, name = "local.txt" }, new HpEntry { id = null, name = "untracked.txt" } ],
			deleted: true, new MockStatusLogger() );
		Assert.True( result );
		Assert.Empty( host.Calls );
	}

	[Fact]
	public async Task SetDeletedAsync_RespectsCancellationTokenDuringBatchFallback()
	{
		using CancellationTokenSource cts = new();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", _ =>
			{
				cts.Cancel();
				return JsonRpc.Error( "UserError", "batch failed" );
			} )
			.Default( false ).Host();
		HpEntry[] entries = [ new HpEntry { id = 1, name = "a.txt" }, new HpEntry { id = 2, name = "b.txt" } ];
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			OpDelete.SetDeletedAsync( entries, deleted: true, token: cts.Token ) );
	}

	[Fact]
	public async Task RestoreDirectoriesDetailedAsync_CallsHpDirectoryRestoreRpc_AndReturnsRestoredDirectoryIds()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 10, 11 } } )
			.On( HpDirectory.ModelName, "get_all_entry_ids", new[] { 101 } )
			.OnRows( HpEntry.ModelName, "search_read", new { id = 101, name = "part.txt", deleted = true } )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		OpContext ctx = new( NullOperationReporter.Instance, static ( _, _ ) => { }, null, null );
		OpRestoreOutcome outcome = await OpDelete.RestoreDirectoriesDetailedAsync( [ 10, 11 ], recursive: true, ctx );

		Assert.Equal( 0, outcome.FailedCount );
		Assert.Equal( [ 10, 11 ], outcome.RestoredDirectoryIds );
		Assert.Equal( [ 101 ], outcome.RestoredEntryIds );
		Assert.Contains( host.Calls, c => c.Is( HpDirectory.ModelName, "restore" ) );
	}

	[Fact]
	public async Task SetDeletedDetailedAsync_DeleteUnmodifiedLocalFiles_RemovesUnmodifiedOnlyAndPreservesModifiedAndCheckedOut()
	{
		byte[] unmodifiedBytes = "vault-clean"u8.ToArray();
		byte[] modifiedRemoteBytes = "vault-original"u8.ToArray();
		byte[] checkedOutBytes = "vault-cm"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", true )
			.On( HpVersion.ModelName, "read", call => call.IntArrayArg( 5 ).Select( vid => vid switch
			{
				501 => OdooRows.Version( 501, "clean.txt", unmodifiedBytes, wcn: @"root\clean.txt" ),
				502 => OdooRows.Version( 502, "dirty.txt", modifiedRemoteBytes, wcn: @"root\dirty.txt" ),
				_ => OdooRows.Version( 503, "mine.txt", checkedOutBytes, wcn: @"root\mine.txt" ),
			} ).ToArray() )
			.Host();

		string cleanPath = host.WriteVaultBytes( "clean.txt", unmodifiedBytes );
		string dirtyPath = host.WriteVaultText( "dirty.txt", "locally-edited" );
		string cmPath = host.WriteVaultBytes( "mine.txt", checkedOutBytes );

		HpEntry[] entries =
		[
			new HpEntry { id = 1, name = "clean.txt", latest_version_id = 501, windows_complete_name = @"root\clean.txt" },
			new HpEntry { id = 2, name = "dirty.txt", latest_version_id = 502, windows_complete_name = @"root\dirty.txt" },
			new HpEntry { id = 3, name = "mine.txt", latest_version_id = 503, windows_complete_name = @"root\mine.txt", checkout_user = 10 },
		];

		OpDeleteOutcome outcome = await OpDelete.SetDeletedDetailedAsync(
			entries, deleted: true, deleteUnmodifiedLocalFiles: true );

		Assert.Equal( 0, outcome.FailedCount );
		Assert.Equal( 1, outcome.DeletedLocalFileCount );
		Assert.False( File.Exists( cleanPath ) );
		Assert.True( File.Exists( dirtyPath ) );
		Assert.True( File.Exists( cmPath ) );
	}
}
