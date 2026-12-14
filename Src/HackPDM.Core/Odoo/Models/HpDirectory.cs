using System.Text.Json;

using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

public sealed class HpDirectory : HpRecord<HpDirectory>, IOdooModel<HpDirectory>
{
	internal const int FlatDirectoryChunkSize = 10_000;
	private static readonly string[] s_flatDirectoryFields = [ nameof( name ), nameof( parent_id ), nameof( deleted ) ];

	public static string ModelName => "hp.directory";
	public static OdooFieldMap<HpDirectory> FieldMap { get; } = new(
		OdooField<HpDirectory>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpDirectory>.String( nameof( parent_path ), static ( r, v ) => r.parent_path = v, static r => r.parent_path ),
		OdooField<HpDirectory>.Many2One( nameof( parent_id ), static ( r, v ) => r.parent_id = v, static r => r.parent_id ),
		OdooField<HpDirectory>.Many2One( nameof( default_cat ), static ( r, v ) => r.default_cat = v, static r => r.default_cat ),
		OdooField<HpDirectory>.Bool( nameof( deleted ), static ( r, v ) => r.deleted = v, static r => r.deleted ),
		OdooField<HpDirectory>.Bool( nameof( sandboxed ), static ( r, v ) => r.sandboxed = v, static r => r.sandboxed ) );

	public string? name { get; set; }
	public string? parent_path { get; set; }
	public Many2One? parent_id { get; set; }
	public Many2One? default_cat { get; set; }
	public bool? deleted { get; set; }
	public bool? sandboxed { get; set; }

	internal static async Task<Result<LastAvailableDirectory>> LastAvailableDirectory( IReadOnlyList<string> paths, CancellationToken token = default )
	{
		Result<OdooRow> last = await OdooRpc.ExecuteAsync<OdooRow>( ModelName, "last_available_directory", [ paths ], OdooRpc.LongTimeout, token ).ConfigureAwait( false );
		return last.Map( row => new LastAvailableDirectory( row?.Int( "index" ) ?? 0, row?.Int( "dir_id" ) ?? 1 ) );
	}

	internal static async Task<HpDirectory[]?> CreateNew( IEnumerable<string> paths, CancellationToken token = default )
	{
		List<string> path = [ PwaPaths.Root, .. paths ];
		LastAvailableDirectory last = ( await LastAvailableDirectory( path, token ).ConfigureAwait( false ) ).Unwrap();
		int nextIndex = last.Index + 1;
		if( nextIndex >= path.Count )
			return await GetRecordByIdAsync( last.DirectoryId, token: token ).ConfigureAwait( false ) is { } existing ? [ existing ] : null;

		Many2One? defaultCategory = OdooDefaults.Instance.Lookups.HpCategories?.Any( c => c.id == 1 ) is true ? 1 : null;
		HpDirectory[] directories = new HpDirectory[ path.Count - nextIndex ];
		int lastParentId = last.DirectoryId;

		for( int i = nextIndex; i < path.Count; i++ ) {
			token.ThrowIfCancellationRequested();
			HpDirectory newDirectory = new()
			{
				name = path[ i ],
				parent_id = lastParentId,
				sandboxed = false,
				deleted = false,
				default_cat = defaultCategory,
			};
			if( await newDirectory.CreateAsync( false, token: token ).ConfigureAwait( false ) == 0 )
				throw new InvalidOperationException( $"directory '{path[ i ]}' not created: {newDirectory.LastError}" );

			directories[ i - nextIndex ] = newDirectory;
			lastParentId = newDirectory.id ?? 0;
		}
		return directories;
	}

	internal static Task<Result<PagedIntList>> SearchSubdirectoryIdsAsync(
		int rootId,
		bool includeDeleted,
		CancellationToken token = default )
	{
		if( rootId <= 0 ) {
			return Task.FromResult( Result<PagedIntList>.Fail( "invalid root directory id" ) );
		}

		OdooDomain domain = includeDeleted
			? OdooDomain.Where( nameof( id ), Operators.ChildOf, rootId )
			: OdooDomain.Where( nameof( id ), Operators.ChildOf, rootId ).And( nameof( deleted ), Operators.NotEqual, true );
		return OdooRpc.SearchIdsPagedAsync( ModelName, domain, OdooRpc.BulkTimeout, token );
	}

