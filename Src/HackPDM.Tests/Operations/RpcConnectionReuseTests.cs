namespace HackPDM.Tests.Operations;

/// <summary>Verifies transport connection reuse TTL recovery, concurrency clamping, double properties, and commit comments.</summary>
[Collection( SharedStateCollection.Name )]
public class RpcConnectionReuseTests
{
	[Fact]
	public async Task SequentialCalls_ToAnHttp10Server_AllSucceed_OnFreshConnections()
	{
		OdooTransport.ResetConnectionReuseCache();
		try
		{
			await using MockOdooServer server = new( _ => new MockHttpResponse(
				200, "OK", JsonRpc.SerializeJsonRpcResult( 42 ), CloseConnection: true, HttpVersion: "HTTP/1.0", DelayMs: 150 ) );
			const int calls = 6;

			for( int i = 0; i < calls; i++ )
			{
				JsonRpcRequest request = new() { Params = new() { Service = "common", Method = "version", Args = [] } };
				JsonRpcResponse? response = await request.SendJsonAsync( server.JsonRpcUrl, timeout: 5_000 );
				Assert.NotNull( response );
				Assert.Equal( 42, response!.Result?.GetInt32() );
			}

			Assert.True( OdooTransport.ServerClosesConnections( server.JsonRpcUrl ) );
			Assert.Equal( calls, server.Connections );
		}
		finally
		{
			OdooTransport.ResetConnectionReuseCache();
		}
	}

	[Fact]
	public async Task ClosesConnections_ExpiresAfterTtl_AndRecoversOnKeepAlive()
	{
		Func<long> prevNow = OdooTransport.NowMs;
		TimeSpan prevTtl = OdooTransport.ClosesConnectionsTtl;
		long fakeClockMs = 10_000;
		bool closeConnections = true;
		OdooTransport.ResetConnectionReuseCache();
		OdooTransport.NowMs = () => fakeClockMs;
		OdooTransport.ClosesConnectionsTtl = TimeSpan.FromSeconds( 5 );

		try
		{
			await using MockOdooServer server = new( _ => closeConnections
				? new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( 1 ), CloseConnection: true, HttpVersion: "HTTP/1.0" )
				: new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( 2 ), CloseConnection: false, HttpVersion: "HTTP/1.1" ) );

			JsonRpcRequest req = new() { Params = new() { Service = "common", Method = "version", Args = [] } };
			_ = await req.SendJsonAsync( server.JsonRpcUrl, timeout: 5_000 );
			Assert.True( OdooTransport.ServerClosesConnections( server.JsonRpcUrl ) );

			fakeClockMs += 6_000;
			Assert.False( OdooTransport.ServerClosesConnections( server.JsonRpcUrl ) );

			_ = await req.SendJsonAsync( server.JsonRpcUrl, timeout: 5_000 );
			Assert.True( OdooTransport.ServerClosesConnections( server.JsonRpcUrl ) );

			closeConnections = false;
			_ = await req.SendJsonAsync( server.JsonRpcUrl, timeout: 5_000 );
			Assert.False( OdooTransport.ServerClosesConnections( server.JsonRpcUrl ) );
		}
		finally
		{
			OdooTransport.NowMs = prevNow;
			OdooTransport.ClosesConnectionsTtl = prevTtl;
			OdooTransport.ResetConnectionReuseCache();
		}
	}

	[Theory]
	[InlineData( null, 2 )]
	[InlineData( 0, 2 )]
	[InlineData( 1, 1 )]
	[InlineData( 2, 2 )]
	[InlineData( 4, 4 )]
	[InlineData( 12, 4 )]
	public void OdooRpc_ChunkParallelism_HonorsConcurrencyOneAndClampsUpperBound( int? configured, int expected )
	{
		using ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MaxConcurrency = configured };
		Assert.Equal( expected, OdooRpc.ChunkParallelism );
	}

	[Fact]
	public void HpVersionProperty_DoublePrecision_RoundTripsWithoutFloatTruncation()
	{
		const double precise = 123456789.98765432d;
		Assert.Equal( precise, OdooValues.ReadDouble( precise ) );
		Assert.Equal( 42d, OdooValues.ReadDouble( 42 ) );
		Assert.Equal( 99L, OdooValues.ReadDouble( 99L ) );
		Assert.Null( OdooValues.ReadDouble( false ) );
		Assert.Null( OdooValues.ReadDouble( null ) );
		Assert.Equal( precise, OdooValues.OutDouble( precise ) );
		Assert.Null( OdooValues.OutDouble( double.NaN ) );
		Assert.Null( OdooValues.OutDouble( double.PositiveInfinity ) );

		HpVersionProperty prop = new();
		Assert.True( prop.TrySetField( nameof( HpVersionProperty.number_value ), precise ) );
		Assert.Equal( precise, prop.number_value );
		Assert.Equal( PropertyType.Number, prop.GetValueType() );
		Dictionary<string, object?> outbound = prop.ToOdoo();
		Assert.Equal( precise, outbound[ nameof( HpVersionProperty.number_value ) ] );

		using ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.Lookups = new OdooLookupCache { RestrictProperties = false };
		HpVersionProperty? fromDouble = HpVersionProperty.FromSwProperty( "", "Mass", "number", precise, 10, 1 );
		Assert.NotNull( fromDouble );
		Assert.Equal( precise, fromDouble!.number_value );

		HpVersionProperty? fromString = HpVersionProperty.FromSwProperty( "", "Mass", "number", "123456789.98765432", 10, 1 );
		Assert.NotNull( fromString );
		Assert.Equal( precise, fromString!.number_value );

		HpVersionProperty? fromNaN = HpVersionProperty.FromSwProperty( "", "Mass", "number", double.NaN, 10, 1 );
		Assert.NotNull( fromNaN );
		Assert.Null( fromNaN!.number_value );
	}

	[Fact]
	public async Task CreateCommitAsync_ForwardsOptionalCommentToCommitName()
	{
		List<Dictionary<string, JsonElement>> payloads = [];
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpPDMCommit.ModelName, "create" ) )
			{
				payloads.Add( JsonObjectCloner.CloneObjectProperties( call.Args[ 5 ] ) );
				return 100 + payloads.Count;
			}
			return null;
		} );
		host.WithNode( 5, "pc" );

		Result<int> r1 = await OdooRpc.CreateCommitAsync( comment: "  Initial release  " );
		Assert.True( r1.Ok );
		Assert.Equal( "Initial release", payloads[ ^1 ][ nameof( HpPDMCommit.name ) ].GetString() );
		Assert.Equal( 5, payloads[ ^1 ][ nameof( HpPDMCommit.node_by ) ].GetInt32() );

		Result<int> r2 = await OdooRpc.CreateCommitAsync( comment: "   " );
		Assert.True( r2.Ok );
		Assert.False( payloads[ ^1 ].ContainsKey( nameof( HpPDMCommit.name ) ) );

		HpPDMCommit commit = new();
		int id3 = await commit.CreateCommitAsync( CancellationToken.None, "BOM update" );
		Assert.True( id3 > 0 );
		Assert.Equal( "BOM update", commit.name );
		Assert.Equal( "BOM update", payloads[ ^1 ][ nameof( HpPDMCommit.name ) ].GetString() );

		HpPDMCommit preset = new() { name = "Preset comment" };
		int id4 = await preset.CreateCommitAsync();
		Assert.True( id4 > 0 );
		Assert.Equal( "Preset comment", payloads[ ^1 ][ nameof( HpPDMCommit.name ) ].GetString() );
	}
}
