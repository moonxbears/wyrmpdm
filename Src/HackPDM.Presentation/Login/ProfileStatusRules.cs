using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Presentation.Login;

public readonly record struct StatusCounts( int Error, int Warning, int Info );

public sealed record KeyringWarningBanner( bool IsVisible, string Title, string Message );

/// <summary>Pure WinUI-free profile status, degraded-keyring warning, and saved/MRU profile switcher rules.</summary>
public static class ProfileStatusRules
{
	public const int MaxStatusMessages = 200;
	public const string KeyringDegradedTitle = "Session-only credentials (system keyring unavailable)";
	public const string DefaultKeyringDegradedWarning =
		"The operating system keyring is unavailable or locked. Your Odoo password is kept in memory for this session only and will not be saved to disk.";

	private static readonly string[] ConfigKeywords =
		[ "must be set", "database", "address is not set", "not a valid server" ];

	private static readonly string[] ConnectionKeywords =
		[ "unencrypted", "timeout", "timed out", "refused", "unreachable", "ssl", "tls", "connect" ];

	public static StatusCounts Increment( StatusCounts counts, StatusMessage status ) => Adjust( counts, status, 1 );
	public static StatusCounts Decrement( StatusCounts counts, StatusMessage status ) => Adjust( counts, status, -1 );

	private static StatusCounts Adjust( StatusCounts counts, StatusMessage status, int delta ) => status switch
	{
		StatusMessage.ERROR => counts with { Error = Math.Max( 0, counts.Error + delta ) },
		StatusMessage.WARNING => counts with { Warning = Math.Max( 0, counts.Warning + delta ) },
		_ => counts with { Info = Math.Max( 0, counts.Info + delta ) },
	};

	public static void AppendCapped(
		IList<BasicStatusMessage> oStatus,
		IList<BasicStatusMessage> filteredStatus,
		ref StatusCounts counts,
		BasicStatusMessage entry,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		clearSelected = false;
		while( oStatus.Count >= MaxStatusMessages )
		{
			BasicStatusMessage evicted = oStatus[ 0 ];
			oStatus.RemoveAt( 0 );
			counts = Decrement( counts, evicted.Status );
			filteredStatus.Remove( evicted );
			if( ReferenceEquals( evicted, selectedMessage ) )
				clearSelected = true;
		}
		oStatus.Add( entry );
		counts = Increment( counts, entry.Status );
		if( matchesFilter( entry ) )
			filteredStatus.Insert( 0, entry );
	}

	public static StatusCounts SyncCapped(
		IReadOnlyList<BasicStatusMessage> source,
		Action<IReadOnlyList<BasicStatusMessage>> replaceOStatus,
		Action<IReadOnlyList<BasicStatusMessage>> replaceFilteredStatus,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		int start = Math.Max( 0, source.Count - MaxStatusMessages );
		int count = source.Count - start;
		List<BasicStatusMessage> capped = new( count );
		List<BasicStatusMessage> filtered = new( count );
		StatusCounts counts = default;

		for( int i = start; i < source.Count; i++ )
		{
			BasicStatusMessage item = source[ i ];
			capped.Add( item );
			counts = Increment( counts, item.Status );
		}
		for( int i = capped.Count - 1; i >= 0; i-- )
		{
			if( matchesFilter( capped[ i ] ) )
				filtered.Add( capped[ i ] );
		}

		replaceOStatus( capped );
		replaceFilteredStatus( filtered );
		clearSelected = selectedMessage is not null && !filtered.Contains( selectedMessage );
		return counts;
	}

	public static bool MatchesFilters(
		BasicStatusMessage item,
		int selectedCategoryFilterIndex,
		IReadOnlyList<string> categoryFilterOptions,
		int selectedLevelFilterIndex )
	{
		if( selectedCategoryFilterIndex > 0 && selectedCategoryFilterIndex < categoryFilterOptions.Count
			&& !string.Equals( item.Category, categoryFilterOptions[ selectedCategoryFilterIndex ], StringComparison.OrdinalIgnoreCase ) )
			return false;

		return selectedLevelFilterIndex switch
		{
			1 => item.Status is StatusMessage.ERROR or StatusMessage.WARNING,
			2 => item.Status is StatusMessage.ERROR,
			3 => item.Status is StatusMessage.INFO or StatusMessage.SUCCESS or StatusMessage.FOUND,
			_ => true,
		};
	}

