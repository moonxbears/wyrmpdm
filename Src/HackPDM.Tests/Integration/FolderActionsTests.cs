using HackPDM.Tests.Core;

using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Directory-tree actions (commit folder, get latest with/without sub-folders, check out,
/// undo check out, delete, restore) and single-assembly undo checkout on KitBot samples.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class FolderActionsTests( ITestOutputHelper output ) : LiveVaultTests( "tree-act", "TR" ), IAsyncLifetime
{
	private const string TopAssembly = SwSamples.ScrewAndNutsAssembly;
	private const string SubAssembly = SwSamples.ShaftAssembly;
	private static readonly string[] TopParts = SwSamples.ScrewAndNutsParts;
	private static readonly string[] SubParts = SwSamples.ShaftParts;
	private static string[] TopFiles => [ TopAssembly, .. TopParts ];
	private static string[] SubFiles => [ SubAssembly, .. SubParts ];

	private string Vault => _temp.Combine( "pwa" );
	private string Top => LocalPath( Vault );
	private string Sub => Path.Combine( Top, "Sub" );
	private string Outside => _temp.Combine( "outside" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured || !SwSamples.HasKitBot )
			return;
		Directory.CreateDirectory( Sub );
		Directory.CreateDirectory( Path.Combine( Outside, "Sub" ) );
		UseTestServer( Vault );
		await LoginAndInitializeAsync();
	}

	public async Task DisposeAsync()
	{
		output.WriteLine( _steps.ToString() );
		if( OdooTestServer.IsConfigured && SwSamples.HasKitBot )
			await DeleteFolderEntriesAsync();
		RestoreAndDispose();
	}

	private Task ExpectAsync( bool inSub, IEnumerable<string> names, FileStatus expected )
		=> AssertEntryStatusesAsync( inSub ? "Sub" : null, names, expected );
	private async Task ExpectAsync( FileStatus top, FileStatus sub )
	{
		await ExpectAsync( false, TopFiles, top );
		await ExpectAsync( true, SubFiles, sub );
	}

	private async Task OnFolderAsync( bool withSubdirectories, Func<IReadOnlyList<int>, Task> action )
	{
		int top = await DirectoryIdAsync( this._folder ) ?? throw new Xunit.Sdk.XunitException( "no folder on the server" );
		PdmResult<IReadOnlyList<int>> idsRes = await this._reads.GetDirectoryEntryIdsAsync(
			new DirectoryEntryIdsQuery( top, Recursive: withSubdirectories ) );
		Assert.True( idsRes.IsSuccess, idsRes.Error?.Message );
		IReadOnlyList<int> ids = idsRes.Value ?? [];
		this.Note( $"folder {this._folder}{( withSubdirectories ? " and its sub-folders" : " only" )}: {ids.Count} entries" );
		this._reporter.Logs.Clear();
		await action( ids );
		this.AssertNoErrors();
	}

	[OdooFact]
	public async Task TreeActions_ApplyToTheFolder_AndItsSubFolders()
	{
		if( !SwSamples.HasKitBot )
			return;

		Step( "1. commit folder on top, then on Sub" );
		CopyKitBot( Top, TopFiles );
		CopyKitBot( Sub, SubFiles );
		PdmResult<CommitPlanDto> topPlan = await this._service.PlanCommitAsync(
			new PlanCommitRequest( LocalPaths: [ this.Top ] ) );
		Assert.True( topPlan.IsSuccess, topPlan.Error?.Message );
		Assert.Equal( TopFiles.Order(), topPlan.Value!.LocalPaths.Select( Path.GetFileName ).Order() );
		_ = await this.ExecuteCommitPathsAsync( [ this.Top ], skipBrokenDependencies: true );
		this.AssertNoErrors();
		await this.ExpectAsync( FileStatus.Ok, FileStatus.Lo );

		_ = await this.ExecuteCommitPathsAsync( [ this.Sub ], skipBrokenDependencies: true );
		this.AssertNoErrors();
		await this.ExpectAsync( true, SubFiles, FileStatus.Ok );

		this.Step( "2. local files gone; get latest top-only, then recursive" );
		MoveAll( this.Top, this.Outside, TopFiles );
		MoveAll( this.Sub, Path.Combine( this.Outside, "Sub" ), SubFiles );
		await this.ExpectAsync( FileStatus.Ro, FileStatus.Ro );
		await this.OnFolderAsync( withSubdirectories: false, ids => this.ExecuteGetLatestIdsAsync( ids ) );
		await this.ExpectAsync( FileStatus.Ok, FileStatus.Ro );
		await this.OnFolderAsync( withSubdirectories: true, ids => this.ExecuteGetLatestIdsAsync( ids ) );
		await this.ExpectAsync( FileStatus.Ok, FileStatus.Ok );

		this.Step( "3. check out the folder tree" );
		await this.OnFolderAsync( withSubdirectories: true, ids => this.ExecuteCheckoutIdsAsync( ids, downloadLatestFirst: true ) );
		await this.ExpectAsync( FileStatus.Cm, FileStatus.Cm );
		Assert.False( new FileInfo( Path.Combine( this.Sub, SubAssembly ) ).IsReadOnly, "checked out files are writable" );

		this.Step( "4. undo the check out of the folder tree" );
		await this.OnFolderAsync( withSubdirectories: true, ids => this.ExecuteUnCheckoutIdsAsync( ids ) );
		await this.ExpectAsync( FileStatus.Ok, FileStatus.Ok );
		Assert.True( new FileInfo( Path.Combine( this.Sub, SubAssembly ) ).IsReadOnly, "released files are read-only again" );

		this.Step( "5. undo check out of one selected assembly (with a local change)" );
		int topAsm = ( await this.EntryIdAsync( TopAssembly ) )!.Value;
		this._reporter.Logs.Clear();
		_ = await this.ExecuteCheckoutIdsAsync( [ topAsm ], downloadLatestFirst: true, includeDependencies: true );
		await this.ExpectAsync( FileStatus.Cm, FileStatus.Ok );

		string asm = Path.Combine( this.Top, TopAssembly );
		AppendPadding( asm );
		_ = await this.ExecuteUnCheckoutIdsAsync( [ topAsm ], includeDependencies: true );
		this.AssertNoErrors();
		await this.ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await this.ExpectAsync( false, TopParts, FileStatus.Ok );
		Assert.False( new FileInfo( asm ).IsReadOnly );

		this.Step( "6. logically delete the folder tree, then restore top-only and recursively" );
		await this.OnFolderAsync( withSubdirectories: true, ids => this.ExecuteLogicalDeleteIdsAsync( ids ) );
		await this.ExpectAsync( FileStatus.Dt, FileStatus.Dt );

		int top = await DirectoryIdAsync( this._folder ) ?? 0;
		_ = await this.ExecuteRestoreDirectoryAsync( top, recursive: false );
		await this.ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await this.ExpectAsync( false, TopParts, FileStatus.Ok );
		await this.ExpectAsync( true, SubFiles, FileStatus.Dt );

		_ = await this.ExecuteRestoreDirectoryAsync( top, recursive: true );
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		await ExpectAsync( true, SubFiles, FileStatus.Ok );
	}
}