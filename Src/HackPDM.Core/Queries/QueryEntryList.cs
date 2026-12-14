using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Core.Queries;

public readonly record struct EntryLoadProgress( string Phase, int Completed = 0, int Total = 0 );

/// <summary>Combines Odoo entries with local files in a directory and resolves each file's sync status (LoadAsync -> Shape).</summary>
public interface IQueryEntryList
{
	Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token );

	Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes,
		IProgress<EntryLoadProgress>? progress, CancellationToken token )
		=> LoadAsync( directoryId, treePath, includeDeleted, filterUnknownTypes, token );

	Task<EntryRow?> RefreshRowAsync(
		EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default );
}

public sealed class QueryEntryList : IQueryEntryList
{
	private const int DefaultMaxCachedChecksums = 10_000;
	private static readonly int[] RetryDelaysMs = [ 200, 400, 800 ];

	private sealed record ChecksumCacheEntry( string Path, long Length, long LastWriteUtcTicks, string Sha1 );

	private readonly int _maxCachedChecksums;
	private readonly Lock _checksumGate = new();
	private readonly Dictionary<string, LinkedListNode<ChecksumCacheEntry>> _checksumCache;
	private readonly LinkedList<ChecksumCacheEntry> _checksumOrder = new();

	public QueryEntryList() : this( DefaultMaxCachedChecksums ) { }

	internal QueryEntryList( int maxCachedChecksums )
	{
		_maxCachedChecksums = Math.Max( 1, maxCachedChecksums );
		_checksumCache = new Dictionary<string, LinkedListNode<ChecksumCacheEntry>>( PwaPaths.PathComparer );
	}

	internal int ChecksumCacheCount
	{
		get
		{
			lock( _checksumGate )
				return _checksumCache.Count;
		}
	}

