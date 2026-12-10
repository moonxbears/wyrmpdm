using System.Globalization;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Core.Queries;

public sealed record EntrySearchQuery(
	string FileName, string NameComparer, bool CheckedOutToMe, bool DeletedRemotely,
	bool LocalOnly, int MaxResults, IReadOnlyList<SearchPropertiesRow> Properties,
	bool AllVersions = false, bool PresentLocally = false );

/// <summary>Searches Odoo entries and the local workspace folder (LoadAsync -> Shape).</summary>
public interface IQuerySearch
{
	Task<List<SearchRow>> SearchAsync( EntrySearchQuery query, CancellationToken token = default );
	Task<Result<List<SearchRow>>> SearchWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
		=> SearchViaLegacyAsync( query, token );
	IEnumerable<SearchPropertiesRow> GetSearchableProperties();
	IReadOnlyList<string> TreeSegmentsBelowRoot( SearchRow row );

	private async Task<Result<List<SearchRow>>> SearchViaLegacyAsync( EntrySearchQuery query, CancellationToken token )
	{
		try
		{
			return Result<List<SearchRow>>.Success( await SearchAsync( query, token ).ConfigureAwait( false ) );
		}
		catch( Exception ex ) when( ex is not OperationCanceledException )
		{
			return Result<List<SearchRow>>.Fail( ex.Message );
		}
	}
}

public sealed class QuerySearch( IPdmOperationLock? operationLock = null ) : IQuerySearch
{
	/// <summary>Names per server lookup when matching local files against the vault.</summary>
	internal const int LocalNameChunk = 100;

	private static readonly string[] ResultFields =
		[ nameof( HpEntry.id ), nameof( HpEntry.name ), "directory_complete_name" ];
	private static readonly string[] PropertyResultFields =
		[ nameof( HpVersionProperty.version_id ), nameof( HpVersionProperty.entry_id ) ];

	private readonly IPdmOperationLock? _operationLock = operationLock;

