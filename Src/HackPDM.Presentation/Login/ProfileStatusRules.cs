using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;

namespace HackPDM.Presentation.Login;

public readonly record struct StatusCounts( int Error, int Warning, int Info );

public sealed record KeyringWarningBanner( bool IsVisible, string Title, string Message );

/// <summary>Pure WinUI-free profile status, degraded-keyring warning, and saved/MRU profile switcher rules (zero ambient static reads).</summary>
public static class ProfileStatusRules
{
	public const int MaxStatusMessages = 200;
	public const string KeyringDegradedTitle = "Session-only credentials (system keyring unavailable)";
	public const string DefaultKeyringDegradedWarning =
		"The operating system keyring is unavailable or locked. Your Odoo password is kept in memory for this session only and will not be saved to disk.";

	private static readonly string[] s_configKeywords =
		[ "must be set", "database", "address is not set", "not a valid server" ];

	private static readonly string[] s_connectionKeywords =
		[ "unencrypted", "timeout", "timed out", "refused", "unreachable", "ssl", "tls", "connect" ];

	public static StatusCounts Increment( StatusCounts counts, StatusMessage status )
	{
		return Adjust( counts, status, 1 );
	}

	public static StatusCounts Decrement( StatusCounts counts, StatusMessage status )
	{
		return Adjust( counts, status, -1 );
	}

	private static StatusCounts Adjust( StatusCounts counts, StatusMessage status, int delta )
	{
		return status switch {
			StatusMessage.ERROR => counts with { Error = Math.Max( 0, counts.Error + delta ) },
			StatusMessage.WARNING => counts with { Warning = Math.Max( 0, counts.Warning + delta ) },
			_ => counts with { Info = Math.Max( 0, counts.Info + delta ) },
		};
	}

	public static void AppendCapped(
		IList<BasicStatusMessage> oStatus,
		IList<BasicStatusMessage> filteredStatus,
		ref StatusCounts counts,
		BasicStatusMessage entry,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		ArgumentNullException.ThrowIfNull( oStatus );
		ArgumentNullException.ThrowIfNull( filteredStatus );
		ArgumentNullException.ThrowIfNull( entry );
		ArgumentNullException.ThrowIfNull( matchesFilter );

		clearSelected = false;
		while( oStatus.Count >= MaxStatusMessages ) {
			BasicStatusMessage evicted = oStatus[ 0 ];
			oStatus.RemoveAt( 0 );
			counts = Decrement( counts, evicted.Status );
			filteredStatus.Remove( evicted );
			if( ReferenceEquals( evicted, selectedMessage ) ) {
				clearSelected = true;
			}
		}
		oStatus.Add( entry );
		counts = Increment( counts, entry.Status );
		if( matchesFilter( entry ) ) {
			filteredStatus.Insert( 0, entry );
		}
	}

