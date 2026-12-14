using System.Buffers;
using System.Collections;
using System.Text.Json;

using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

internal readonly record struct FlatRemoteDirectory( int Id, int ParentId, string Name, bool IsDeleted );

/// <summary>Paged integer list backed by 64 KB SOH arrays (16,384 ints per page) to avoid LOH allocations.</summary>
internal sealed class PagedIntList : IReadOnlyList<int>
{
	internal const int PageSize = 16_384;
	private const int PageShift = 14;
	private const int PageMask = PageSize - 1;

	private readonly List<int[]> _pages = [];
	private int _count;

	public int Count => this._count;

	public int this[ int index ] {
		get {
			if( ( uint )index >= ( uint )this._count ) {
				throw new ArgumentOutOfRangeException( nameof( index ) );
			}
			return this._pages[ index >> PageShift ][ index & PageMask ];
		}
	}

	public void Add( int value )
	{
		int pageIdx = this._count >> PageShift;
		int slotIdx = this._count & PageMask;
		if( pageIdx == this._pages.Count ) {
			this._pages.Add( new int[ PageSize ] );
		}
		this._pages[ pageIdx ][ slotIdx ] = value;
		this._count++;
	}

	public int[] CopySlice( int offset, int maxCount )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( offset );
		ArgumentOutOfRangeException.ThrowIfNegative( maxCount );
		if( offset > this._count ) {
			throw new ArgumentOutOfRangeException( nameof( offset ) );
		}

		int count = Math.Min( maxCount, this._count - offset );
		if( count == 0 ) {
			return [];
		}

		int[] result = new int[ count ];
		int remaining = count;
		int srcPos = offset;
		int dstPos = 0;
		while( remaining > 0 ) {
			int pageIdx = srcPos >> PageShift;
			int slotIdx = srcPos & PageMask;
			int toCopy = Math.Min( remaining, PageSize - slotIdx );
			Array.Copy( this._pages[ pageIdx ], slotIdx, result, dstPos, toCopy );
			srcPos += toCopy;
			dstPos += toCopy;
			remaining -= toCopy;
		}
		return result;
	}

	public IEnumerator<int> GetEnumerator()
	{
		for( int i = 0; i < this._count; i++ ) {
			yield return this._pages[ i >> PageShift ][ i & PageMask ];
		}
	}

	IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
}

/// <summary>Streaming 64 KB pooled <see cref="Utf8JsonReader"/> parser for Odoo JSON-RPC 2.0 responses.</summary>
internal static class OdooStreamJsonReader
{
	private const int InitialBufferSize = 65_536;
	private const int MaxBufferSize = 16 * 1024 * 1024;

	private enum ResultTarget
	{
		IntPages,
		FlatDirectories,
	}

	private enum ReaderPhase
	{
		ExpectRoot,
		RootObject,
		ErrorValue,
		ErrorObject,
		ErrorCodeValue,
		ErrorMessageValue,
		ErrorDataValue,
		ErrorDataObject,
		ErrorDataNameValue,
		ErrorDataMessageValue,
		ResultValue,
		IntPagesArray,
		FlatDirArray,
		FlatDirObject,
		FlatDirIdValue,
		FlatDirNameValue,
		FlatDirDeletedValue,
		FlatDirParentIdValue,
		FlatDirParentArrayFirst,
		FlatDirParentArrayRest,
		SkipValue,
		Done,
	}

	internal static ValueTask<Result<PagedIntList>> ReadIntPagesAsync(
		Stream stream,
		CancellationToken token = default )
		=> ReadEnvelopeAsync(
			stream,
			ResultTarget.IntPages,
			static state => Result<PagedIntList>.Success( state.IntPages ?? new PagedIntList() ),
			token );

