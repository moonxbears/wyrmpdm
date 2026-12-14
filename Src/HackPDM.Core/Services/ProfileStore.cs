using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

public sealed class SavedProfileData
{
	[JsonPropertyName( nameof( OdooAddress ) )] public string? OdooAddress { get; set; }
	[JsonPropertyName( nameof( OdooPort ) )] public string? OdooPort { get; set; }
	[JsonPropertyName( nameof( OdooUseHttps ) )] public bool? OdooUseHttps { get; set; }
	[JsonPropertyName( nameof( OdooDb ) )] public string? OdooDb { get; set; }
	[JsonPropertyName( nameof( PWAPathAbsolute ) )] public string? PWAPathAbsolute { get; set; }
	[JsonPropertyName( nameof( OdooCredentialTarget ) )] public string? OdooCredentialTarget { get; set; }
	[JsonPropertyName( nameof( Username ) )] public string? Username { get; set; }
	[JsonPropertyName( nameof( Password ) )] public string? Password { get; set; }
}

/// <summary>Saved/MRU connection profile stored in settings.json (metadata + keychain target only; never stores passwords).</summary>
[Bindable( true )]
public sealed record SavedProfileEntry
{
	[JsonPropertyName( nameof( Id ) )] public string Id { get; set; } = string.Empty;
	[JsonPropertyName( nameof( DisplayName ) )] public string DisplayName { get; set; } = string.Empty;
	[JsonPropertyName( nameof( OdooAddress ) )] public string? OdooAddress { get; set; }
	[JsonPropertyName( nameof( OdooPort ) )] public string? OdooPort { get; set; }
	[JsonPropertyName( nameof( OdooUseHttps ) )] public bool OdooUseHttps { get; set; } = true;
	[JsonPropertyName( nameof( OdooDb ) )] public string? OdooDb { get; set; }
	[JsonPropertyName( nameof( PWAPathAbsolute ) )] public string? PWAPathAbsolute { get; set; }
	[JsonPropertyName( nameof( OdooCredentialTarget ) )] public string? OdooCredentialTarget { get; set; }
	[JsonPropertyName( nameof( Username ) )] public string? Username { get; set; }
	[JsonPropertyName( nameof( LastUsedUtc ) )] public DateTimeOffset LastUsedUtc { get; set; }

	public SavedProfileData ToSavedProfileData() => new()
	{
		OdooAddress = OdooAddress,
		OdooPort = OdooPort,
		OdooUseHttps = OdooUseHttps,
		OdooDb = OdooDb,
		PWAPathAbsolute = PWAPathAbsolute,
		OdooCredentialTarget = OdooCredentialTarget,
		Username = Username,
		Password = null,
	};

	public static SavedProfileEntry FromProfileData(
		SavedProfileData data,
		string? id = null,
		string? displayName = null,
		DateTimeOffset? lastUsedUtc = null )
	{
		ArgumentNullException.ThrowIfNull( data );
		bool useHttps = data.OdooUseHttps ?? true;
		string credTarget = string.IsNullOrWhiteSpace( data.OdooCredentialTarget )
			? PdmConstants.DefaultOdooCredentials
			: data.OdooCredentialTarget.Trim();
		string resolvedId = !string.IsNullOrWhiteSpace( id )
			? id.Trim()
			: ProfileStore.BuildProfileId( data.OdooAddress, data.OdooPort, useHttps, data.OdooDb, data.Username, credTarget );
		string resolvedName = !string.IsNullOrWhiteSpace( displayName )
			? displayName.Trim()
			: ProfileStore.BuildDisplayName( data.OdooAddress, data.OdooDb, data.Username );
		return new()
		{
			Id = resolvedId,
			DisplayName = resolvedName,
			OdooAddress = data.OdooAddress?.Trim(),
			OdooPort = data.OdooPort?.Trim(),
			OdooUseHttps = useHttps,
			OdooDb = data.OdooDb?.Trim(),
			PWAPathAbsolute = data.PWAPathAbsolute?.Trim(),
			OdooCredentialTarget = credTarget,
			Username = data.Username?.Trim(),
			LastUsedUtc = lastUsedUtc ?? DateTimeOffset.UtcNow,
		};
	}
}

[JsonSourceGenerationOptions( WriteIndented = true )]
[JsonSerializable( typeof( SavedProfileData ) )]
[JsonSerializable( typeof( SavedProfileEntry ) )]
[JsonSerializable( typeof( List<SavedProfileEntry> ), TypeInfoPropertyName = "SavedProfileEntryList" )]
internal partial class ProfileJsonContext : JsonSerializerContext;

