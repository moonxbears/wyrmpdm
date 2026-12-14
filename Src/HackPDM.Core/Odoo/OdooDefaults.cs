using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Credentials;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Odoo;

/// <summary>Connection settings backed by local JSON settings and the OS credential store.</summary>
public sealed class OdooConnectionSettings( ISettingsProvider? settings ) : IOdooConnectionSummary
{
	private readonly Lock _gate = new();
	private ISettingsProvider? _settings = settings;
	private string? _user;
	private string? _pass;
	private string? _address;
	private string? _port;
	private string? _db;
	private string? _url;
	private string? _credentialTarget;
	private bool? _useHttps;

	public ISettingsProvider? Settings
	{
		get
		{
			lock( this._gate )
				return this._settings;
		}
		set
		{
			lock( this._gate )
			{
				if( ReferenceEquals( this._settings, value ) )
					return;
				this._settings = value;
				this._user = null;
				this._pass = null;
				this._address = null;
				this._port = null;
				this._db = null;
				this._url = null;
				this._credentialTarget = null;
				this._useHttps = null;
			}
		}
	}

	private (string? UserName, string? Password)? ReadCreds()
		=> CrossPlatformCredentialManager.ReadCredential( this.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );

	public string? OdooUser
	{
		get
		{
			lock( this._gate )
			{
				if( !string.IsNullOrEmpty( this._user ) )
					return this._user;
			}
			string? readUser = this.ReadCreds()?.UserName;
			lock( this._gate )
			{
				if( string.IsNullOrEmpty( this._user ) )
					this._user = readUser;
				return this._user;
			}
		}
		set
		{
			lock( this._gate )
				this._user = value;
		}
	}

	public string? OdooPass
	{
		get
		{
			lock( this._gate )
			{
				if( this._pass is not null )
					return this._pass;
			}
			string? readPass = this.ReadCreds()?.Password;
			lock( this._gate )
				return this._pass ??= readPass;
		}
		set
		{
			lock( this._gate )
				this._pass = value;
		}
	}

	public bool SaveCredentials() => SaveCredentials( this.OdooUser, this.OdooPass, this.OdooCredentialTarget );

	public static bool SaveCredentials( string? username, string? password, string? credentialName = null )
	{
		if( string.IsNullOrEmpty( password ) || string.IsNullOrEmpty( username ) )
			return false;
		CrossPlatformCredentialManager.WriteCredential( credentialName ?? PdmConstants.DefaultOdooCredentials, username, password );
		return true;
	}

	private string? GetSetting( ref string? cache, string key, string? fallback = null )
	{
		ISettingsProvider? provider;
		lock( this._gate )
		{
			if( cache is not null )
				return cache;
			provider = this._settings;
		}
		string? value = fallback is null ? provider?.Get<string>( key ) : provider?.Get( key, fallback );
		lock( this._gate )
		{
			if( ReferenceEquals( this._settings, provider ) )
				cache ??= value;
			return cache ?? value;
		}
	}

	private void ApplySetting<T>(
		ref T cache, T value, string key, bool clearUrl = false, List<KeyValuePair<string, object?>>? batch = null )
	{
		ISettingsProvider? provider = null;
		lock( this._gate )
		{
			cache = value;
			if( clearUrl )
				this._url = null;
			if( batch is not null )
				batch.Add( new( key, value ) );
			else
				provider = this._settings;
		}
		provider?.Set( key, value );
	}

	private void UpdateCredentialTarget( string? value, List<KeyValuePair<string, object?>>? batch = null )
	{
		ISettingsProvider? provider = null;
		lock( this._gate )
		{
			if( !string.Equals( this._credentialTarget, value, StringComparison.Ordinal ) )
				this._user = this._pass = null;
			this._credentialTarget = value;
			if( batch is not null )
				batch.Add( new( nameof( this.OdooCredentialTarget ), value ) );
			else
				provider = this._settings;
		}
		provider?.Set( nameof( this.OdooCredentialTarget ), value );
	}

	public string? OdooAddress
	{
		get => this.GetSetting( ref this._address, nameof( this.OdooAddress ) );
		set => this.ApplySetting( ref this._address, value, nameof( this.OdooAddress ), clearUrl: true );
	}

