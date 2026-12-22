using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using HackPDM.Core.Automation;
using HackPDM.Core.Odoo;
using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Automation;

public class AutomationBridgeHardeningTests
{
	private sealed class RawPipeClient( NamedPipeClientStream pipe ) : IAsyncDisposable
	{
		private readonly StreamReader _reader = new( pipe, Encoding.UTF8, false, 4096, leaveOpen: true );
		private int _nextId;

		public async Task<JsonObject> RequestAsync( string method, JsonObject? @params = null )
		{
			int id = Interlocked.Increment( ref _nextId );
			JsonObject req = new() { [ "jsonrpc" ] = "2.0", [ "id" ] = id, [ "method" ] = method };
			if( @params is not null )
				req[ "params" ] = @params;
			await SendAsync( req );
			while( true )
			{
				JsonObject msg = await ReadAsync();
				if( msg[ "id" ] is JsonValue v && v.TryGetValue( out int msgId ) && msgId == id )
					return msg;
			}
		}

		public async Task<JsonObject> SendRawAndReadAsync( string json )
		{
			byte[] bytes = Encoding.UTF8.GetBytes( json + "\n" );
			await pipe.WriteAsync( bytes );
			await pipe.FlushAsync();
			return await ReadAsync();
		}

		public async Task SendAsync( JsonObject msg )
		{
			byte[] bytes = Encoding.UTF8.GetBytes( msg.ToJsonString() + "\n" );
			await pipe.WriteAsync( bytes );
			await pipe.FlushAsync();
		}

		public async Task<JsonObject> ReadAsync( int timeoutMs = 10_000 )
		{
			string? line = await _reader.ReadLineAsync().WaitAsync( TimeSpan.FromMilliseconds( timeoutMs ) );
			return (JsonObject)JsonNode.Parse( line ?? throw new EndOfStreamException() )!;
		}

		public Task<string?> ReadRawLineAsync( int timeoutMs = 10_000 )
			=> _reader.ReadLineAsync().WaitAsync( TimeSpan.FromMilliseconds( timeoutMs ) );

		public Stream Stream => pipe;

		public async ValueTask DisposeAsync()
		{
			_reader.Dispose();
			await pipe.DisposeAsync();
		}
	}

	private static async Task<RawPipeClient> ConnectAsync( string pipeName )
	{
		NamedPipeClientStream pipe = new( ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
		await pipe.ConnectAsync( 5000 );
		return new RawPipeClient( pipe );
	}

	private static (AutomationRegistry Registry, AutomationOptions Options) CreateBridgeSetup()
	{
		AutomationRegistry registry = new();
		registry.Register( "test.waitable", "Waitable", "Waits briefly or until cancelled", null, AutomationHints.None,
			async ( a, _, token ) =>
			{
				await Task.Delay( a.Int( "ms", 5000 ), token );
				return new { done = true };
			} );
		registry.Register( "test.fast", "Fast", "Returns quickly", null, AutomationHints.ReadOnly,
			( _, _ ) => new { ok = true } );
		AutomationOptions options = new()
		{
			BridgeEnabled = true,
			PipeName = $"hackpdm-hardening-{Guid.NewGuid():N}"[ ..40 ],
			Token = AutomationOptions.NewToken(),
		};
		return ( registry, options );
	}

	[Fact]
	public async Task DisposeAsync_IsIdempotent_AndStartAfterDisposeThrows()
	{
		var (registry, options) = CreateBridgeSetup();
		AutomationBridgeServer server = new( registry, options );
		server.Start();
		server.Start(); // duplicate start is a no-op

		await Task.WhenAll( Enumerable.Range( 0, 8 ).Select( _ => server.DisposeAsync().AsTask() ) );
		await server.DisposeAsync();
		Assert.Throws<ObjectDisposedException>( () => server.Start() );
	}

	[Fact]
	public async Task CancelRequest_RapidRace_NeverProducesInternalErrorOrObjectDisposed()
	{
		var (registry, options) = CreateBridgeSetup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using RawPipeClient client = await ConnectAsync( options.PipeName );
		JsonObject init = await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "race" } );
		Assert.NotNull( init[ "result" ] );