/// <summary>Loads, saves, manages MRU saved profiles, and applies JSON connection profiles.</summary>
public static class ProfileStore
{
	public const string SavedProfilesKey = "SavedProfiles";
	public const int MaxSavedProfiles = 20;

	private static readonly Lock ApplyGate = new();

	public static SavedProfileData Template => new()
	{
		OdooAddress = "",
		OdooCredentialTarget = PdmConstants.DefaultOdooCredentials,
		OdooDb = "odoopdm",
		OdooPort = "443",
		OdooUseHttps = true,
		PWAPathAbsolute = @"C:\path\to\pwa",
		Username = "{username}",
		Password = "{password} - leave blank to keep the password out of this file. "
			+ "After a login, the password is saved in the system keychain under OdooCredentialTarget.",
	};

	public static SavedProfileData Current( bool includePassword )
	{
		OdooConnectionSettings conn = OdooDefaults.Instance.Connection;
		return new()
		{
			OdooAddress = conn.OdooAddress ?? "",
			OdooPort = conn.OdooPort ?? "",
			OdooUseHttps = conn.OdooUseHttps,
			OdooDb = conn.OdooDb ?? "",
			OdooCredentialTarget = conn.OdooCredentialTarget ?? "",
			PWAPathAbsolute = HackDefaults.Instance.PwaPathAbsolute,
			Username = conn.OdooUser ?? "",
			Password = includePassword ? conn.OdooPass ?? "" : null,
		};
	}

	public static bool TryValidatePwaPath( string? path, out string? normalizedPath, out string? error )
	{
		normalizedPath = null;
		error = null;
		if( string.IsNullOrWhiteSpace( path ) )
		{
			error = "PWAPathAbsolute must be a fully qualified directory path.";
			return false;
		}
		string trimmed = path.Trim();
		if( trimmed.IndexOfAny( Path.GetInvalidPathChars() ) >= 0 || !Path.IsPathFullyQualified( trimmed ) )
		{
			error = $"PWAPathAbsolute '{trimmed}' is not a valid fully qualified directory path.";
			return false;
		}

		string fullPwa;
		try
		{
			fullPwa = Path.TrimEndingDirectorySeparator( Path.GetFullPath( trimmed ) );
		}
		catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException )
		{
			error = $"PWAPathAbsolute '{trimmed}' is invalid: {ex.Message}";
			return false;
		}

