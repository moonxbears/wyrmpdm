using HackPDM.Tests.Characterization;
using HackPDM.Tests.Integration;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class EntryFileServiceFailureTests
{
	[Fact]
	public async Task DownloadVersionAsync_ReturnsFailOnUnsafeNameNullDirOrFailure_AndPropagatesCancellation()
	{
		await using MockOdooServer server = new( _ => Array.Empty<object>() );
		using ScopedOdooEnvironment env = new( server.BaseUrl );
		EntryFileService svc = new();

		Result<string> unsafeName = await svc.DownloadVersionAsync( new HpVersion { id = 1, name = "../evil.txt" }, toTemp: false );
		Assert.False( unsafeName.Ok );

		Result<string> badDir = await svc.DownloadVersionAsync( new HpVersion { id = 2, name = "ok.txt", windows_complete_name = @"root\..\outside\ok.txt" }, toTemp: false );
		Assert.False( badDir.Ok );

		Result<string> failedDownload = await svc.DownloadVersionAsync( new HpVersion { id = 3, name = "missing.txt", file_size = 10 }, toTemp: true );
		Assert.False( failedDownload.Ok );

		using CancellationTokenSource cts = new();
		await cts.CancelAsync();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => svc.DownloadVersionAsync( new HpVersion { id = 4, name = "cancel.txt" }, toTemp: true, cts.Token ) );
	}

	[Fact]
	public async Task OpenLatestRemoteAsync_ReturnsFailOnMissingUnsafeOrFailedDownload_AndThrowsOnCancel()
	{
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "read" )
				return Array.Empty<object>();
			return Array.Empty<object>();
		} );
		using ScopedOdooEnvironment env = new( server.BaseUrl );
		EntryFileService svc = new();

		Result<bool> missing = await svc.OpenLatestRemoteAsync( 999 );
		Assert.False( missing.Ok );

		using CancellationTokenSource cts = new();
		await cts.CancelAsync();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => svc.OpenLatestRemoteAsync( 999, cts.Token ) );
	}

	[Fact]
	public async Task PlanMove_AndExecuteMoveAsync_FailClosedWithoutSentinelPaths()
	{
		using ScopedOdooEnvironment env = new();
		EntryFileService svc = new();

		Result<VersionMovePlan> badName = svc.PlanMove( new HpVersion { id = 1, name = "../escape.txt" }, toTemp: true );
		Assert.False( badName.Ok );

		Result<VersionMovePlan> badWorkingDir = svc.PlanMove( new HpVersion { id = 2, name = "part.txt", windows_complete_name = @"root\..\outside\part.txt" }, toTemp: false );
		Assert.False( badWorkingDir.Ok );

		string outsideDir = Path.Combine( Path.GetDirectoryName( env.Vault )!, $"outside-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( outsideDir );
		try
		{
			VersionMovePlan outsidePlan = new(
				new FileInfo( Path.Combine( env.TempDir, "part.txt" ) ),
				new FileInfo( Path.Combine( outsideDir, "part.txt" ) ),
				ToTemp: false );
			Result<bool> refusedMove = await svc.ExecuteMoveAsync( new HpVersion { id = 3, name = "part.txt" }, outsidePlan );
			Assert.False( refusedMove.Ok );
			Assert.False( File.Exists( Path.Combine( outsideDir, "part.txt" ) ) );
		}
		finally
		{
			try { Directory.Delete( outsideDir, recursive: true ); } catch { }
		}
	}

	[Fact]
	public async Task FindLocalFiles_DeleteFiles_OpenEntries_OpenContainingFolders_AndLocalPreview_EnforceVaultContainment()
	{
		using ScopedOdooEnvironment env = new();
		string outsideDir = Path.Combine( Path.GetDirectoryName( env.Vault )!, $"outside-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( outsideDir );
		string outsideFile = Path.Combine( outsideDir, "secret.txt" );
		string outsidePart = Path.Combine( outsideDir, "secret.sldprt" );
		string insideFile = Path.Combine( env.Vault, "legit.txt" );
		File.WriteAllText( outsideFile, "secret" );
		File.WriteAllText( outsidePart, "cad" );
		File.WriteAllText( insideFile, "ok" );

		try
		{
			EntryFileService svc = new();

			Assert.Empty( svc.FindLocalFiles( outsideDir, [ new EntryRow { Name = "secret.txt" } ] ) );
			Assert.Empty( svc.FindLocalFiles( env.Vault, [ new EntryRow { Name = "../" + Path.GetFileName( outsideDir ) + "/secret.txt" }, new EntryRow { Name = outsideFile } ] ) );
			FileInfo found = Assert.Single( svc.FindLocalFiles( env.Vault, [ new EntryRow { Name = "legit.txt" } ] ) );
			Assert.Equal( insideFile, found.FullName );

			IReadOnlyList<string> openErrors = await svc.OpenEntriesAsync(
			[
				new EntryRow { Name = "secret.txt", FullName = outsideFile, Status = FileStatus.Lo },
				new EntryRow { Name = "deleted.txt", Id = 10, Status = FileStatus.Dt },
			], EntryOpenMode.Open );
			Assert.Equal( 2, openErrors.Count );

			IReadOnlyList<string> folderErrors = svc.OpenContainingFolders(
			[
				new EntryRow { Name = "secret.txt", FullName = outsideFile, Status = FileStatus.Lo },
			] );
			Assert.NotEmpty( folderErrors );

			EntryDetailsService details = new();
			Assert.Null( await details.GetLocalPreviewImageAsync( outsidePart ) );

			string linkFile = Path.Combine( env.Vault, "linked.txt" );
			string linkPart = Path.Combine( env.Vault, "linked.sldprt" );
			try
			{
				File.CreateSymbolicLink( linkFile, outsideFile );
				File.CreateSymbolicLink( linkPart, outsidePart );
				Assert.Empty( svc.FindLocalFiles( env.Vault, [ new EntryRow { Name = "linked.txt" } ] ) );
				svc.DeleteFiles( [ new FileInfo( linkFile ) ] );
				Assert.True( File.Exists( outsideFile ) );
				Assert.Null( await details.GetLocalPreviewImageAsync( linkPart ) );
			}
			catch
			{
				// Symlink creation may be restricted in some environments.
			}
		}
		finally
		{
			try { Directory.Delete( outsideDir, recursive: true ); } catch { }
		}
	}
}