	internal static async Task<Result<FlatRemoteDirectory[][]>> FetchFlatDirectoryChunksAsync(
		PagedIntList ids,
		IProgress<string>? progress,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( ids );
		if( ids.Count == 0 ) {
			return Result<FlatRemoteDirectory[][]>.Success( [] );
		}

		using CancellationTokenSource siblingCts = CancellationTokenSource.CreateLinkedTokenSource( token );
		int completed = 0;
		int total = ids.Count;
		long lastReportTick = Environment.TickCount64;
		Lock progressGate = new();
		string? firstError = null;

		try {
			Result<FlatRemoteDirectory[]>[] results = await OdooRpc.FetchChunksAsync(
				ids,
				FlatDirectoryChunkSize,
				pause: null,
				async ( chunk, ct ) => {
					Result<FlatRemoteDirectory[]> chunkRes = await OdooRpc.ExecuteStreamAsync(
						ModelName,
						"read",
						[ chunk, s_flatDirectoryFields ],
						OdooStreamJsonReader.ReadFlatDirectoryChunkAsync,
						OdooRpc.BulkTimeout,
						ct ).ConfigureAwait( false );

					if( !chunkRes.Ok ) {
						Interlocked.CompareExchange( ref firstError, chunkRes.Error, null );
						siblingCts.Cancel();
						return chunkRes;
					}

					int done = Interlocked.Add( ref completed, chunk.Count );
					if( progress is not null ) {
						bool shouldReport = false;
						lock( progressGate ) {
							long now = Environment.TickCount64;
							if( done >= total || ( now - lastReportTick ) >= 100 ) {
								lastReportTick = now;
								shouldReport = true;
							}
						}
						if( shouldReport ) {
							progress.Report( $"Loading folders ({done:N0}/{total:N0})…" );
						}
					}

					return chunkRes;
				},
				siblingCts.Token ).ConfigureAwait( false );

			if( Volatile.Read( ref firstError ) is { } recordedError ) {
				return Result<FlatRemoteDirectory[][]>.Fail( recordedError );
			}

			FlatRemoteDirectory[][] chunks = new FlatRemoteDirectory[ results.Length ][];
			for( int i = 0; i < results.Length; i++ ) {
				Result<FlatRemoteDirectory[]> batch = results[ i ];
				if( !batch.Ok ) {
					return Result<FlatRemoteDirectory[][]>.Fail( batch.Error );
				}
				chunks[ i ] = batch.Value ?? [];
			}
			return Result<FlatRemoteDirectory[][]>.Success( chunks );
		} catch( OperationCanceledException ) when( !token.IsCancellationRequested ) {
			return Result<FlatRemoteDirectory[][]>.Fail( Volatile.Read( ref firstError ) ?? "Failed fetching directory chunks." );
		}
	}

	public Task<Result<SubdirectoryDto>> GetSubdirectoriesAsync(
		bool withEntries = true,
		CancellationToken token = default )
		=> this.GetSubdirectoriesAsync( withEntries, includeDeleted: false, token );

