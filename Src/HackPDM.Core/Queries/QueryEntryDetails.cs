using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Queries;

/// <summary>Loads detail tabs (history, parents, children, properties, version info) and preview images (LoadAsync -> Shape).</summary>
public interface IQueryEntryDetails
{
	Task<List<HistoryRow>> GetHistoryAsync( EntryRow entry, CancellationToken token = default );
	Task<List<ParentRow>> GetParentsAsync( EntryRow entry, CancellationToken token = default );
	Task<List<ParentRow>> GetParentsAsync( EntryRow entry, bool allVersions, CancellationToken token = default )
		=> GetParentsAsync( entry, token );
	Task<List<ChildrenRow>> GetChildrenAsync( EntryRow entry, CancellationToken token = default );
	Task<List<PropertiesRow>> GetPropertiesAsync( EntryRow entry, CancellationToken token = default );
	Task<List<VersionRow>> GetVersionInfoAsync( EntryRow entry, CancellationToken token = default );
	ValueTask<byte[]?> GetPreviewImageAsync( int? versionId, CancellationToken token = default );
	ValueTask<byte[]?> GetLocalPreviewImageAsync( string? filePath, CancellationToken token = default );
}

public sealed class QueryEntryDetails( IDocumentParserRegistry? parserRegistry = null ) : IQueryEntryDetails
{
	private readonly IDocumentParserRegistry _parsers = parserRegistry ?? DocumentParserRegistry.Default;
	private static readonly string[] HistoryIncludedFields =
	[
		nameof( HpVersion.file_modify_stamp ),
		nameof( HpVersion.file_size ),
	];
	private static readonly string[] HistoryInsertFields = [ "create_uid" ];
	private static readonly string[] ReleaseFields = [ "release_version_id", "release_stamp" ];
	private static readonly string[] RelationIncludedFields = [ nameof( HpVersion.name ) ];
	private static readonly string[] RelationInsertFields = [ "directory_complete_name" ];
	private static readonly string[] PropertyExcludedFields = [ nameof( HpVersionProperty.entry_id ) ];
	private static readonly string[] VersionInfoIncludedFields =
	[
		nameof( HpVersion.name ), nameof( HpVersion.checksum ), nameof( HpVersion.file_size ),
		nameof( HpVersion.dir_id ), nameof( HpVersion.node_id ), nameof( HpVersion.entry_id ),
		nameof( HpVersion.attachment_id ), nameof( HpVersion.file_modify_stamp ),
	];

	public async Task<List<HistoryRow>> GetHistoryAsync( EntryRow entry, CancellationToken token = default )
	{
		if( entry.Id is not int id )
			return [];
		HpVersion[] versions = await HpEntry.GetRelatedRecordByIdsOrThrowAsync<HpVersion>(
			[ id ], "version_ids", includedFields: HistoryIncludedFields, insertFields: HistoryInsertFields,
			token: token ).ConfigureAwait( false );
		int[] versionIds = [ .. versions.Select( static v => v.id ?? 0 ).Where( static vid => vid > 0 ).Distinct() ];
		Dictionary<int, DateTime> releaseDates = versionIds.Length > 0
			? await LoadReleaseDatesByVersionAsync( versionIds, token ).ConfigureAwait( false )
			: [];
		return ShapeHistory( versions, OdooDefaults.Instance.Lookups.IdToUser, releaseDates );
	}

	public Task<List<ParentRow>> GetParentsAsync( EntryRow entry, CancellationToken token = default )
		=> GetParentsAsync( entry, allVersions: false, token );

