namespace HackPDM.Core.Configuration;

/// <summary>Per-user config and data folders across Windows, Linux, and macOS.</summary>
public static class AppDataPaths
{
	public const string FolderName = "HackPDM";
	public const string ConfigDirVariable = "HACKPDM_CONFIG_DIR";
	public const string DataDirVariable = "HACKPDM_DATA_DIR";

	public static string Config
		=> Override( ConfigDirVariable ) ?? Under( Environment.SpecialFolder.ApplicationData, ".config" );

	public static string Data
		=> Override( DataDirVariable ) ?? Under( Environment.SpecialFolder.LocalApplicationData, Path.Combine( ".local", "share" ) );

	public static bool IsConfigOverridden => Override( ConfigDirVariable ) is not null;

	internal static string ResolveUserRoot()
	{
		string userProfile = Environment.GetFolderPath( Environment.SpecialFolder.UserProfile );
		if( !string.IsNullOrEmpty( userProfile ) )
			return userProfile;
		return Environment.GetEnvironmentVariable( "HOME" ) is { Length: > 0 } home ? home : Path.GetTempPath();
	}

	private static string? Override( string variable )
		=> Environment.GetEnvironmentVariable( variable ) is { Length: > 0 } dir
			? Path.GetFullPath( dir )
			: null;

	private static string Under( Environment.SpecialFolder folder, string homeFallback )
	{
		string root = Environment.GetFolderPath( folder );
		if( string.IsNullOrEmpty( root ) )
			root = Path.Combine( ResolveUserRoot(), homeFallback );
		return Path.Combine( root, FolderName );
	}
}

/// <summary>Process-wide local workspace (PWA) settings.</summary>
public sealed class HackDefaults
{
	public const string PersistDownloadResumeKey = "PersistDownloadResume";
	public const string PwaPathAbsoluteKey = "PWAPathAbsolute";

	private static HackDefaults s_instance = new();
	private readonly Lock _gate = new();
	private ISettingsProvider? _settingsProvider;
	private string? _cachedPwaAbsolute;
	private string? _cachedPwaRelative;
	private string? _relativeFor;

	public static HackDefaults Instance
	{
		get => Volatile.Read( ref s_instance );
		set => Volatile.Write( ref s_instance, value ?? new HackDefaults() );
	}

	public ISettingsProvider? SettingsProvider
	{
		get
		{
			lock( this._gate )
				return this._settingsProvider;
		}
		set
		{
			lock( this._gate )
			{
				if( !ReferenceEquals( this._settingsProvider, value ) )
				{
					this._settingsProvider = value;
					this._cachedPwaAbsolute = null;
					this._cachedPwaRelative = null;
					this._relativeFor = null;
				}
			}
		}
	}

	public string PwaPathAbsolute
	{
		get
		{
			ISettingsProvider? provider;
			lock( this._gate )
			{
				if( this._cachedPwaAbsolute is { } cached )
					return cached;
				provider = this._settingsProvider;
			}
			string resolved = provider?.Get<string>( PwaPathAbsoluteKey ) ?? "";
			lock( this._gate )
			{
				if( ReferenceEquals( this._settingsProvider, provider ) )
					this._cachedPwaAbsolute ??= resolved;
				return this._cachedPwaAbsolute ?? resolved;
			}
		}
		set
		{
			string normalized = value ?? "";
			ISettingsProvider? provider;
			lock( this._gate )
			{
				this._cachedPwaAbsolute = normalized;
				provider = this._settingsProvider;
			}
			provider?.Set( PwaPathAbsoluteKey, value );
		}
	}

	public bool PersistDownloadResume
	{
		get
		{
			ISettingsProvider? provider;
			lock( this._gate )
				provider = this._settingsProvider;
			return provider?.Get( PersistDownloadResumeKey, true ) ?? true;
		}
		set
		{
			ISettingsProvider? provider;
			lock( this._gate )
				provider = this._settingsProvider;
			provider?.Set( PersistDownloadResumeKey, value );
		}
	}

	public void SetPwaPathCached( string? value )
	{
		lock( this._gate )
			this._cachedPwaAbsolute = value ?? "";
	}

	public string PwaPathRelative
	{
		get
		{
			string absolute = this.PwaPathAbsolute;
			lock( this._gate )
			{
				if( this._cachedPwaRelative is null || !string.Equals( this._relativeFor, absolute, StringComparison.Ordinal ) )
				{
					this._cachedPwaRelative = Path.GetFileName( Path.TrimEndingDirectorySeparator( absolute ) );
					this._relativeFor = absolute;
				}
				return this._cachedPwaRelative;
			}
		}
		set
		{
			string absolute = this.PwaPathAbsolute;
			lock( this._gate )
			{
				this._cachedPwaRelative = value;
				this._relativeFor = absolute;
			}
		}
	}

	public HackDefaults() { }

	public HackDefaults( ISettingsProvider settingsProvider ) => ( Instance ??= this ).SettingsProvider = settingsProvider;
}