	public string? OdooPort
	{
		get => this.GetSetting( ref this._port, nameof( this.OdooPort ) );
		set => this.ApplySetting( ref this._port, value, nameof( this.OdooPort ), clearUrl: true );
	}

	public string? OdooDb
	{
		get => this.GetSetting( ref this._db, nameof( this.OdooDb ) );
		set => this.ApplySetting( ref this._db, value, nameof( this.OdooDb ) );
	}

	public bool OdooUseHttps
	{
		get
		{
			ISettingsProvider? provider;
			lock( this._gate )
			{
				if( this._useHttps is { } cached )
					return cached;
				provider = this._settings;
			}
			bool resolved = provider?.Get( nameof( this.OdooUseHttps ), true ) ?? true;
			lock( this._gate )
			{
				if( ReferenceEquals( this._settings, provider ) )
					this._useHttps ??= resolved;
				return this._useHttps ?? resolved;
			}
		}
		set => this.ApplySetting( ref this._useHttps, (bool?)value, nameof( this.OdooUseHttps ), clearUrl: true );
	}

	public string? OdooUrl
	{
		get
		{
			lock( this._gate )
			{
				if( this._url is { } cached )
					return cached;
			}
			string? built = OdooEndpoint.BuildUrl( this.OdooAddress, this.OdooPort, this.OdooUseHttps );
			lock( this._gate )
				return this._url ??= built;
		}
		set
		{
			lock( this._gate )
				this._url = value;
		}
	}

	public string? OdooCredentialTarget
	{
		get => this.GetSetting( ref this._credentialTarget, nameof( this.OdooCredentialTarget ), PdmConstants.DefaultOdooCredentials );
		set => this.UpdateCredentialTarget( value );
	}

	string IOdooConnectionSummary.Address => this.OdooAddress ?? "";
	string IOdooConnectionSummary.Port => this.OdooPort ?? "";
	string IOdooConnectionSummary.Database => this.OdooDb ?? "";
	string IOdooConnectionSummary.User => this.OdooUser ?? "";
	string IOdooConnectionSummary.PwaPath => PwaPaths.Vault;
	bool IOdooConnectionSummary.UseHttps => this.OdooUseHttps;
	bool IOdooConnectionSummary.HasStoredPassword => !string.IsNullOrEmpty( this.OdooPass );

	public void ApplyConnectionSettings(
		string? address, string? port, string? db, bool? useHttps, string? credentialTarget = null )
	{
		List<KeyValuePair<string, object?>> batch = new( 5 );
		this.ApplyBatch( address, port, db, useHttps, credentialTarget, batch );
		ISettingsProvider? provider = this.Settings;
		if( batch.Count > 0 )
			provider?.SetMany( batch );
	}

	internal void ApplyBatch(
		string? address, string? port, string? db, bool? useHttps, string? credentialTarget,
		List<KeyValuePair<string, object?>> batch )
	{
		lock( this._gate )
		{
			if( address is not null )
			{
				this._address = address;
				this._url = null;
				batch.Add( new( nameof( this.OdooAddress ), address ) );
			}
			if( port is not null )
			{
				this._port = port;
				this._url = null;
				batch.Add( new( nameof( this.OdooPort ), port ) );
			}
			if( db is not null )
			{
				this._db = db;
				batch.Add( new( nameof( this.OdooDb ), db ) );
			}
			if( useHttps is bool https )
			{
				this._useHttps = https;
				this._url = null;
				batch.Add( new( nameof( this.OdooUseHttps ), (bool?)https ) );
			}
			if( credentialTarget is not null )
			{
				if( !string.Equals( this._credentialTarget, credentialTarget, StringComparison.Ordinal ) )
					this._user = this._pass = null;
				this._credentialTarget = credentialTarget;
				batch.Add( new( nameof( this.OdooCredentialTarget ), credentialTarget ) );
			}
		}
	}
}

/// <summary>Immutable reference data read from Odoo after login.</summary>
public sealed record OdooLookupCache
{
	public const int DefaultBatchSize = 50;
	public const int DefaultConcurrency = 2;
	private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds( 250 );