	public static string FormatCountsText( int totalCount, StatusCounts counts )
	{
		if( totalCount == 0 )
			return "No status messages";
		List<string> parts = new( 3 );
		if( counts.Error > 0 )
			parts.Add( counts.Error == 1 ? "1 error" : $"{counts.Error} errors" );
		if( counts.Warning > 0 )
			parts.Add( counts.Warning == 1 ? "1 warning" : $"{counts.Warning} warnings" );
		if( counts.Info > 0 )
			parts.Add( $"{counts.Info} info" );
		return string.Join( " · ", parts );
	}

	public static string ClassifyErrorCategory( string message )
		=> ContainsAny( message, ConfigKeywords ) ? ProfileStatusCategory.Configuration
			: ContainsAny( message, ConnectionKeywords ) ? ProfileStatusCategory.Connection
			: ProfileStatusCategory.Login;

	public static string FormatConnectionTarget( IOdooConnectionSummary connection, string? existingUrl = null )
	{
		ArgumentNullException.ThrowIfNull( connection );
		return FormatConnectionTarget(
			connection.Address,
			connection.Port,
			connection.UseHttps,
			existingUrl,
			connection.User,
			connection.Database );
	}

	public static string FormatConnectionTarget(
		string? rawAddress,
		string? rawPort,
		bool useHttps,
		string? existingUrl,
		string? rawUser,
		string? rawDb )
	{
		string host = rawAddress?.Trim() ?? string.Empty;
		if( host.Length == 0 )
			return "No Odoo server configured yet";
		string url = existingUrl is { Length: > 0 } u ? u : OdooEndpoint.BuildUrl( host, rawPort, useHttps );
		string user = rawUser is { Length: > 0 } usr ? usr : "(no user)";
		string db = rawDb is { Length: > 0 } d ? d : "(no db)";
		return $"{user} @ {db} — {url}";
	}

	public static KeyringWarningBanner BuildKeyringWarning( bool isDegraded, string? warningDetail )
	{
		if( !isDegraded )
			return new KeyringWarningBanner( false, string.Empty, string.Empty );
		string detail = string.IsNullOrWhiteSpace( warningDetail )
			? DefaultKeyringDegradedWarning
			: warningDetail.Trim();
		return new KeyringWarningBanner( true, KeyringDegradedTitle, detail );
	}

	public static string ResolveCurrentProfileId( OdooConnectionSettings? connection = null )
	{
		OdooConnectionSettings conn = connection ?? OdooDefaults.Instance.Connection;
		return ProfileStore.BuildProfileId(
			conn.OdooAddress,
			conn.OdooPort,
			conn.OdooUseHttps,
			conn.OdooDb,
			conn.OdooUser,
			conn.OdooCredentialTarget );
	}

	public static SavedProfileEntry? FindActiveSavedProfile(
		IReadOnlyList<SavedProfileEntry> profiles,
		string? address,
		string? port,
		bool useHttps,
		string? db,
		string? username,
		string? credentialTarget )
	{
		ArgumentNullException.ThrowIfNull( profiles );
		if( profiles.Count == 0 )
			return null;

		string targetId = ProfileStore.BuildProfileId( address, port, useHttps, db, username, credentialTarget );
		for( int i = 0; i < profiles.Count; i++ )
		{
			if( string.Equals( profiles[ i ].Id, targetId, StringComparison.OrdinalIgnoreCase ) )
				return profiles[ i ];
		}

		string normHost = ( address ?? string.Empty ).Trim();
		string normDb = ( db ?? string.Empty ).Trim();
		string normUser = ( username ?? string.Empty ).Trim();
		if( normHost.Length == 0 && normDb.Length == 0 )
			return null;

		for( int i = 0; i < profiles.Count; i++ )
		{
			SavedProfileEntry candidate = profiles[ i ];
			if( candidate.OdooUseHttps == useHttps
				&& string.Equals( candidate.OdooAddress?.Trim() ?? string.Empty, normHost, StringComparison.OrdinalIgnoreCase )
				&& string.Equals( candidate.OdooDb?.Trim() ?? string.Empty, normDb, StringComparison.OrdinalIgnoreCase )
				&& ( normUser.Length == 0
					|| string.Equals( candidate.Username?.Trim() ?? string.Empty, normUser, StringComparison.OrdinalIgnoreCase ) ) )
			{
				return candidate;
			}
		}
		return null;
	}