	public static StatusCounts SyncCapped(
		IReadOnlyList<BasicStatusMessage> source,
		Action<IReadOnlyList<BasicStatusMessage>> replaceOStatus,
		Action<IReadOnlyList<BasicStatusMessage>> replaceFilteredStatus,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		ArgumentNullException.ThrowIfNull( source );
		ArgumentNullException.ThrowIfNull( replaceOStatus );
		ArgumentNullException.ThrowIfNull( replaceFilteredStatus );
		ArgumentNullException.ThrowIfNull( matchesFilter );

		int start = Math.Max( 0, source.Count - MaxStatusMessages );
		int count = source.Count - start;
		List<BasicStatusMessage> capped = new( count );
		List<BasicStatusMessage> filtered = new( count );
		StatusCounts counts = default;

		for( int i = start; i < source.Count; i++ ) {
			BasicStatusMessage item = source[ i ];
			capped.Add( item );
			counts = Increment( counts, item.Status );
		}
		for( int i = capped.Count - 1; i >= 0; i-- ) {
			if( matchesFilter( capped[ i ] ) ) {
				filtered.Add( capped[ i ] );
			}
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
		ArgumentNullException.ThrowIfNull( item );
		ArgumentNullException.ThrowIfNull( categoryFilterOptions );

		if( selectedCategoryFilterIndex > 0 && selectedCategoryFilterIndex < categoryFilterOptions.Count
			&& !string.Equals( item.Category, categoryFilterOptions[ selectedCategoryFilterIndex ], StringComparison.OrdinalIgnoreCase ) ) {
			return false;
		}

		return selectedLevelFilterIndex switch {
			1 => item.Status is StatusMessage.ERROR or StatusMessage.WARNING,
			2 => item.Status is StatusMessage.ERROR,
			3 => item.Status is StatusMessage.INFO or StatusMessage.SUCCESS or StatusMessage.FOUND,
			_ => true,
		};
	}

	public static string FormatCountsText( int totalCount, StatusCounts counts )
	{
		if( totalCount == 0 ) {
			return "No status messages";
		}
		List<string> parts = new( 3 );
		if( counts.Error > 0 ) {
			parts.Add( counts.Error == 1 ? "1 error" : $"{counts.Error} errors" );
		}
		if( counts.Warning > 0 ) {
			parts.Add( counts.Warning == 1 ? "1 warning" : $"{counts.Warning} warnings" );
		}
		if( counts.Info > 0 ) {
			parts.Add( $"{counts.Info} info" );
		}
		return string.Join( " · ", parts );
	}

	public static string ClassifyErrorCategory( string message )
	{
		return ContainsAny( message, s_configKeywords ) ? ProfileStatusCategory.Configuration
			: ContainsAny( message, s_connectionKeywords ) ? ProfileStatusCategory.Connection
			: ProfileStatusCategory.Login;
	}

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
		if( host.Length == 0 ) {
			return "No Odoo server configured yet";
		}
		string url = existingUrl is { Length: > 0 } u ? u : OdooEndpoint.BuildUrl( host, rawPort, useHttps );
		string user = rawUser is { Length: > 0 } usr ? usr : "(no user)";
		string db = rawDb is { Length: > 0 } d ? d : "(no db)";
		return $"{user} @ {db} — {url}";
	}

	public static KeyringWarningBanner BuildKeyringWarning( bool isDegraded, string? warningDetail )
	{
		if( !isDegraded ) {
			return new KeyringWarningBanner( false, string.Empty, string.Empty );
		}
		string detail = string.IsNullOrWhiteSpace( warningDetail )
			? DefaultKeyringDegradedWarning
			: warningDetail.Trim();
		return new KeyringWarningBanner( true, KeyringDegradedTitle, detail );
	}