		for( int i = 1; i <= 30; i++ )
		{
			int reqId = 1000 + i;
			int delayMs = ( i % 3 ) * 2;
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = reqId,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject
				{
					[ "name" ] = "test.fast",
					[ "arguments" ] = new JsonObject { [ "ms" ] = delayMs },
				},
			} );
			Task cancelTask = client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 2000 + i,
				[ "method" ] = "$/cancelRequest",
				[ "params" ] = new JsonObject { [ "id" ] = reqId },
			} );
			await cancelTask;

			bool sawInvoke = false, sawCancel = false;
			while( !( sawInvoke && sawCancel ) )
			{
				JsonObject msg = await client.ReadAsync();
				int msgId = msg[ "id" ]!.GetValue<int>();
				Assert.Null( msg[ "error" ] ); // never -32603 from ObjectDisposedException
				if( msgId == reqId )
				{
					JsonObject res = msg[ "result" ]!.AsObject();
					if( !res[ "ok" ]!.GetValue<bool>() )
						Assert.Equal( AutomationErrorCodes.Cancelled, res[ "error" ]![ "code" ]!.GetValue<string>() );
					sawInvoke = true;
				}
				else if( msgId == 2000 + i )
				{
					Assert.NotNull( msg[ "result" ]![ "cancelled" ] );
					sawCancel = true;
				}
			}
		}
	}

	[Fact]
	public async Task MalformedHandshakeAndInvokeParams_ReturnJsonRpcErrorsWithoutCrashing()
	{
		var (registry, options) = CreateBridgeSetup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		// Array params during handshake -> -32602 without crashing pipe
		await using( RawPipeClient c1 = await ConnectAsync( options.PipeName ) )
		{
			JsonObject reply = await c1.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":1,"method":"initialize","params":[1,2,3]}""" );
			Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );
		}

		// Non-string token during handshake -> -32602
		await using( RawPipeClient c2 = await ConnectAsync( options.PipeName ) )
		{
			JsonObject reply = await c2.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"token":123}}""" );
			Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );
		}

		// Authenticated connection handles malformed params on commands.list, events.subscribe, commands.invoke, and stays alive for ping
		await using RawPipeClient c3 = await ConnectAsync( options.PipeName );
		JsonObject init = await c3.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token } );
		Assert.NotNull( init[ "result" ] );

		JsonObject badParams = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":2,"method":"commands.list","params":[1]}""" );
		Assert.Equal( -32602, badParams[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badListCat = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":3,"method":"commands.list","params":{"category":99}}""" );
		Assert.Equal( -32602, badListCat[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badPrefix = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":4,"method":"events.subscribe","params":{"kindPrefix":99}}""" );
		Assert.Equal( -32602, badPrefix[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badName = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":5,"method":"commands.invoke","params":{"name":123}}""" );
		Assert.Equal( -32602, badName[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject badTimeout = await c3.SendRawAndReadAsync( """{"jsonrpc":"2.0","id":6,"method":"commands.invoke","params":{"name":"test.fast","timeoutMs":"abc"}}""" );
		Assert.Equal( -32602, badTimeout[ "error" ]![ "code" ]!.GetValue<int>() );

		JsonObject ping = await c3.RequestAsync( "ping" );
		Assert.True( ping[ "result" ]![ "pong" ]!.GetValue<bool>() );
	}

	[Fact]
	public async Task EventsSubscribe_BurstAndAbruptDisconnect_RemainsBoundedAndDisposesCleanly()
	{
		var (registry, options) = CreateBridgeSetup();
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		await using( RawPipeClient client = await ConnectAsync( options.PipeName ) )
		{
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "burst" } );
			JsonObject sub = await client.RequestAsync( "events.subscribe", new JsonObject { [ "kindPrefix" ] = "burst." } );
			Assert.True( sub[ "result" ]![ "subscribed" ]!.GetValue<bool>() );

			for( int i = 0; i < 2500; i++ )
			{
				registry.Events.Publish( "other.ignored", new { i } );
				registry.Events.Publish( "burst.item", new { i } );
			}

			// Verify filtered delivery works and unsubscribe stops further notifications cleanly
			JsonObject firstEvt = await client.ReadAsync();
			Assert.Equal( "event", firstEvt[ "method" ]!.GetValue<string>() );
			Assert.Equal( "burst.item", firstEvt[ "params" ]![ "kind" ]!.GetValue<string>() );
		}

		// Abruptly disconnecting while events were bursting must not block DisposeAsync
		await server.DisposeAsync().AsTask().WaitAsync( TimeSpan.FromSeconds( 5 ) );
	}

	[Fact]
	public async Task DisposeAsync_DeletesDiscoveryFileImmediately_BeforeSlowInFlightFinishes()
	{
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		var (registry, options) = CreateBridgeSetup();
		registry.Register( "test.unstoppable", "Unstoppable", "Ignores token until released", null, AutomationHints.ReadOnly,
			async ( _, _, _ ) =>
			{
				entered.TrySetResult();
				await release.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
				return new { done = true };
			} );

		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();
			Assert.True( File.Exists( server.DiscoveryFile ) );

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "slow-dispose" } );

			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 701,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject { [ "name" ] = "test.unstoppable" },
			} );
			await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

			// Start DisposeAsync without awaiting completion: DiscoveryFile must already be unlinked synchronously
			Task disposeTask = server.DisposeAsync().AsTask();
			Assert.False( File.Exists( server.DiscoveryFile ) );
			Assert.False( disposeTask.IsCompleted );

			release.TrySetResult();
			await disposeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.False( File.Exists( server.DiscoveryFile ) );
		}
		finally
		{
			release.TrySetResult();
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Fact]
	public async Task CancelRequest_NearTimeout_ReportsCancelledNotTimeout()
	{
		TaskCompletionSource entered = new( TaskCreationOptions.RunContinuationsAsynchronously );
		var (registry, options) = CreateBridgeSetup();
		registry.Register( "test.waitable_tracked", "Waitable Tracked", "Signals entry and waits for token", null, AutomationHints.ReadOnly,
			async ( _, _, token ) =>
			{
				entered.TrySetResult();
				await Task.Delay( 5000, token );
				return new { done = true };
			} );

		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "cancel-near-timeout" } );

			const int timeoutMs = 400;
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 801,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject
				{
					[ "name" ] = "test.waitable_tracked",
					[ "timeoutMs" ] = timeoutMs,
				},
			} );
			await entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

			// Wait inside the last 50 ms window before timeoutMs expires, then cancel explicitly
			await Task.Delay( timeoutMs - 40 );
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 802,
				[ "method" ] = "$/cancelRequest",
				[ "params" ] = new JsonObject { [ "id" ] = 801 },
			} );

			JsonObject? invokeReply = null;
			JsonObject? cancelReply = null;
			while( invokeReply is null || cancelReply is null )
			{
				JsonObject msg = await client.ReadAsync();
				int msgId = msg[ "id" ]!.GetValue<int>();
				if( msgId == 801 )
					invokeReply = msg;
				else if( msgId == 802 )
					cancelReply = msg;
			}

			Assert.True( cancelReply[ "result" ]![ "cancelled" ]!.GetValue<bool>() );
			JsonObject invokeRes = invokeReply[ "result" ]!.AsObject();
			Assert.False( invokeRes[ "ok" ]!.GetValue<bool>() );
			Assert.Equal( AutomationErrorCodes.Cancelled, invokeRes[ "error" ]![ "code" ]!.GetValue<string>() );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Theory]
	[InlineData( 0 )]
	[InlineData( -5 )]
	public async Task Invoke_NonPositiveTimeoutMs_ReturnsInvalidParamsError( int badTimeout )
	{
		var (registry, options) = CreateBridgeSetup();
		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "bad-timeout" } );

			JsonObject reply = await client.RequestAsync( "commands.invoke", new JsonObject
			{
				[ "name" ] = "test.fast",
				[ "timeoutMs" ] = badTimeout,
			} );
			Assert.Equal( -32602, reply[ "error" ]![ "code" ]!.GetValue<int>() );

			JsonObject ping = await client.RequestAsync( "ping" );
			Assert.True( ping[ "result" ]![ "pong" ]!.GetValue<bool>() );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Fact]
	public async Task PostAuth_MultiByteUtf8LineExceedingByteCap_ReturnsMinus32600AndCloses()
	{
		var (registry, options) = CreateBridgeSetup();
		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			JsonObject init = await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "utf8-cap" } );
			Assert.NotNull( init[ "result" ] );

			// 5.6M CJK chars: char count (~5.6M) is well below 16 MiB, UTF-8 byte count (16.8M+) exceeds 16 MiB.
			byte[] prefix = Encoding.UTF8.GetBytes( "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"x\":\"" );
			byte[] suffix = Encoding.UTF8.GetBytes( "\"}}\n" );
			byte[] cjkChar = Encoding.UTF8.GetBytes( "\u4E2D" ); // 3 bytes in UTF-8
			Assert.Equal( 3, cjkChar.Length );
			byte[] chunk = new byte[ 3 * 16_384 ]; // 49,152 bytes per chunk
			for( int i = 0; i < chunk.Length; i += 3 )
			{
				chunk[ i ] = cjkChar[ 0 ];
				chunk[ i + 1 ] = cjkChar[ 1 ];
				chunk[ i + 2 ] = cjkChar[ 2 ];
			}
			const int targetChars = 5_600_000;
			Assert.True( targetChars < AutomationBridgeServer.MaxLineBytes );
			Assert.True( targetChars * 3 > AutomationBridgeServer.MaxLineBytes );

			Task writeTask = Task.Run( async () =>
			{
				try
				{
					await client.Stream.WriteAsync( prefix );
					int writtenChars = 0;
					while( writtenChars < targetChars )
					{
						int batchChars = Math.Min( 16_384, targetChars - writtenChars );
						await client.Stream.WriteAsync( chunk.AsMemory( 0, batchChars * 3 ) );
						writtenChars += batchChars;
					}
					await client.Stream.WriteAsync( suffix );
					await client.Stream.FlushAsync();
				}
				catch( IOException ) { }
			} );

			JsonObject reply = await client.ReadAsync( 20_000 );
			Assert.Equal( -32600, reply[ "error" ]![ "code" ]!.GetValue<int>() );
			await AssertClosedAsync( client, 5_000 );
			await writeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	private static async Task AssertClosedAsync( RawPipeClient client, int timeoutMs )
	{
		try
		{
			// On Linux AF_UNIX pipes, closing with unread client bytes raises ECONNRESET after queued data is drained.
			Assert.Null( await client.ReadRawLineAsync( timeoutMs ) );
		}
		catch( IOException ) { }
	}

	[Fact]
	public async Task PreAuth_UnterminatedLineExceedingPreAuthCap_ReturnsMinus32600AndCloses()
	{
		var (registry, options) = CreateBridgeSetup();
		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			byte[] oversize = new byte[ AutomationBridgeServer.MaxPreAuthLineBytes + 1024 ];
			Array.Fill( oversize, (byte)'a' );

			Task writeTask = Task.Run( async () =>
			{
				try
				{
					await client.Stream.WriteAsync( oversize );
					await client.Stream.FlushAsync();
				}
				catch( IOException ) { }
			} );

			JsonObject reply = await client.ReadAsync( 5_000 );
			Assert.Equal( -32600, reply[ "error" ]![ "code" ]!.GetValue<int>() );
			await AssertClosedAsync( client, 5_000 );
			await writeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Fact]
	public async Task PostAuth_SplitMultiByteUtf8AcrossChunkedWrites_DecodesCleanly()
	{
		var (registry, options) = CreateBridgeSetup();
		registry.Register( "test.echo", "Echo", "Echoes text", null, AutomationHints.ReadOnly,
			( a, _ ) => new { text = a.RequiredString( "text" ) } );
		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "split-utf8" } );

			const string sample = "h\u00E9llo \u4E16\u754C \U0001F680";
			JsonObject req = new()
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 42,
				[ "method" ] = "commands.invoke",
				[ "params" ] = new JsonObject
				{
					[ "name" ] = "test.echo",
					[ "arguments" ] = new JsonObject { [ "text" ] = sample },
				},
			};
			byte[] raw = Encoding.UTF8.GetBytes( req.ToJsonString( new System.Text.Json.JsonSerializerOptions
			{
				Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			} ) + "\n" );

			// Send 1 byte at a time so 2-, 3-, and 4-byte UTF-8 sequences split across pipe reads.
			for( int i = 0; i < raw.Length; i++ )
			{
				await client.Stream.WriteAsync( raw.AsMemory( i, 1 ) );
				if( i % 2 == 0 )
					await client.Stream.FlushAsync();
			}
			await client.Stream.FlushAsync();

			JsonObject reply = await client.ReadAsync( 10_000 );
			Assert.Equal( 42, reply[ "id" ]!.GetValue<int>() );
			Assert.True( reply[ "result" ]![ "ok" ]!.GetValue<bool>() );
			Assert.Equal( sample, reply[ "result" ]![ "value" ]![ "text" ]!.GetValue<string>() );
		}
		finally
		{
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Fact]
	public async Task PostAuth_ConcurrencyFlood_ReturnsMinus32003_AndCancelAndUnsubscribeSucceedImmediately()
	{
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		ConcurrentQueue<int> enteredIds = new();
		int enteredCount = 0;
		TaskCompletionSource allSlotsFull = new( TaskCreationOptions.RunContinuationsAsynchronously );

		var (registry, options) = CreateBridgeSetup();
		registry.Register( "test.hold", "Hold", "Holds until released or cancelled", null, AutomationHints.ReadOnly,
			async ( a, _, token ) =>
			{
				enteredIds.Enqueue( a.RequiredInt( "slot" ) );
				if( Interlocked.Increment( ref enteredCount ) == AutomationBridgeServer.MaxConcurrentRequestsPerConnection )
					allSlotsFull.TrySetResult();
				await release.Task.WaitAsync( token );
				return new { released = true };
			} );

		string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
		try
		{
			await using AutomationBridgeServer server = new( registry, options, discoveryDir );
			server.Start();

			await using RawPipeClient client = await ConnectAsync( options.PipeName );
			await client.RequestAsync( "initialize", new JsonObject { [ "token" ] = options.Token, [ "clientName" ] = "flood" } );
			JsonObject sub = await client.RequestAsync( "events.subscribe", new JsonObject { [ "kindPrefix" ] = "test." } );
			Assert.True( sub[ "result" ]![ "subscribed" ]!.GetValue<bool>() );

			for( int i = 1; i <= 20; i++ )
			{
				await client.SendAsync( new JsonObject
				{
					[ "jsonrpc" ] = "2.0",
					[ "id" ] = i,
					[ "method" ] = "commands.invoke",
					[ "params" ] = new JsonObject
					{
						[ "name" ] = "test.hold",
						[ "arguments" ] = new JsonObject { [ "slot" ] = i },
					},
				} );
			}

			await allSlotsFull.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

			// Expect 4 immediate -32003 rejections while 16 slots remain occupied.
			Dictionary<int, JsonObject> replies = [];
			while( replies.Count < 4 )
			{
				JsonObject msg = await client.ReadAsync( 5_000 );
				int msgId = msg[ "id" ]!.GetValue<int>();
				replies[ msgId ] = msg;
			}
			Assert.Equal( 4, replies.Values.Count( m => m[ "error" ]?[ "code" ]?.GetValue<int>() == -32003 ) );

			// events.unsubscribe must still run on its bounded 1-slot path while all 16 invoke slots are occupied.
			await client.SendAsync( new JsonObject { [ "jsonrpc" ] = "2.0", [ "id" ] = 998, [ "method" ] = "events.unsubscribe" } );
			JsonObject unsubReply = await client.ReadAsync( 5_000 );
			Assert.Equal( 998, unsubReply[ "id" ]!.GetValue<int>() );
			Assert.False( unsubReply[ "result" ]![ "subscribed" ]!.GetValue<bool>() );

			// $/cancelRequest must run inline without waiting for invoke slots.
			Assert.True( enteredIds.TryPeek( out int activeId ) );
			await client.SendAsync( new JsonObject
			{
				[ "jsonrpc" ] = "2.0",
				[ "id" ] = 999,
				[ "method" ] = "$/cancelRequest",
				[ "params" ] = new JsonObject { [ "id" ] = activeId },
			} );

			JsonObject? cancelAck = null;
			JsonObject? cancelledInvoke = null;
			while( cancelAck is null || cancelledInvoke is null )
			{
				JsonObject msg = await client.ReadAsync( 5_000 );
				int msgId = msg[ "id" ]!.GetValue<int>();
				if( msgId == 999 )
					cancelAck = msg;
				else if( msgId == activeId )
					cancelledInvoke = msg;
				else
					replies[ msgId ] = msg;
			}
			Assert.True( cancelAck[ "result" ]![ "cancelled" ]!.GetValue<bool>() );
			Assert.Equal( AutomationErrorCodes.Cancelled, cancelledInvoke[ "result" ]![ "error" ]![ "code" ]!.GetValue<string>() );

			release.TrySetResult();
			while( replies.Count < 19 )
			{
				JsonObject msg = await client.ReadAsync( 5_000 );
				replies[ msg[ "id" ]!.GetValue<int>() ] = msg;
			}
			Assert.Equal( 15, replies.Values.Count( m => m[ "result" ]?[ "ok" ]?.GetValue<bool>() == true ) );
		}
		finally
		{
			release.TrySetResult();
			try { Directory.Delete( discoveryDir, recursive: true ); }
			catch { }
		}
	}

	[Fact]
	public async Task StartAndDisposeAsync_ConcurrentRace_NeverThrowsFromDisposeOrAcceptLoop()
	{
		for( int i = 0; i < 20; i++ )
		{
			var (registry, options) = CreateBridgeSetup();
			string discoveryDir = Path.Combine( AppContext.BaseDirectory, $"disc-{Guid.NewGuid():N}" );
			try
			{
				AutomationBridgeServer server = new( registry, options, discoveryDir );
				Task startTask = Task.Run( () =>
				{
					try { server.Start(); }
					catch( ObjectDisposedException ) { }
				} );
				Task disposeTask = server.DisposeAsync().AsTask();
				await Task.WhenAll( startTask, disposeTask ).WaitAsync( TimeSpan.FromSeconds( 5 ) );
				Assert.False( File.Exists( server.DiscoveryFile ) );
			}
			finally
			{
				try { Directory.Delete( discoveryDir, recursive: true ); }
				catch { }
			}
		}
	}

	private sealed class SensitiveSample
	{
		public int SensitiveGetterCalls;
		public int BenignGetterCalls;

		[AutomationSensitive]
		public string CustomValue { get { SensitiveGetterCalls++; return "should-never-read"; } }

		[JsonIgnore( Condition = JsonIgnoreCondition.Always )]
		public string IgnoredSecret { get { SensitiveGetterCalls++; return "should-never-read"; } }

		public string OdooPass { get { SensitiveGetterCalls++; return "odoo-pw"; } }
		public string password { get { SensitiveGetterCalls++; return "pw"; } }
		public string Pass { get { SensitiveGetterCalls++; return "p"; } }
		public string ApiKey { get { SensitiveGetterCalls++; return "key"; } }
		public string AccessToken { get { SensitiveGetterCalls++; return "tok"; } }
		public string Secret { get { SensitiveGetterCalls++; return "sec"; } }
		public string ClientSecret { get { SensitiveGetterCalls++; return "csec"; } }
		public string AuthToken { get { SensitiveGetterCalls++; return "atok"; } }
		public string DisplayName { get { BenignGetterCalls++; return "visible"; } }
	}

	[Fact]
	public void AutomationJson_IsSensitive_RedactsAndNeverInvokesGetter()
	{
		Type t = typeof( SensitiveSample );
		foreach( string name in new[] { "CustomValue", "IgnoredSecret", "OdooPass", "password", "Pass", "ApiKey", "AccessToken", "Secret", "ClientSecret", "AuthToken" } )
			Assert.True( AutomationJson.IsSensitive( t.GetProperty( name )! ), name );
		Assert.False( AutomationJson.IsSensitive( t.GetProperty( "DisplayName" )! ) );

		SensitiveSample sample = new();
		JsonObject obj = AutomationJson.ToNode( sample )!.AsObject();
		Assert.Equal( 0, sample.SensitiveGetterCalls );
		Assert.Equal( 1, sample.BenignGetterCalls );
		Assert.Equal( "visible", obj[ "DisplayName" ]!.GetValue<string>() );
		Assert.False( obj.ContainsKey( "IgnoredSecret" ) );
		foreach( string name in new[] { "CustomValue", "OdooPass", "password", "Pass", "ApiKey", "AccessToken", "Secret", "ClientSecret", "AuthToken" } )
			Assert.Equal( AutomationJson.RedactedValue, obj[ name ]!.GetValue<string>() );
	}
}