	internal static ValueTask<Result<FlatRemoteDirectory[]>> ReadFlatDirectoryChunkAsync(
		Stream stream,
		CancellationToken token = default )
		=> ReadEnvelopeAsync(
			stream,
			ResultTarget.FlatDirectories,
			static state => Result<FlatRemoteDirectory[]>.Success(
				state.Directories is { Count: > 0 } list ? [ .. list ] : [] ),
			token );

	private static async ValueTask<Result<T>> ReadEnvelopeAsync<T>(
		Stream stream,
		ResultTarget target,
		Func<ParserState, Result<T>> buildResult,
		CancellationToken token )
	{
		ArgumentNullException.ThrowIfNull( stream );

		byte[] buffer = ArrayPool<byte>.Shared.Rent( InitialBufferSize );
		try {
			JsonReaderState readerState = new( new JsonReaderOptions { MaxDepth = 512 } );
			ParserState state = new( target );
			int unread = 0;
			bool isFinalBlock = false;
			bool checkedBom = false;

			while( !isFinalBlock && state.Phase != ReaderPhase.Done && state.FailureReason is null ) {
				if( unread == buffer.Length ) {
					if( buffer.Length >= MaxBufferSize ) {
						return Result<T>.Fail( "JSON-RPC response token exceeds maximum supported buffer size." );
					}
					int nextSize = Math.Min( MaxBufferSize, buffer.Length * 2 );
					byte[] larger = ArrayPool<byte>.Shared.Rent( nextSize );
					Buffer.BlockCopy( buffer, 0, larger, 0, unread );
					ArrayPool<byte>.Shared.Return( buffer );
					buffer = larger;
				}

				int bytesRead = await stream.ReadAsync( buffer.AsMemory( unread ), token ).ConfigureAwait( false );
				if( bytesRead == 0 ) {
					isFinalBlock = true;
				}

				int totalBytes = unread + bytesRead;
				if( !checkedBom ) {
					if( totalBytes < 3 && !isFinalBlock ) {
						unread = totalBytes;
						continue;
					}
					checkedBom = true;
					if( totalBytes >= 3 && buffer[ 0 ] == 0xEF && buffer[ 1 ] == 0xBB && buffer[ 2 ] == 0xBF ) {
						Buffer.BlockCopy( buffer, 3, buffer, 0, totalBytes - 3 );
						totalBytes -= 3;
					}
				}

				if( totalBytes == 0 && isFinalBlock ) {
					break;
				}

				int consumed = ParseSpan( buffer.AsSpan( 0, totalBytes ), isFinalBlock, ref readerState, state );
				unread = totalBytes - consumed;
				if( unread > 0 && consumed > 0 ) {
					Buffer.BlockCopy( buffer, consumed, buffer, 0, unread );
				}
			}

			if( state.FailureReason is { } failure ) {
				return Result<T>.Fail( failure );
			}
			if( state.Phase != ReaderPhase.Done ) {
				return Result<T>.Fail( state.SawRootToken ? "Truncated JSON-RPC response." : "no response from the server" );
			}
			if( state.HasError ) {
				return Result<T>.Fail( state.FormatError() );
			}
			return buildResult( state );
		} catch( JsonException ex ) {
			return Result<T>.Fail( $"Invalid JSON-RPC response: {ex.Message}" );
		} finally {
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	private static int ParseSpan(
		ReadOnlySpan<byte> data,
		bool isFinalBlock,
		ref JsonReaderState readerState,
		ParserState state )
	{
		Utf8JsonReader reader = new( data, isFinalBlock, readerState );
		while( state.Phase != ReaderPhase.Done && state.FailureReason is null && reader.Read() ) {
			state.SawRootToken = true;
			AdvanceToken( ref reader, state );
		}
		readerState = reader.CurrentState;
		return ( int )reader.BytesConsumed;
	}

	private static void AdvanceToken( ref Utf8JsonReader reader, ParserState state )
	{
		JsonTokenType token = reader.TokenType;
		switch( state.Phase ) {
			case ReaderPhase.ExpectRoot:
			if( token == JsonTokenType.StartObject ) {
				state.Phase = ReaderPhase.RootObject;
			} else if( token == JsonTokenType.Null ) {
				state.FailureReason = "no response from the server";
			} else {
				state.FailureReason = $"Expected JSON-RPC response object, got {token}.";
			}
			break;

			case ReaderPhase.RootObject:
			if( token == JsonTokenType.EndObject ) {
				state.Phase = ReaderPhase.Done;
			} else if( token == JsonTokenType.PropertyName ) {
				if( reader.ValueTextEquals( "error"u8 ) ) {
					state.Phase = ReaderPhase.ErrorValue;
				} else if( reader.ValueTextEquals( "result"u8 ) ) {
					state.Phase = ReaderPhase.ResultValue;
				} else {
					state.BeginSkip( ReaderPhase.RootObject );
				}
			}
			break;

			case ReaderPhase.ErrorValue:
			if( token == JsonTokenType.StartObject ) {
				state.HasError = true;
				state.Phase = ReaderPhase.ErrorObject;
			} else if( token is JsonTokenType.Null or JsonTokenType.False ) {
				state.Phase = ReaderPhase.RootObject;
			} else {
				state.FailureReason = $"Expected JSON-RPC error object, got {token}.";
			}
			break;

			case ReaderPhase.ErrorObject:
			if( token == JsonTokenType.EndObject ) {
				state.Phase = ReaderPhase.RootObject;
			} else if( token == JsonTokenType.PropertyName ) {
				if( reader.ValueTextEquals( "code"u8 ) ) {
					state.Phase = ReaderPhase.ErrorCodeValue;
				} else if( reader.ValueTextEquals( "message"u8 ) ) {
					state.Phase = ReaderPhase.ErrorMessageValue;
				} else if( reader.ValueTextEquals( "data"u8 ) ) {
					state.Phase = ReaderPhase.ErrorDataValue;
				} else {
					state.BeginSkip( ReaderPhase.ErrorObject );
				}
			}
			break;

			case ReaderPhase.ErrorCodeValue:
			if( token == JsonTokenType.Number && reader.TryGetInt32( out int code ) ) {
				state.ErrorCode = code;
				state.Phase = ReaderPhase.ErrorObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.ErrorObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.Phase = ReaderPhase.ErrorObject;
			}
			break;

			case ReaderPhase.ErrorMessageValue:
			if( token == JsonTokenType.String ) {
				state.ErrorMessage = reader.GetString();
				state.Phase = ReaderPhase.ErrorObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.ErrorObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.Phase = ReaderPhase.ErrorObject;
			}
			break;

			case ReaderPhase.ErrorDataValue:
			if( token == JsonTokenType.StartObject ) {
				state.Phase = ReaderPhase.ErrorDataObject;
			} else if( token == JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.ErrorObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.Phase = ReaderPhase.ErrorObject;
			}
			break;

			case ReaderPhase.ErrorDataObject:
			if( token == JsonTokenType.EndObject ) {
				state.Phase = ReaderPhase.ErrorObject;
			} else if( token == JsonTokenType.PropertyName ) {
				if( reader.ValueTextEquals( "name"u8 ) ) {
					state.Phase = ReaderPhase.ErrorDataNameValue;
				} else if( reader.ValueTextEquals( "message"u8 ) ) {
					state.Phase = ReaderPhase.ErrorDataMessageValue;
				} else {
					state.BeginSkip( ReaderPhase.ErrorDataObject );
				}
			}
			break;

			case ReaderPhase.ErrorDataNameValue:
			if( token == JsonTokenType.String ) {
				state.ErrorDataName = reader.GetString();
				state.Phase = ReaderPhase.ErrorDataObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.ErrorDataObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.Phase = ReaderPhase.ErrorDataObject;
			}
			break;

			case ReaderPhase.ErrorDataMessageValue:
			if( token == JsonTokenType.String ) {
				state.ErrorDataMessage = reader.GetString();
				state.Phase = ReaderPhase.ErrorDataObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.ErrorDataObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.Phase = ReaderPhase.ErrorDataObject;
			}
			break;

			case ReaderPhase.ResultValue:
			if( token == JsonTokenType.StartArray ) {
				if( state.Target == ResultTarget.IntPages ) {
					state.IntPages ??= new PagedIntList();
					state.Phase = ReaderPhase.IntPagesArray;
				} else {
					state.Directories ??= [];
					state.Phase = ReaderPhase.FlatDirArray;
				}
			} else if( token is JsonTokenType.Null or JsonTokenType.False ) {
				state.Phase = ReaderPhase.RootObject;
			} else {
				state.FailureReason = $"Expected JSON-RPC array result, got {token}.";
			}
			break;

			case ReaderPhase.IntPagesArray:
			if( token == JsonTokenType.EndArray ) {
				state.Phase = ReaderPhase.RootObject;
			} else if( token == JsonTokenType.Number && reader.TryGetInt32( out int id ) ) {
				state.IntPages!.Add( id );
			} else {
				state.FailureReason = $"Expected integer ID in search result, got {token}.";
			}
			break;

			case ReaderPhase.FlatDirArray:
			if( token == JsonTokenType.EndArray ) {
				state.Phase = ReaderPhase.RootObject;
			} else if( token == JsonTokenType.StartObject ) {
				state.ResetFlatDir();
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token == JsonTokenType.Null ) {
				// Skip null array element.
			} else {
				state.FailureReason = $"Expected directory object in array, got {token}.";
			}
			break;

			case ReaderPhase.FlatDirObject:
			if( token == JsonTokenType.EndObject ) {
				state.Directories!.Add( new FlatRemoteDirectory(
					state.CurrentId,
					state.CurrentParentId,
					state.CurrentName ?? string.Empty,
					state.CurrentDeleted ) );
				state.Phase = ReaderPhase.FlatDirArray;
			} else if( token == JsonTokenType.PropertyName ) {
				if( reader.ValueTextEquals( "id"u8 ) ) {
					state.Phase = ReaderPhase.FlatDirIdValue;
				} else if( reader.ValueTextEquals( "name"u8 ) ) {
					state.Phase = ReaderPhase.FlatDirNameValue;
				} else if( reader.ValueTextEquals( "parent_id"u8 ) ) {
					state.Phase = ReaderPhase.FlatDirParentIdValue;
				} else if( reader.ValueTextEquals( "deleted"u8 ) ) {
					state.Phase = ReaderPhase.FlatDirDeletedValue;
				} else {
					state.BeginSkip( ReaderPhase.FlatDirObject );
				}
			}
			break;

			case ReaderPhase.FlatDirIdValue:
			if( token == JsonTokenType.Number && reader.TryGetInt32( out int dirId ) ) {
				state.CurrentId = dirId;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.Null or JsonTokenType.False ) {
				state.CurrentId = 0;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.FlatDirObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.FailureReason = $"Expected integer directory id, got {token}.";
			}
			break;

			case ReaderPhase.FlatDirNameValue:
			if( token == JsonTokenType.String ) {
				state.CurrentName = reader.GetString();
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.False or JsonTokenType.Null ) {
				state.CurrentName = string.Empty;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.FlatDirObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.FailureReason = $"Expected string directory name, got {token}.";
			}
			break;

			case ReaderPhase.FlatDirDeletedValue:
			if( token == JsonTokenType.True ) {
				state.CurrentDeleted = true;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.False or JsonTokenType.Null ) {
				state.CurrentDeleted = false;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.FlatDirObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.FailureReason = $"Expected boolean deleted flag, got {token}.";
			}
			break;

			case ReaderPhase.FlatDirParentIdValue:
			if( token == JsonTokenType.StartArray ) {
				state.Phase = ReaderPhase.FlatDirParentArrayFirst;
			} else if( token == JsonTokenType.Number && reader.TryGetInt32( out int parentId ) ) {
				state.CurrentParentId = parentId;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.False or JsonTokenType.Null ) {
				state.CurrentParentId = 0;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token == JsonTokenType.StartObject ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.FlatDirObject;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.FailureReason = $"Expected Many2One parent_id, got {token}.";
			}
			break;

			case ReaderPhase.FlatDirParentArrayFirst:
			if( token == JsonTokenType.EndArray ) {
				state.CurrentParentId = 0;
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token == JsonTokenType.Number && reader.TryGetInt32( out int tupleParentId ) ) {
				state.CurrentParentId = tupleParentId;
				state.Phase = ReaderPhase.FlatDirParentArrayRest;
			} else if( token is JsonTokenType.False or JsonTokenType.Null ) {
				state.CurrentParentId = 0;
				state.Phase = ReaderPhase.FlatDirParentArrayRest;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.FlatDirParentArrayRest;
				state.Phase = ReaderPhase.SkipValue;
			} else {
				state.CurrentParentId = 0;
				state.Phase = ReaderPhase.FlatDirParentArrayRest;
			}
			break;

			case ReaderPhase.FlatDirParentArrayRest:
			if( token == JsonTokenType.EndArray ) {
				state.Phase = ReaderPhase.FlatDirObject;
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth = 1;
				state.ReturnPhase = ReaderPhase.FlatDirParentArrayRest;
				state.Phase = ReaderPhase.SkipValue;
			}
			break;

			case ReaderPhase.SkipValue:
			if( state.SkipDepth == 0 ) {
				if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
					state.SkipDepth = 1;
				} else {
					state.Phase = state.ReturnPhase;
				}
			} else if( token is JsonTokenType.StartObject or JsonTokenType.StartArray ) {
				state.SkipDepth++;
			} else if( token is JsonTokenType.EndObject or JsonTokenType.EndArray ) {
				state.SkipDepth--;
				if( state.SkipDepth == 0 ) {
					state.Phase = state.ReturnPhase;
				}
			}
			break;
		}
	}

	private sealed class ParserState( ResultTarget target )
	{
		public ResultTarget Target { get; } = target;
		public ReaderPhase Phase { get; set; } = ReaderPhase.ExpectRoot;
		public ReaderPhase ReturnPhase { get; set; }
		public int SkipDepth { get; set; }
		public bool SawRootToken { get; set; }
		public string? FailureReason { get; set; }

		public bool HasError { get; set; }
		public int? ErrorCode { get; set; }
		public string? ErrorMessage { get; set; }
		public string? ErrorDataName { get; set; }
		public string? ErrorDataMessage { get; set; }

		public PagedIntList? IntPages { get; set; }
		public List<FlatRemoteDirectory>? Directories { get; set; }

		public int CurrentId { get; set; }
		public int CurrentParentId { get; set; }
		public string? CurrentName { get; set; }
		public bool CurrentDeleted { get; set; }

		public void BeginSkip( ReaderPhase returnPhase )
		{
			this.ReturnPhase = returnPhase;
			this.SkipDepth = 0;
			this.Phase = ReaderPhase.SkipValue;
		}

		public void ResetFlatDir()
		{
			this.CurrentId = 0;
			this.CurrentParentId = 0;
			this.CurrentName = null;
			this.CurrentDeleted = false;
		}

		public string FormatError()
		{
			if( !string.IsNullOrEmpty( this.ErrorDataMessage ) ) {
				return string.IsNullOrEmpty( this.ErrorDataName )
					? this.ErrorDataMessage
					: $"{this.ErrorDataName}: {this.ErrorDataMessage}";
			}
			if( !string.IsNullOrEmpty( this.ErrorMessage ) ) {
				return this.ErrorMessage;
			}
			return this.ErrorCode is int code ? $"RPC error {code}" : "unknown error";
		}
	}
}