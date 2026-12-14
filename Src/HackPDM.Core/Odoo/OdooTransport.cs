using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using HackPDM.Core.Contracts;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

internal sealed class JsonRpcRequest
{
	public string Version { get; set; } = "2.0";
	public string Method { get; set; } = "call";
	public JsonRpcParams Params { get; set; } = new();
}

internal sealed class JsonRpcParams
{
	public string? Service { get; set; }
	public string? Method { get; set; }
	public List<object?>? Args { get; set; }
}

internal sealed class JsonRpcResponse
{
	public string? Version { get; set; }
	public string? ID { get; set; }
	public JsonElement? Result { get; set; }
	public JsonRpcError? Error { get; set; }
}

internal sealed class JsonRpcError
{
	public JsonElement? Code { get; set; }
	public string? Message { get; set; }
	public JsonRpcData? Data { get; set; }

	public string Describe()
		=> !string.IsNullOrEmpty( Data?.Message )
			? ( string.IsNullOrEmpty( Data?.Name ) ? Data!.Message! : $"{Data!.Name}: {Data.Message}" )
			: Message ?? "unknown error";

	public OdooRpcError ToRpcError()
		=> new(
			ExceptionName: Data?.Name,
			Message: Describe(),
			JsonRpcCode: Code is { ValueKind: JsonValueKind.Number } c && c.TryGetInt32( out int n ) ? n : null,
			HttpStatus: null );
}

internal sealed class JsonRpcData
{
	public string? Name { get; set; }
	public string? Debug { get; set; }
	public string? Message { get; set; }
	public List<object?>? Args { get; set; }
	public Dictionary<string, JsonElement>? Context { get; set; }
}

internal sealed record OdooRpcError(
	string? ExceptionName,
	string Message,
	int? JsonRpcCode,
	HttpStatusCode? HttpStatus );

/// <summary>HTTP transport for Odoo JSON-RPC with connection pooling and HTTP/1.0 Werkzeug fallback.</summary>
internal static class OdooTransport
{
	private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds( 100 );
	private static readonly ConcurrentDictionary<(IWebProxy? Proxy, bool Pooled), Lazy<HttpClient>> HttpClients = new();
	private static readonly ConcurrentDictionary<string, long> ClosesConnections = new( StringComparer.OrdinalIgnoreCase );

	internal static TimeSpan ClosesConnectionsTtl { get; set; } = TimeSpan.FromMinutes( 5 );
	internal static Func<long> NowMs { get; set; } = static () => Environment.TickCount64;

	private static HttpClient CreateHttpClient( IWebProxy? proxy, bool pooled )
	{
		SocketsHttpHandler handler = new()
		{
			AutomaticDecompression = DecompressionMethods.All,
			PooledConnectionLifetime = pooled ? TimeSpan.FromMinutes( 5 ) : TimeSpan.Zero,
			ConnectTimeout = TimeSpan.FromSeconds( 15 ),
		};
		if( proxy is not null ) {
			handler.Proxy = proxy;
			handler.UseProxy = true;
		}
		return new HttpClient( handler ) { Timeout = Timeout.InfiniteTimeSpan };
	}

	private static HttpClient HttpClientFor( IWebProxy? proxy, bool pooled )
		=> HttpClients.GetOrAdd(
			(proxy, pooled),
			static key => new Lazy<HttpClient>( () => CreateHttpClient( key.Proxy, key.Pooled ), LazyThreadSafetyMode.ExecutionAndPublication ) ).Value;

	private static string AuthorityOf( string url ) => new Uri( url ).GetLeftPart( UriPartial.Authority );

	internal static void ResetConnectionReuseCache() => ClosesConnections.Clear();

	internal static bool ServerClosesConnections( string url )
	{
		if( ClosesConnections.IsEmpty )
			return false;
		string authority = AuthorityOf( url );
		if( !ClosesConnections.TryGetValue( authority, out long expiresAtMs ) )
			return false;
		if( NowMs() < expiresAtMs )
			return true;
		ClosesConnections.TryRemove( new KeyValuePair<string, long>( authority, expiresAtMs ) );
		return false;
	}