	public async Task<Result<SubdirectoryDto>> GetSubdirectoriesAsync(
		bool withEntries,
		bool includeDeleted,
		CancellationToken token = default )
	{
		if( !this.IsRecord || this.id is not int directoryId ) {
			return Result<SubdirectoryDto>.Fail( "not a directory read from the server" );
		}

		if( !withEntries ) {
			Result<PagedIntList> idsRes = await SearchSubdirectoryIdsAsync( directoryId, includeDeleted, token ).ConfigureAwait( false );
			if( !idsRes.Ok ) {
				return Result<SubdirectoryDto>.Fail( idsRes.Error );
			}

			PagedIntList ids = idsRes.Value ?? new PagedIntList();
			Result<FlatRemoteDirectory[][]> chunksRes = await FetchFlatDirectoryChunksAsync( ids, progress: null, token ).ConfigureAwait( false );
			if( !chunksRes.Ok ) {
				return Result<SubdirectoryDto>.Fail( chunksRes.Error );
			}

			return Result<SubdirectoryDto>.Success( AssembleFlatSubdirectories(
				directoryId,
				this.name ?? "",
				this.deleted is true,
				includeDeleted,
				chunksRes.Value ?? [],
				token ) );
		}

		if( !includeDeleted ) {
			Result<OdooRow> tree = await OdooRpc.ExecuteAsync<OdooRow>(
				ModelName,
				"get_children_directories_by_id",
				[ directoryId, withEntries ],
				OdooRpc.BulkTimeout,
				token,
				retryTransient: false ).ConfigureAwait( false );
			return tree.Map( static row => SubdirectoryDto.FromRow( row ?? [] ) );
		}

		Result<HpDirectory[]> dirsRes = await Repository<HpDirectory>.SearchReadAsync(
			OdooDomain.Where( nameof( id ), Operators.ChildOf, directoryId ),
			FieldSelection.Only( [ nameof( name ), nameof( parent_id ), nameof( deleted ) ] ),
			timeoutMs: OdooRpc.BulkTimeout,
			token: token ).ConfigureAwait( false );
		if( !dirsRes.Ok ) {
			return Result<SubdirectoryDto>.Fail( dirsRes.Error );
		}

		HpDirectory[] rows = dirsRes.Value ?? [];
		Dictionary<int, (string Name, bool IsDeleted)> nodes = new( rows.Length );
		Dictionary<int, List<int>> childrenByParent = [];
		foreach( HpDirectory row in rows ) {
			if( row.id is not int rowId || rowId <= 0 ) {
				continue;
			}
			if( !nodes.TryAdd( rowId, (row.name ?? "", row.deleted is true) ) ) {
				continue;
			}
			if( row.parent_id?.id is int parentId and > 0 && rowId != directoryId ) {
				if( !childrenByParent.TryGetValue( parentId, out List<int>? list ) ) {
					childrenByParent[ parentId ] = list = [];
				}
				list.Add( rowId );
			}
		}

		if( !nodes.ContainsKey( directoryId ) ) {
			return Result<SubdirectoryDto>.Success( new SubdirectoryDto( directoryId, this.name ?? "", [], [], IsDeleted: this.deleted is true ) );
		}

		Dictionary<int, IReadOnlyList<RemoteEntryDto>> entriesByDir = [];
		foreach( int dirId in nodes.Keys ) {
			token.ThrowIfCancellationRequested();
			Result<IReadOnlyList<RemoteEntryDto>> dirEntries = await GetEntriesAsync( dirId, showInActive: true, token ).ConfigureAwait( false );
			if( dirEntries.Ok && dirEntries.Value is { Count: > 0 } loaded ) {
				entriesByDir[ dirId ] = loaded;
			}
		}

		return Result<SubdirectoryDto>.Success( BuildSubdirectoryDtoIterative( directoryId, nodes, childrenByParent, entriesByDir, token ) );
	}

	private static SubdirectoryDto AssembleFlatSubdirectories(
		int rootId,
		string rootName,
		bool rootDeletedFallback,
		bool includeDeleted,
		FlatRemoteDirectory[][] chunks,
		CancellationToken token )
	{
		int totalCount = 0;
		for( int i = 0; i < chunks.Length; i++ ) {
			totalCount += chunks[ i ].Length;
		}

		Dictionary<int, (string Name, bool IsDeleted)> nodes = new( totalCount );
		Dictionary<int, List<int>> childrenByParent = [];

		for( int c = 0; c < chunks.Length; c++ ) {
			FlatRemoteDirectory[] chunk = chunks[ c ];
			for( int i = 0; i < chunk.Length; i++ ) {
				token.ThrowIfCancellationRequested();
				FlatRemoteDirectory dir = chunk[ i ];
				if( dir.Id <= 0 ) {
					continue;
				}
				if( !includeDeleted && dir.IsDeleted && dir.Id != rootId ) {
					continue;
				}
				if( !nodes.TryAdd( dir.Id, (dir.Name, dir.IsDeleted) ) ) {
					continue;
				}
				if( dir.ParentId > 0 && dir.Id != rootId ) {
					if( !childrenByParent.TryGetValue( dir.ParentId, out List<int>? list ) ) {
						childrenByParent[ dir.ParentId ] = list = [];
					}
					list.Add( dir.Id );
				}
			}
		}

		if( !nodes.ContainsKey( rootId ) ) {
			return new SubdirectoryDto( rootId, rootName, [], [], IsDeleted: rootDeletedFallback );
		}

		return BuildSubdirectoryDtoIterative( rootId, nodes, childrenByParent, entriesByDir: null, token );
	}

