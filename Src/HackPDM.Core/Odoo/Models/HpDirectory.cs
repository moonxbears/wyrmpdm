using System.Text.Json;

using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

public sealed class HpDirectory : HpRecord<HpDirectory>, IOdooModel<HpDirectory>
{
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

		for( int i = nextIndex; i < path.Count; i++ )
		{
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

	public Task<Result<SubdirectoryDto>> GetSubdirectoriesAsync(
		bool withEntries = true,
		CancellationToken token = default )
		=> GetSubdirectoriesAsync( withEntries, includeDeleted: false, token );

	public async Task<Result<SubdirectoryDto>> GetSubdirectoriesAsync(
		bool withEntries,
		bool includeDeleted,
		CancellationToken token = default )
	{
		if( !IsRecord || id is not int directoryId )
			return Result<SubdirectoryDto>.Fail( "not a directory read from the server" );

		if( !includeDeleted )
		{
			Result<OdooRow> tree = await OdooRpc.ExecuteAsync<OdooRow>(
				ModelName,
				"get_children_directories_by_id",
				[ directoryId, withEntries ],
				OdooRpc.LongTimeout,
				token ).ConfigureAwait( false );
			return tree.Map( static row => SubdirectoryDto.FromRow( row ?? [] ) );
		}

		Result<HpDirectory[]> dirsRes = await Repository<HpDirectory>.SearchReadAsync(
			OdooDomain.Where( nameof( id ), Operators.ChildOf, directoryId ),
			FieldSelection.Only( [ nameof( name ), nameof( parent_id ), nameof( deleted ) ] ),
			timeoutMs: OdooRpc.LongTimeout,
			token: token ).ConfigureAwait( false );
		if( !dirsRes.Ok )
			return Result<SubdirectoryDto>.Fail( dirsRes.Error );

		HpDirectory[] rows = dirsRes.Value ?? [];
		Dictionary<int, HpDirectory> byId = new( rows.Length );
		Dictionary<int, List<HpDirectory>> childrenByParent = [];
		foreach( HpDirectory row in rows )
		{
			if( row.id is not int rowId || rowId <= 0 )
				continue;
			byId[ rowId ] = row;
			if( row.parent_id?.id is int parentId and > 0 )
			{
				if( !childrenByParent.TryGetValue( parentId, out List<HpDirectory>? list ) )
					childrenByParent[ parentId ] = list = [];
				list.Add( row );
			}
		}

		if( !byId.ContainsKey( directoryId ) )
			return Result<SubdirectoryDto>.Success( new SubdirectoryDto( directoryId, name ?? "", [], [], IsDeleted: deleted is true ) );

		Dictionary<int, IReadOnlyList<RemoteEntryDto>> entriesByDir = [];
		if( withEntries )
		{
			foreach( int dirId in byId.Keys )
			{
				token.ThrowIfCancellationRequested();
				Result<IReadOnlyList<RemoteEntryDto>> dirEntries = await GetEntriesAsync( dirId, showInActive: true, token ).ConfigureAwait( false );
				if( dirEntries.Ok && dirEntries.Value is { Count: > 0 } loaded )
					entriesByDir[ dirId ] = loaded;
			}
		}

		HashSet<int> visited = [];
		SubdirectoryDto BuildNode( int dirId )
		{
			visited.Add( dirId );
			HpDirectory current = byId[ dirId ];
			List<SubdirectoryDto> childNodes = [];
			if( childrenByParent.TryGetValue( dirId, out List<HpDirectory>? kids ) )
			{
				kids.Sort( static ( a, b ) => ( a.id ?? 0 ).CompareTo( b.id ?? 0 ) );
				foreach( HpDirectory kid in kids )
				{
					if( kid.id is int kidId && visited.Add( kidId ) )
						childNodes.Add( BuildNode( kidId ) );
				}
			}
			return new SubdirectoryDto(
				Id: dirId,
				Name: current.name ?? "",
				Directories: childNodes,
				Entries: entriesByDir.GetValueOrDefault( dirId ) ?? [],
				IsDeleted: current.deleted is true );
		}

		return Result<SubdirectoryDto>.Success( BuildNode( directoryId ) );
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
		if( json.ValueKind == JsonValueKind.Object )
		{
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
		foreach( JsonElement item in array.EnumerateArray() )
		{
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