	public Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token )
		=> LoadAsync( directoryId, treePath, includeDeleted, filterUnknownTypes, progress: null, token );

	public async Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes,
		IProgress<EntryLoadProgress>? progress, CancellationToken token )
	{
		string? localFolder = treePath is null ? PwaPaths.Vault : PwaPaths.ToAbsolute( treePath );
		IReadOnlyList<RemoteEntryDto>? remote = await FetchRemoteEntriesAsync(
			directoryId, includeDeleted, progress, token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		Dictionary<string, FileInfo> localFilesByPath = treePath is not null && localFolder is not null
			? ScanLocalDirectory( localFolder )
			: new Dictionary<string, FileInfo>( PwaPaths.PathComparer );
		token.ThrowIfCancellationRequested();

		string? folderRelPath = localFolder is not null && ( remote is { Count: > 0 } || localFilesByPath.Count > 0 )
			? PwaPaths.ToTreeFolderPath( localFolder ) : null;

		HashSet<string> matchedPaths = new( PwaPaths.PathComparer );
		HackFile?[]? resolvedLocals = remote is { Count: > 0 } && localFilesByPath.Count > 0 && localFolder is not null
			? await MatchAndHashLocalsAsync( remote, localFolder, localFilesByPath, matchedPaths, folderRelPath, progress, token )
				.ConfigureAwait( false )
			: null;

		token.ThrowIfCancellationRequested();
		List<HackFile> localOnlyFiles = localFilesByPath.Count > matchedPaths.Count
			? [ .. localFilesByPath.Where( kv => !matchedPaths.Contains( kv.Key ) )
				.Select( kv => CreateHackFile( kv.Value, folderRelPath, computeChecksum: false ) ) ]
			: [];

		progress?.Report( new EntryLoadProgress( "Preparing entry list…" ) );
		return Shape( remote, resolvedLocals, localOnlyFiles, OdooDefaults.Instance, filterUnknownTypes, directoryId );
	}

	public async Task<EntryRow?> RefreshRowAsync(
		EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		RemoteEntryDto? remote = existing?.Remote;
		HackFile? local = await ReadLocalFileWithRetryAsync( localPath, remote, token ).ConfigureAwait( false );
		OdooDefaults defaults = OdooDefaults.Instance;
		if( remote is not null )
			return ShapeRemoteRow( remote, local, defaults, existing?.DirectoryId );
		return local is null ? null : ShapeLocalRow( local, filterUnknownTypes, defaults, existing?.DirectoryId );
	}

	/// <summary>Pure projection converting loaded remote entries and local files into display rows.</summary>
	internal static EntryListResult Shape(
		IReadOnlyList<RemoteEntryDto>? remote, HackFile?[]? resolvedLocals, IReadOnlyList<HackFile> localOnlyFiles,
		OdooDefaults defaults, bool filterUnknownTypes, int? directoryId = null )
	{
		int remoteCount = remote?.Count ?? 0;
		List<EntryRow> rows = new( remoteCount + localOnlyFiles.Count );
		int matchedCount = 0;

		if( remote is { Count: > 0 } )
		{
			for( int i = 0; i < remote.Count; i++ )
			{
				HackFile? local = resolvedLocals is not null && i < resolvedLocals.Length ? resolvedLocals[ i ] : null;
				if( local is not null )
					matchedCount++;
				rows.Add( ShapeRemoteRow( remote[ i ], local, defaults, directoryId ) );
			}
		}

		for( int i = 0; i < localOnlyFiles.Count; i++ )
			rows.Add( ShapeLocalRow( localOnlyFiles[ i ], filterUnknownTypes, defaults, directoryId ) );

		return new EntryListResult( rows, remoteCount, localOnlyFiles.Count, matchedCount );
	}

	internal static EntryRow ShapeRemoteRow(
		RemoteEntryDto entry, HackFile? local, OdooDefaults defaults, int? directoryId = null )
	{
		OdooLookupCache lookups = defaults.Lookups;
		HpUser? checkout = entry.CheckoutUserId is int userId ? lookups.IdToUser.GetValueOrDefault( userId ) : null;
		int? myNodeId = lookups.MyNode?.id;
		int? checkoutNodeId = entry.CheckoutNodeId;
		string? checkoutNodeName = !string.IsNullOrWhiteSpace( entry.CheckoutNodeName )
			? entry.CheckoutNodeName
			: checkoutNodeId is int nid && lookups.IdToNode.TryGetValue( nid, out HpNode? cachedNode )
				? cachedNode.name
				: null;

		object latestChecksum = (object?)ResolveRemoteChecksum( entry ) ?? false;
		FileStatus status = EntryStatusResolver.ResolveRemote(
			entry.Deleted, entry.CheckoutUserId, defaults.OdooId, latestChecksum,
			local?.Checksum, entry.LatestDate ?? default, local?.ModifiedDate,
			checkoutNodeId, myNodeId );
		bool isCheckedOutByMeOnOtherNode = !entry.Deleted
			&& EntryStatusResolver.IsCheckedOutByMeOnOtherNode( entry.CheckoutUserId, defaults.OdooId, checkoutNodeId, myNodeId );

		return new EntryRow
		{
			Id = entry.Id,
			DirectoryId = directoryId,
			Name = entry.Name,
			Type = entry.Type,
			Size = entry.Size,
			Checkout = checkout,
			CheckoutNodeId = checkoutNodeId,
			CheckoutNodeName = checkoutNodeName,
			IsCheckedOutByMeOnOtherNode = isCheckedOutByMeOnOtherNode,
			ReprType = local?.Exists is true ? EntryReprType.Both : EntryReprType.Remote,
			LatestReleaseId = entry.LatestReleaseId,
			LatestId = entry.LatestVersionId,
			RemoteDate = entry.LatestDate,
			LocalDate = local?.ModifiedDate.Year is null or 1 ? null : local?.ModifiedDate,
			Status = status,
			Category = ResolveCategory( entry.Category, lookups ),
			FullName = entry.FullName,
			LocalFile = local?.Exists is true ? local.Info : null,
			Remote = entry,
		};
	}

	internal static EntryRow ShapeLocalRow(
		HackFile file, bool filterUnknownTypes, OdooDefaults defaults, int? directoryId = null )
	{
		OdooLookupCache lookups = defaults.Lookups;
		string extension = file.TypeExt?.ToLowerInvariant() ?? "";
		bool knownType = lookups.TryResolveTypeAndCategory( file.Name, out HpType? resolvedType, out HpCategory? resolvedCategory );
		FileStatus status = EntryStatusResolver.ResolveLocal(
			lookups.RestrictTypes is true, filterUnknownTypes,
			knownType, EntryStatusResolver.IsFilteredName( file.Name ) );
		HpCategory? category = resolvedCategory ?? lookups.ExtToCat.GetValueOrDefault( extension );
		string displayType = !string.IsNullOrWhiteSpace( resolvedType?.file_ext )
			? resolvedType.file_ext.Trim().TrimStart( '.' )
			: extension.TrimStart( '.' );

		return new EntryRow
		{
			Id = null,
			DirectoryId = directoryId,
			Name = file.Name,
			Type = displayType,
			Size = file.FileSize,
			LocalDate = file.ModifiedDate,
			RemoteDate = null,
			Status = status,
			Checkout = null,
			Category = category,
			FullName = file.FullPath,
			LocalFile = file.Exists is true ? file.Info : null,
			ReprType = EntryReprType.Local,
		};
	}

	private static string? ResolveRemoteChecksum( RemoteEntryDto entry )
		=> entry.LatestChecksum ?? ( entry.LatestVersionId is > 0 && entry.Size == 0 ? Checksums.EmptySha1 : null );

	private static async Task<IReadOnlyList<RemoteEntryDto>?> FetchRemoteEntriesAsync(
		int? directoryId, bool includeDeleted, IProgress<EntryLoadProgress>? progress, CancellationToken token )
	{
		if( directoryId is not int id || id == 0 ) {
			return null;
		}
		progress?.Report( new EntryLoadProgress( "Fetching entries from Odoo…" ) );
		Result<OdooRow> rawEntries = await OdooRpc.ExecuteAsync<OdooRow>(
			HpDirectory.ModelName,
			"get_entries",
			[ new object?[] { id, includeDeleted } ],
			OdooRpc.LongTimeout,
			token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		if( !rawEntries.Ok ) {
			HackLogger.Error( "EntryList", $"Entries of directory {id} could not be read: {rawEntries.Error}" );
			throw new OdooException( $"Could not load directory entries: {rawEntries.Error}" );
		}

		OdooRow? rawMap = rawEntries.Value;
		IReadOnlyList<RemoteEntryDto> list = RemoteEntryDto.ListFrom( rawMap );
		if( list.Count == 0 ) {
			return list;
		}

		int[] missingNodeIds = CollectMissingCheckoutNodeIds( list, rawMap );
		if( missingNodeIds.Length == 0 ) {
			return list;
		}

		Dictionary<int, (int? NodeId, string? NodeName)> nodesByEntry = await OdooVersionQueries
			.FetchCheckoutNodesByEntryIdsAsync( missingNodeIds, token ).ConfigureAwait( false );
		if( nodesByEntry.Count == 0 ) {
			return list;
		}

		List<RemoteEntryDto> enriched = new( list.Count );
		foreach( RemoteEntryDto item in list ) {
			enriched.Add( nodesByEntry.TryGetValue( item.Id, out (int? NodeId, string? NodeName) node )
				? item with { CheckoutNodeId = node.NodeId, CheckoutNodeName = node.NodeName }
				: item );
		}
		return enriched;
	}

	private static int[] CollectMissingCheckoutNodeIds(
		IReadOnlyList<RemoteEntryDto> list,
		IReadOnlyDictionary<string, object?>? rawMap )
	{
		List<int>? missing = null;
		for( int i = 0; i < list.Count; i++ ) {
			RemoteEntryDto entry = list[ i ];
			if( entry.CheckoutUserId is not > 0 || entry.CheckoutNodeId is not null || entry.Id <= 0 ) {
				continue;
			}
			if( HasExplicitCheckoutNode( rawMap, entry.Name ) ) {
				continue;
			}
			missing ??= [];
			if( !missing.Contains( entry.Id ) ) {
				missing.Add( entry.Id );
			}
		}
		return missing is null ? [] : [ .. missing ];
	}

	private static bool HasExplicitCheckoutNode( IReadOnlyDictionary<string, object?>? rawMap, string entryName )
	{
		return rawMap is not null
			&& rawMap.TryGetValue( entryName, out object? rawEntry )
			&& rawEntry is IReadOnlyDictionary<string, object?> row
			&& row.ContainsKey( "checkout_node" );
	}

	private static bool TryFastChecksum( RemoteEntryDto? entry, long localLength, out string? checksum )
	{
		if( entry is not { Deleted: false, CheckoutUserId: null or 0 } || ResolveRemoteChecksum( entry ) is null )
			checksum = null;
		else if( localLength == 0 )
			checksum = Checksums.EmptySha1;
		else if( entry.Size > 0 && localLength != entry.Size )
			checksum = "!";
		else
		{
			checksum = null;
			return false;
		}
		return true;
	}

	private async Task<HackFile?[]> MatchAndHashLocalsAsync(
		IReadOnlyList<RemoteEntryDto> remote, string localFolder, Dictionary<string, FileInfo> localFilesByPath,
		HashSet<string> matchedPaths, string? folderRelPath, IProgress<EntryLoadProgress>? progress, CancellationToken token )
	{
		HackFile?[] resolved = new HackFile?[ remote.Count ];
		List<(int Index, FileInfo Info)> toHash = [];
		string normalizedLocalFolder = Path.GetFullPath( localFolder );
		bool isWindows = OperatingSystem.IsWindows();
		Dictionary<string, FileInfo>? byNameCi = null;

		for( int i = 0; i < remote.Count; i++ ) {
			RemoteEntryDto entry = remote[ i ];
			if( entry.FullName is not { } remotePath || PwaPaths.ContainsTraversalSegment( remotePath )
				|| !LocalFileWriter.IsSingleSafeFileName( entry.Name ) ) {
				continue;
			}

			if( !localFilesByPath.TryGetValue( Path.Combine( normalizedLocalFolder, entry.Name ), out FileInfo? localInfo ) ) {
				if( isWindows ) {
					continue;
				}
				byNameCi ??= BuildCaseInsensitiveNameMap( localFilesByPath );
				if( !byNameCi.TryGetValue( entry.Name, out localInfo ) || matchedPaths.Contains( localInfo.FullName ) ) {
					continue;
				}
			}

			matchedPaths.Add( localInfo.FullName );
			if( TryFastChecksum( entry, localInfo.Length, out string? fastChecksum ) )
				resolved[ i ] = CreateHackFile( localInfo, folderRelPath, checksum: fastChecksum );
			else
				toHash.Add( ( i, localInfo ) );
		}

		if( toHash.Count > 0 )
		{
			int total = toHash.Count;
			int done = 0;
			progress?.Report( new EntryLoadProgress(
				$"Comparing {total} local file{( total == 1 ? "" : "s" )}…", 0, total ) );

			ParallelOptions opts = AsyncHelper.ParallelOptions( FileOps.DiskParallelism, token );
			await Parallel.ForEachAsync( toHash, opts, ( item, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				resolved[ item.Index ] = CreateHackFile( item.Info, folderRelPath, computeChecksum: true );
				int current = Interlocked.Increment( ref done );
				if( current == total || current % 16 == 0 )
					progress?.Report( new EntryLoadProgress(
						$"Comparing local files ({current} / {total})…", current, total ) );
				return ValueTask.CompletedTask;
			} ).ConfigureAwait( false );
		}
		return resolved;
	}

	private static HpCategory? ResolveCategory( string? category, OdooLookupCache lookups )
	{
		if( category is null )
			return null;
		if( lookups.NameToCategory.TryGetValue( category, out HpCategory? found ) )
			return found;
		return lookups.NameToCategory.Count == 0 && lookups.HpCategories is { } cats
			? Array.Find( cats, c => string.Equals( c.name, category, StringComparison.Ordinal ) ) : null;
	}

	private static Dictionary<string, FileInfo> BuildCaseInsensitiveNameMap( Dictionary<string, FileInfo> filesByPath )
	{
		Dictionary<string, FileInfo> map = new( filesByPath.Count, StringComparer.OrdinalIgnoreCase );
		foreach( FileInfo file in filesByPath.Values.OrderBy( static f => f.Name, StringComparer.Ordinal ) )
			map.TryAdd( file.Name, file );
		return map;
	}

	private static Dictionary<string, FileInfo> ScanLocalDirectory( string folderPath )
	{
		Dictionary<string, FileInfo> files = new( PwaPaths.PathComparer );
		if( string.IsNullOrEmpty( folderPath ) || !Directory.Exists( folderPath ) )
			return files;
		DirectoryInfo dir = new( Path.GetFullPath( folderPath ) );
		foreach( FileInfo file in dir.EnumerateFiles( "*", FileOps.ShallowEnumOptions ) )
			files[ file.FullName ] = file;
		return files;
	}

	private HackFile CreateHackFile(
		FileInfo fileInfo, string? relativeFolder, bool computeChecksum = false, string? checksum = null )
	{
		HackFile hack = new( fileInfo, computeChecksum: false );
		if( checksum is not null )
			hack.Checksum = checksum;
		else if( computeChecksum && fileInfo.Exists )
			hack.Checksum = GetOrComputeChecksum( fileInfo );
		if( relativeFolder is not null )
			hack.RelativePath = relativeFolder;
		return hack;
	}

	internal string? GetOrComputeChecksum( FileInfo fileInfo )
	{
		long length = fileInfo.Length;
		long ticks = fileInfo.LastWriteTimeUtc.Ticks;
		string path = fileInfo.FullName;

		lock( _checksumGate )
		{
			if( _checksumCache.TryGetValue( path, out LinkedListNode<ChecksumCacheEntry>? node )
				&& node.Value.Length == length
				&& node.Value.LastWriteUtcTicks == ticks )
			{
				if( !ReferenceEquals( _checksumOrder.First, node ) )
				{
					_checksumOrder.Remove( node );
					_checksumOrder.AddFirst( node );
				}
				return node.Value.Sha1;
			}
		}

		string? sha1 = Checksums.OfFile( path );
		if( sha1 is not null )
		{
			ChecksumCacheEntry entry = new( path, length, ticks, sha1 );
			lock( _checksumGate )
			{
				if( _checksumCache.TryGetValue( path, out LinkedListNode<ChecksumCacheEntry>? existing ) )
				{
					existing.Value = entry;
					if( !ReferenceEquals( _checksumOrder.First, existing ) )
					{
						_checksumOrder.Remove( existing );
						_checksumOrder.AddFirst( existing );
					}
				}
				else
				{
					LinkedListNode<ChecksumCacheEntry> fresh = _checksumOrder.AddFirst( entry );
					_checksumCache[ path ] = fresh;
					while( _checksumCache.Count > _maxCachedChecksums && _checksumOrder.Last is { } oldest )
					{
						_checksumOrder.RemoveLast();
						_checksumCache.Remove( oldest.Value.Path );
					}
				}
			}
		}
		return sha1;
	}

	private async Task<HackFile?> ReadLocalFileWithRetryAsync( string localPath, RemoteEntryDto? remote, CancellationToken token )
	{
		for( int attempt = 0; ; attempt++ )
		{
			token.ThrowIfCancellationRequested();
			if( !File.Exists( localPath ) )
				return null;
			HackFile? local = HackFile.GetFromPath( localPath, computeChecksum: false ) is { Exists: true } hack ? hack : null;
			if( local is null )
				return null;
			if( TryFastChecksum( remote, local.FileSize ?? 0, out string? fastChecksum ) )
			{
				local.Checksum = fastChecksum;
				return local;
			}
			local.Checksum = local.Info is { } info ? this.GetOrComputeChecksum( info ) : Checksums.OfFile( localPath );
			if( local.Checksum is not null || attempt >= RetryDelaysMs.Length || !File.Exists( localPath ) )
				return local;
			await Task.Delay( RetryDelaysMs[ attempt ], token ).ConfigureAwait( false );
		}
	}
}