		string? tempPath = PdmConstants.TemporaryPath;
		if( !string.IsNullOrWhiteSpace( tempPath ) && Path.IsPathFullyQualified( tempPath ) )
		{
			try
			{
				string fullTemp = Path.TrimEndingDirectorySeparator( Path.GetFullPath( tempPath ) );
				if( IsSameOrInside( fullTemp, fullPwa ) || IsSameOrInside( fullPwa, fullTemp ) )
				{
					error = $"PWAPathAbsolute '{fullPwa}' cannot be the same as, inside, or a parent of the temporary folder '{fullTemp}'.";
					return false;
				}
			}
			catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException )
			{
			}
		}

		normalizedPath = fullPwa;
		return true;
	}

	public static void Apply( SavedProfileData profile )
	{
		ArgumentNullException.ThrowIfNull( profile );
		lock( ApplyGate )
			ApplyLocked( profile );
	}

	public static Task ApplyAsync( SavedProfileData profile, CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return Task.FromCanceled( token );
		Apply( profile );
		return Task.CompletedTask;
	}

	public static async Task<SavedProfileData?> ReadAsync( string path )
	{
		string json = await File.ReadAllTextAsync( path, Encoding.UTF8 ).ConfigureAwait( false );
		return JsonSerializer.Deserialize( json, ProfileJsonContext.Default.SavedProfileData );
	}

	public static async Task WriteAsync( string path, SavedProfileData profile )
	{
		ArgumentNullException.ThrowIfNull( profile );
		byte[] payload = JsonSerializer.SerializeToUtf8Bytes( profile, ProfileJsonContext.Default.SavedProfileData );
		UnixFileMode? mode = string.IsNullOrEmpty( profile.Password ) ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
		await AtomicFileStore.WriteAtomicAsync( Path.GetFullPath( path ), payload, unixMode: mode ).ConfigureAwait( false );
	}

	public static string BuildProfileId(
		string? address, string? port, bool useHttps, string? db, string? username, string? credentialTarget )
	{
		string scheme = useHttps ? "https" : "http";
		string host = ( address ?? "" ).Trim().ToLowerInvariant();
		string resolvedPort = ( port ?? "" ).Trim();
		string resolvedDb = ( db ?? "" ).Trim().ToLowerInvariant();
		string resolvedUser = ( username ?? "" ).Trim().ToLowerInvariant();
		string resolvedTarget = ( credentialTarget ?? "" ).Trim();
		string core = $"{scheme}://{host}:{resolvedPort}/{resolvedDb}@{resolvedUser}";
		if( !string.IsNullOrEmpty( resolvedTarget )
			&& !string.Equals( resolvedTarget, PdmConstants.DefaultOdooCredentials, StringComparison.Ordinal ) )
		{
			core = $"{core}#{resolvedTarget.ToLowerInvariant()}";
		}
		return host.Length > 0 || resolvedDb.Length > 0 || resolvedUser.Length > 0
			? core
			: Guid.NewGuid().ToString( "N" );
	}

	public static string BuildDisplayName( string? address, string? db, string? username )
	{
		string host = ( address ?? "" ).Trim();
		string resolvedDb = ( db ?? "" ).Trim();
		string resolvedUser = ( username ?? "" ).Trim();
		if( resolvedUser.Length > 0 && resolvedDb.Length > 0 && host.Length > 0 )
			return $"{resolvedUser} @ {resolvedDb} ({host})";
		if( resolvedDb.Length > 0 && host.Length > 0 )
			return $"{resolvedDb} ({host})";
		if( host.Length > 0 )
			return host;
		if( resolvedDb.Length > 0 )
			return resolvedDb;
		return resolvedUser.Length > 0 ? resolvedUser : "Default Profile";
	}

	public static IReadOnlyList<SavedProfileEntry> GetSavedProfiles( ISettingsProvider? settings = null )
	{
		lock( ApplyGate )
			return ReadSavedProfilesLocked( ResolveSettings( settings ) );
	}

	public static SavedProfileEntry? FindSavedProfile( string profileId, ISettingsProvider? settings = null )
	{
		if( string.IsNullOrWhiteSpace( profileId ) )
			return null;
		string key = profileId.Trim();
		lock( ApplyGate )
			return FindInList( ReadSavedProfilesLocked( ResolveSettings( settings ) ), key );
	}

	public static SavedProfileEntry UpsertSavedProfile( SavedProfileEntry entry, ISettingsProvider? settings = null )
	{
		ArgumentNullException.ThrowIfNull( entry );
		string? validatedPwa = ValidateOptionalPwaPath( entry.PWAPathAbsolute, nameof( entry ) );
		string credTarget = string.IsNullOrWhiteSpace( entry.OdooCredentialTarget )
			? PdmConstants.DefaultOdooCredentials
			: entry.OdooCredentialTarget.Trim();
		string resolvedId = !string.IsNullOrWhiteSpace( entry.Id )
			? entry.Id.Trim()
			: BuildProfileId( entry.OdooAddress, entry.OdooPort, entry.OdooUseHttps, entry.OdooDb, entry.Username, credTarget );
		string resolvedName = !string.IsNullOrWhiteSpace( entry.DisplayName )
			? entry.DisplayName.Trim()
			: BuildDisplayName( entry.OdooAddress, entry.OdooDb, entry.Username );
		SavedProfileEntry normalized = entry with
		{
			Id = resolvedId,
			DisplayName = resolvedName,
			OdooAddress = entry.OdooAddress?.Trim(),
			OdooPort = entry.OdooPort?.Trim(),
			OdooDb = entry.OdooDb?.Trim(),
			PWAPathAbsolute = validatedPwa,
			OdooCredentialTarget = credTarget,
			Username = entry.Username?.Trim(),
			LastUsedUtc = entry.LastUsedUtc == default ? DateTimeOffset.UtcNow : entry.LastUsedUtc,
		};

		lock( ApplyGate )
		{
			ISettingsProvider? store = ResolveSettings( settings );
			List<SavedProfileEntry> list = ReadSavedProfilesLocked( store );
			list.RemoveAll( p => string.Equals( p.Id, normalized.Id, StringComparison.OrdinalIgnoreCase ) );
			list.Insert( 0, normalized );
			SortAndTrim( list );
			WriteSavedProfilesLocked( store, list );
			return normalized;
		}
	}

	public static SavedProfileEntry SaveCurrentProfile(
		string? displayName = null, string? profileId = null, ISettingsProvider? settings = null )
	{
		SavedProfileData current = Current( includePassword: false );
		SavedProfileEntry entry = SavedProfileEntry.FromProfileData( current, profileId, displayName, DateTimeOffset.UtcNow );
		return UpsertSavedProfile( entry, settings );
	}

	public static bool RemoveSavedProfile( string profileId, ISettingsProvider? settings = null )
	{
		if( string.IsNullOrWhiteSpace( profileId ) )
			return false;
		string key = profileId.Trim();
		lock( ApplyGate )
		{
			ISettingsProvider? store = ResolveSettings( settings );
			List<SavedProfileEntry> list = ReadSavedProfilesLocked( store );
			int removed = list.RemoveAll( p => string.Equals( p.Id, key, StringComparison.OrdinalIgnoreCase ) );
			if( removed == 0 )
				return false;
			WriteSavedProfilesLocked( store, list );
			return true;
		}
	}

	public static SavedProfileEntry? SwitchToSavedProfile( string profileId, ISettingsProvider? settings = null )
		=> TrySwitchToSavedProfile( profileId, out SavedProfileEntry? switched, settings ) ? switched : null;

	public static bool TrySwitchToSavedProfile(
		string profileId, out SavedProfileEntry? profile, ISettingsProvider? settings = null )
	{
		profile = null;
		if( string.IsNullOrWhiteSpace( profileId ) )
			return false;
		string key = profileId.Trim();
		lock( ApplyGate )
		{
			ISettingsProvider? store = ResolveSettings( settings );
			List<SavedProfileEntry> list = ReadSavedProfilesLocked( store );
			SavedProfileEntry? found = FindInList( list, key );
			if( found is null )
				return false;

			ApplyLocked( found.ToSavedProfileData() );

			SavedProfileEntry updated = found with { LastUsedUtc = DateTimeOffset.UtcNow };
			list.RemoveAll( p => string.Equals( p.Id, found.Id, StringComparison.OrdinalIgnoreCase ) );
			list.Insert( 0, updated );
			SortAndTrim( list );
			WriteSavedProfilesLocked( store, list );

			profile = updated;
			return true;
		}
	}

	private static void ApplyLocked( SavedProfileData profile )
	{
		string? validatedPwa = ValidateOptionalPwaPath( profile.PWAPathAbsolute, nameof( profile ) );

		OdooDefaults odoo = OdooDefaults.Instance;
		OdooConnectionSettings conn = odoo.Connection;
		string? previousTarget = conn.OdooCredentialTarget;
		string? previousAddress = conn.OdooAddress;
		string? previousDb = conn.OdooDb;
		string? previousUser = conn.OdooUser;

		string? credTarget = profile.OdooCredentialTarget is null
			? null
			: profile.OdooCredentialTarget.Length == 0 ? PdmConstants.DefaultOdooCredentials : profile.OdooCredentialTarget;

		List<KeyValuePair<string, object?>> batch = new( 6 );
		conn.ApplyBatch(
			profile.OdooAddress, profile.OdooPort, profile.OdooDb, profile.OdooUseHttps, credTarget, batch );

		ISettingsProvider? odooSettings = conn.Settings;
		if( validatedPwa is not null )
		{
			if( ReferenceEquals( odooSettings, HackDefaults.Instance.SettingsProvider ) )
			{
				HackDefaults.Instance.SetPwaPathCached( validatedPwa );
				batch.Add( new( nameof( SavedProfileData.PWAPathAbsolute ), validatedPwa ) );
			}
			else
			{
				HackDefaults.Instance.PwaPathAbsolute = validatedPwa;
			}
		}

		if( batch.Count > 0 )
			odooSettings?.SetMany( batch );

		conn.OdooUrl = null;
		odoo.OdooId = 0;
		odoo.Lookups = OdooLookupCache.Empty;

		string? activeTarget = conn.OdooCredentialTarget;
		bool targetChanged = !string.Equals( previousTarget, activeTarget, StringComparison.Ordinal );
		bool endpointChanged = ( profile.OdooAddress is not null
				&& !string.Equals( previousAddress, profile.OdooAddress, StringComparison.OrdinalIgnoreCase ) )
			|| ( profile.OdooDb is not null
				&& !string.Equals( previousDb, profile.OdooDb, StringComparison.Ordinal ) );
		bool userChanged = !string.IsNullOrEmpty( profile.Username )
			&& !string.Equals( previousUser, profile.Username, StringComparison.OrdinalIgnoreCase );

		conn.OdooUser = null;
		conn.OdooPass = null;
		string? storedUser = conn.OdooUser;
		if( !string.IsNullOrEmpty( profile.Username ) )
			conn.OdooUser = profile.Username;

		if( !string.IsNullOrEmpty( profile.Password ) )
		{
			conn.OdooPass = profile.Password;
		}
		else
		{
			bool keychainUserMismatch = !string.IsNullOrEmpty( profile.Username )
				&& !string.IsNullOrEmpty( storedUser )
				&& !string.Equals( storedUser, profile.Username, StringComparison.OrdinalIgnoreCase );
			bool bleedRiskOnSameTarget = !targetChanged
				&& !string.IsNullOrEmpty( storedUser )
				&& ( endpointChanged || userChanged );
			if( keychainUserMismatch || bleedRiskOnSameTarget )
				conn.OdooPass = "";
		}
	}

	private static string? ValidateOptionalPwaPath( string? rawPwaPath, string paramName )
	{
		if( rawPwaPath is null )
			return null;
		if( rawPwaPath.Length == 0 )
			return "";
		if( !TryValidatePwaPath( rawPwaPath, out string? normalized, out string? error ) )
			throw new ArgumentException( error, paramName );
		return normalized;
	}

	private static ISettingsProvider? ResolveSettings( ISettingsProvider? settings )
		=> settings ?? OdooDefaults.Instance.Connection.Settings ?? HackDefaults.Instance.SettingsProvider;

	private static List<SavedProfileEntry> ReadSavedProfilesLocked( ISettingsProvider? store )
	{
		if( store is null )
			return [];
		try
		{
			List<SavedProfileEntry>? raw = null;
			JsonElement element = store.Get<JsonElement>( SavedProfilesKey );
			if( element.ValueKind == JsonValueKind.Array )
				raw = JsonSerializer.Deserialize( element, ProfileJsonContext.Default.SavedProfileEntryList );
			else if( store.Get<string>( SavedProfilesKey ) is { Length: > 0 } json )
				raw = JsonSerializer.Deserialize( json, ProfileJsonContext.Default.SavedProfileEntryList );

			if( raw is null || raw.Count == 0 )
				return [];

			List<SavedProfileEntry> valid = new( raw.Count );
			HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );
			foreach( SavedProfileEntry item in raw )
			{
				if( item is null || string.IsNullOrWhiteSpace( item.Id ) )
					continue;
				if( seen.Add( item.Id.Trim() ) )
					valid.Add( item );
			}
			SortAndTrim( valid );
			return valid;
		}
		catch( Exception ex ) when( ex is JsonException or NotSupportedException or InvalidOperationException )
		{
			HackLogger.Warn( "Profile", $"SavedProfiles setting could not be parsed; ignoring corrupt list: {ex.Message}", ex );
			return [];
		}
	}

	private static void WriteSavedProfilesLocked( ISettingsProvider? store, List<SavedProfileEntry> list )
	{
		if( store is null )
			return;
		JsonElement element = JsonSerializer.SerializeToElement( list, ProfileJsonContext.Default.SavedProfileEntryList ).Clone();
		store.Set( SavedProfilesKey, element );
	}

	private static SavedProfileEntry? FindInList( List<SavedProfileEntry> list, string key )
	{
		foreach( SavedProfileEntry item in list )
		{
			if( string.Equals( item.Id, key, StringComparison.OrdinalIgnoreCase ) )
				return item;
		}
		foreach( SavedProfileEntry item in list )
		{
			if( string.Equals( item.DisplayName, key, StringComparison.OrdinalIgnoreCase ) )
				return item;
		}
		return null;
	}

	private static void SortAndTrim( List<SavedProfileEntry> list )
	{
		list.Sort( static ( a, b ) => b.LastUsedUtc.CompareTo( a.LastUsedUtc ) );
		if( list.Count > MaxSavedProfiles )
			list.RemoveRange( MaxSavedProfiles, list.Count - MaxSavedProfiles );
	}

	private static bool IsSameOrInside( string candidate, string root )
	{
		if( string.Equals( candidate, root, PwaPaths.PathComparison ) )
			return true;
		string prefix = root.EndsWith( Path.DirectorySeparatorChar ) ? root : root + Path.DirectorySeparatorChar;
		return candidate.StartsWith( prefix, PwaPaths.PathComparison );
	}
}