	public static string FormatSavedProfileSubtitle( SavedProfileEntry entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		string host = entry.OdooAddress?.Trim() ?? string.Empty;
		string endpoint = host.Length > 0
			? OdooEndpoint.BuildUrl( host, entry.OdooPort, entry.OdooUseHttps )
			: "(no server)";
		string pwa = entry.PWAPathAbsolute?.Trim() ?? string.Empty;
		return pwa.Length > 0 ? $"{endpoint} · {pwa}" : $"{endpoint} · (no vault folder)";
	}

	public static bool CanSwitchToProfile( SavedProfileEntry? selected, string? activeProfileId, bool canMutateSession )
		=> canMutateSession
			&& selected is not null
			&& !string.IsNullOrWhiteSpace( selected.Id )
			&& !string.Equals( selected.Id, activeProfileId, StringComparison.OrdinalIgnoreCase );

	public static bool CanSaveCurrentProfile( string? address, string? db, bool canMutateSession )
		=> canMutateSession && ( !string.IsNullOrWhiteSpace( address ) || !string.IsNullOrWhiteSpace( db ) );

	/// <summary>Updates the active saved profile's PWA path when the user changes their local vault folder.</summary>
	public static SavedProfileEntry? SyncActiveProfilePwa( string? newPwaPath, ISettingsProvider? settings = null )
	{
		if( !ProfileStore.TryValidatePwaPath( newPwaPath, out string? normalizedPwa, out _ )
			|| string.IsNullOrEmpty( normalizedPwa ) )
		{
			return null;
		}

		OdooConnectionSettings conn = OdooDefaults.Instance.Connection;
		IReadOnlyList<SavedProfileEntry> saved = ProfileStore.GetSavedProfiles( settings );
		SavedProfileEntry? active = FindActiveSavedProfile(
			saved,
			conn.OdooAddress,
			conn.OdooPort,
			conn.OdooUseHttps,
			conn.OdooDb,
			conn.OdooUser,
			conn.OdooCredentialTarget );
		if( active is null )
			return null;

		if( string.Equals( active.PWAPathAbsolute, normalizedPwa, PwaPaths.PathComparison ) )
			return active;

		return ProfileStore.UpsertSavedProfile(
			active with { PWAPathAbsolute = normalizedPwa, LastUsedUtc = DateTimeOffset.UtcNow },
			settings );
	}

	/// <summary>Switches to a saved/MRU profile and resets session state including stale version mismatch.</summary>
	public static bool ApplyProfileSwitchAndResetSession(
		LoginSession session,
		string profileId,
		ISettingsProvider? settings,
		out SavedProfileEntry? switched )
	{
		ArgumentNullException.ThrowIfNull( session );
		if( !ProfileStore.TrySwitchToSavedProfile( profileId, out switched, settings ) || switched is null )
			return false;

		session.ResetSessionState( clearVersionMismatch: true );
		return true;
	}

	/// <summary>Applies a loaded JSON profile, resets session state including version mismatch, and optionally records MRU without password.</summary>
	public static bool ApplyProfileDataAndResetSession(
		LoginSession session,
		SavedProfileData profile,
		bool saveToMru,
		ISettingsProvider? settings,
		out SavedProfileEntry? savedEntry )
	{
		ArgumentNullException.ThrowIfNull( session );
		ArgumentNullException.ThrowIfNull( profile );

		OdooDefaults d = OdooDefaults.Instance;
		string? beforeUrl = d.OdooUrl;
		string? beforeDb = d.OdooDb;
		string? beforeUser = d.OdooUser;
		string? beforePass = d.OdooPass;
		string? beforeTarget = d.OdooCredentialTarget;
		string beforePwa = HackDefaults.Instance.PwaPathAbsolute;

		ProfileStore.Apply( profile );
		session.ResetSessionState( clearVersionMismatch: true );
		savedEntry = saveToMru ? ProfileStore.SaveCurrentProfile( settings: settings ) : null;

		return !string.Equals( beforePwa, HackDefaults.Instance.PwaPathAbsolute, PwaPaths.PathComparison )
			|| !string.Equals( beforeUrl, d.OdooUrl, StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( beforeDb, d.OdooDb, StringComparison.Ordinal )
			|| !string.Equals( beforeUser, d.OdooUser, StringComparison.Ordinal )
			|| !string.Equals( beforePass, d.OdooPass, StringComparison.Ordinal )
			|| !string.Equals( beforeTarget, d.OdooCredentialTarget, StringComparison.Ordinal );
	}

	private static bool ContainsAny( string text, string[] keywords )
		=> keywords.Any( k => text.Contains( k, StringComparison.OrdinalIgnoreCase ) );
}