	private static void NoteConnectionReuse( string url, HttpResponseMessage response )
	{
		bool keepAlive = response.Version >= HttpVersion.Version11
			? response.Headers.ConnectionClose != true
			: response.Headers.Connection.Contains( "keep-alive", StringComparer.OrdinalIgnoreCase );
		string authority = AuthorityOf( url );
		if( !keepAlive ) {
			long ttlMs = (long)Math.Max( 0, ClosesConnectionsTtl.TotalMilliseconds );
			if( ttlMs > 0 )
				ClosesConnections[ authority ] = NowMs() + ttlMs;
			else
				ClosesConnections.TryRemove( authority, out _ );
		} else if( !ClosesConnections.IsEmpty ) {
			ClosesConnections.TryRemove( authority, out _ );
		}
	}

	private static CancellationTokenSource RequestTimeout( int timeoutMs )
		=> new( timeoutMs > 0 ? TimeSpan.FromMilliseconds( timeoutMs ) : DefaultRequestTimeout );

	public static Task<JsonRpcResponse?> SendJsonAsync(
		this JsonRpcRequest request,
		string url,
		int timeout = 0,
		IWebProxy? proxy = null,
		CancellationToken token = default )
		=> request.SendJsonAsync( url, ParseResponse, timeout, proxy, token );

	internal static async Task<TResult> SendJsonAsync<TResult>(
		this JsonRpcRequest request,
		string url,
		Func<JsonElement, TResult> parseRoot,
		int timeout = 0,
		IWebProxy? proxy = null,
		CancellationToken token = default )
	{
		using CancellationTokenSource cts = RequestTimeout( timeout );
		using CancellationTokenRegistration link = token.CanBeCanceled
			? token.UnsafeRegister( static state => ( (CancellationTokenSource)state! ).Cancel(), cts )
			: default;
		HttpClient httpClient = HttpClientFor( proxy, pooled: !ServerClosesConnections( url ) );

		using HttpContent body = SerializeRequest( request );
		using HttpRequestMessage message = new( HttpMethod.Post, url )
		{
			Content = body,
		};
		using HttpResponseMessage response = await httpClient.SendAsync(
			message,
			HttpCompletionOption.ResponseHeadersRead,
			cts.Token ).ConfigureAwait( false );
		NoteConnectionReuse( url, response );
		response.EnsureSuccessStatusCode();
		Stream stream = await response.Content.ReadAsStreamAsync( cts.Token ).ConfigureAwait( false );
		await using( stream.ConfigureAwait( false ) ) {
			using JsonDocument doc = await JsonDocument.ParseAsync( stream, new JsonDocumentOptions { MaxDepth = 512 }, cts.Token ).ConfigureAwait( false );
			return parseRoot( doc.RootElement );
		}
	}

	internal static async Task<TResult> SendJsonStreamAsync<TResult>(
		this JsonRpcRequest request,
		string url,
		Func<Stream, CancellationToken, ValueTask<TResult>> readStream,
		int timeout = 0,
		IWebProxy? proxy = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( request );
		ArgumentException.ThrowIfNullOrEmpty( url );
		ArgumentNullException.ThrowIfNull( readStream );

		using CancellationTokenSource cts = RequestTimeout( timeout );
		using CancellationTokenRegistration link = token.CanBeCanceled
			? token.UnsafeRegister( static state => ( (CancellationTokenSource)state! ).Cancel(), cts )
			: default;
		HttpClient httpClient = HttpClientFor( proxy, pooled: !ServerClosesConnections( url ) );

		using HttpContent body = SerializeRequest( request );
		using HttpRequestMessage message = new( HttpMethod.Post, url )
		{
			Content = body,
		};
		using HttpResponseMessage response = await httpClient.SendAsync(
			message,
			HttpCompletionOption.ResponseHeadersRead,
			cts.Token ).ConfigureAwait( false );
		NoteConnectionReuse( url, response );
		response.EnsureSuccessStatusCode();
		Stream stream = await response.Content.ReadAsStreamAsync( cts.Token ).ConfigureAwait( false );
		await using( stream.ConfigureAwait( false ) ) {
			return await readStream( stream, cts.Token ).ConfigureAwait( false );
		}
	}