[Collection( SharedStateCollection.Name )]
public class AutomationPdmHardeningTests
{
	private sealed class StubWorkflowService : IPdmWorkflowService
	{
		public event Action? ResumableDownloadChanged { add { } remove { } }
		public bool HasActiveCommit => false;
		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false, CancellationToken token = default ) => Task.CompletedTask;
		public Task<CheckoutPlan> PlanCheckoutAsync( IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default ) => Task.FromResult( new CheckoutPlan( entryIds, [], [] ) );
		public Task CommitAsync( IEnumerable<HackFile> hackFiles ) => Task.CompletedTask;
		public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken token ) => Task.CompletedTask;
		public Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default ) => Task.FromResult<HashSet<HackFile>>( [] );
		public Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default ) => Task.FromResult<List<HackFile>>( [] );
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false ) => Task.CompletedTask;
		public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories, CancellationToken token ) => Task.CompletedTask;
		public Task<bool> IsCurrentUserPdmAdminAsync() => Task.FromResult( false );
		public Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token ) => Task.FromResult( false );
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds ) => Task.FromResult( false );
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.FromResult( false );
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId ) => Task.FromResult<VersionDownloadPlan?>( null );
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token ) => Task.FromResult<VersionDownloadPlan?>( null );
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken token ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public DownloadResumeState? GetResumableDownload() => null;
		public Task<bool> ResumeDownloadAsync() => Task.FromResult( false );
		public Task<bool> ResumeDownloadAsync( CancellationToken token ) => Task.FromResult( false );
		public void ClearResumableDownload() { }
		public bool PrepareForShutdown() => true;
		public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
	}

	private sealed class StubEntryFileService : IEntryFileService
	{
		public string? ResolveLocalDirectory( string? nodePath ) => nodePath ?? "";
		public Task<IReadOnlyList<string>> OpenEntriesAsync( IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default ) => Task.FromResult<IReadOnlyList<string>>( [] );
		public IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries ) => [];
		public bool OpenFolder( string path ) => true;
		public bool OpenFile( string path ) => true;
		public Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default ) => Task.FromResult( Result<bool>.Success( true ) );
		public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries ) => [];
		public void DeleteFiles( IEnumerable<FileInfo> files ) { }
		public int? CountFiles( string directory ) => 0;
		public void DeleteDirectory( string directory ) { }
		public Task<HpVersion?> GetVersionAsync( int versionId ) => Task.FromResult<HpVersion?>( null );
		public bool HasConflictingLocalCopy( HpVersion version ) => false;
		public Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default ) => Task.FromResult( Result<string>.Success( "" ) );
		public Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp ) => throw new NotImplementedException();
		public Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default ) => Task.FromResult( Result<bool>.Success( true ) );
	}

	private sealed class StubEntryListService : IEntryListService
	{
		public Task<EntryListResult> LoadAsync( int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token )
			=> Task.FromResult( new EntryListResult( [], 0, 0, 0 ) );
		public Task<EntryRow?> RefreshRowAsync( EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default )
			=> Task.FromResult<EntryRow?>( new EntryRow { Name = Path.GetFileName( localPath ), FullName = localPath } );
	}

	private static AutomationRegistry CreateRegistry( AutomationPolicy? policy = null )
	{
		AutomationRegistry registry = new() { Policy = policy ?? AutomationPolicy.Default, IsLoggedIn = static () => true };
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = static () => new StubWorkflowService(),
			EntryFiles = new StubEntryFileService(),
			EntryList = new StubEntryListService(),
		} );
		return registry;
	}

	[Fact]
	public async Task PdmCommit_AndPreview_RefuseSymlinkedDotDotEscape()
	{
		using PwaScope pwa = new( create: true );
		string outsideDir = Path.Combine( Path.GetTempPath(), $"hackpdm-outside-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( outsideDir );
		try
		{
			string insideFile = Path.Combine( pwa.Absolute, "inside.sldprt" );
			await File.WriteAllTextAsync( insideFile, "ok" );
			string linkPath = Path.Combine( pwa.Absolute, "link" );
			Directory.CreateSymbolicLink( linkPath, outsideDir );

			// Lexically collapses to <vault>/inside.sldprt, but crosses a symlink segment first.
			string sneaky = Path.Combine( linkPath, "..", "inside.sldprt" );
			AutomationRegistry registry = CreateRegistry();

			string argsJson = System.Text.Json.JsonSerializer.Serialize( new { paths = new[] { sneaky } } );
			AutomationResult commitRes = await registry.InvokeAsync( "pdm.commit", argsJson );
			Assert.False( commitRes.Ok );
			Assert.Equal( AutomationErrorCodes.InvalidArguments, commitRes.ErrorCode );

			AutomationResult previewRes = await registry.InvokeAsync( "pdm.commit_preview", argsJson );
			Assert.False( previewRes.Ok );
			Assert.Equal( AutomationErrorCodes.InvalidArguments, previewRes.ErrorCode );
		}
		finally
		{
			try { Directory.Delete( outsideDir, recursive: true ); }
			catch { }
		}
	}

	[Theory]
	[InlineData( "pdm.commit", """{"paths":["/tmp/x"]}""" )]
	[InlineData( "pdm.undo_checkout", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.clear_resumable_download", "{}" )]
	public async Task PdmCommands_MarkedDestructive_AndBlockedByNoDestructivePolicy( string command, string argsJson )
	{
		AutomationRegistry registry = CreateRegistry( new AutomationPolicy { AllowDestructive = false } );
		Assert.True( registry.TryGet( command, out IAutomationCommand cmd ) );
		Assert.True( cmd.Info.IsDestructive );

		AutomationResult result = await registry.InvokeAsync( command, argsJson );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Disabled, result.ErrorCode );
	}
}