	public static string ResolveCurrentProfileId( OdooConnectionSettings connection )
	{
		ArgumentNullException.ThrowIfNull( connection );
		return ProfileStore.BuildProfileId(
			connection.OdooAddress,
			connection.OdooPort,
			connection.OdooUseHttps,
			connection.OdooDb,
			connection.OdooUser,
			connection.OdooCredentialTarget );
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
		if( profiles.Count == 0 ) {
			return null;
		}

		string targetId = ProfileStore.BuildProfileId( address, port, useHttps, db, username, credentialTarget );
		for( int i = 0; i < profiles.Count; i++ ) {
			if( string.Equals( profiles[ i ].Id, targetId, StringComparison.OrdinalIgnoreCase ) ) {
				return profiles[ i ];
			}
		}

		string normHost = ( address ?? string.Empty ).Trim();
		string normDb = ( db ?? string.Empty ).Trim();
		string normUser = ( username ?? string.Empty ).Trim();
		if( normHost.Length == 0 && normDb.Length == 0 ) {
			return null;
		}

		for( int i = 0; i < profiles.Count; i++ ) {
			SavedProfileEntry candidate = profiles[ i ];
			if( candidate.OdooUseHttps == useHttps
				&& string.Equals( candidate.OdooAddress?.Trim() ?? string.Empty, normHost, StringComparison.OrdinalIgnoreCase )
				&& string.Equals( candidate.OdooDb?.Trim() ?? string.Empty, normDb, StringComparison.OrdinalIgnoreCase )
				&& ( normUser.Length == 0
					|| string.Equals( candidate.Username?.Trim() ?? string.Empty, normUser, StringComparison.OrdinalIgnoreCase ) ) ) {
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
	{
		return canMutateSession
			&& selected is not null
			&& !string.IsNullOrWhiteSpace( selected.Id )
			&& !string.Equals( selected.Id, activeProfileId, StringComparison.OrdinalIgnoreCase );
	}

	public static bool CanSaveCurrentProfile( string? address, string? db, bool canMutateSession )
	{
		return canMutateSession && ( !string.IsNullOrWhiteSpace( address ) || !string.IsNullOrWhiteSpace( db ) );
	}

	/// <summary>Updates the active saved profile's PWA path when the user changes their local vault folder.</summary>
	public static SavedProfileEntry? SyncActiveProfilePwa(
		string? newPwaPath,
		OdooConnectionSettings connection,
		ISettingsProvider? settings = null )
	{
		ArgumentNullException.ThrowIfNull( connection );
		if( !ProfileStore.TryValidatePwaPath( newPwaPath, out string? normalizedPwa, out _ )
			|| string.IsNullOrEmpty( normalizedPwa ) ) {
			return null;
		}

		IReadOnlyList<SavedProfileEntry> saved = ProfileStore.GetSavedProfiles( settings );
		SavedProfileEntry? active = FindActiveSavedProfile(
			saved,
			connection.OdooAddress,
			connection.OdooPort,
			connection.OdooUseHttps,
			connection.OdooDb,
			connection.OdooUser,
			connection.OdooCredentialTarget );
		if( active is null ) {
			return null;
		}

		if( string.Equals( active.PWAPathAbsolute, normalizedPwa, PwaPaths.PathComparison ) ) {
			return active;
		}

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
		if( !ProfileStore.TrySwitchToSavedProfile( profileId, out switched, settings ) || switched is null ) {
			return false;
		}

		session.ResetSessionState( clearVersionMismatch: true );
		return true;
	}

	/// <summary>Applies a loaded JSON profile, resets session state including version mismatch, and optionally records MRU without password.</summary>
	public static bool ApplyProfileDataAndResetSession(
		LoginSession session,
		SavedProfileData profile,
		bool saveToMru,
		ISettingsProvider? settings,
		OdooDefaults odooDefaults,
		HackDefaults hackDefaults,
		out SavedProfileEntry? savedEntry )
	{
		ArgumentNullException.ThrowIfNull( session );
		ArgumentNullException.ThrowIfNull( profile );
		ArgumentNullException.ThrowIfNull( odooDefaults );
		ArgumentNullException.ThrowIfNull( hackDefaults );

		string? beforeUrl = odooDefaults.OdooUrl;
		string? beforeDb = odooDefaults.OdooDb;
		string? beforeUser = odooDefaults.OdooUser;
		string? beforePass = odooDefaults.OdooPass;
		string? beforeTarget = odooDefaults.OdooCredentialTarget;
		string beforePwa = hackDefaults.PwaPathAbsolute;

		ProfileStore.Apply( profile );
		session.ResetSessionState( clearVersionMismatch: true );
		savedEntry = saveToMru ? ProfileStore.SaveCurrentProfile( settings: settings ) : null;

		return !string.Equals( beforePwa, hackDefaults.PwaPathAbsolute, PwaPaths.PathComparison )
			|| !string.Equals( beforeUrl, odooDefaults.OdooUrl, StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( beforeDb, odooDefaults.OdooDb, StringComparison.Ordinal )
			|| !string.Equals( beforeUser, odooDefaults.OdooUser, StringComparison.Ordinal )
			|| !string.Equals( beforePass, odooDefaults.OdooPass, StringComparison.Ordinal )
			|| !string.Equals( beforeTarget, odooDefaults.OdooCredentialTarget, StringComparison.Ordinal );
	}

	private static bool ContainsAny( string text, string[] keywords )
	{
		return keywords.Any( k => text.Contains( k, StringComparison.OrdinalIgnoreCase ) );
	}
}