	internal static HttpContent SerializeRequest( JsonRpcRequest request )
	{
		using PooledBufferWriter buffer = new( 1024 );
		using( Utf8JsonWriter writer = new( buffer ) ) {
			writer.WriteStartObject();
			writer.WriteString( "jsonrpc", request.Version );
			writer.WriteString( "method", request.Method );
			writer.WriteStartObject( "params" );
			writer.WriteString( "service", request.Params.Service );
			writer.WriteString( "method", request.Params.Method );
			writer.WritePropertyName( "args" );
			WriteRpcValue( writer, request.Params.Args );
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		var (rented, length) = buffer.DetachBuffer();
		PooledJsonContent content = new( rented, length );
		content.Headers.ContentType = new MediaTypeHeaderValue( "application/json" ) { CharSet = "utf-8" };
		return content;
	}

	private sealed class PooledBufferWriter( int initialCapacity ) : IBufferWriter<byte>, IDisposable
	{
		private byte[]? _buffer = ArrayPool<byte>.Shared.Rent( Math.Max( 256, initialCapacity ) );
		private int _written;

		public void Advance( int count )
		{
			ArgumentOutOfRangeException.ThrowIfNegative( count );
			_written += count;
		}

		public Memory<byte> GetMemory( int sizeHint = 0 )
		{
			EnsureCapacity( sizeHint );
			return _buffer!.AsMemory( _written );
		}

		public Span<byte> GetSpan( int sizeHint = 0 )
		{
			EnsureCapacity( sizeHint );
			return _buffer!.AsSpan( _written );
		}

		public (byte[] Buffer, int Length) DetachBuffer()
		{
			byte[]? buf = Interlocked.Exchange( ref _buffer, null )
				?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			return (buf, _written);
		}

		public void Dispose()
		{
			if( Interlocked.Exchange( ref _buffer, null ) is { } buf )
				ArrayPool<byte>.Shared.Return( buf );
		}

		private void EnsureCapacity( int sizeHint )
		{
			byte[] current = _buffer ?? throw new ObjectDisposedException( nameof( PooledBufferWriter ) );
			int needed = Math.Max( sizeHint, 1 );
			if( current.Length - _written >= needed )
				return;

			int nextSize = Math.Max( current.Length * 2, _written + needed );
			byte[] next = ArrayPool<byte>.Shared.Rent( nextSize );
			current.AsSpan( 0, _written ).CopyTo( next );
			_buffer = next;
			ArrayPool<byte>.Shared.Return( current );
		}
	}

	private sealed class PooledJsonContent( byte[] buffer, int length ) : HttpContent
	{
		private byte[]? _buffer = buffer;
		private readonly int _length = length;

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context )
			=> SerializeToStreamAsync( stream, context, CancellationToken.None );

		private byte[] BufferOrThrow()
			=> Volatile.Read( ref _buffer ) ?? throw new ObjectDisposedException( nameof( PooledJsonContent ) );

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context, CancellationToken cancellationToken )
			=> stream.WriteAsync( BufferOrThrow().AsMemory( 0, _length ), cancellationToken ).AsTask();

		protected override Task<Stream> CreateContentReadStreamAsync( CancellationToken cancellationToken )
			=> Task.FromResult<Stream>( new MemoryStream( BufferOrThrow(), 0, _length, writable: false ) );

		protected override bool TryComputeLength( out long length )
		{
			length = _length;
			return true;
		}

