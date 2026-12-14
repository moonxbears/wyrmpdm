using System.Text;
using System.Text.Json;

using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class Wave0TreeIngestionTests
{
	private sealed class ChunkedReadStream( byte[] data, int maxChunkSize ) : Stream
	{
		private readonly byte[] _data = data;
		private readonly int _maxChunkSize = maxChunkSize;
		private int _offset;

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => this._data.Length;
		public override long Position {
			get => this._offset;
			set => throw new NotSupportedException();
		}

		public override void Flush()
		{
		}

		public override int Read( byte[] buffer, int offset, int count )
		{
			int toCopy = Math.Min( Math.Min( count, this._maxChunkSize ), this._data.Length - this._offset );
			if( toCopy <= 0 ) {
				return 0;
			}
			Buffer.BlockCopy( this._data, this._offset, buffer, offset, toCopy );
			this._offset += toCopy;
			return toCopy;
		}

		public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
		{
			cancellationToken.ThrowIfCancellationRequested();
			int toCopy = Math.Min( Math.Min( buffer.Length, this._maxChunkSize ), this._data.Length - this._offset );
			if( toCopy <= 0 ) {
				return ValueTask.FromResult( 0 );
			}
			this._data.AsSpan( this._offset, toCopy ).CopyTo( buffer.Span );
			this._offset += toCopy;
			return ValueTask.FromResult( toCopy );
		}

		public override long Seek( long offset, SeekOrigin origin )
		{
			throw new NotSupportedException();
		}
		public override void SetLength( long value )
		{
			throw new NotSupportedException();
		}
		public override void Write( byte[] buffer, int offset, int count )
		{
			throw new NotSupportedException();
		}
	}

	[Fact]
	public async Task Depth500_SendJsonAsync_StreamingAssembly_AndDirectoryNodeTraversals_SucceedWithoutOverflowOrJsonException()
	{
		const int ChainDepth = 500;
		string nestedOkJson = BuildNestedJsonRpcPayload( ChainDepth );
		string nestedTooDeepJson = BuildNestedJsonRpcPayload( 520 );
		bool returnTooDeep = false;

		(int Id, int ParentId, string Name, bool Deleted)[] chainDirs = new (int, int, string, bool)[ ChainDepth ];
		for( int i = 0; i < ChainDepth; i++ ) {
			int id = i + 1;
			chainDirs[ i ] = (id, i, id == 1 ? "root" : $"level_{id}", false);
		}

		await using OdooTestHost host = OdooMock.Create()
			.On( "test.depth", "nested", _ => new MockHttpResponse( 200, "OK", returnTooDeep ? nestedTooDeepJson : nestedOkJson ) )
			.WithDirectories( chainDirs )
			.Host()
			.WithRootDir( id: 1, name: "root" );

		Result<JsonElement> depth500Res = await OdooRpc.ExecuteAsync<JsonElement>( "test.depth", "nested", [] );
		Assert.True( depth500Res.Ok, depth500Res.Error );
		int observedDepth = 0;
		JsonElement cursor = depth500Res.Value;
		while( cursor.ValueKind == JsonValueKind.Object && cursor.TryGetProperty( "c", out JsonElement childEl ) ) {
			observedDepth++;
			cursor = childEl;
		}
		Assert.Equal( ChainDepth, observedDepth );

		returnTooDeep = true;
		Result<JsonElement> depth520Res = await OdooRpc.ExecuteAsync<JsonElement>( "test.depth", "nested", [] );
		Assert.False( depth520Res.Ok );

		// Streaming reader also handles depth-500 nested unknown properties via iterative SkipValue.
		string deepIgnoredFieldJson = "{\"jsonrpc\":\"2.0\",\"id\":null,\"result\":[{\"id\":2,\"parent_id\":[1,\"root\"],\"extra\":"
			+ BuildNestedObject( ChainDepth - 2 )
			+ ",\"name\":\"deep_skip\",\"deleted\":false}]}";
		await using MemoryStream deepSkipStream = new( Encoding.UTF8.GetBytes( deepIgnoredFieldJson ) );
		Result<FlatRemoteDirectory[]> deepSkipRes = await OdooStreamJsonReader.ReadFlatDirectoryChunkAsync( deepSkipStream );
		Assert.True( deepSkipRes.Ok, deepSkipRes.Error );
		FlatRemoteDirectory parsedDeep = Assert.Single( deepSkipRes.Value! );
		Assert.Equal( 2, parsedDeep.Id );
		Assert.Equal( 1, parsedDeep.ParentId );
		Assert.Equal( "deep_skip", parsedDeep.Name );

		DirectoryNode? tree = await new QueryTree().LoadAsync();
		Assert.NotNull( tree );
		Assert.Equal( ChainDepth, tree!.CountRecursive() );
		tree.SortRecursive();

		string[] leafSegments = new string[ ChainDepth - 1 ];
		for( int i = 0; i < leafSegments.Length; i++ ) {
			leafSegments[ i ] = $"level_{i + 2}";
		}
		DirectoryNode? deepLeaf = tree.FindBySegments( leafSegments );
		Assert.NotNull( deepLeaf );
		Assert.Equal( ChainDepth, deepLeaf!.DirectoryId );

		DirectoryNode? filtered = tree.Filter( $"level_{ChainDepth}" );
		Assert.NotNull( filtered );
		Assert.Equal( ChainDepth, filtered!.CountRecursive() );

		HpDirectory remoteRoot = new() { id = 1, name = "root", IsRecord = true };
		Result<SubdirectoryDto> dtoRes = await remoteRoot.GetSubdirectoriesAsync( withEntries: false );
		Assert.True( dtoRes.Ok, dtoRes.Error );
		SubdirectoryDto dtoCursor = dtoRes.Value!;
		int dtoDepth = 1;
		while( dtoCursor.Directories.Count > 0 ) {
			dtoCursor = Assert.Single( dtoCursor.Directories );
			dtoDepth++;
		}
		Assert.Equal( ChainDepth, dtoDepth );
		Assert.Equal( $"level_{ChainDepth}", dtoCursor.Name );
	}

	[Fact]
	public async Task HostileFlatPayload_HandlesCycles_ActiveUnderDeleted_Orphans_FalseFields_AndM2OCompleteName()
	{
		const string hostileReadPayload =
			"{\"jsonrpc\":\"2.0\",\"id\":null,\"result\":["
			+ "{\"id\":1,\"name\":\"root\",\"parent_id\":[51,\"root / CycleThruRoot\"],\"deleted\":false},"
			+ "{\"id\":10,\"name\":\"CycleA\",\"parent_id\":[11,\"CycleB\"],\"deleted\":false},"
			+ "{\"id\":11,\"name\":\"CycleB\",\"parent_id\":[10,\"CycleA\"],\"deleted\":false},"
			+ "{\"id\":12,\"name\":\"SelfCycle\",\"parent_id\":[12,\"SelfCycle\"],\"deleted\":false},"
			+ "{\"id\":20,\"name\":\"DeletedParent\",\"parent_id\":[1,\"root\"],\"deleted\":true},"
			+ "{\"id\":21,\"name\":\"ActiveUnderDeleted\",\"parent_id\":[20,\"root / DeletedParent\"],\"deleted\":false},"
			+ "{\"id\":30,\"name\":\"OrphanDir\",\"parent_id\":999999,\"deleted\":false},"
			+ "{\"id\":31,\"name\":\"FalseParent\",\"parent_id\":false,\"deleted\":false},"
			+ "{\"id\":32,\"name\":false,\"parent_id\":[1,\"root / ignored\",{\"extra\":[1,2]}],\"deleted\":false},"
			+ "{\"id\":40,\"name\":\"ValidChild\",\"parent_id\":[1,\"root / ValidChild\"],\"deleted\":false},"
			+ "{\"id\":50,\"name\":\"RootCycleOne\",\"parent_id\":[1,\"root\"],\"deleted\":false},"
			+ "{\"id\":51,\"name\":\"RootCycleTwo\",\"parent_id\":[50,\"root / RootCycleOne\"],\"deleted\":false}"
			+ "]}";

		await using MemoryStream readerStream = new( Encoding.UTF8.GetBytes( hostileReadPayload ) );
		Result<FlatRemoteDirectory[]> parsedRes = await OdooStreamJsonReader.ReadFlatDirectoryChunkAsync( readerStream );
		Assert.True( parsedRes.Ok, parsedRes.Error );
		FlatRemoteDirectory[] parsed = parsedRes.Value!;
		Assert.Equal( 12, parsed.Length );
		Assert.Equal( 0, parsed.Single( static d => d.Id == 31 ).ParentId );
		FlatRemoteDirectory falseNameRow = parsed.Single( static d => d.Id == 32 );
		Assert.Equal( 1, falseNameRow.ParentId );
		Assert.Equal( string.Empty, falseNameRow.Name );
		Assert.Equal( 1, parsed.Single( static d => d.Id == 40 ).ParentId );

		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "search", new[] { 1, 10, 11, 12, 20, 21, 30, 31, 32, 40, 50, 51 } )
			.On( HpDirectory.ModelName, "read", _ => new MockHttpResponse( 200, "OK", hostileReadPayload ) )
			.Host()
			.WithRootDir( id: 1, name: "root" );

		DirectoryNode? activeOnly = await new QueryTree().LoadAsync( includeDeleted: false );
		Assert.NotNull( activeOnly );
		Assert.Null( activeOnly!.FindChild( "CycleA" ) );
		Assert.Null( activeOnly.FindChild( "CycleB" ) );
		Assert.Null( activeOnly.FindChild( "SelfCycle" ) );
		Assert.Null( activeOnly.FindChild( "DeletedParent" ) );
		Assert.Null( activeOnly.FindChild( "ActiveUnderDeleted" ) );
		Assert.Null( activeOnly.FindChild( "OrphanDir" ) );
		Assert.Null( activeOnly.FindChild( "FalseParent" ) );

		// Non-empty fallback for "name": false uses PwaPaths.Root ("root"), ValidChild is intact, and 1->50->51->1 terminates cleanly.
		Assert.Contains( activeOnly.Children, static c => c.DirectoryId == 32 && c.Name == PwaPaths.Root );
		Assert.NotNull( activeOnly.FindChild( "ValidChild" ) );
		DirectoryNode? cycleOne = activeOnly.FindChild( "RootCycleOne" );
		Assert.NotNull( cycleOne );
		DirectoryNode? cycleTwo = cycleOne!.FindChild( "RootCycleTwo" );
		Assert.NotNull( cycleTwo );
		Assert.Empty( cycleTwo!.Children );
		Assert.Equal( 5, activeOnly.CountRecursive() );

		DirectoryNode? withDeleted = await new QueryTree().LoadAsync( includeDeleted: true );
		Assert.NotNull( withDeleted );
		DirectoryNode? deletedParent = withDeleted!.FindChild( "DeletedParent" );
		Assert.NotNull( deletedParent );
		Assert.True( deletedParent!.IsDeleted );
		DirectoryNode? activeChild = deletedParent.FindChild( "ActiveUnderDeleted" );
		Assert.NotNull( activeChild );
		Assert.False( activeChild!.IsDeleted );
	}

	[Fact]
	public async Task StreamReader_AndRpc_RejectErrorEnvelope_TruncatedStream_NonObjectRoot_AndMalformedJson()
	{
		string errorBody = JsonRpc.JsonRpcErrorBody( "AccessError", "permission denied" );
		await using( ChunkedReadStream errStream = new( Encoding.UTF8.GetBytes( errorBody ), maxChunkSize: 7 ) ) {
			Result<PagedIntList> errIds = await OdooStreamJsonReader.ReadIntPagesAsync( errStream );
			Assert.False( errIds.Ok );
			Assert.Contains( "AccessError", errIds.Error, StringComparison.Ordinal );
			Assert.Contains( "permission denied", errIds.Error, StringComparison.Ordinal );
		}

		await using( ChunkedReadStream errDirStream = new( Encoding.UTF8.GetBytes( errorBody ), maxChunkSize: 7 ) ) {
			Result<FlatRemoteDirectory[]> errDirs = await OdooStreamJsonReader.ReadFlatDirectoryChunkAsync( errDirStream );
			Assert.False( errDirs.Ok );
			Assert.Contains( "permission denied", errDirs.Error, StringComparison.Ordinal );
		}

		string[] invalidIntPayloads =
		[
			"",
			"{\"jsonrpc\":\"2.0\",\"result\":[1,2",
			"[1,2,3]",
			"null",
			"\"string-root\"",
			"{\"jsonrpc\":\"2.0\",\"result\":[1,,2]}",
			"{\"jsonrpc\":\"2.0\",\"result\":{\"not\":\"array\"}}",
		];
		foreach( string payload in invalidIntPayloads ) {
			await using ChunkedReadStream stream = new( Encoding.UTF8.GetBytes( payload ), maxChunkSize: 5 );
			Result<PagedIntList> res = await OdooStreamJsonReader.ReadIntPagesAsync( stream );
			Assert.False( res.Ok, $"Expected failure for int payload: {payload}" );
		}

		string[] invalidDirPayloads =
		[
			"",
			"{\"jsonrpc\":\"2.0\",\"result\":[{\"id\":1,\"name\":\"a\"",
			"[{\"id\":1}]",
			"42",
			"{\"jsonrpc\":\"2.0\",\"result\":[{\"id\":1,\"name\":123}]}",
			"{\"jsonrpc\":\"2.0\",\"result\":[{broken}]}",
		];
		foreach( string payload in invalidDirPayloads ) {
			await using ChunkedReadStream stream = new( Encoding.UTF8.GetBytes( payload ), maxChunkSize: 5 );
			Result<FlatRemoteDirectory[]> res = await OdooStreamJsonReader.ReadFlatDirectoryChunkAsync( stream );
			Assert.False( res.Ok, $"Expected failure for directory payload: {payload}" );
		}

		// End-to-end RPC error and truncated HTTP stream handling.
		await using OdooTestHost errorHost = OdooMock.Create()
			.OnError( HpDirectory.ModelName, "search", "UserError", "search exploded" )
			.Host()
			.WithRootDir( id: 1, name: "root" );
		Result<PagedIntList> rpcErr = await HpDirectory.SearchSubdirectoryIdsAsync( 1, includeDeleted: false );
		Assert.False( rpcErr.Ok );
		Assert.Contains( "search exploded", rpcErr.Error, StringComparison.Ordinal );
		Assert.Null( await new QueryTree().LoadAsync() );

		await using OdooTestHost truncatedHost = OdooMock.Create()
			.On( HpDirectory.ModelName, "search", new[] { 1, 2 } )
			.On( HpDirectory.ModelName, "read", _ => new MockHttpResponse(
				200,
				"OK",
				"{\"jsonrpc\":\"2.0\",\"result\":[{\"id\":1,\"name\":\"root\"",
				TruncateBody: true ) )
			.Host()
			.WithRootDir( id: 1, name: "root" );
		PagedIntList idsForTruncated = new();
		idsForTruncated.Add( 1 );
		idsForTruncated.Add( 2 );
		Result<FlatRemoteDirectory[][]> truncatedRes = await HpDirectory.FetchFlatDirectoryChunksAsync( idsForTruncated, progress: null );
		Assert.False( truncatedRes.Ok );
		Assert.Null( await new QueryTree().LoadAsync() );
	}

	[Fact]
	public async Task DirectoryTree_SiblingOrdering_IsDeterministic_AndMergePrefersCaseFirstExactMatch()
	{
		List<(int Id, int ParentId, string Name, bool Deleted)> lowerFirstDirs =
		[
			( 1, 0, "root", false ),
			( 2, 1, "parts", false ),
			( 3, 1, "Parts", false ),
		];
		List<(int Id, int ParentId, string Name, bool Deleted)> upperFirstDirs =
		[
			( 1, 0, "root", false ),
			( 3, 1, "Parts", false ),
			( 2, 1, "parts", false ),
		];
		for( int i = 0; i < 18; i++ ) {
			int id = 100 + i;
			string name = $"Extra_{i:D2}";
			lowerFirstDirs.Add( (id, 1, name, false) );
			upperFirstDirs.Add( (id, 1, name, false) );
		}

		DirectoryNode treeLowerFirst;
		await using( OdooTestHost hostA = OdooMock.Create()
			.WithDirectories( [ .. lowerFirstDirs ] )
			.Host()
			.WithRootDir( id: 1, name: "root" ) ) {
			treeLowerFirst = ( await new QueryTree().LoadAsync() )!;
		}

		DirectoryNode treeUpperFirst;
		await using( OdooTestHost hostB = OdooMock.Create()
			.WithDirectories( [ .. upperFirstDirs ] )
			.Host()
			.WithRootDir( id: 1, name: "root" ) ) {
			treeUpperFirst = ( await new QueryTree().LoadAsync() )!;
		}

		string[] expectedNames = [ .. treeUpperFirst.Children.Select( static c => c.Name ) ];
		Assert.Equal( expectedNames, treeLowerFirst.Children.Select( static c => c.Name ).ToArray() );
		int upperIdx = Array.IndexOf( expectedNames, "Parts" );
		int lowerIdx = Array.IndexOf( expectedNames, "parts" );
		Assert.True( upperIdx >= 0 && lowerIdx == upperIdx + 1 );

		// Case-first merge: when both "Parts" (id=2) and "parts" (id=3) exist remotely on case-sensitive FS, exact "parts" wins.
		if( !OperatingSystem.IsWindows() ) {
			await using OdooTestHost dualHost = OdooMock.Create()
				.WithDirectories(
					( 1, 0, "root", false ),
					( 2, 1, "Parts", false ),
					( 3, 1, "parts", false ) )
				.Host()
				.WithRootDir( id: 1, name: "root" );
			Directory.CreateDirectory( Path.Combine( dualHost.Vault, "parts" ) );

			DirectoryNode? dualTree = await new QueryTree().LoadAsync();
			Assert.NotNull( dualTree );
			DirectoryNode upperNode = dualTree!.Children.Single( static c => c.DirectoryId == 2 );
			DirectoryNode lowerNode = dualTree.Children.Single( static c => c.DirectoryId == 3 );
			Assert.False( upperNode.ExistsLocally );
			Assert.True( lowerNode.ExistsLocally );
		}

		// Fallback case-insensitive merge: remote only "Parts" (id=2) + local "parts/LocalSub" binds under "Parts".
		await using OdooTestHost mergeHost = OdooMock.Create()
			.WithDirectories(
				( 1, 0, "root", false ),
				( 2, 1, "Parts", false ) )
			.Host()
			.WithRootDir( id: 1, name: "root" );
		Directory.CreateDirectory( Path.Combine( mergeHost.Vault, "parts", "LocalSub" ) );

		DirectoryNode? merged = await new QueryTree().LoadAsync();
		Assert.NotNull( merged );
		DirectoryNode mergedParts = Assert.Single( merged!.Children );
		Assert.Equal( "Parts", mergedParts.Name );
		Assert.Equal( 2, mergedParts.DirectoryId );
		Assert.True( mergedParts.ExistsLocally );
		DirectoryNode localSub = Assert.Single( mergedParts.Children );
		Assert.Equal( "LocalSub", localSub.Name );
		Assert.False( localSub.IsRemote );
	}

	[Fact]
	public async Task MultiChunkTreeIngestion_ExceedsChunkAndPageBoundaries_MergesLocalInParallel_AndDedupsStringsWithoutIntern()
	{
		const int GroupCount = 20;
		const int TotalRemoteDirs = 16_500;
		string uniquePrefix = $"Dedup_{Guid.NewGuid():N}";
		string sharedRemoteLeafName = $"{uniquePrefix}_RemoteLeaf";
		string sharedLocalOnlyName = $"{uniquePrefix}_LocalOnly";
		Assert.Null( string.IsInterned( sharedRemoteLeafName ) );
		Assert.Null( string.IsInterned( sharedLocalOnlyName ) );

		string[] leafTemplates = new string[ 10 ];
		leafTemplates[ 0 ] = sharedRemoteLeafName;
		for( int i = 1; i < leafTemplates.Length; i++ ) {
			leafTemplates[ i ] = $"{uniquePrefix}_Leaf_{i}";
		}

		(int Id, int ParentId, string Name, bool Deleted)[] dirs = new (int, int, string, bool)[ TotalRemoteDirs ];
		dirs[ 0 ] = (1, 0, "root", false);
		for( int g = 0; g < GroupCount; g++ ) {
			dirs[ 1 + g ] = (2 + g, 1, $"Group_{g:D2}", false);
		}
		for( int idx = 1 + GroupCount; idx < TotalRemoteDirs; idx++ ) {
			int id = idx + 1;
			int relIdx = idx - 1 - GroupCount;
			int groupOffset = relIdx % GroupCount;
			int parentId = 2 + groupOffset;
			int leafSlot = ( relIdx / GroupCount ) % leafTemplates.Length;
			string name = relIdx < GroupCount
				? sharedRemoteLeafName
				: $"{leafTemplates[ leafSlot ]}_{idx}";
			dirs[ idx ] = (id, parentId, name, false);
		}

		await using OdooTestHost host = OdooMock.Create()
			.WithDirectories( dirs )
			.Host()
			.WithRootDir( id: 1, name: "root" );

		Directory.CreateDirectory( Path.Combine( host.Vault, "Group_00", sharedRemoteLeafName ) );
		Directory.CreateDirectory( Path.Combine( host.Vault, "Group_01", sharedRemoteLeafName ) );
		Directory.CreateDirectory( Path.Combine( host.Vault, "Group_00", sharedLocalOnlyName ) );
		Directory.CreateDirectory( Path.Combine( host.Vault, "Group_01", sharedLocalOnlyName ) );

		DirectoryNode? tree = await new QueryTree().LoadAsync();
		Assert.NotNull( tree );
		Assert.Equal( TotalRemoteDirs + 2, tree!.CountRecursive() );

		int searchCalls = host.Calls.Count( static c => c.Is( HpDirectory.ModelName, "search" ) );
		RpcCall[] readCalls = host.Calls.Where( static c => c.Is( HpDirectory.ModelName, "read" ) ).ToArray();
		Assert.Equal( 1, searchCalls );
		Assert.Equal( 2, readCalls.Length );
		Assert.Equal( TotalRemoteDirs, readCalls.Sum( static c => c.IntArrayArg( 5 ).Length ) );

		DirectoryNode group0 = tree.FindChild( "Group_00" )!;
		DirectoryNode group1 = tree.FindChild( "Group_01" )!;
		DirectoryNode group2 = tree.FindChild( "Group_02" )!;

		DirectoryNode g0RemoteLeaf = group0.Children.First( c => c.Name == sharedRemoteLeafName );
		DirectoryNode g1RemoteLeaf = group1.Children.First( c => c.Name == sharedRemoteLeafName );
		DirectoryNode g2RemoteLeaf = group2.Children.First( c => c.Name == sharedRemoteLeafName );
		Assert.True( g0RemoteLeaf.ExistsLocally );
		Assert.True( g1RemoteLeaf.ExistsLocally );
		Assert.False( g2RemoteLeaf.ExistsLocally );
		Assert.True( ReferenceEquals( g0RemoteLeaf.Name, g1RemoteLeaf.Name ) );
		Assert.True( ReferenceEquals( g0RemoteLeaf.Name, g2RemoteLeaf.Name ) );
		Assert.Null( string.IsInterned( g0RemoteLeaf.Name ) );

		DirectoryNode g0LocalOnly = group0.FindChild( sharedLocalOnlyName )!;
		DirectoryNode g1LocalOnly = group1.FindChild( sharedLocalOnlyName )!;
		Assert.False( g0LocalOnly.IsRemote );
		Assert.False( g1LocalOnly.IsRemote );
		Assert.True( ReferenceEquals( g0LocalOnly.Name, g1LocalOnly.Name ) );
		Assert.Null( string.IsInterned( g0LocalOnly.Name ) );

		// Cross-check PagedIntList page boundary (> 16,384) directly.
		Result<PagedIntList> pagedRes = await HpDirectory.SearchSubdirectoryIdsAsync( 1, includeDeleted: false );
		Assert.True( pagedRes.Ok, pagedRes.Error );
		PagedIntList pagedIds = pagedRes.Value!;
		Assert.Equal( TotalRemoteDirs, pagedIds.Count );
		Assert.True( pagedIds.Count > PagedIntList.PageSize );
		int[] crossPageSlice = pagedIds.CopySlice( PagedIntList.PageSize - 2, 5 );
		Assert.Equal( 5, crossPageSlice.Length );
		Assert.Equal( pagedIds[ PagedIntList.PageSize ], crossPageSlice[ 2 ] );
	}

	private static string BuildNestedJsonRpcPayload( int depth )
	{
		return "{\"jsonrpc\":\"2.0\",\"id\":null,\"result\":" + BuildNestedObject( depth ) + "}";
	}

	private static string BuildNestedObject( int depth )
	{
		StringBuilder sb = new( ( depth * 7 ) + 2 );
		for( int i = 0; i < depth; i++ ) {
			sb.Append( "{\"c\":" );
		}
		sb.Append( '1' );
		for( int i = 0; i < depth; i++ ) {
			sb.Append( '}' );
		}
		return sb.ToString();
	}
}