	public async Task<List<ParentRow>> GetParentsAsync( EntryRow entry, bool allVersions, CancellationToken token = default )
	{
		HpVersion[] versions = allVersions && entry.Id is int entryId and > 0
			? DeduplicateVersions( await HpEntry.GetRelatedRecordByIdsOrThrowAsync<HpVersion>(
				[ entryId ], $"version_ids.{nameof( HpVersion.parent_ids )}",
				includedFields: RelationIncludedFields, insertFields: RelationInsertFields,
				token: token ).ConfigureAwait( false ) )
			: await LoadRelatedVersionsAsync( entry, nameof( HpVersion.parent_ids ), token ).ConfigureAwait( false );

		return ShapeRelatedRows(
			versions,
			static v => new ParentRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway },
			static r => r.Version );
	}

	public async Task<List<ChildrenRow>> GetChildrenAsync( EntryRow entry, CancellationToken token = default )
	{
		bool shouldScanLocal = entry.Id is null || entry.Status is FileStatus.Lo or FileStatus.Cm or FileStatus.Lm;
		if( shouldScanLocal && entry.ResolveLocalPath() is { Length: > 0 } localPath
			&& File.Exists( localPath )
			&& this._parsers.Resolve( localPath ) is not null ) {
			(List<ChildrenRow> localRows, Exception? localError) = await TryReadLocalChildrenAsync(
				localPath, token, this._parsers ).ConfigureAwait( false );
			if( localError is null ) {
				return localRows;
			}
			if( entry.Id is null ) {
				throw new InvalidOperationException(
					$"Could not read local document references for '{entry.Name}': {localError.Message}", localError );
			}
			HackLogger.Warn(
				"EntryDetails",
				$"Local reference scan failed for '{localPath}'; falling back to server dependents: {localError.Message}",
				localError );
		}

		return entry.Id is null
			? []
			: ShapeRelatedRows(
				await LoadRelatedVersionsAsync( entry, nameof( HpVersion.child_ids ), token ).ConfigureAwait( false ),
				static v => new ChildrenRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway ?? "" },
				static r => r.Version );
	}

	private static async Task<(List<ChildrenRow> Rows, Exception? Error)> TryReadLocalChildrenAsync(
		string localFilePath,
		CancellationToken token,
		IDocumentParserRegistry? parserRegistry )
	{
		token.ThrowIfCancellationRequested();
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		if( string.IsNullOrWhiteSpace( localFilePath ) || !File.Exists( localFilePath ) )
			return ([], null);
		IDocumentMetadataParser? parser = parsers.Resolve( localFilePath );
		if( parser is null )
			return ([], null);

		List<SwDependencies.Reference> references;
		try {
			IReadOnlyList<string> storedRefs = await parser.ReadDependenciesAsync( localFilePath, token ).ConfigureAwait( false );
			SwReferenceResolver resolver = new( PwaPaths.Vault );
			references = new List<SwDependencies.Reference>( storedRefs.Count );
			for( int i = 0; i < storedRefs.Count; i++ ) {
				token.ThrowIfCancellationRequested();
				string stored = storedRefs[ i ];
				references.Add( new SwDependencies.Reference( stored, resolver.ResolveDetailed( stored, localFilePath, token ) ) );
			}
		} catch( OperationCanceledException ) {
			throw;
		} catch( Exception ex ) {
			return ([], ex);
		}

		if( references.Count == 0 )
			return ([], null);

		HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );
		List<ChildrenRow> rows = new( references.Count );
		foreach( SwDependencies.Reference reference in references ) {
			token.ThrowIfCancellationRequested();
			string key = !string.IsNullOrEmpty( reference.Local ) ? reference.Local : reference.Stored;
			if( string.IsNullOrWhiteSpace( key ) || !seen.Add( key ) )
				continue;

			string name = Path.GetFileName( key );
			string basePath = FormatLocalReferenceBasePath( reference );
			rows.Add( new ChildrenRow {
				Version = 0,
				Name = string.IsNullOrEmpty( name ) ? key : name,
				BasePath = basePath,
			} );
		}

		rows.Sort( static ( a, b ) => StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name ) );
		return (rows, null);
	}

	private static string FormatLocalReferenceBasePath( SwDependencies.Reference reference )
	{
		if( reference.Local is { Length: > 0 } local ) {
			string? dir = Path.GetDirectoryName( local );
			if( string.IsNullOrEmpty( dir ) )
				return "";
			if( PwaPaths.LocalSegments( dir ) is { } segs )
				return string.Join( Path.DirectorySeparatorChar, segs );
			return dir;
		}

		string? storedDir = Path.GetDirectoryName( reference.Stored );
		return storedDir ?? "";
	}

	public async Task<List<PropertiesRow>> GetPropertiesAsync( EntryRow entry, CancellationToken token = default )
	{
		if( entry.Id is not int id ) {
			if( entry.ResolveLocalPath() is { Length: > 0 } localPath
				&& File.Exists( localPath )
				&& this._parsers.Resolve( localPath ) is { } parser ) {
				return await ReadLocalPropertiesAsync( entry.Name, localPath, parser, token ).ConfigureAwait( false );
			}
			return [];
		}
		HpVersionProperty[] props = await HpEntry.GetRelatedRecordByIdsOrThrowAsync<HpVersionProperty>(
			[ id ], "version_ids.version_property_ids", excludedFields: PropertyExcludedFields, token: token )
			.ConfigureAwait( false );
		return ShapeProperties( props );
	}

	private static async Task<List<PropertiesRow>> ReadLocalPropertiesAsync(
		string? entryName,
		string localFilePath,
		IDocumentMetadataParser parser,
		CancellationToken token )
	{
		try {
			if( DocumentParserRegistry.IsBuiltInSolidWorksParser( parser ) && SolidWorksUtil.DocMgr is { } docMgr ) {
				return ReadLocalSolidWorksProperties( localFilePath, docMgr, token );
			}

			IReadOnlyDictionary<string, string> rawProps = await parser
				.ReadPropertiesAsync( localFilePath, token ).ConfigureAwait( false );
			return ShapeLocalDictionaryProperties( rawProps, token );
		} catch( OperationCanceledException ) {
			throw;
		} catch( Exception ex ) {
			HackLogger.Warn( "EntryDetails", $"Could not read local properties for '{localFilePath}': {ex.Message}", ex );
			throw new InvalidOperationException(
				$"Could not read local properties for '{entryName}': {ex.Message}", ex );
		}
	}

	private static List<PropertiesRow> ReadLocalSolidWorksProperties(
		string localFilePath,
		ISwDocumentReader docMgr,
		CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		List<Tuple<string, string, string, object>>? raw = docMgr.GetProperties( localFilePath );
		if( raw is not { Count: > 0 } ) {
			return [];
		}

		List<PropertiesRow> rows = new( raw.Count );
		foreach( Tuple<string, string, string, object> item in raw ) {
			token.ThrowIfCancellationRequested();
			string? config = string.IsNullOrEmpty( item.Item1 ) ? null : item.Item1;
			rows.Add( new PropertiesRow
			{
				Version = 0,
				Configuration = config,
				Name = item.Item2,
				Type = ParsePropertyType( item.Item3 ),
				ValueData = item.Item4,
			} );
		}

		SortLocalProperties( rows );
		return rows;
	}

	private static List<PropertiesRow> ShapeLocalDictionaryProperties(
		IReadOnlyDictionary<string, string> rawProps,
		CancellationToken token )
	{
		if( rawProps.Count == 0 ) {
			return [];
		}

		List<PropertiesRow> rows = new( rawProps.Count );
		foreach( KeyValuePair<string, string> pair in rawProps ) {
			token.ThrowIfCancellationRequested();
			int sep = pair.Key.IndexOf( ':' );
			string? config = sep > 0 ? pair.Key[ ..sep ] : null;
			string name = sep > 0 ? pair.Key[ ( sep + 1 ).. ] : pair.Key;
			rows.Add( new PropertiesRow
			{
				Version = 0,
				Configuration = config,
				Name = name,
				Type = PropertyType.Text,
				ValueData = pair.Value,
			} );
		}

		SortLocalProperties( rows );
		return rows;
	}

	private static PropertyType ParsePropertyType( string? rawType )
		=> rawType?.Trim().ToLowerInvariant() switch
		{
			"text" => PropertyType.Text,
			"number" => PropertyType.Number,
			"yesno" => PropertyType.Yesno,
			"date" => PropertyType.Date,
			_ => PropertyType.None,
		};

	private static void SortLocalProperties( List<PropertiesRow> rows )
		=> rows.Sort( static ( a, b ) => {
			int cfg = StringComparer.OrdinalIgnoreCase.Compare( a.Configuration ?? string.Empty, b.Configuration ?? string.Empty );
			return cfg != 0 ? cfg : StringComparer.OrdinalIgnoreCase.Compare( a.Name ?? string.Empty, b.Name ?? string.Empty );
		} );

	public async Task<List<VersionRow>> GetVersionInfoAsync( EntryRow entry, CancellationToken token = default )
	{
		if( entry.Id is null )
			return [];
		HpVersion? version = entry.LatestId is null
			? ( await HpEntry.GetRelatedRecordByIdsOrThrowAsync<HpVersion>(
				[ entry.Id.Value ], nameof( HpEntry.latest_version_id ),
				includedFields: VersionInfoIncludedFields, token: token )
				.ConfigureAwait( false ) ).FirstOrDefault()
			: await HpVersion.GetRecordByIdOrThrowAsync(
				entry.LatestId.Value, includedFields: VersionInfoIncludedFields, token: token )
				.ConfigureAwait( false );
		return ShapeVersionInfo( version );
	}

	public async ValueTask<byte[]?> GetPreviewImageAsync( int? versionId, CancellationToken token = default )
	{
		if( token.IsCancellationRequested || versionId is not int id || id == 0 )
			return null;
		HpVersion? version = ( await HpVersion.GetRecordsByIdsAsync(
			[ id ], includedFields: [ nameof( HpVersion.preview_image ) ], token: token )
			.ConfigureAwait( false ) )?.FirstOrDefault();
		return !token.IsCancellationRequested && version?.preview_image is { Length: > 0 } bytes ? bytes : null;
	}

	public async ValueTask<byte[]?> GetLocalPreviewImageAsync( string? filePath, CancellationToken token = default )
	{
		if( token.IsCancellationRequested || string.IsNullOrWhiteSpace( filePath ) )
			return null;
		IDocumentMetadataParser? parser = this._parsers.Resolve( filePath );
		if( parser is null )
			return null;
		return await parser.ExtractPreviewBytesAsync( filePath, token ).ConfigureAwait( false );
	}

	private static async Task<Dictionary<int, DateTime>> LoadReleaseDatesByVersionAsync(
		IReadOnlyList<int> versionIds, CancellationToken token )
	{
		Dictionary<int, DateTime> dates = [];
		if( versionIds.Count == 0 )
			return dates;

		Result<IReadOnlyList<OdooRow>> res = await OdooRpc.SearchReadAsync(
			"hp.release",
			OdooDomain.Where( "release_version_id", Operators.In, versionIds ),
			ReleaseFields,
			timeoutMs: OdooRpc.LongTimeout,
			token: token ).ConfigureAwait( false );
		if( !res.Ok )
			throw new OdooException( res.Error ?? "Failed to query release dates." );
		if( res.Value is not { Count: > 0 } rows )
			return dates;

		foreach( OdooRow row in rows ) {
			int? vid = row.RefId( "release_version_id" );
			DateTime? stamp = OdooValues.ReadDateTime( row.GetValueOrDefault( "release_stamp" ) );
			if( vid is int versionId and > 0 && stamp is DateTime dt && dt != default ) {
				if( !dates.TryGetValue( versionId, out DateTime existing ) || dt > existing )
					dates[ versionId ] = dt;
			}
		}
		return dates;
	}

	private static HpVersion[] DeduplicateVersions( HpVersion[] versions )
	{
		if( versions.Length <= 1 )
			return versions;
		HashSet<int> seenIds = new( versions.Length );
		List<HpVersion> unique = new( versions.Length );
		foreach( HpVersion version in versions ) {
			int vid = version.id ?? 0;
			if( vid <= 0 || seenIds.Add( vid ) )
				unique.Add( version );
		}
		return [ .. unique ];
	}

	private static async Task<HpVersion[]> LoadRelatedVersionsAsync( EntryRow entry, string relation, CancellationToken token )
		=> entry switch {
			{ LatestId: not ( null or 0 ) } => await HpVersion.GetRelatedRecordByIdsOrThrowAsync<HpVersion>(
				[ entry.LatestId.Value ], relation, includedFields: RelationIncludedFields,
				insertFields: RelationInsertFields, token: token ).ConfigureAwait( false ),
			{ Id: not ( null or 0 ) } => await HpEntry.GetRelatedRecordByIdsOrThrowAsync<HpVersion>(
				[ entry.Id.Value ], $"{nameof( HpEntry.latest_version_id )}.{relation}",
				includedFields: RelationIncludedFields, insertFields: RelationInsertFields, token: token )
				.ConfigureAwait( false ),
			_ => [],
		};

	internal static List<HistoryRow> ShapeHistory( HpVersion[] versions, IReadOnlyDictionary<int, HpUser> idToUser )
		=> ShapeHistory( versions, idToUser, releaseDatesByVersionId: null );

	internal static List<HistoryRow> ShapeHistory(
		HpVersion[] versions,
		IReadOnlyDictionary<int, HpUser> idToUser,
		IReadOnlyDictionary<int, DateTime>? releaseDatesByVersionId )
		=> [ .. versions.Select( version =>
		{
			int? modUser = OdooValues.Many2OneId( version.HashedValues.GetValueOrDefault( "create_uid" ) );
			DateTime? relDate = version.id is int vid
				&& releaseDatesByVersionId is not null
				&& releaseDatesByVersionId.TryGetValue( vid, out DateTime stamp )
				? stamp
				: null;
			return new HistoryRow
			{
				Version = version.id ?? 0,
				ModUser = modUser is int u ? idToUser.GetValueOrDefault( u ) : null,
				ModDate = version.file_modify_stamp,
				Size = version.file_size,
				RelDate = relDate,
			};
		} ).OrderByDescending( static r => r.Version ) ];

	internal static List<TRow> ShapeRelatedRows<TRow>(
		HpVersion[] versions, Func<HpVersion, TRow> map, Func<TRow, int> orderKey )
		=> [ .. versions.Select( map ).OrderByDescending( orderKey ) ];

	internal static List<PropertiesRow> ShapeProperties( HpVersionProperty[] props )
		=> [ .. props.Where( static p => p.id is not ( null or 0 ) ).Select( static p =>
		{
			PropertyType type = p.GetValueType();
			return new PropertiesRow
			{
				Version = p.version_id?.id ?? 0,
				Configuration = p.sw_config_name,
				Name = p.prop_name,
				Property = p.prop_id,
				Type = type,
				ValueData = type switch
				{
					PropertyType.Yesno => p.yesno_value,
					PropertyType.Number => p.number_value,
					PropertyType.Text => p.text_value,
					PropertyType.Date => p.date_value,
					_ => null,
				},
			};
		} ).OrderByDescending( static r => r.Version ) ];

	internal static List<VersionRow> ShapeVersionInfo( HpVersion? version )
		=> version is null
			? []
			:
			[
				new VersionRow
				{
					Id = version.id ?? 0, Name = version.name, Checksum = version.checksum,
					FileSize = version.file_size, DirectoryId = version.dir_id, NodeId = version.node_id,
					EntryId = version.entry_id, AttachmentId = version.attachment_id,
					ModifyDate = version.file_modify_stamp, OdooCompletePath = version.dir_id?.name,
				},
			];
}