	public static OdooLookupCache Empty { get; } = new();

	public HpNode[]? HpNodes
	{
		get;
		init
		{
			field = value;
			this.IdToNode = BuildIdToNode( value );
		}
	}
	public Dictionary<int, HpNode> IdToNode { get; init; } = [];
	public HpNode? MyNode { get; init; }
	public HpDirectory? HpDirectoryRoot { get; init; }
	public HpUser[]? HpUsers { get; init; }
	public HpProperty[]? HpProperties { get; init; }
	public HpType[]? HpTypes
	{
		get;
		init
		{
			field = value;
			TypeRegexMatchers = BuildTypeRegexMatchers( value );
		}
	}
	public HpCategory[]? HpCategories { get; init; }
	public HpEntryNameFilter[]? HpEntryNameFilters { get; init; }
	public HpSetting[]? HpSettings { get; init; }

	public bool? RestrictTypes { get; init; }
	public bool? RestrictProperties { get; init; }
	public bool? EnforceSandboxIsolation { get; init; }
	public bool IsCurrentUserPdmAdmin { get; init; }
	public int? MaxBatchSize { get; init; }
	public int? MaxConcurrency { get; init; }

	public int DownloadBatchSize => MaxBatchSize is > 0 and int size ? size : DefaultBatchSize;
	public int ConcurrencySize => MaxConcurrency is > 0 and int count ? count : DefaultConcurrency;
	public bool IsSandboxIsolationEnforced => EnforceSandboxIsolation ?? true;
	public string ServerRootName => HpDirectoryRoot?.name is { Length: > 0 } rootName ? rootName.Trim() : PwaPaths.DefaultRoot;

