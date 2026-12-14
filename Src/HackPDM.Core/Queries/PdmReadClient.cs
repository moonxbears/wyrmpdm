using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Core.Queries;

/// <summary>
/// Canonical sealed implementation of <see cref="IPdmReadClient"/>.
/// Performs 100% read-only queries and strictly never invokes server or workspace writes.
/// </summary>
public sealed class PdmReadClient(
	IQueryTree? queryTree = null,
	IQueryEntryList? queryEntries = null,
	IQueryEntryDetails? queryDetails = null,
	IQuerySearch? querySearch = null,
	IOdooReadOnlyGateway? readOnlyGateway = null,
	Func<DownloadResumeDto?>? readResumeState = null,
	IPdmReadInterceptorRegistry? readInterceptors = null,
	IPdmCallContextAccessor? callContextAccessor = null ) : IPdmReadClient
{
	private readonly IQueryTree _tree = queryTree ?? new QueryTree();
	private readonly IQueryEntryList _entries = queryEntries ?? new QueryEntryList();
	private readonly IQueryEntryDetails _details = queryDetails ?? new QueryEntryDetails();
	private readonly IQuerySearch _search = querySearch ?? new QuerySearch();
	private readonly IPdmReadInterceptorRegistry _readInterceptors = readInterceptors ?? new PdmReadInterceptorRegistry();
	private readonly IPdmCallContextAccessor _callContextAccessor = callContextAccessor ?? new PdmCallContextAccessor();

	public IOdooReadOnlyGateway ReadOnlyGateway { get; } = readOnlyGateway ?? new OdooReadOnlyGateway();

	public Task<PdmResult<ServerProbeDto>> ProbeServerAsync(
		ProbeServerQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.probe_server",
			query,
			async token => {
				PdmResult<JsonElement> res = await OdooRpc.ProbeCommonVersionAsync( query.Url, query.AllowPlainHttp, token: token ).ConfigureAwait( false );
				if( !res.IsSuccess )
					return PdmResult<ServerProbeDto>.Failure( res.Error! );

				JsonElement el = res.Value;
				string? serverVer = JsonObjectCloner.OptionalString( el, "server_version" )
					?? JsonObjectCloner.OptionalString( el, "server_serie" );
				int? proto = el.ValueKind == JsonValueKind.Object
					&& el.TryGetProperty( "protocol_version", out JsonElement pv )
					&& pv.ValueKind == JsonValueKind.Number
					&& pv.TryGetInt32( out int p )
						? p : null;

				return PdmResult<ServerProbeDto>.Success( new ServerProbeDto( query.Url, Reachable: true, ServerVersion: serverVer, ProtocolVersion: proto ) );
			},
			ct );
	}

	public Task<PdmResult<SessionStatusDto>> GetSessionStatusAsync( CancellationToken ct = default )
	{
		return this.RunReadPipelineAsync(
			"pdm.session_status",
			query: null,
			async token => {
				OdooDefaults odoo = OdooDefaults.Instance;
				bool isAuth = odoo.OdooId > 0;
				bool isAdmin = isAuth && await ResolveCurrentUserPdmAdminAsync( odoo, token ).ConfigureAwait( false );

				return PdmResult<SessionStatusDto>.Success( new SessionStatusDto(
					IsAuthenticated: isAuth,
					UserId: odoo.OdooId,
					Username: odoo.OdooUser,
					Database: odoo.OdooDb,
					OdooUrl: odoo.OdooUrl,
					NodeId: odoo.MyNode?.id,
					NodeName: odoo.MyNode?.name,
					RootDirectoryId: odoo.HpDirectoryRoot?.id,
					VaultRootPath: HackDefaults.Instance.PwaPathAbsolute,
					TempRootPath: PdmConstants.TemporaryPath,
					VersionMismatchMessage: null,
					IsPdmAdmin: isAdmin,
					CredentialStoreDegraded: CrossPlatformCredentialManager.IsDegraded ) );
			},
			ct );
	}

	public Task<PdmResult<LookupTablesDto>> GetLookupTablesAsync(
		LookupTablesQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.lookup_tables",
			query,
			async token => {
				try {
					OdooDefaults odoo = OdooDefaults.Instance;
					OdooLookupCache cache;
					if( query.ForceReload ) {
						if( odoo.OdooId > 0 ) {
							Result<OdooLookupCache> refreshed = await odoo.RefreshLookupsAsync( token ).ConfigureAwait( false );
							if( !refreshed.Ok )
								return PdmResult<LookupTablesDto>.Failure( PdmErrorCode.UpstreamError, refreshed.Error );
							cache = refreshed.Value!;
						} else {
							cache = await OdooLookupCache.LoadReadOnlyAsync( token ).ConfigureAwait( false );
						}
					} else {
						cache = odoo.Lookups.HpTypes is null
							? await OdooLookupCache.LoadReadOnlyAsync( token ).ConfigureAwait( false )
							: odoo.Lookups;
					}

					EntryFilterDto[] filters = [ .. ( cache.HpEntryNameFilters ?? [] ).Select( static f =>
						new EntryFilterDto(
							f.id ?? 0,
							f.name_proto ?? "",
							f.name_regex,
							Ignored: !string.IsNullOrEmpty( f.name_regex ),
							Description: f.description ) ) ];
					FileTypeDto[] types = [ .. ( cache.HpTypes ?? [] ).Select( static t =>
						new FileTypeDto( t.id ?? 0, t.description ?? t.file_ext ?? "", t.file_ext, null, t.cat_id?.id, Ignored: false, TypeRegex: t.type_regex ) ) ];
					PropertyDefDto[] props = [ .. ( cache.HpProperties ?? [] ).Select( static p =>
						new PropertyDefDto( p.id ?? 0, p.name ?? "", p.prop_type ?? "text" ) ) ];
					CategoryDto[] cats = [ .. ( cache.HpCategories ?? [] ).Select( static c =>
						new CategoryDto( c.id ?? 0, c.name ?? "" ) ) ];
					bool isComplete = cache.HpTypes is not null
						&& cache.HpCategories is not null
						&& cache.HpProperties is not null
						&& cache.HpEntryNameFilters is not null
						&& cache.HpSettings is not null
						&& cache.SettingsError is null;

					return PdmResult<LookupTablesDto>.Success( new LookupTablesDto(
						filters,
						types,
						props,
						cats,
						RestrictTypes: cache.RestrictTypes,
						RestrictProperties: cache.RestrictProperties,
						IsComplete: isComplete ) );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<LookupTablesDto>.Failure( PdmErrorCode.Cancelled, "Cancelled loading lookup tables." );
				} catch( Exception ex ) {
					return PdmResult<LookupTablesDto>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<bool>> IsCurrentUserPdmAdminAsync( CancellationToken ct = default )
	{
		return this.RunReadPipelineAsync(
			"pdm.is_pdm_admin",
			query: null,
			async token => {
				OdooDefaults odoo = OdooDefaults.Instance;
				if( odoo.OdooId <= 0 )
					return PdmResult<bool>.Success( false );
				try {
					return PdmResult<bool>.Success( await ResolveCurrentUserPdmAdminAsync( odoo, token ).ConfigureAwait( false ) );
				} catch( Exception ex ) {
					return PdmResult<bool>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<DirectoryTreeNodeDto>> GetDirectoryTreeAsync(
		DirectoryTreeQuery query, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.directory_tree",
			query,
			async token => {
				try {
					string opId = Guid.NewGuid().ToString( "N" );
					IProgress<string>? strProgress = progress is null
						? null
						: new Progress<string>( msg => progress.Report( new PdmProgressEvent(
							opId, "pdm.directory_tree", PdmProgressKind.Log, Message: msg, TimestampUtc: DateTimeOffset.UtcNow ) ) );

					DirectoryNode? root = await this._tree.LoadAsync( strProgress, query.IncludeDeleted, token ).ConfigureAwait( false );
					if( root is null )
						return PdmResult<DirectoryTreeNodeDto>.Failure( PdmErrorCode.NotFound, "Directory tree could not be loaded." );

					static DirectoryTreeNodeDto MapNode( DirectoryNode node, string? parentPath, int? parentId )
					{
						string path = parentPath is null ? node.Name : $"{parentPath}{PwaPaths.DirectorySeparator}{node.Name}";
						return new DirectoryTreeNodeDto(
							Id: node.DirectoryId,
							Name: node.Name,
							CompleteName: path,
							ParentId: parentId,
							EntryCount: 0,
							Children: [ .. node.Children.Select( c => MapNode( c, path, node.DirectoryId ) ) ],
							IsDeleted: node.IsDeleted );
					}

					return PdmResult<DirectoryTreeNodeDto>.Success( MapNode( root, parentPath: null, parentId: null ) );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<DirectoryTreeNodeDto>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
				} catch( Exception ex ) {
					return PdmResult<DirectoryTreeNodeDto>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<IReadOnlyList<DirectorySummaryDto>>> FindDirectoriesAsync(
		FindDirectoriesQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.find_directories",
			query,
			async token => {
				try {
					if( query.Ids is { Count: > 0 } ids ) {
						Result<IReadOnlyList<OdooRow>> res = await OdooRpc.ReadAsync(
							HpDirectory.ModelName,
							[ .. ids.Where( static id => id > 0 ).Distinct() ],
							[ nameof( HpDirectory.id ), nameof( HpDirectory.name ), "complete_name", nameof( HpDirectory.parent_id ) ],
							token: token ).ConfigureAwait( false );
						if( !res.Ok )
							return PdmResult<IReadOnlyList<DirectorySummaryDto>>.Failure( PdmErrorCode.UpstreamError, res.Error );

						return PdmResult<IReadOnlyList<DirectorySummaryDto>>.Success(
							[ .. ( res.Value ?? [] ).Select( MapDirectorySummary ) ] );
					}

					OdooDomain domain = string.IsNullOrWhiteSpace( query.PathPrefix )
						? OdooDomain.All
						: OdooDomain.Where( "complete_name", Operators.ILike, PwaPaths.EscapeLikeLiteral( query.PathPrefix ) );

					Result<IReadOnlyList<OdooRow>> searchRes = await OdooRpc.SearchReadAsync(
						HpDirectory.ModelName,
						domain,
						[ nameof( HpDirectory.id ), nameof( HpDirectory.name ), "complete_name", nameof( HpDirectory.parent_id ) ],
						limit: 500,
						token: token ).ConfigureAwait( false );

					if( !searchRes.Ok )
						return PdmResult<IReadOnlyList<DirectorySummaryDto>>.Failure( PdmErrorCode.UpstreamError, searchRes.Error );

					return PdmResult<IReadOnlyList<DirectorySummaryDto>>.Success(
						[ .. ( searchRes.Value ?? [] ).Select( MapDirectorySummary ) ] );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<IReadOnlyList<DirectorySummaryDto>>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
				} catch( Exception ex ) {
					return PdmResult<IReadOnlyList<DirectorySummaryDto>>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<IReadOnlyList<int>>> GetDirectoryEntryIdsAsync(
		DirectoryEntryIdsQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.directory_entry_ids",
			query,
			async token => {
				if( query.DirectoryId <= 0 )
					return PdmResult<IReadOnlyList<int>>.Failure( PdmErrorCode.InvalidInput, "DirectoryId must be positive." );

				Result<IReadOnlyList<int>> res = await HpDirectory.GetDirectoryEntryIDsAsync(
					query.DirectoryId, withSubEntries: query.Recursive, withDeleted: false, token: token ).ConfigureAwait( false );
				return res.Ok
					? PdmResult<IReadOnlyList<int>>.Success( res.Value ?? [] )
					: PdmResult<IReadOnlyList<int>>.Failure( PdmErrorCode.UpstreamError, res.Error );
			},
			ct );
	}

	public Task<PdmResult<EntryListPageDto>> ListDirectoryEntriesAsync(
		ListEntriesQuery query, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.list_entries",
			query,
			async token => {
				try {
					string? treePath = query.DirectoryCompleteName is { Length: > 0 }
						? query.DirectoryCompleteName
						: query.LocalFolderPath is { Length: > 0 }
							? PwaPaths.ToTreeFolderPath( query.LocalFolderPath )
							: null;
					string opId = Guid.NewGuid().ToString( "N" );
					IProgress<EntryLoadProgress>? loadProgress = progress is null
						? null
						: new Progress<EntryLoadProgress>( p => progress.Report( new PdmProgressEvent(
							opId, "pdm.list_entries", PdmProgressKind.ItemProcessed,
							Phase: p.Phase, Processed: p.Completed, Total: p.Total, TimestampUtc: DateTimeOffset.UtcNow ) ) );

					EntryListResult result = await this._entries.LoadAsync(
						query.DirectoryId,
						treePath,
						query.IncludeDeleted,
						filterUnknownTypes: !query.IncludeFiltered,
						loadProgress,
						token ).ConfigureAwait( false );

					List<EntryDto> entries = new( result.Rows.Count );
					foreach( EntryRow row in result.Rows ) {
						if( !query.IncludeLocalOnly && row.ReprType == EntryReprType.Local )
							continue;
						entries.Add( MapEntryDto( row ) );
					}

					return PdmResult<EntryListPageDto>.Success( new EntryListPageDto(
						entries, result.RemoteCount, result.LocalOnlyCount, result.LocalAndRemoteCount ) );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<EntryListPageDto>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
				} catch( Exception ex ) {
					return PdmResult<EntryListPageDto>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<EntryDto?>> RefreshEntryStatusAsync(
		RefreshEntryQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.refresh_entry",
			query,
			async token => {
				if( query.EntryId <= 0 )
					return PdmResult<EntryDto?>.Failure( PdmErrorCode.InvalidInput, "EntryId must be positive." );
				try {
					HpEntry? entry = await HpEntry.GetRecordByIdAsync( query.EntryId, token: token ).ConfigureAwait( false );
					if( entry is null )
						return PdmResult<EntryDto?>.Success( null );
					string? localPath = PwaPaths.ToAbsolute( entry.windows_complete_name );
					if( localPath is null && !string.IsNullOrWhiteSpace( query.DirectoryCompleteName ) && !string.IsNullOrWhiteSpace( entry.name ) )
						localPath = PwaPaths.ToAbsolute( $"{query.DirectoryCompleteName}{PwaPaths.DirectorySeparator}{entry.name}" );
					EntryRow row = new()
					{
						Id = entry.id,
						DirectoryId = entry.dir_id?.id,
						Name = entry.name,
						FullName = entry.windows_complete_name,
						LatestId = entry.latest_version_id?.id,
						CheckoutNodeId = entry.checkout_node?.id,
						CheckoutNodeName = entry.checkout_node?.name,
					};
					if( localPath is null )
						return PdmResult<EntryDto?>.Success( MapEntryDto( row ) );
					EntryRow? refreshed = await this._entries.RefreshRowAsync( row, localPath, filterUnknownTypes: false, token ).ConfigureAwait( false );
					return PdmResult<EntryDto?>.Success( refreshed is null ? null : MapEntryDto( refreshed ) );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<EntryDto?>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
				} catch( Exception ex ) {
					return PdmResult<EntryDto?>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<IReadOnlyList<VersionHistoryDto>>> GetEntryHistoryAsync(
		EntryDetailQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.entry_history",
			query,
			token => this.GetEntryHistoryCoreAsync( query, token ),
			ct );
	}

	public Task<PdmResult<IReadOnlyList<VersionRelationDto>>> GetEntryParentsAsync(
		EntryDetailQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.entry_parents",
			query,
			token => this.GetEntryParentsCoreAsync( query, token ),
			ct );
	}

	public Task<PdmResult<IReadOnlyList<VersionRelationDto>>> GetEntryChildrenAsync(
		EntryDetailQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.entry_children",
			query,
			token => this.GetEntryChildrenCoreAsync( query, token ),
			ct );
	}

	public Task<PdmResult<IReadOnlyList<VersionPropertyDto>>> GetEntryPropertiesAsync(
		EntryDetailQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.entry_properties",
			query,
			token => this.GetEntryPropertiesCoreAsync( query, token ),
			ct );
	}

	public Task<PdmResult<IReadOnlyDictionary<int, VersionDetailDto>>> GetVersionsBatchAsync(
		IReadOnlyList<int> versionIds, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( versionIds );
		return this.RunReadPipelineAsync(
			"pdm.versions_batch",
			versionIds,
			async token => {
				int[] ids = [ .. versionIds.Where( static id => id > 0 ).Distinct() ];
				if( ids.Length == 0 )
					return PdmResult<IReadOnlyDictionary<int, VersionDetailDto>>.Success( new Dictionary<int, VersionDetailDto>() );
				try {
					Dictionary<int, HpVersion> map = await OdooVersionQueries.FetchVersionsMapAsync(
						ids,
						[
							nameof( HpVersion.id ), nameof( HpVersion.name ), nameof( HpVersion.entry_id ),
							nameof( HpVersion.file_size ), nameof( HpVersion.checksum ), nameof( HpVersion.file_modify_stamp ),
							nameof( HpVersion.windows_complete_name ), nameof( HpVersion.dir_id ), nameof( HpVersion.checkout_user ),
						],
						chunkSize: 500, pause: null, maxParallelism: null, throwErrorPrefix: null, token ).ConfigureAwait( false );

					int me = OdooDefaults.Instance.OdooId;
					Dictionary<int, VersionDetailDto> result = new( map.Count );
					foreach( KeyValuePair<int, HpVersion> pair in map ) {
						int vid = pair.Key;
						HpVersion v = pair.Value;
						result[ vid ] = new VersionDetailDto(
							VersionId: vid,
							EntryId: v.entry_id?.id ?? 0,
							Name: v.name ?? "",
							Revision: 0,
							FileSize: v.file_size ?? 0,
							Checksum: v.checksum,
							FileModifyStamp: v.file_modify_stamp,
							WindowsCompleteName: v.windows_complete_name,
							DirectoryCompleteName: v.dir_id?.name,
							CheckedOutToCurrentUser: ( v.checkout_user?.id is int cu && cu == me ) || v.IsEntryCheckedOutToCurrentUser is true,
							CheckoutUserName: v.checkout_user?.name );
					}
					return PdmResult<IReadOnlyDictionary<int, VersionDetailDto>>.Success( result );
				} catch( Exception ex ) {
					return PdmResult<IReadOnlyDictionary<int, VersionDetailDto>>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>> GetEntryDetailsBatchAsync(
		BatchEntryDetailsQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.entry_details",
			query,
			async token => {
				int[] entryIds = [ .. query.EntryIds.Where( static id => id > 0 ).Distinct() ];
				if( entryIds.Length == 0 )
					return PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>.Success( new Dictionary<int, EntryDetailsBundleDto>() );

				ConcurrentDictionary<int, EntryDetailsBundleDto> bundles = new();
				ConcurrentQueue<PdmItemError> itemErrors = new();
				try {
					ParallelOptions options = AsyncHelper.ParallelOptions(
						Math.Min( entryIds.Length, OdooRpc.ChunkParallelism ), token );
					await Parallel.ForEachAsync( entryIds, options, async ( id, itemCt ) => {
						EntryDetailQuery single = new( id );
						Task<PdmResult<IReadOnlyList<VersionHistoryDto>>>? historyTask = query.IncludeHistory
							? this.GetEntryHistoryCoreAsync( single, itemCt )
							: null;
						Task<PdmResult<IReadOnlyList<VersionRelationDto>>>? parentsTask = query.IncludeParents
							? this.GetEntryParentsCoreAsync( single, itemCt )
							: null;
						Task<PdmResult<IReadOnlyList<VersionRelationDto>>>? childrenTask = query.IncludeChildren
							? this.GetEntryChildrenCoreAsync( single, itemCt )
							: null;
						Task<PdmResult<IReadOnlyList<VersionPropertyDto>>>? propsTask = query.IncludeProperties
							? this.GetEntryPropertiesCoreAsync( single, itemCt )
							: null;

						PdmResult<IReadOnlyList<VersionHistoryDto>> historyRes = historyTask is not null
							? await historyTask.ConfigureAwait( false )
							: PdmResult<IReadOnlyList<VersionHistoryDto>>.Success( [] );
						PdmResult<IReadOnlyList<VersionRelationDto>> parentsRes = parentsTask is not null
							? await parentsTask.ConfigureAwait( false )
							: PdmResult<IReadOnlyList<VersionRelationDto>>.Success( [] );
						PdmResult<IReadOnlyList<VersionRelationDto>> childrenRes = childrenTask is not null
							? await childrenTask.ConfigureAwait( false )
							: PdmResult<IReadOnlyList<VersionRelationDto>>.Success( [] );
						PdmResult<IReadOnlyList<VersionPropertyDto>> propsRes = propsTask is not null
							? await propsTask.ConfigureAwait( false )
							: PdmResult<IReadOnlyList<VersionPropertyDto>>.Success( [] );

						PdmError? firstError = historyRes.Error ?? parentsRes.Error ?? childrenRes.Error ?? propsRes.Error;
						if( firstError is not null ) {
							itemErrors.Enqueue( new PdmItemError(
								id.ToString( CultureInfo.InvariantCulture ),
								firstError.Code,
								firstError.Message ) );
							return;
						}

						bundles[ id ] = new EntryDetailsBundleDto(
							id,
							historyRes.Value ?? [],
							parentsRes.Value ?? [],
							childrenRes.Value ?? [],
							propsRes.Value ?? [] );
					} ).ConfigureAwait( false );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
				} catch( Exception ex ) {
					return PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}

				Dictionary<int, EntryDetailsBundleDto> result = new( bundles );
				if( itemErrors.IsEmpty )
					return PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>.Success( result );

				PdmItemError[] errors = [ .. itemErrors ];
				if( result.Count > 0 ) {
					return PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>.Partial(
						result,
						new PdmError(
							PdmErrorCode.PartialFailure,
							$"Failed to load details for {errors.Length} entry(s): {errors[ 0 ].Message}",
							ItemErrors: errors ) );
				}

				return PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>.Failure(
					new PdmError( errors[ 0 ].Code, errors[ 0 ].Message, ItemErrors: errors ) );
			},
			ct );
	}

	public Task<PdmResult<SearchResultsDto>> SearchEntriesAsync(
		SearchEntriesQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.search_entries",
			query,
			async token => {
				try {
					List<SearchPropertiesRow> propRows = [];
					if( !string.IsNullOrWhiteSpace( query.PropertyName ) ) {
						HpProperty? propDef = OdooDefaults.Instance.Lookups.ExtToProp.GetValueOrDefault( query.PropertyName.Trim() );
						Operators propOp = OperatorNames.TryParseOdooOperator( query.PropertyOperator, out Operators parsedOp )
							? parsedOp
							: Operators.ILike;
						propRows.Add( new SearchPropertiesRow {
							ID = propDef?.id ?? 0,
							Name = propDef?.name ?? query.PropertyName,
							Value = query.PropertyValue ?? "",
							Comparer = propOp,
							IsTextOrDate = propDef?.prop_type is "text" or "date",
						} );
					}
					int offset = Math.Max( 0, query.Offset );
					int limit = Math.Clamp( query.Limit, 1, 5000 );
					int maxResults = (int)Math.Clamp( (long)offset + limit + 1L, 1L, 5000L );
					EntrySearchQuery legacyQuery = new(
						FileName: query.NamePattern ?? "",
						NameComparer: "ilike",
						CheckedOutToMe: false,
						DeletedRemotely: query.IncludeDeleted,
						LocalOnly: false,
						MaxResults: maxResults,
						Properties: propRows,
						AllVersions: query.AllVersions || !query.LatestOnly,
						PresentLocally: query.PresentLocally );

					Result<List<SearchRow>> res = await this._search.SearchWithStatusAsync( legacyQuery, token ).ConfigureAwait( false );
					if( !res.Ok )
						return PdmResult<SearchResultsDto>.Failure( PdmErrorCode.UpstreamError, res.Error );

					List<SearchRow> rows = res.Value ?? [];
					SearchResultItemDto[] items = [ .. rows.Skip( offset ).Take( limit ).Select( static r => new SearchResultItemDto(
						EntryId: r.Id ?? 0,
						LatestVersionId: 0,
						Name: r.Name ?? "",
						FullName: string.IsNullOrEmpty( r.Directory ) ? ( r.Name ?? "" ) : $"{r.Directory}\\{r.Name}",
						Revision: 0,
						FileSize: 0,
						DirectoryCompleteName: r.Directory,
						FileTypeName: null,
						CheckoutUserName: null,
						Deleted: false ) ) ];

					return PdmResult<SearchResultsDto>.Success( new SearchResultsDto( items, rows.Count, offset + items.Length < rows.Count ) );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<SearchResultsDto>.Failure( PdmErrorCode.Cancelled, "Search cancelled." );
				} catch( Exception ex ) {
					return PdmResult<SearchResultsDto>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<IReadOnlyList<SearchablePropertyDto>>> GetSearchablePropertiesAsync( CancellationToken ct = default )
	{
		return this.RunReadPipelineAsync(
			"pdm.searchable_properties",
			query: null,
			token => {
				token.ThrowIfCancellationRequested();
				SearchablePropertyDto[] items = [ .. this._search.GetSearchableProperties().Select( static p => new SearchablePropertyDto(
					Id: p.ID,
					Name: p.Name ?? "",
					PropType: p.IsTextOrDate ? "text" : "number" ) ) ];
				return Task.FromResult( PdmResult<IReadOnlyList<SearchablePropertyDto>>.Success( items ) );
			},
			ct );
	}

	public Task<PdmResult<PreviewImageDto?>> GetPreviewImageAsync(
		PreviewImageQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.get_preview",
			query,
			async token => {
				try {
					int? versionId = query.VersionId;
					if( versionId is not > 0 && query.EntryId is int eid && eid > 0 ) {
						HpEntry? entry = await HpEntry.GetRecordByIdAsync( eid, includedFields: [ nameof( HpEntry.latest_version_id ) ], token: token ).ConfigureAwait( false );
						versionId = entry?.latest_version_id?.id;
					}
					if( versionId is not int vid || vid <= 0 )
						return PdmResult<PreviewImageDto?>.Success( null );

					byte[]? bytes = await this._details.GetPreviewImageAsync( vid, token ).ConfigureAwait( false );
					return PdmResult<PreviewImageDto?>.Success( bytes is { Length: > 0 } ? new PreviewImageDto( vid, bytes ) : null );
				} catch( Exception ex ) {
					return PdmResult<PreviewImageDto?>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<VersionContentStream>> OpenVersionContentStreamAsync(
		ReadVersionContentQuery query, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( query );
		return this.RunReadPipelineAsync(
			"pdm.open_version_content",
			query,
			async token => {
				if( query.VersionId <= 0 )
					return PdmResult<VersionContentStream>.Failure( PdmErrorCode.InvalidInput, "VersionId must be positive." );

				try {
					HpVersion? version = await HpVersion.GetRecordByIdAsync(
						query.VersionId,
						includedFields: [ nameof( HpVersion.id ), nameof( HpVersion.name ), nameof( HpVersion.file_size ), nameof( HpVersion.checksum ) ],
						token: token ).ConfigureAwait( false );
					if( version is null )
						return PdmResult<VersionContentStream>.Failure( PdmErrorCode.NotFound, $"Version {query.VersionId} was not found." );

					Result<byte[]> bytesRes = await ContentTransfer.DownloadBytesAsync( version, token ).ConfigureAwait( false );
					if( !bytesRes.Ok )
						return PdmResult<VersionContentStream>.Failure( PdmErrorCode.UpstreamError, bytesRes.Error );

					byte[] bytes = bytesRes.Value ?? [];
					MemoryStream ms = new( bytes, writable: false );
					return PdmResult<VersionContentStream>.Success( new VersionContentStream(
						VersionId: query.VersionId,
						FileName: version.name ?? $"version-{query.VersionId}",
						ContentLength: bytes.Length,
						Checksum: version.checksum,
						Stream: ms ) );
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					return PdmResult<VersionContentStream>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
				} catch( Exception ex ) {
					return PdmResult<VersionContentStream>.Failure( OdooTransport.ClassifyException( ex, token ) );
				}
			},
			ct );
	}

	public Task<PdmResult<DownloadResumeDto?>> GetResumableDownloadAsync( CancellationToken ct = default )
	{
		return this.RunReadPipelineAsync(
			"pdm.get_resumable_download",
			query: null,
			token => {
				token.ThrowIfCancellationRequested();
				if( readResumeState is not null )
					return Task.FromResult( PdmResult<DownloadResumeDto?>.Success( readResumeState() ) );

				DownloadResumeState? state = OpDownloadResume.GetStoredForCurrentAccount();
				if( state is null )
					return Task.FromResult( PdmResult<DownloadResumeDto?>.Success( null ) );

				return Task.FromResult( PdmResult<DownloadResumeDto?>.Success( new DownloadResumeDto(
					OperationName: string.IsNullOrWhiteSpace( state.OperationKind ) ? DownloadResumeKind.GetLatest : state.OperationKind,
					SavedAtUtc: state.UpdatedUtc,
					RemainingVersionIds: state.RemainingVersionIds,
					CompletedVersionIds: [],
					TotalCount: state.TotalCount > 0 ? state.TotalCount : state.RemainingCount,
					DownloadedBytes: state.DownloadedBytes,
					IsValid: state.HasRemainingWork,
					Summary: state.FormatSummary() ) ) );
			},
			ct );
	}

	// =========================================================================
	// Read Interception Pipeline & Core Detail Queries
	// =========================================================================

	private async Task<PdmResult<TResult>> RunReadPipelineAsync<TResult>(
		string operationName,
		object? query,
		Func<CancellationToken, Task<PdmResult<TResult>>> executeAsync,
		CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		IReadOnlyList<IPdmReadInterceptor> interceptors = this._readInterceptors.GetAll();
		if( interceptors.Count == 0 )
			return await executeAsync( ct ).ConfigureAwait( false );

		ReadInterceptionContext interceptionCtx = new(
			operationName,
			this._callContextAccessor.Current,
			query,
			new Dictionary<string, object?>( StringComparer.Ordinal ) );

		try {
			for( int i = 0; i < interceptors.Count; i++ ) {
				PdmResult veto = await interceptors[ i ].OnBeforeReadAsync( interceptionCtx, ct ).ConfigureAwait( false );
				if( !veto.IsSuccess )
					return PdmResult<TResult>.Failure( veto.Error! );
			}
		} catch( OperationCanceledException ) when( ct.IsCancellationRequested ) {
			return PdmResult<TResult>.Failure( PdmErrorCode.Cancelled, "Cancelled." );
		} catch( Exception ex ) {
			return PdmResult<TResult>.Failure( OdooTransport.ClassifyException( ex, ct ) );
		}

		PdmResult<TResult> result = await executeAsync( ct ).ConfigureAwait( false );
		object? observedPayload = result.IsSuccess ? result.Value : result.Error;
		for( int i = 0; i < interceptors.Count; i++ ) {
			try {
				await interceptors[ i ].OnAfterReadAsync( interceptionCtx, observedPayload, ct ).ConfigureAwait( false );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( PdmReadClient ),
					$"Read interceptor '{interceptors[ i ].InterceptorId}' failed in OnAfterReadAsync: {ex.Message}", ex );
			}
		}
		return result;
	}

	private async Task<PdmResult<IReadOnlyList<VersionHistoryDto>>> GetEntryHistoryCoreAsync(
		EntryDetailQuery query, CancellationToken ct )
	{
		if( query.EntryId <= 0 )
			return PdmResult<IReadOnlyList<VersionHistoryDto>>.Failure( PdmErrorCode.InvalidInput, "EntryId must be positive." );
		try {
			List<HistoryRow> rows = await this._details.GetHistoryAsync( new EntryRow { Id = query.EntryId, LatestId = query.VersionId }, ct ).ConfigureAwait( false );
			return PdmResult<IReadOnlyList<VersionHistoryDto>>.Success(
				[ .. rows.Select( r => new VersionHistoryDto(
					VersionId: r.Version,
					EntryId: query.EntryId,
					Name: r.Name ?? "",
					Revision: 0,
					AttachmentId: 0,
					FileSize: r.Size ?? 0,
					Checksum: null,
					FileModifyStamp: r.ModDate,
					CreatedByName: r.ModUser?.name,
					CreatedDate: r.RelDate,
					FullName: null,
					DirectoryCompleteName: null,
					HasPreview: false ) ) ] );
		} catch( Exception ex ) {
			return PdmResult<IReadOnlyList<VersionHistoryDto>>.Failure( OdooTransport.ClassifyException( ex, ct ) );
		}
	}

	private async Task<PdmResult<IReadOnlyList<VersionRelationDto>>> GetEntryParentsCoreAsync(
		EntryDetailQuery query, CancellationToken ct )
	{
		if( query.EntryId <= 0 )
			return PdmResult<IReadOnlyList<VersionRelationDto>>.Failure( PdmErrorCode.InvalidInput, "EntryId must be positive." );
		try {
			List<ParentRow> rows = await this._details
				.GetParentsAsync( new EntryRow { Id = query.EntryId, LatestId = query.VersionId }, query.AllVersions, ct )
				.ConfigureAwait( false );
			return PdmResult<IReadOnlyList<VersionRelationDto>>.Success(
				[ .. rows.Select( r => new VersionRelationDto(
					ChildVersionId: query.VersionId ?? 0,
					ParentVersionId: r.Version,
					EntryId: query.EntryId,
					EntryName: r.Name ?? "",
					Revision: 0,
					FullName: r.BasePath,
					VersionName: r.Name,
					FileTypeName: null,
					Count: 1,
					Checksum: null ) ) ] );
		} catch( Exception ex ) {
			return PdmResult<IReadOnlyList<VersionRelationDto>>.Failure( OdooTransport.ClassifyException( ex, ct ) );
		}
	}

	private async Task<PdmResult<IReadOnlyList<VersionRelationDto>>> GetEntryChildrenCoreAsync(
		EntryDetailQuery query, CancellationToken ct )
	{
		if( query.EntryId <= 0 )
			return PdmResult<IReadOnlyList<VersionRelationDto>>.Failure( PdmErrorCode.InvalidInput, "EntryId must be positive." );
		try {
			List<ChildrenRow> rows = await this._details.GetChildrenAsync( new EntryRow { Id = query.EntryId, LatestId = query.VersionId }, ct ).ConfigureAwait( false );
			return PdmResult<IReadOnlyList<VersionRelationDto>>.Success(
				[ .. rows.Select( r => new VersionRelationDto(
					ChildVersionId: r.Version,
					ParentVersionId: query.VersionId ?? 0,
					EntryId: query.EntryId,
					EntryName: r.Name ?? "",
					Revision: 0,
					FullName: r.BasePath,
					VersionName: r.Name,
					FileTypeName: null,
					Count: 1,
					Checksum: null ) ) ] );
		} catch( Exception ex ) {
			return PdmResult<IReadOnlyList<VersionRelationDto>>.Failure( OdooTransport.ClassifyException( ex, ct ) );
		}
	}

	private async Task<PdmResult<IReadOnlyList<VersionPropertyDto>>> GetEntryPropertiesCoreAsync(
		EntryDetailQuery query, CancellationToken ct )
	{
		if( query.EntryId <= 0 )
			return PdmResult<IReadOnlyList<VersionPropertyDto>>.Failure( PdmErrorCode.InvalidInput, "EntryId must be positive." );
		try {
			List<PropertiesRow> rows = await this._details.GetPropertiesAsync( new EntryRow { Id = query.EntryId, LatestId = query.VersionId }, ct ).ConfigureAwait( false );
			return PdmResult<IReadOnlyList<VersionPropertyDto>>.Success(
				[ .. rows.Select( static r => new VersionPropertyDto(
					Id: r.Property ?? 0,
					Name: r.Name ?? "",
					Value: r.ValueData?.ToString() ?? "",
					PropType: r.Type ?? PropertyType.None ) ) ] );
		} catch( Exception ex ) {
			return PdmResult<IReadOnlyList<VersionPropertyDto>>.Failure( OdooTransport.ClassifyException( ex, ct ) );
		}
	}

	private static Task<bool> ResolveCurrentUserPdmAdminAsync( OdooDefaults odoo, CancellationToken ct )
	{
		return odoo.Lookups.HpSettings is not null
			? Task.FromResult( odoo.IsCurrentUserPdmAdmin )
			: IsCurrentUserPdmAdminCoreAsync( ct );
	}

	private static async Task<bool> IsCurrentUserPdmAdminCoreAsync( CancellationToken ct )
	{
		Result<bool> res = await OdooRpc.ExecuteAsync<bool>(
			"res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: ct ).ConfigureAwait( false );
		return res.ValueOr( false );
	}

	private static DirectorySummaryDto MapDirectorySummary( OdooRow row )
	{
		string complete = row.Text( "complete_name" ) ?? row.Text( nameof( HpDirectory.name ) ) ?? "";
		return new DirectorySummaryDto(
			Id: row.Int( nameof( HpDirectory.id ) ) ?? 0,
			Name: row.Text( nameof( HpDirectory.name ) ) ?? "",
			CompleteName: complete,
			ParentId: row.RefId( nameof( HpDirectory.parent_id ) ),
			PathSegments: PwaPaths.SegmentsBelowRoot( complete ) );
	}

	private static EntryDto MapEntryDto( EntryRow row )
	{
		return new EntryDto(
			Name: row.Name ?? "",
			FullName: row.FullName ?? "",
			Extension: row.Type,
			FileTypeName: row.Type,
			CategoryName: row.Category?.name,
			CheckoutUserName: row.Checkout?.name,
			LocalPath: row.ResolveLocalPath(),
			EntryId: row.Id,
			DirectoryId: row.DirectoryId,
			LatestVersionId: row.LatestId,
			Revision: null,
			SizeBytes: row.Size,
			Checksum: row.Remote?.LatestChecksum,
			LocalDate: row.LocalDate,
			RemoteDate: row.RemoteDate,
			Status: row.Status,
			Deleted: row.Status == FileStatus.Dt || row.Remote?.Deleted is true,
			LocalOnly: row.ReprType == EntryReprType.Local,
			CheckedOutToCurrentUser: row.Status == FileStatus.Cm,
			CheckoutNodeId: row.CheckoutNodeId,
			CheckoutNodeName: row.CheckoutNodeName );
	}
}