		protected override void Dispose( bool disposing )
		{
			if( disposing && Interlocked.Exchange( ref _buffer, null ) is { } buf )
				ArrayPool<byte>.Shared.Return( buf );
			base.Dispose( disposing );
		}
	}

	private static void WriteRpcValue( Utf8JsonWriter writer, object? value )
	{
		if( value is null )
			writer.WriteNullValue();
		else if( value is bool b )
			writer.WriteBooleanValue( b );
		else if( value is string s )
			writer.WriteStringValue( s );
		else if( value is int or long or short or byte )
			writer.WriteNumberValue( Convert.ToInt64( value ) );
		else if( value is uint or ulong )
			writer.WriteNumberValue( Convert.ToUInt64( value ) );
		else if( value is float f )
			writer.WriteNumberValue( f );
		else if( value is double d )
			writer.WriteNumberValue( d );
		else if( value is decimal m )
			writer.WriteNumberValue( m );
		else if( value is byte[] bytes )
			writer.WriteBase64StringValue( bytes );
		else if( value is ReadOnlyMemory<byte> mem )
			writer.WriteBase64StringValue( mem.Span );
		else if( value is DateTime dt )
			writer.WriteStringValue( OdooValues.OutDateTime( dt ) );
		else if( value is DateTimeOffset dto )
			writer.WriteStringValue( dto );
		else if( value is Guid g )
			writer.WriteStringValue( g );
		else if( value is JsonElement je )
			je.WriteTo( writer );
		else if( value is JsonDocument jd )
			jd.RootElement.WriteTo( writer );
		else if( value is OdooDomain domain )
			WriteRpcValue( writer, domain.ToRpc() );
		else if( value is DomainTerm term )
			WriteRpcValue( writer, term.ToRpc() );
		else if( value is IReadOnlyDictionary<string, object?> roDict ) {
			writer.WriteStartObject();
			foreach( var (k, v) in roDict ) {
				writer.WritePropertyName( k );
				WriteRpcValue( writer, v );
			}
			writer.WriteEndObject();
		} else if( value is IDictionary dict ) {
			writer.WriteStartObject();
			foreach( DictionaryEntry entry in dict ) {
				writer.WritePropertyName( entry.Key?.ToString() ?? "" );
				WriteRpcValue( writer, entry.Value );
			}
			writer.WriteEndObject();
		} else if( value is IReadOnlyList<int> ints ) {
			writer.WriteStartArray();
			for( int i = 0; i < ints.Count; i++ ) {
				writer.WriteNumberValue( ints[ i ] );
			}
			writer.WriteEndArray();
		} else if( value is IEnumerable items ) {
			writer.WriteStartArray();
			foreach( object? item in items )
				WriteRpcValue( writer, item );
			writer.WriteEndArray();
		} else
			writer.WriteStringValue( value.ToString() );
	}

	internal static Result<T> ParseRpcResult<T>( JsonElement root, Func<JsonElement, Result<T>> mapResult )
	{
		if( root.ValueKind == JsonValueKind.Null )
			return Result<T>.Fail( "no response from the server" );
		if( root.ValueKind != JsonValueKind.Object )
			throw new JsonException( $"Expected JSON-RPC response object, got {root.ValueKind}." );
		if( JsonObjectCloner.TryKind( root, "error", JsonValueKind.Object, out JsonElement err ) )
			return Result<T>.Fail( ParseError( err ).Describe() );
		return mapResult( root.TryGetProperty( "result", out JsonElement res ) ? res : default );
	}

	internal static PdmResult<T> ParseRpcPdmResult<T>( JsonElement root, Func<JsonElement, PdmResult<T>> mapResult )
	{
		if( root.ValueKind == JsonValueKind.Null )
			return PdmResult<T>.Failure( PdmErrorCode.UpstreamUnavailable, "no response from the server", isRetryable: true );
		if( root.ValueKind != JsonValueKind.Object )
			throw new JsonException( $"Expected JSON-RPC response object, got {root.ValueKind}." );
		if( JsonObjectCloner.TryKind( root, "error", JsonValueKind.Object, out JsonElement err ) )
			return PdmResult<T>.Failure( ClassifyRpcError( ParseError( err ).ToRpcError() ) );
		return mapResult( root.TryGetProperty( "result", out JsonElement res ) ? res : default );
	}

	internal static PdmError ClassifyRpcError( OdooRpcError error )
	{
		string name = error.ExceptionName ?? string.Empty;
		string msg = error.Message ?? "Odoo RPC error";

		if( name.Contains( "AccessDenied", StringComparison.OrdinalIgnoreCase ) )
			return new PdmError( PdmErrorCode.Unauthenticated, msg );
		if( name.Contains( "AccessError", StringComparison.OrdinalIgnoreCase ) )
			return new PdmError( PdmErrorCode.Forbidden, msg );
		if( name.Contains( "MissingError", StringComparison.OrdinalIgnoreCase ) )
			return new PdmError( PdmErrorCode.NotFound, msg );
		if( name.Contains( "ValidationError", StringComparison.OrdinalIgnoreCase ) )
			return new PdmError( PdmErrorCode.ValidationFailed, msg );
		if( name.Contains( "UserError", StringComparison.OrdinalIgnoreCase ) ) {
			bool conflict = msg.Contains( "checked out", StringComparison.OrdinalIgnoreCase )
				|| msg.Contains( "checkout", StringComparison.OrdinalIgnoreCase )
				|| msg.Contains( "deleted", StringComparison.OrdinalIgnoreCase )
				|| msg.Contains( "conflict", StringComparison.OrdinalIgnoreCase );
			return new PdmError( conflict ? PdmErrorCode.Conflict : PdmErrorCode.UpstreamError, msg );
		}
		if( error.HttpStatus is HttpStatusCode.Unauthorized )
			return new PdmError( PdmErrorCode.Unauthenticated, msg );
		if( error.HttpStatus is HttpStatusCode.Forbidden )
			return new PdmError( PdmErrorCode.Forbidden, msg );
		if( error.HttpStatus is HttpStatusCode.NotFound )
			return new PdmError( PdmErrorCode.NotFound, msg );
		if( error.HttpStatus is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout )
			return new PdmError( PdmErrorCode.Timeout, msg, IsRetryable: true );
		if( error.HttpStatus is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable )
			return new PdmError( PdmErrorCode.UpstreamUnavailable, msg, IsRetryable: true );

		return new PdmError( PdmErrorCode.UpstreamError, msg );
	}

	internal static PdmError ClassifyException( Exception exception, CancellationToken callerToken = default )
	{
		if( exception is OperationCanceledException && callerToken.IsCancellationRequested )
			return new PdmError( PdmErrorCode.Cancelled, "Operation cancelled." );
		if( exception is TaskCanceledException or TimeoutException )
			return new PdmError( PdmErrorCode.Timeout, exception.Message, IsRetryable: true );
		if( exception is HttpRequestException http ) {
			if( http.StatusCode is { } code )
				return ClassifyRpcError( new OdooRpcError( null, http.Message, null, code ) );
			return new PdmError( PdmErrorCode.UpstreamUnavailable, http.Message, IsRetryable: true );
		}
		if( exception is IOException or HttpIOException )
			return new PdmError( PdmErrorCode.UpstreamUnavailable, exception.Message, IsRetryable: true );
		return new PdmError( PdmErrorCode.UpstreamError, exception.Message );
	}

	internal static JsonRpcResponse? ParseResponse( JsonElement root )
	{
		if( root.ValueKind == JsonValueKind.Null )
			return null;
		if( root.ValueKind != JsonValueKind.Object )
			throw new JsonException( $"Expected JSON-RPC response object, got {root.ValueKind}." );

		return new() {
			Version = JsonObjectCloner.OptionalString( root, "jsonrpc" ),
			ID = root.TryGetProperty( "id", out JsonElement id ) ? id.ValueKind switch {
				JsonValueKind.String => id.GetString(),
				JsonValueKind.Null or JsonValueKind.Undefined => null,
				_ => id.GetRawText(),
			} : null,
			Result = root.TryGetProperty( "result", out JsonElement res ) ? res.Clone() : null,
			Error = JsonObjectCloner.TryKind( root, "error", JsonValueKind.Object, out JsonElement err ) ? ParseError( err ) : null,
		};
	}

	private static JsonRpcError ParseError( JsonElement err )
		=> new() {
			Message = JsonObjectCloner.OptionalString( err, "message" ),
			Code = err.TryGetProperty( "code", out JsonElement code ) ? code.Clone() : null,
			Data = JsonObjectCloner.TryKind( err, "data", JsonValueKind.Object, out JsonElement data ) ? ParseErrorData( data ) : null,
		};

	private static JsonRpcData ParseErrorData( JsonElement data )
		=> new() {
			Name = JsonObjectCloner.OptionalString( data, "name" ),
			Debug = JsonObjectCloner.OptionalString( data, "debug" ),
			Message = JsonObjectCloner.OptionalString( data, "message" ),
			Args = JsonObjectCloner.TryKind( data, "arguments", JsonValueKind.Array, out JsonElement args )
				? [ .. args.EnumerateArray().Select( OdooValues.FromJson ) ]
				: null,
			Context = JsonObjectCloner.TryKind( data, "context", JsonValueKind.Object, out JsonElement ctx )
				? JsonObjectCloner.CloneObjectProperties( ctx )
				: null,
		};
}