using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Tries to break the vault through the client's own code as two regular (non-admin) users,
/// Alice and Bob, each with their own working folder.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class AttackTests( ITestOutputHelper output ) : LiveVaultTests( "atk", "AT" ), IAsyncLifetime
{
	private const string Password = "hackpdm-attack-pw";
	private string _alice = "", _bob = "";
	private int _aliceId;

	private string AliceVault => _temp.Combine( "alice" );
	private string BobVault => _temp.Combine( "bob" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured )
			return;
		UseTestServer( null );
		await LoginAndInitializeAsync();
		string tag = Guid.NewGuid().ToString( "N" )[ ..8 ];
		(_alice, _aliceId) = await CreateUserAsync( $"atk-alice-{tag}", Password );
		(_bob, _) = await CreateUserAsync( $"atk-bob-{tag}", Password );
		await AsAliceAsync();
	}

	public async Task DisposeAsync()
	{
		output.WriteLine( _reporter.Dump() );
		if( OdooTestServer.IsConfigured ) {
			await AsAdminAsync();
			await DeleteFolderEntriesAsync();
		}
		RestoreAndDispose();
	}

	private static async Task LoginAsync( string login, string password, string vault )
	{
		OdooDefaults.Instance.OdooUser = login;
		OdooDefaults.Instance.OdooPass = password;
		OdooDefaults.Instance.OdooId = await OdooTestServer.LoginAsync();
		UseVault( vault );
	}

	private Task AsAliceAsync() => LoginAsync( _alice, Password, AliceVault );
	private Task AsBobAsync() => LoginAsync( _bob, Password, BobVault );
	private Task AsAdminAsync() => LoginAsync( OdooTestServer.User, OdooTestServer.Password, AliceVault );

	private async Task<int> SharedFileAsync( string name, string contents )
	{
		await this.AsAliceAsync();
		_ = await this.ExecuteCommitPathsAsync( [ this.WriteVaultFile( this.AliceVault, name, contents ) ] );
		int id = await this.RequireEntryIdAsync( name );
		await this.AsBobAsync();
		_ = await this.ExecuteGetLatestIdsAsync( [ id ] );
		Assert.Equal( contents, File.ReadAllText( this.LocalPath( this.BobVault, name ) ) );
		return id;
	}

	private async Task<int> AliceUpdatesToV2Async( string name )
	{
		int id = await this.SharedFileAsync( name, "v1\n" );
		await this.AsAliceAsync();
		_ = await this.ExecuteCheckoutIdsAsync( [ id ] );
		_ = await this.ExecuteCommitPathsAsync( [ this.WriteVaultFile( this.AliceVault, name, "v2\n" ) ] );
		return id;
	}

	private async Task AssertCommitAroundRefusedAsync(
		string path, bool existing, string expectedError, string name, string? failMessage = null )
	{
		HpPDMCommit commit = new() { node_by = OdooDefaults.Instance.MyNode?.id };
		await commit.CreateCommitAsync();
		Assert.True( await OpCommit.CommitRecordInternalAsync(
			Hack( path ), commit, inOdoo: existing, log: null, onRecordStaged: null, onBytesUploaded: null,
			directoryCache: null, remoteEntryCache: null, clearOnFailure: true, token: default ) );
		var (committed, error) = await commit.ServerCommit();
		Assert.False( committed, failMessage );
		Assert.Contains( expectedError, error );
		Assert.Equal( 1, await VersionCountAsync( name ) );
	}

	[OdooFact]
	public async Task Bob_CannotTake_Release_Delete_OrCommit_AFileAliceHasCheckedOut()
	{
		int id = await SharedFileAsync( "held.txt", "alice v1\n" );
		await this.AsAliceAsync();
		_ = await this.ExecuteCheckoutIdsAsync( [ id ] );
		Assert.Equal( this._aliceId, await this.HolderAsync( "held.txt" ) );

		await this.AsBobAsync();
		this._reporter.Clear();
		_ = await this.ExecuteCheckoutIdsAsync( [ id ] );
		Assert.Contains( this._reporter.Errors, e => e.Contains( "Cannot check out held.txt: it is checked out to" ) );
		_ = await this.ExecuteUnCheckoutIdsAsync( [ id ] );
		Assert.Contains( this._reporter.Errors, e => e.Contains( "Cannot undo the check out of held.txt" ) );
		_ = await this.ExecuteLogicalDeleteIdsAsync( [ id ] );
		Assert.Contains( this._reporter.Errors, e => e.Contains( "Could not mark held.txt deleted" ) );
		Assert.Equal( this._aliceId, await this.HolderAsync( "held.txt" ) );
		Assert.Equal( false, ( await this.RequireEntryAsync( "held.txt" ) )[ "deleted" ] );

		string bobs = this.WriteVaultFile( this.BobVault, "held.txt", "bob's change\n" );
		_ = await this.ExecuteCommitPathsAsync( [ bobs ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );
		await AssertCommitAroundRefusedAsync( bobs, existing: true, "checked out to another user", "held.txt" );
		Assert.Equal( _aliceId, await HolderAsync( "held.txt" ) );
	}

	[OdooFact]
	public async Task Bob_CannotCommit_AFileNobodyHasCheckedOut_EvenAroundTheClient()
	{
		await SharedFileAsync( "free.txt", "v1\n" );
		await AsBobAsync();
		string bobs = WriteVaultFile( BobVault, "free.txt", "bob's unreviewed change\n" );

		this._reporter.Clear();
		_ = await this.ExecuteCommitPathsAsync( [ bobs ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );
		await AssertCommitAroundRefusedAsync(
			bobs, existing: true, "not checked out", "free.txt",
			"the server accepted a new version of a file nobody checked out" );
	}

	[OdooFact]
	public async Task NewFile_WithAnExistingName_CannotReplaceTheVaultFile()
	{
		await SharedFileAsync( "dup.txt", "alice's\n" );
		await AsBobAsync();
		string dup = WriteVaultFile( BobVault, "dup.txt", "bob's own file of the same name\n" );
		await AssertCommitAroundRefusedAsync( dup, existing: false, "already exists", "dup.txt" );
	}

	[OdooFact]
	public async Task GetLatest_KeepsUncommittedChanges_ToACheckedOutFile()
	{
		int id = await SharedFileAsync( "work.txt", "v1\n" );
		await this.AsAliceAsync();
		_ = await this.ExecuteCheckoutIdsAsync( [ id ] );
		string mine = this.WriteVaultFile( this.AliceVault, "work.txt", "two hours of work\n" );
		_ = await this.ExecuteGetLatestIdsAsync( [ id ] );
		Assert.Equal( "two hours of work\n", File.ReadAllText( mine ) );
	}

	[OdooFact]
	public async Task GetLatest_KeepsLocalChanges_ToAFileThatIsNotCheckedOut()
	{
		int id = await this.SharedFileAsync( "draft.txt", "v1\n" );
		await this.AsBobAsync();
		string bobs = this.WriteVaultFile( this.BobVault, "draft.txt", "bob edited without checking out\n" );
		_ = await this.ExecuteGetLatestIdsAsync( [ id ] );
		Assert.Equal( "bob edited without checking out\n", File.ReadAllText( bobs ) );
		Assert.Contains( this._reporter.Lines, l => l.Contains( "draft.txt" ) && l.Contains( "local changes" ) );
	}

	[OdooFact]
	public async Task GetLatest_UpdatesAnOlderUnchangedCopy()
	{
		int id = await this.AliceUpdatesToV2Async( "older.txt" );
		Assert.Equal( 2, await this.VersionCountAsync( "older.txt" ) );

		await this.AsBobAsync();
		string bobs = this.LocalPath( this.BobVault, "older.txt" );
		Assert.True( new FileInfo( bobs ).IsReadOnly );
		this._reporter.Clear();
		_ = await this.ExecuteGetLatestIdsAsync( [ id ] );
		this.AssertNoErrors();
		Assert.Equal( "v2\n", File.ReadAllText( bobs ) );
		Assert.True( new FileInfo( bobs ).IsReadOnly );
	}

	[OdooFact]
	public async Task Checkout_ThenGetLatest_OfAStaleCopy_UpdatesIt()
	{
		int id = await this.AliceUpdatesToV2Async( "stale.txt" );
		await this.AsBobAsync();
		_ = await this.ExecuteCheckoutIdsAsync( [ id ] );
		_ = await this.ExecuteGetLatestIdsAsync( [ id ] );
		Assert.Equal( "v2\n", File.ReadAllText( this.LocalPath( this.BobVault, "stale.txt" ) ) );
	}

	[OdooTheory]
	[InlineData( "CON.txt" )]
	[InlineData( "colon:name.txt" )]
	[InlineData( "question?.txt" )]
	[InlineData( "trailing dot." )]
	public async Task Commit_OfANameWindowsCannotHold_IsRefused_AndLeavesNothing( string name )
	{
		if( OperatingSystem.IsWindows() )
			return;
		await AsBobAsync();
		string good = WriteVaultFile( BobVault, "good.txt", "fine\n" );
		string bad = WriteVaultFile( BobVault, name, "bad name\n" );

		this._reporter.Clear();
		_ = await this.ExecuteCommitPathsAsync( [ good, bad ] );
		Assert.Null( await EntryAsync( name ) );
		if( _reporter.Lines.Any( l => l.StartsWith( "SKIP" ) && l.Contains( name ) ) )
			return;
		Assert.Contains( _reporter.Lines, l => l.StartsWith( "ERROR" ) );
		Assert.DoesNotContain( _reporter.Notices, n => n.Message.EndsWith( "Completed!" ) );
		Assert.Null( await EntryAsync( "good.txt" ) );
	}

	[OdooFact]
	public async Task Commit_OfTwoFilesDifferingOnlyInCase_IsRefused()
	{
		if( OperatingSystem.IsWindows() )
			return;
		await AsBobAsync();
		string upper = WriteVaultFile( BobVault, "Case.txt", "upper\n" );
		string lower = WriteVaultFile( BobVault, "case.txt", "lower\n" );

		this._reporter.Clear();
		_ = await this.ExecuteCommitPathsAsync( [ upper, lower ] );
		Assert.Contains( _reporter.Lines, l => l.StartsWith( "ERROR" ) );
		Assert.Null( await EntryAsync( "Case.txt" ) );
		Assert.Null( await EntryAsync( "case.txt" ) );
	}

	[OdooFact]
	public async Task Commit_OfAFileDeletedAfterItWasPicked_FailsCleanly()
	{
		await this.AsBobAsync();
		string gone = this.WriteVaultFile( this.BobVault, "vanishing.txt", "here a moment\n" );
		File.Delete( gone );

		this._reporter.Clear();
		PdmResult<CommitOutcomeDto> res = await this.ExecuteCommitPathsAsync( [ gone ] );
		Assert.Null( await this.EntryAsync( "vanishing.txt" ) );
		Assert.Equal( 0, res.Value?.CommittedCount ?? 0 );
	}

	[OdooFact]
	public async Task PermanentDelete_ByAUser_IsRefused_AndLeavesTheFileWhole()
	{
		int id = await this.SharedFileAsync( "keep.txt", "keep me\n" );
		await this.AsBobAsync();
		this._reporter.Clear();
		Assert.False( ( await this.ExecutePermanentDeleteIdsAsync( [ id ] ) ).IsSuccess );

		await this.AsAdminAsync();
		Assert.Equal( 1, await this.VersionCountAsync( "keep.txt" ) );

		string again = this._temp.Combine( "check" );
		HackDefaults.Instance.PwaPathAbsolute = again;
		_ = await this.ExecuteGetLatestIdsAsync( [ id ] );
		Assert.Equal( "keep me\n", File.ReadAllText( this.LocalPath( again, "keep.txt" ) ) );
	}
}