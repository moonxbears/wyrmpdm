using HackPDM.Tests.Core;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class QueryEntryDetailsTests
{
	[Fact]
	public async Task GetParentsAsync_ThrowsOdooException_WhenRpcFails()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "related_browse", "AccessError", "parents denied" )
			.OnError( HpEntry.ModelName, "related_browse", "AccessError", "all parents denied" )
			.Host();

		QueryEntryDetails details = new();
		EntryRow entry = new() { Id = 10, LatestId = 200, Name = "part.sldprt", Status = FileStatus.Ok };

		OdooException latestEx = await Assert.ThrowsAsync<OdooException>(
			() => details.GetParentsAsync( entry, allVersions: false ) );
		Assert.Contains( "parents denied", latestEx.Message );

		OdooException allEx = await Assert.ThrowsAsync<OdooException>(
			() => details.GetParentsAsync( entry, allVersions: true ) );
		Assert.Contains( "all parents denied", allEx.Message );
	}

	[Fact]
	public async Task GetChildrenAsync_ThrowsOdooException_WhenRpcFails_OnRemoteEntry()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "related_browse", "AccessError", "dependents denied" )
			.Host();

		QueryEntryDetails details = new();
		EntryRow remoteEntry = new() { Id = 10, LatestId = 200, Name = "asm.sldasm", Status = FileStatus.Ok };

		OdooException ex = await Assert.ThrowsAsync<OdooException>(
			() => details.GetChildrenAsync( remoteEntry ) );
		Assert.Contains( "dependents denied", ex.Message );
	}

	[Fact]
	public async Task GetPropertiesAsync_ThrowsOdooException_WhenRpcFails_OnRemoteEntry()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "related_browse", "AccessError", "properties denied" )
			.Host();

		QueryEntryDetails details = new();
		EntryRow remoteEntry = new() { Id = 10, LatestId = 200, Name = "part.sldprt", Status = FileStatus.Ok };

		OdooException ex = await Assert.ThrowsAsync<OdooException>(
			() => details.GetPropertiesAsync( remoteEntry ) );
		Assert.Contains( "properties denied", ex.Message );
	}

	[Fact]
	public async Task GetHistoryAsync_ThrowsOdooException_WhenReleaseLookupFails()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "related_browse", _ => (object[])[
				new { id = 200, create_uid = OdooRows.M2O( 10, "Alice" ), file_size = 512 },
			] )
			.OnError( "hp.release", "search_read", "AccessError", "release lookup failed" )
			.Host();

		QueryEntryDetails details = new();
		EntryRow remoteEntry = new() { Id = 10, LatestId = 200, Name = "part.sldprt", Status = FileStatus.Ok };

		OdooException ex = await Assert.ThrowsAsync<OdooException>(
			() => details.GetHistoryAsync( remoteEntry ) );
		Assert.Contains( "release lookup failed", ex.Message );
	}

	[Fact]
	public async Task GetVersionInfoAsync_ThrowsOdooException_WhenRpcFails()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "read", "AccessError", "version info denied" )
			.OnError( HpEntry.ModelName, "related_browse", "AccessError", "entry version info denied" )
			.Host();

		QueryEntryDetails details = new();
		EntryRow latestEntry = new() { Id = 10, LatestId = 200, Name = "part.sldprt", Status = FileStatus.Ok };
		EntryRow entryWithoutLatest = new() { Id = 10, LatestId = null, Name = "part.sldprt", Status = FileStatus.Ok };

		OdooException latestEx = await Assert.ThrowsAsync<OdooException>(
			() => details.GetVersionInfoAsync( latestEntry ) );
		Assert.Contains( "version info denied", latestEx.Message );

		OdooException fallbackEx = await Assert.ThrowsAsync<OdooException>(
			() => details.GetVersionInfoAsync( entryWithoutLatest ) );
		Assert.Contains( "entry version info denied", fallbackEx.Message );
	}

	[Fact]
	public async Task GetChildrenAsync_FallsBackToServerDependents_WhenLocalScanFailsForLmEntry()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "related_browse", _ => (object[])[
				new { id = 401, name = "server_child.sldprt", directory_complete_name = "root / Parts" },
			] )
			.Host();

		string asmPath = host.WriteVaultText( "Assemblies/main.sldasm", "corrupt" );
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		try {
			SolidWorksUtil.DocMgr = new ThrowingSwReader( new IOException( "corrupt cfbf stream" ) );
			QueryEntryDetails details = new();
			EntryRow lmEntry = new() {
				Id = 10,
				LatestId = 200,
				Name = "main.sldasm",
				FullName = asmPath,
				ReprType = EntryReprType.Local,
				Status = FileStatus.Lm,
			};

			ChildrenRow child = Assert.Single( await details.GetChildrenAsync( lmEntry ) );
			Assert.Equal( 401, child.Version );
			Assert.Equal( "server_child.sldprt", child.Name );
			Assert.Equal( "Parts", child.BasePath );
		} finally {
			SolidWorksUtil.DocMgr = prevDocMgr;
		}
	}

	[Fact]
	public async Task GetChildrenAsync_ThrowsInvalidOperationException_WhenLocalScanFailsForLocalOnlyEntry()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		string asmPath = host.WriteVaultText( "Assemblies/local.sldasm", "corrupt" );
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		try {
			SolidWorksUtil.DocMgr = new ThrowingSwReader( new IOException( "corrupt cfbf stream" ) );
			QueryEntryDetails details = new();
			EntryRow localEntry = new() {
				Id = null,
				Name = "local.sldasm",
				FullName = asmPath,
				ReprType = EntryReprType.Local,
				Status = FileStatus.Lo,
			};

			InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
				() => details.GetChildrenAsync( localEntry ) );
			Assert.Contains( "local.sldasm", ex.Message );
		} finally {
			SolidWorksUtil.DocMgr = prevDocMgr;
		}
	}

	[Fact]
	public async Task GetPropertiesAsync_ReadsLocalSolidWorksProperties_ForLocalOnlyEntry_AndThrowsOnParserError()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		string partPath = host.WriteVaultText( "Parts/local.sldprt", "dummy" );
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		try {
			List<Tuple<string, string, string, object>> props =
			[
				Tuple.Create( "Default", "Material", "Text", (object)"6061 Alloy" ),
			];
			SolidWorksUtil.DocMgr = new PropertySwReader( props );

			QueryEntryDetails details = new();
			EntryRow localEntry = new() {
				Id = null,
				Name = "local.sldprt",
				FullName = partPath,
				ReprType = EntryReprType.Local,
				Status = FileStatus.Lo,
			};

			PropertiesRow row = Assert.Single( await details.GetPropertiesAsync( localEntry ) );
			Assert.Equal( "Default", row.Configuration );
			Assert.Equal( "Material", row.Name );
			Assert.Equal( "6061 Alloy", row.ValueData );

			SolidWorksUtil.DocMgr = new ThrowingSwReader( new IOException( "unreadable property summary" ) );
			InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
				() => details.GetPropertiesAsync( localEntry ) );
			Assert.Contains( "local.sldprt", ex.Message );
		} finally {
			SolidWorksUtil.DocMgr = prevDocMgr;
		}
	}

	private sealed class ThrowingSwReader( Exception failure ) : ISwDocumentReader
	{
		public List<string[]>? GetDependencies( string fileName, bool noInterrupt = false ) => throw failure;
		public List<Tuple<string, string, string, object>>? GetProperties( string fileName ) => throw failure;
		public byte[]? GetPreviewPng( string fileName ) => throw failure;
	}

	private sealed class PropertySwReader( List<Tuple<string, string, string, object>> properties ) : ISwDocumentReader
	{
		public List<string[]>? GetDependencies( string fileName, bool noInterrupt = false ) => [];
		public List<Tuple<string, string, string, object>>? GetProperties( string fileName ) => properties;
		public byte[]? GetPreviewPng( string fileName ) => null;
	}
}