	private static SubdirectoryDto BuildSubdirectoryDtoIterative(
		int rootId,
		Dictionary<int, (string Name, bool IsDeleted)> nodes,
		Dictionary<int, List<int>> childrenByParent,
		Dictionary<int, IReadOnlyList<RemoteEntryDto>>? entriesByDir,
		CancellationToken token )
	{
		List<int> order = [];
		HashSet<int> visited = [ rootId ];
		Stack<int> stack = new();
		stack.Push( rootId );

		while( stack.Count > 0 ) {
			token.ThrowIfCancellationRequested();
			int dirId = stack.Pop();
			order.Add( dirId );
			if( !childrenByParent.TryGetValue( dirId, out List<int>? kids ) ) {
				continue;
			}
			kids.Sort();
			for( int i = kids.Count - 1; i >= 0; i-- ) {
				int kidId = kids[ i ];
				if( nodes.ContainsKey( kidId ) && visited.Add( kidId ) ) {
					stack.Push( kidId );
				}
			}
		}

		Dictionary<int, SubdirectoryDto> built = new( order.Count );
		for( int i = order.Count - 1; i >= 0; i-- ) {
			token.ThrowIfCancellationRequested();
			int dirId = order[ i ];
			(string dirName, bool isDeleted) = nodes[ dirId ];
			SubdirectoryDto[] childDtos = [];
			if( childrenByParent.TryGetValue( dirId, out List<int>? kids ) && kids.Count > 0 ) {
				List<SubdirectoryDto> collected = new( kids.Count );
				for( int k = 0; k < kids.Count; k++ ) {
					if( built.Remove( kids[ k ], out SubdirectoryDto? childDto ) ) {
						collected.Add( childDto );
					}
				}
				if( collected.Count > 0 ) {
					childDtos = [ .. collected ];
				}
			}

			IReadOnlyList<RemoteEntryDto> entries = entriesByDir is not null && entriesByDir.TryGetValue( dirId, out IReadOnlyList<RemoteEntryDto>? found )
				? found
				: [];
			built[ dirId ] = new SubdirectoryDto( dirId, dirName, childDtos, entries, IsDeleted: isDeleted );
		}

		return built[ rootId ];
	}

	public static async Task<Result<IReadOnlyList<int>>> RestoreAsync(
		IReadOnlyList<int> dirIds,
		bool recursive = true,
		CancellationToken ct = default )
	{
		if( dirIds is null )
			return Result<IReadOnlyList<int>>.Fail( "no directories specified" );
		int[] validIds = [ .. dirIds.Where( static id => id > 0 ).Distinct() ];
		if( validIds.Length == 0 )
			return Result<IReadOnlyList<int>>.Success( [] );

		return await OdooRpc.ExecuteAndParseAsync(
			ModelName,
			"restore",
			[ validIds, recursive ],
			json => Result<IReadOnlyList<int>>.Success( ParseRestoredDirectoryIds( json, validIds ) ),
			OdooRpc.LongTimeout,
			ct ).ConfigureAwait( false );
	}

	private static IReadOnlyList<int> ParseRestoredDirectoryIds( JsonElement json, IReadOnlyList<int> requestedIds )
	{
		if( json.ValueKind == JsonValueKind.Object ) {
			if( json.TryGetProperty( "restored_dir_ids", out JsonElement dirIdsEl ) && dirIdsEl.ValueKind == JsonValueKind.Array )
				return ParseIntArray( dirIdsEl );
			if( json.TryGetProperty( "restored_ids", out JsonElement altIdsEl ) && altIdsEl.ValueKind == JsonValueKind.Array )
				return ParseIntArray( altIdsEl );
			return [];
		}
		if( json.ValueKind == JsonValueKind.Array )
			return ParseIntArray( json );
		if( json.ValueKind == JsonValueKind.True )
			return requestedIds;
		return [];
	}

	private static List<int> ParseIntArray( JsonElement array )
	{
		List<int> ids = new( array.GetArrayLength() );
		foreach( JsonElement item in array.EnumerateArray() ) {
			if( item.ValueKind == JsonValueKind.Number && item.TryGetInt32( out int id ) && id > 0 )
				ids.Add( id );
		}
		return ids;
	}

	public static async Task<Result<IReadOnlyList<RemoteEntryDto>>> GetEntriesAsync(
		int directoryId,
		bool showInActive = false,
		CancellationToken token = default )
	{
		Result<OdooRow> entries = await OdooRpc.ExecuteAsync<OdooRow>(
			ModelName,
			"get_entries",
			[ new object?[] { directoryId, showInActive } ],
			OdooRpc.LongTimeout,
			token ).ConfigureAwait( false );
		return entries.Map( RemoteEntryDto.ListFrom );
	}

	public static Task<Result<IReadOnlyList<int>>> GetDirectoryEntryIDsAsync(
		int directoryId, bool withSubEntries = false, bool withDeleted = false, CancellationToken token = default )
		=> directoryId != 0
			? OdooRpc.ExecuteAsync<IReadOnlyList<int>>( ModelName, "get_all_entry_ids", [ directoryId, withDeleted, withSubEntries ], 60_000, token )
			: Task.FromResult( Result<IReadOnlyList<int>>.Fail( "no directory" ) );
}