	public async Task<List<SearchRow>> SearchAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		Result<List<SearchRow>> result = await SearchWithStatusAsync( query, token ).ConfigureAwait( false );
		return result.Ok ? result.Value ?? [] : throw new InvalidOperationException( result.Error ?? "Entry search failed." );
	}

	public async Task<Result<List<SearchRow>>> SearchWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		int maxResults = query.MaxResults > 0 ? query.MaxResults : int.MaxValue;
		Result<List<SearchRow>> result = query.LocalOnly
			? await LoadLocalAgainstServerAsync( query, maxResults, token ).ConfigureAwait( false )
			: await LoadServerAsync( query, maxResults, token ).ConfigureAwait( false );
		if( result.Ok && result.Value is { } rows )
			rows.Sort( static ( a, b ) => string.CompareOrdinal( a.Name, b.Name ) );
		return result;
	}

	public IEnumerable<SearchPropertiesRow> GetSearchableProperties()
		=> OdooDefaults.Instance.Lookups.IdToProp.Select( pair => new SearchPropertiesRow
		{
			Name = pair.Value.name,
			ID = pair.Key,
			IsTextOrDate = pair.Value.prop_type is "text" or "date",
		} );

	public IReadOnlyList<string> TreeSegmentsBelowRoot( SearchRow row )
		=> string.IsNullOrEmpty( row.Directory )
			? []
			: row.Id is not null
				? PwaPaths.SegmentsBelowRoot( row.Directory )
				: PwaPaths.LocalSegments( row.Directory ) ?? [];

	internal static List<SearchRow> ShapeServerRows( IReadOnlyList<OdooRow> results, int maxResults, bool presentLocally = false )
	{
		IEnumerable<OdooRow> filtered = presentLocally
			? results.Where( IsPresentLocally )
			: results;

		return [ .. filtered.Take( maxResults ).Select( static entry => new SearchRow
		{
			Id = entry.Int( nameof( HpEntry.id ) ),
			Name = entry.Text( nameof( HpEntry.name ) ),
			Directory = entry.Text( "directory_complete_name" ),
		} ) ];
	}

	internal static List<SearchRow> ShapeLocalOnlyRows(
		IReadOnlyList<(FileInfo File, string ServerDirectory)> local,
		IReadOnlyDictionary<string, HashSet<string>> remotePathsByName,
		int maxResults )
		=> [ .. local
			.Where( item => !remotePathsByName.TryGetValue( item.File.Name, out HashSet<string>? paths )
				|| !paths.Contains( item.ServerDirectory ) )
			.Take( maxResults )
			.Select( static item => new SearchRow { Id = null, Name = item.File.Name, Directory = item.File.DirectoryName } ) ];

	internal static async ValueTask<(OdooDomain Domain, bool Impossible)> BuildDomainWithStatusAsync(
		EntrySearchQuery query, CancellationToken token = default )
	{
		(OdooDomain domain, bool impossible, string? error) = await BuildDomainCoreAsync( query, token ).ConfigureAwait( false );
		return error is null ? ( domain, impossible ) : throw new InvalidOperationException( error );
	}

	internal static bool TryBuildPropertyFilterTerm(
		SearchPropertiesRow property, out string field, out object? value, out string? error )
	{
		HpProperty? propDef = OdooDefaults.Instance.Lookups.IdToProp.GetValueOrDefault( property.ID );
		string propName = property.Name ?? propDef?.name ?? $"#{property.ID}";
		string? propType = propDef?.prop_type;
		field = ResolvePropertyField( propType );

		if( property.Comparer is Operators.ChildOf or Operators.ParentOf )
		{
			value = null;
			error = $"Operator '{property.Comparer.ToOdoo()}' is not supported for property '{propName}'.";
			return false;
		}

		if( property.Comparer == Operators.Unset )
		{
			value = false;
			error = null;
			return true;
		}

		string? raw = property.Value;
		if( property.Comparer is Operators.In or Operators.NotIn )
			return TryParseListValue( propType, propName, property.Comparer, raw, out value, out error );

		(object? parsedValue, string? parsedError) = ParseSinglePropertyValue( propType, propName, raw );
		if( parsedError is not null )
		{
			field = string.Empty;
			value = null;
			error = parsedError;
			return false;
		}
		value = parsedValue;
		error = null;
		return true;
	}

	private static string ResolvePropertyField( string? propType ) => propType switch
	{
		"number" => nameof( HpVersionProperty.number_value ),
		"yesno" => nameof( HpVersionProperty.yesno_value ),
		"date" => nameof( HpVersionProperty.date_value ),
		_ => nameof( HpVersionProperty.text_value ),
	};

	private static (object? Value, string? Error) ParseSinglePropertyValue( string? propType, string propName, string? raw )
		=> propType switch
		{
			"number" => double.TryParse( raw?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double num )
				&& double.IsFinite( num )
				? ( num, null )
				: ( null, $"Property '{propName}' requires a valid number." ),
			"yesno" => ParseYesNo( raw ) is { } flag
				? ( flag, null )
				: ( null, $"Property '{propName}' requires true/false (or yes/no, 1/0)." ),
			"date" => !string.IsNullOrWhiteSpace( raw )
				&& DateTime.TryParse(
					raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime date )
				? ( OdooValues.OutDateTime( date ), null )
				: ( null, $"Property '{propName}' requires a valid date." ),
			_ => ( raw ?? string.Empty, null ),
		};

	private static bool TryParseListValue(
		string? propType, string propName, Operators op, string? raw, out object? value, out string? error )
	{
		string[] items = OdooDomain.SplitListValues( raw );
		if( items.Length == 0 )
		{
			value = null;
			error = $"Property '{propName}' requires at least one comma-separated value for '{op.ToOdoo()}'.";
			return false;
		}

		if( propType is not ( "number" or "yesno" or "date" ) )
		{
			value = items;
			error = null;
			return true;
		}

		List<object> parsed = new( items.Length );
		foreach( string item in items )
		{
			(object? singleVal, string? singleErr) = ParseSinglePropertyValue( propType, propName, item );
			if( singleErr is not null )
			{
				value = null;
				error = singleErr;
				return false;
			}
			parsed.Add( singleVal! );
		}
		value = parsed;
		error = null;
		return true;
	}

	private static bool IsPresentLocally( OdooRow entry )
	{
		string? name = entry.Text( nameof( HpEntry.name ) );
		if( !PwaPaths.IsSingleSafeFileName( name ) )
			return false;
		string? dir = entry.Text( "directory_complete_name" );
		string? localDir = !string.IsNullOrWhiteSpace( dir )
			? PwaPaths.ToAbsolute( dir )
			: ( string.IsNullOrWhiteSpace( PwaPaths.Vault ) ? null : PwaPaths.Vault );
		if( string.IsNullOrWhiteSpace( localDir ) )
			return false;
		string fullPath = Path.Combine( localDir, name );
		return PwaPaths.IsInside( fullPath ) && File.Exists( fullPath );
	}

	private static async Task<Result<List<SearchRow>>> LoadServerAsync(
		EntrySearchQuery query, int maxResults, CancellationToken token )
	{
		(OdooDomain domain, bool impossible, string? error) = await BuildDomainCoreAsync( query, token ).ConfigureAwait( false );
		if( error is not null )
			return Result<List<SearchRow>>.Fail( error );
		if( impossible )
			return Result<List<SearchRow>>.Success( [] );

		int? rpcLimit = !query.PresentLocally && query.MaxResults > 0 ? query.MaxResults : null;
		Result<IReadOnlyList<OdooRow>> found = await OdooRpc.SearchReadAsync(
			HpEntry.ModelName, domain, ResultFields, limit: rpcLimit, timeoutMs: OdooRpc.LongTimeout, token: token )
			.ConfigureAwait( false );
		if( !found.Ok )
		{
			HackLogger.Error( "EntrySearch", $"Entry search failed: {found.Error}" );
			return Result<List<SearchRow>>.Fail( found.Error ?? "entry search failed" );
		}
		return Result<List<SearchRow>>.Success( ShapeServerRows( found.ValueOr( [] ), maxResults, query.PresentLocally ) );
	}

	/// <summary>
	/// "Local only" (audit S4-01): scan the working folder first (honoring ignore-filter rules), then ask the server
	/// about active non-deleted entries matching those file names, case-insensitively. A failed server read is reported
	/// so local files are not falsely marked local-only.
	/// </summary>
	private async Task<Result<List<SearchRow>>> LoadLocalAgainstServerAsync(
		EntrySearchQuery query, int maxResults, CancellationToken token )
	{
		_operationLock?.ThrowIfLockedByOther( "Local Only Search" );
		List<(FileInfo File, string ServerDirectory)> local = await Task
			.Run( () => ScanLocalFiles( query.FileName, token ), token ).ConfigureAwait( false );
		if( local.Count == 0 )
			return Result<List<SearchRow>>.Success( [] );

		OdooDomain activeEntriesDomain = OdooDomain
			.Where( nameof( HpEntry.deleted ), false )
			.And( $"{nameof( HpEntry.dir_id )}.{nameof( HpDirectory.deleted )}", false );

		Dictionary<string, HashSet<string>> remotePathsByName = new( StringComparer.OrdinalIgnoreCase );
		string[] names = [ .. local.Select( static l => l.File.Name ).Distinct( StringComparer.OrdinalIgnoreCase ) ];
		for( int start = 0; start < names.Length; start += LocalNameChunk )
		{
			OdooDomain nameFilter = QueryDependencies.BuildILikeOrDomain(
				nameof( HpEntry.name ), OdooRpc.SliceChunk( names, start, LocalNameChunk ) );
			Result<IReadOnlyList<OdooRow>> found = await OdooRpc.SearchReadAsync(
				HpEntry.ModelName, activeEntriesDomain & nameFilter, ResultFields,
				timeoutMs: OdooRpc.LongTimeout, token: token ).ConfigureAwait( false );
			if( !found.Ok )
			{
				HackLogger.Error( "EntrySearch", $"Entry search failed: {found.Error}" );
				return Result<List<SearchRow>>.Fail( $"the server lookup failed: {found.Error}" );
			}
			foreach( OdooRow entry in found.ValueOr( [] ) )
			{
				if( entry.Text( nameof( HpEntry.name ) ) is string name
					&& entry.Text( "directory_complete_name" ) is string path )
				{
					if( !remotePathsByName.TryGetValue( name, out HashSet<string>? paths ) )
						remotePathsByName[ name ] = paths = new( StringComparer.OrdinalIgnoreCase );
					paths.Add( path );
				}
			}
		}

		return Result<List<SearchRow>>.Success( ShapeLocalOnlyRows( local, remotePathsByName, maxResults ) );
	}

	private static async ValueTask<(OdooDomain Domain, bool Impossible, string? Error)> BuildDomainCoreAsync(
		EntrySearchQuery query, CancellationToken token )
	{
		OdooDomain domain = OdooDomain.All;
		if( query.FileName.Length > 0 )
			domain = domain.And( nameof( HpEntry.name ), query.NameComparer, query.FileName );
		if( query.LocalOnly )
			return ( domain, false, null );

		if( query.CheckedOutToMe )
			domain = domain.And( nameof( HpEntry.checkout_user ), OdooDefaults.Instance.OdooId );
		domain = query.DeletedRemotely
			? domain.And( nameof( HpEntry.deleted ), true )
			: domain.And( nameof( HpEntry.deleted ), false )
				.And( $"{nameof( HpEntry.dir_id )}.{nameof( HpDirectory.deleted )}", false );

		if( query.Properties.Count == 0 )
			return ( domain, false, null );

		Result<HashSet<int>> matched = await MatchPropertiesAsync( query.Properties, query.AllVersions, token )
			.ConfigureAwait( false );
		if( !matched.Ok )
			return ( domain, true, matched.Error );
		int[] matchedIds = [ .. matched.Value! ];
		string targetField = query.AllVersions ? nameof( HpEntry.id ) : nameof( HpEntry.latest_version_id );
		return ( domain.And( targetField, Operators.In, matchedIds ),
			matchedIds.Length == 0, null );
	}

	private static bool? ParseYesNo( string? raw ) => raw?.Trim().ToLowerInvariant() switch
	{
		"true" or "yes" or "1" => true,
		"false" or "no" or "0" => false,
		_ => null,
	};

	private static async Task<Result<HashSet<int>>> MatchPropertiesAsync(
		IReadOnlyList<SearchPropertiesRow> properties, bool returnEntryIds, CancellationToken token )
	{
		OdooDomain[] filters = new OdooDomain[ properties.Count ];
		for( int i = 0; i < properties.Count; i++ )
		{
			SearchPropertiesRow property = properties[ i ];
			if( !TryBuildPropertyFilterTerm( property, out string field, out object? value, out string? error ) )
				return Result<HashSet<int>>.Fail( error ?? "Invalid property filter." );
			filters[ i ] = OdooDomain.Where( nameof( HpVersionProperty.prop_id ), property.ID )
				.And( field, property.Comparer, value );
		}

		Task<Result<IReadOnlyList<OdooRow>>>[] queries = [ .. filters.Select( filter =>
			OdooRpc.SearchReadAsync(
				HpVersionProperty.ModelName, filter, PropertyResultFields, timeoutMs: OdooRpc.LongTimeout, token: token ) ) ];

		Result<IReadOnlyList<OdooRow>>[] allMatches = await Task.WhenAll( queries ).ConfigureAwait( false );
		Dictionary<int, int>? versionToEntry = null;
		foreach( Result<IReadOnlyList<OdooRow>> match in allMatches )
		{
			if( !match.Ok )
			{
				string err = match.Error ?? "property search failed";
				HackLogger.Error( "EntrySearch", $"Property search failed: {err}" );
				return Result<HashSet<int>>.Fail( err );
			}
			IReadOnlyList<OdooRow> rows = match.ValueOr( [] );
			Dictionary<int, int> next = new( rows.Count );
			foreach( OdooRow row in rows )
			{
				if( row.RefId( nameof( HpVersionProperty.version_id ) ) is int vid and not 0
					&& ( versionToEntry is null || versionToEntry.ContainsKey( vid ) ) )
				{
					int entryId = row.RefId( nameof( HpVersionProperty.entry_id ) )
						?? ( versionToEntry is not null && versionToEntry.TryGetValue( vid, out int prevEntry ) ? prevEntry : 0 );
					next[ vid ] = entryId;
				}
			}
			versionToEntry = next;
			if( versionToEntry.Count == 0 )
				break;
		}

		if( versionToEntry is null || versionToEntry.Count == 0 )
			return Result<HashSet<int>>.Success( [] );

		if( !returnEntryIds )
			return Result<HashSet<int>>.Success( [ .. versionToEntry.Keys ] );

		HashSet<int> entryIds = new( versionToEntry.Count );
		foreach( int eid in versionToEntry.Values )
		{
			if( eid > 0 )
				entryIds.Add( eid );
		}
		return Result<HashSet<int>>.Success( entryIds );
	}

	private static List<(FileInfo File, string ServerDirectory)> ScanLocalFiles( string fileName, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		string pwaPath = HackDefaults.Instance.PwaPathAbsolute;
		if( string.IsNullOrWhiteSpace( pwaPath ) )
			return [];
		DirectoryInfo pwa = new( pwaPath );
		if( !pwa.Exists )
			return [];

		bool hasFilter = !string.IsNullOrEmpty( fileName );
		List<(FileInfo, string)> files = [];
		foreach( FileInfo file in pwa.EnumerateFiles( "*", FileOps.RecursiveEnumOptions ) )
		{
			token.ThrowIfCancellationRequested();
			if( EntryStatusResolver.IsFilteredName( file.Name ) )
				continue;
			if( hasFilter && !file.Name.Contains( fileName, StringComparison.OrdinalIgnoreCase ) )
				continue;
			files.Add( ( file, PwaPaths.ToServerDirectory( file.DirectoryName ) ?? "" ) );
		}
		return files;
	}
}