	public string[] EntryFilterPatterns
	{
		get;
		init
		{
			field = value ?? [];
			EntryFilterRegex = BuildFilterRegex( field );
		}
	} = [];
	public Regex? EntryFilterRegex { get; init; }
	internal IReadOnlyList<(Regex Pattern, HpType Type)> TypeRegexMatchers { get; private init; } = [];
	public Dictionary<string, HpType> ExtToType { get; init; } = [];
	public Dictionary<string, HpCategory> ExtToCat { get; init; } = [];
	public Dictionary<string, HpProperty> ExtToProp { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public Dictionary<int, HpProperty> IdToProp { get; init; } = [];
	public Dictionary<int, HpUser> IdToUser { get; init; } = [];
	public Dictionary<int, HpCategory> IdToCategory { get; init; } = [];
	public FrozenDictionary<string, HpCategory> NameToCategory { get; init; } = FrozenDictionary<string, HpCategory>.Empty;
	internal string? SettingsError { get; init; }

	/// <summary>
	/// Resolves an <see cref="HpType"/> for <paramref name="fileName"/> by evaluating compiled
	/// <see cref="HpType.type_regex"/> patterns first (supporting multi-part extensions such as <c>.prt.25</c>)
	/// and then falling back to the extension map.
	/// </summary>
	public bool TryResolveType( string? fileName, out HpType? type )
	{
		type = null;
		if( string.IsNullOrWhiteSpace( fileName ) )
			return false;

		string name = fileName.IndexOfAny( PwaPaths.AnySeparator ) >= 0 ? Path.GetFileName( fileName ) : fileName;
		if( string.IsNullOrEmpty( name ) )
			return false;

		IReadOnlyList<(Regex Pattern, HpType Type)> matchers = TypeRegexMatchers;
		for( int i = 0; i < matchers.Count; i++ )
		{
			try
			{
				if( matchers[ i ].Pattern.IsMatch( name ) )
				{
					type = matchers[ i ].Type;
					return true;
				}
			}
			catch( RegexMatchTimeoutException )
			{
			}
		}

		string ext = Path.GetExtension( name );
		if( ext.Length <= 1 )
			return false;

		if( ExtToType.TryGetValue( ext, out HpType? byExt ) )
		{
			type = byExt;
			return true;
		}

		if( ExtToType.Count == 0 && HpTypes is { Length: > 0 } types )
		{
			for( int i = 0; i < types.Length; i++ )
			{
				if( Extension( types[ i ].file_ext ) is { } candidateExt
					&& string.Equals( candidateExt, ext, StringComparison.OrdinalIgnoreCase ) )
				{
					type = types[ i ];
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Resolves both the <see cref="HpType"/> and <see cref="HpCategory"/> associated with <paramref name="fileName"/>
	/// in a single <see cref="TypeRegexMatchers"/> pass, returning <see langword="true"/> when the file type is known.
	/// </summary>
	public bool TryResolveTypeAndCategory( string? fileName, out HpType? type, out HpCategory? category )
	{
		type = null;
		category = null;
		if( string.IsNullOrWhiteSpace( fileName ) ) {
			return false;
		}

		bool knownType = this.TryResolveType( fileName, out type );
		if( knownType && type?.cat_id?.id is int catId ) {
			category = this.ResolveCategoryById( catId );
			if( category is not null ) {
				return true;
			}
		}

		string ext = Path.GetExtension( fileName );
		if( ext.Length > 1 ) {
			_ = this.ExtToCat.TryGetValue( ext, out category );
		}
		return knownType;
	}

	/// <summary>Resolves the <see cref="HpCategory"/> associated with <paramref name="fileName"/> via type regex or extension.</summary>
	public bool TryResolveCategory( string? fileName, out HpCategory? category )
	{
		_ = this.TryResolveTypeAndCategory( fileName, out _, out category );
		return category is not null;
	}

	private HpCategory? ResolveCategoryById( int catId )
	{
		if( this.IdToCategory.TryGetValue( catId, out HpCategory? byId ) ) {
			return byId;
		}
		if( this.HpCategories is { Length: > 0 } categories ) {
			for( int i = 0; i < categories.Length; i++ ) {
				if( categories[ i ].id == catId ) {
					return categories[ i ];
				}
			}
		}
		return null;
	}

	public static Task<OdooLookupCache> LoadAsync( CancellationToken token ) => LoadAsync( progress: null, registerMissingNode: true, token );

	public static Task<OdooLookupCache> LoadAsync( IProgress<string>? progress = null, CancellationToken token = default )
		=> LoadAsync( progress, registerMissingNode: true, token );

	internal static Task<OdooLookupCache> LoadReadOnlyAsync( CancellationToken token = default )
		=> LoadAsync( progress: null, registerMissingNode: false, token );

	private static async Task<OdooLookupCache> LoadAsync( IProgress<string>? progress, bool registerMissingNode, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		string machine = Environment.MachineName.ToLowerInvariant();
		progress?.Report( "Loading workspace metadata (nodes, users, types, settings)…" );

		Task<Result<HpNode[]>> nodesTask = LoadAllAsync<HpNode>( token );
		Task<HpDirectory?> rootTask = LoadRootAsync( token );
		Task<Result<HpUser[]>> usersTask = LoadAllAsync<HpUser>( token );
		Task<Result<HpProperty[]>> propsTask = LoadAllAsync<HpProperty>( token );
		Task<Result<HpType[]>> typesTask = LoadAllAsync<HpType>( token );
		Task<Result<HpCategory[]>> catsTask = LoadAllAsync<HpCategory>( token );
		Task<Result<HpEntryNameFilter[]>> filtersTask = LoadAllAsync<HpEntryNameFilter>( token );
		Task<Result<HpSetting[]>> settingsTask = LoadAllAsync<HpSetting>( token, logAsError: true );
		Task<bool> adminTask = LoadIsPdmAdminAsync( token );

		await Task.WhenAll( nodesTask, rootTask, usersTask, propsTask, typesTask, catsTask, filtersTask, settingsTask, adminTask ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();

		Result<HpNode[]> nodesRes = nodesTask.Result;
		HpNode[]? nodes = nodesRes.Ok ? nodesRes.Value : null;
		HpNode? myNode = registerMissingNode
			? await ResolveOrRegisterNodeAsync( nodes, nodesRes.Ok, machine, progress, token ).ConfigureAwait( false )
			: nodes?.FirstOrDefault( node => string.Equals( node.name, machine, StringComparison.OrdinalIgnoreCase ) );

		HpUser[]? users = usersTask.Result.Value;
		HpProperty[]? properties = propsTask.Result.Value;
		HpType[]? types = typesTask.Result.Value;
		HpCategory[]? categories = catsTask.Result.Value;
		HpEntryNameFilter[]? filters = filtersTask.Result.Value;
		Result<HpSetting[]> settingsRes = settingsTask.Result;
		HpSetting[]? settings = settingsRes.Ok ? settingsRes.Value ?? [] : null;

		HpSetting? Setting( string name ) => settings?.FirstOrDefault( s => s.name == name );
		Dictionary<int, HpCategory> categoryById = MapBy( categories, static c => c.id ?? 0 );
		var (extToType, extToCat) = BuildExtensionMaps( types, categoryById );
		string[] patterns = [ .. filters?.Select( static f => f.name_regex ).OfType<string>() ?? [] ];

		return new OdooLookupCache
		{
			HpNodes = nodes,
			MyNode = myNode,
			HpDirectoryRoot = rootTask.Result,
			HpUsers = users,
			HpProperties = properties,
			HpTypes = types,
			HpCategories = categories,
			HpEntryNameFilters = filters,
			HpSettings = settings,
			SettingsError = settingsRes.Ok ? null : settingsRes.Error ?? $"failed reading {HpSetting.ModelName}",
			RestrictTypes = settings is null ? null : Setting( PdmConstants.RestrictTypesKey )?.bool_value ?? true,
			RestrictProperties = settings is null ? null : Setting( PdmConstants.RestrictPropKey )?.bool_value ?? true,
			EnforceSandboxIsolation = settings is null ? null : Setting( PdmConstants.EnforceSandboxIsolationKey )?.bool_value ?? true,
			IsCurrentUserPdmAdmin = adminTask.Result,
			MaxBatchSize = Setting( "max_batch_size" )?.int_value,
			MaxConcurrency = Setting( "max_concurrency" )?.int_value,
			EntryFilterPatterns = patterns,
			IdToUser = MapBy( users, static u => u.id ?? 0 ),
			IdToCategory = categoryById,
			ExtToProp = MapBy( properties, static p => p.name ?? "", StringComparer.OrdinalIgnoreCase ),
			IdToProp = MapBy( properties, static p => p.id ?? 0 ),
			ExtToType = extToType,
			ExtToCat = extToCat,
			NameToCategory = MapBy( categories, static c => c.name ).ToFrozenDictionary( StringComparer.Ordinal ),
		};
	}

	private static async Task<TResult> TryLookupAsync<TResult>(
		Func<Task<TResult>> load, Func<Exception, TResult> onError, CancellationToken token )
	{
		try
		{
			return await load().ConfigureAwait( false );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			throw;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "OdooLookup", $"Reference lookup failed: {ex.Message}", ex );
			return onError( ex );
		}
	}

	private static Task<Result<T[]>> LoadAllAsync<T>( CancellationToken token, bool logAsError = false )
		where T : HpRecord<T>, IOdooModel<T>, new()
		=> TryLookupAsync( async () =>
		{
			Result<T[]> res = await Repository<T>.SearchReadAsync( token: token ).ConfigureAwait( false );
			if( !res.Ok )
			{
				string msg = $"Failed loading {T.ModelName}: {res.Error}";
				if( logAsError )
					HackLogger.Error( "OdooLookup", msg );
				else
					HackLogger.Warn( "OdooLookup", msg );
			}
			return res;
		}, static ex => Result<T[]>.Fail( ex.Message ), token );

	private static Task<bool> LoadIsPdmAdminAsync( CancellationToken token )
		=> TryLookupAsync( async () =>
		{
			Result<bool> res = await OdooRpc.ExecuteAsync<bool>(
				"res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: token ).ConfigureAwait( false );
			return res.Ok && res.Value;
		}, static _ => false, token );

	private static Task<HpDirectory?> LoadRootAsync( CancellationToken token )
		=> TryLookupAsync( async () =>
		{
			Result<HpDirectory[]> searchRes = await Repository<HpDirectory>.SearchReadAsync(
				OdooDomain.Where( nameof( HpDirectory.parent_id ), Operators.Equal, false ),
				token: token ).ConfigureAwait( false );
			if( searchRes.Ok && searchRes.Value is { Length: > 0 } roots )
			{
				return roots.FirstOrDefault( static d => d.deleted is not true && d.id == 1 )
					?? roots.FirstOrDefault( static d => d.deleted is not true )
					?? roots[ 0 ];
			}

			Result<HpDirectory[]> res = await Repository<HpDirectory>.ReadAsync( [ 1 ], token: token ).ConfigureAwait( false );
			if( res.Ok )
				return res.Value?.FirstOrDefault();
			HackLogger.Warn( "OdooLookup", $"Failed loading {HpDirectory.ModelName}(1): {res.Error}" );
			return null;
		}, static _ => null, token );

	private static Task<HpNode?> ResolveOrRegisterNodeAsync(
		HpNode[]? nodes, bool nodesRead, string machine, IProgress<string>? progress, CancellationToken token )
	{
		HpNode? myNode = nodes?.FirstOrDefault( node => string.Equals( node.name, machine, StringComparison.OrdinalIgnoreCase ) );
		if( myNode is not null || !nodesRead )
			return Task.FromResult( myNode );
		progress?.Report( $"Registering workstation node '{machine}'…" );
		return TryLookupAsync( async () =>
		{
			int createdId = await new HpNode { name = machine }.CreateAsync( token: token ).ConfigureAwait( false );
			return createdId != 0 ? await HpNode.GetRecordByIdAsync( createdId, token: token ).ConfigureAwait( false ) : null;
		}, static _ => null, token );
	}

	private static (Dictionary<string, HpType> ExtToType, Dictionary<string, HpCategory> ExtToCat) BuildExtensionMaps(
		HpType[]? types, Dictionary<int, HpCategory> categoryById )
	{
		Dictionary<string, HpType> extToType = new( StringComparer.OrdinalIgnoreCase );
		Dictionary<string, HpCategory> extToCat = new( StringComparer.OrdinalIgnoreCase );
		foreach( HpType t in types ?? [] )
		{
			if( Extension( t.file_ext ) is not { } ext )
				continue;
			extToType.TryAdd( ext, t );
			if( t.cat_id?.id is int catId && categoryById.TryGetValue( catId, out HpCategory? cat ) )
				extToCat.TryAdd( ext, cat );
		}
		return ( extToType, extToCat );
	}

	internal static (Regex Pattern, HpType Type)[] BuildTypeRegexMatchers( HpType[]? types )
	{
		if( types is not { Length: > 0 } )
			return [];
		List<(Regex Pattern, HpType Type)>? compiled = null;
		for( int i = 0; i < types.Length; i++ )
		{
			HpType type = types[ i ];
			string? rawPattern = type.type_regex;
			if( string.IsNullOrWhiteSpace( rawPattern ) )
				continue;
			try
			{
				Regex regex = new(
					rawPattern,
					RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
					RegexTimeout );
				( compiled ??= [] ).Add( ( regex, type ) );
			}
			catch( ArgumentException ex )
			{
				HackLogger.Warn( "OdooLookup", $"Ignoring invalid hp.type regex '{rawPattern}': {ex.Message}" );
			}
		}
		return compiled is null ? [] : [ .. compiled ];
	}

	internal static Regex? BuildFilterRegex( string[]? patterns )
	{
		if( patterns is not { Length: > 0 } )
			return null;
		List<string>? valid = null;
		for( int i = 0; i < patterns.Length; i++ )
		{
			string pattern = patterns[ i ];
			if( string.IsNullOrEmpty( pattern ) )
				continue;
			try
			{
				_ = new Regex( pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout );
				( valid ??= new( patterns.Length ) ).Add( $"(?:{pattern})" );
			}
			catch( ArgumentException ex )
			{
				HackLogger.Warn( "OdooLookup", $"Ignoring invalid entry filter regex '{pattern}': {ex.Message}" );
			}
		}
		return valid is null
			? null
			: new Regex( string.Join( "|", valid ), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout );
	}

	private static Dictionary<int, HpNode> BuildIdToNode( HpNode[]? nodes )
	{
		if( nodes is not { Length: > 0 } ) {
			return [];
		}
		Dictionary<int, HpNode> map = new( nodes.Length );
		for( int i = 0; i < nodes.Length; i++ ) {
			HpNode node = nodes[ i ];
			if( node.id is int id and > 0 ) {
				map.TryAdd( id, node );
			}
		}
		return map;
	}

	private static Dictionary<TKey, TValue> MapBy<TValue, TKey>(
		IEnumerable<TValue>? records, Func<TValue, TKey?> key, IEqualityComparer<TKey>? comparer = null ) where TKey : notnull
	{
		Dictionary<TKey, TValue> map = new( comparer );
		foreach( TValue record in records ?? [] )
		{
			if( key( record ) is { } k )
				map.TryAdd( k, record );
		}
		return map;
	}

	private static string? Extension( string? fileExt )
	{
		if( string.IsNullOrWhiteSpace( fileExt ) )
			return null;
		string trimmed = fileExt.Trim().TrimStart( '.' );
		return trimmed.Length == 0 ? null : $".{trimmed.ToLowerInvariant()}";
	}
}

internal static class OdooPrimitivesWiring
{
#pragma warning disable CA2255
	[ModuleInitializer]
	internal static void Initialize()
#pragma warning restore CA2255
	{
		PwaPaths.ConfigureServerRootProvider( static () => OdooDefaults.Instance?.ServerRootName );
	}
}

/// <summary>Process-wide Odoo session: connection settings, logged-in user id, and reference lookup cache.</summary>
public sealed class OdooDefaults
{
	private static OdooDefaults s_instance = new();
	public static OdooDefaults Instance
	{
		get => Volatile.Read( ref s_instance );
		set => Volatile.Write( ref s_instance, value ?? new OdooDefaults() );
	}

	private OdooLookupCache _lookups = OdooLookupCache.Empty;
	private int _odooId;
	private string? _loginError;

	public OdooConnectionSettings Connection { get; }
	public OdooLookupCache Lookups
	{
		get => Volatile.Read( ref _lookups );
		set => Volatile.Write( ref _lookups, value ?? OdooLookupCache.Empty );
	}

	public OdooDefaults() => Connection = new OdooConnectionSettings( null );

	public OdooDefaults( ISettingsProvider settingsProvider )
	{
		Connection = new OdooConnectionSettings( settingsProvider );
		if( Instance is not null )
			Instance.Settings = settingsProvider;
		else
			Instance = this;
	}

	public ISettingsProvider? Settings { get => Connection.Settings; set => Connection.Settings = value; }
	public string? OdooUser { get => Connection.OdooUser; set => Connection.OdooUser = value; }
	public string? OdooPass { get => Connection.OdooPass; set => Connection.OdooPass = value; }
	public string? OdooAddress { get => Connection.OdooAddress; set => Connection.OdooAddress = value; }
	public string? OdooPort { get => Connection.OdooPort; set => Connection.OdooPort = value; }
	public string? OdooDb { get => Connection.OdooDb; set => Connection.OdooDb = value; }
	public string? OdooUrl { get => Connection.OdooUrl; set => Connection.OdooUrl = value; }
	public bool OdooUseHttps { get => Connection.OdooUseHttps; set => Connection.OdooUseHttps = value; }
	public string? OdooCredentialTarget { get => Connection.OdooCredentialTarget; set => Connection.OdooCredentialTarget = value; }

	public bool SaveCredentials() => Connection.SaveCredentials();

	private readonly SemaphoreSlim _loginGate = new( 1, 1 );

	public int OdooId
	{
		get => Volatile.Read( ref this._odooId );
		set => Volatile.Write( ref this._odooId, value );
	}

	public string? LoginError
	{
		get => Volatile.Read( ref this._loginError );
		private set => Volatile.Write( ref this._loginError, value );
	}

	public async ValueTask InitializeLoginAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( OdooId != 0 )
			return;
		await _loginGate.WaitAsync( token ).ConfigureAwait( false );
		try
		{
			if( OdooId != 0 )
				return;
			Result<int> login = await OdooRpc.LoginAsync( 7000, token ).ConfigureAwait( false );
			LoginError = login.Error;
			OdooId = login.ValueOr( 0 );
		}
		finally
		{
			_loginGate.Release();
		}
	}

	public Task InitializeAsync( CancellationToken token ) => InitializeAsync( progress: null, token );

	public async Task InitializeAsync( IProgress<string>? progress = null, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		progress?.Report( "Signing in to Odoo…" );
		await InitializeLoginAsync( token ).ConfigureAwait( false );
		if( OdooId == 0 )
			throw new Exception( $"login failed: {LoginError ?? "no user id"}" );
		OdooLookupCache lookups = await OdooLookupCache.LoadAsync( progress, token ).ConfigureAwait( false );
		if( lookups.HpSettings is null )
		{
			OdooId = 0;
			Lookups = OdooLookupCache.Empty;
			LoginError = lookups.SettingsError ?? "could not load server settings";
			throw new InvalidOperationException( $"settings load failed: {LoginError}" );
		}
		Lookups = lookups;
	}

	/// <summary>
	/// Reloads all server lookup tables (types, categories, properties, filters, settings, nodes, users, root directory,
	/// and PDM admin status) and atomically swaps <see cref="Lookups"/> if <c>hp.settings</c> loaded cleanly.
	/// </summary>
	public async Task<Result<OdooLookupCache>> RefreshLookupsAsync( CancellationToken ct = default )
	{
		ct.ThrowIfCancellationRequested();
		if( OdooId == 0 )
			return Result<OdooLookupCache>.Fail( "not signed in" );
		OdooLookupCache refreshed = await OdooLookupCache.LoadAsync( progress: null, token: ct ).ConfigureAwait( false );
		if( refreshed.HpSettings is null )
			return Result<OdooLookupCache>.Fail( refreshed.SettingsError ?? "could not load server settings" );
		Lookups = refreshed;
		return Result<OdooLookupCache>.Success( refreshed );
	}

	public bool TryResolveType( string? fileName, out HpType? type ) => Lookups.TryResolveType( fileName, out type );
	public bool TryResolveCategory( string? fileName, out HpCategory? category ) => Lookups.TryResolveCategory( fileName, out category );

	public HpNode? MyNode => Lookups.MyNode;
	public HpDirectory? HpDirectoryRoot => Lookups.HpDirectoryRoot;
	public string ServerRootName => Lookups.ServerRootName;
	public FrozenDictionary<string, HpCategory> NameToCategory => Lookups.NameToCategory;
	public int DownloadBatchSize => Lookups.DownloadBatchSize;
	public int ConcurrencySize => Lookups.ConcurrencySize;
	public HpSetting[]? HpSettings => Lookups.HpSettings;
	public bool? RestrictProperties => Lookups.RestrictProperties;
	public bool? RestrictTypes => Lookups.RestrictTypes;
	public bool EnforceSandboxIsolation => Lookups.IsSandboxIsolationEnforced;
	public bool IsCurrentUserPdmAdmin => Lookups.IsCurrentUserPdmAdmin;
	public HpEntryNameFilter[]? HpEntryNameFilters => Lookups.HpEntryNameFilters;
	public HpCategory[]? HpCategories => Lookups.HpCategories;
	public HpType[]? HpTypes => Lookups.HpTypes;
	public HpProperty[]? HpProperties => Lookups.HpProperties;
	public HpNode[]? HpNodes => Lookups.HpNodes;
	public HpUser[]? HpUsers => Lookups.HpUsers;
	public Dictionary<string, HpType> ExtToType => Lookups.ExtToType;
	public Dictionary<string, HpCategory> ExtToCat => Lookups.ExtToCat;
	public Dictionary<string, HpProperty> ExtToProp => Lookups.ExtToProp;
	public Dictionary<int, HpProperty> IdToProp => Lookups.IdToProp;
	public Dictionary<int, HpUser> IdToUser => Lookups.IdToUser;
	public Dictionary<int, HpCategory> IdToCategory => this.Lookups.IdToCategory;
	public Dictionary<int, HpNode> IdToNode => this.Lookups.IdToNode;
}