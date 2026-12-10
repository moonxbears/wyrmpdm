using System.Text;

using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Client;

/// <summary>
/// Behavioral tests for active profile PWA synchronization (W1.1 Commit B),
/// session reset clearing version mismatch on profile/server switch,
/// saved/MRU profile switcher rules (#29), and degraded keyring warnings (#9).
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class ProfileFolderSyncTests : IDisposable
{
	private readonly TempDir _temp = new( "profile-folder-sync" );

	public void Dispose() => _temp.Dispose();

	private static (JsonFileSettingsProvider Settings, string SettingsPath) CreateIsolatedSettings( TempDir dir )
	{
		string path = dir.Combine( "settings.json" );
		return (new JsonFileSettingsProvider( path ), path);
	}

	[Fact]
	public void SyncActiveProfilePwa_UpdatesMatchingSavedProfile_AndPreservesOtherProfiles()
	{
		using ScopedOdooEnvironment env = new();
		(JsonFileSettingsProvider settings, string _) = CreateIsolatedSettings( _temp );
		string pwaA1 = _temp.SubDir( "vault-a1" );
		string pwaA2 = _temp.SubDir( "vault-a2" );
		string pwaB = _temp.SubDir( "vault-b" );
		string tempFolder = _temp.SubDir( "temp-work" );
		string previousTemp = PdmConstants.TemporaryPath;

		try {
			PdmConstants.TemporaryPath = tempFolder;
			_ = new HackDefaults( settings );
			_ = new OdooDefaults( settings );

			SavedProfileEntry profileB = ProfileStore.UpsertSavedProfile( new SavedProfileEntry
			{
				OdooAddress = "odoo-b.example.com",
				OdooPort = "443",
				OdooUseHttps = true,
				OdooDb = "db_b",
				Username = "bob",
				PWAPathAbsolute = pwaB,
				OdooCredentialTarget = "HackPDM_B",
				LastUsedUtc = DateTimeOffset.UtcNow.AddMinutes( -5 ),
			}, settings );

			OdooDefaults.Instance.Connection.ApplyConnectionSettings( "odoo-a.example.com", "443", "db_a", true, "HackPDM_A" );
			OdooDefaults.Instance.OdooUser = "alice";
			HackDefaults.Instance.SetPwaPathCached( pwaA1 );
			SavedProfileEntry profileA = ProfileStore.SaveCurrentProfile( settings: settings );
			Assert.Equal( pwaA1, profileA.PWAPathAbsolute );

			// User updates local PWA folder in HackSettings -> active profile PWA syncs automatically
			HackDefaults.Instance.SetPwaPathCached( pwaA2 );
			SavedProfileEntry? synced = ProfileStatusRules.SyncActiveProfilePwa( pwaA2, OdooDefaults.Instance.Connection, settings );
			Assert.NotNull( synced );
			Assert.Equal( profileA.Id, synced!.Id );
			Assert.Equal( pwaA2, synced.PWAPathAbsolute );

			// Profile B remains untouched; switching B -> A restores the updated pwaA2
			LoginSession session = new();
			Assert.True( ProfileStatusRules.ApplyProfileSwitchAndResetSession( session, profileB.Id, settings, out SavedProfileEntry? switchedB ) );
			Assert.Equal( pwaB, switchedB!.PWAPathAbsolute );
			Assert.Equal( pwaB, HackDefaults.Instance.PwaPathAbsolute );

			Assert.True( ProfileStatusRules.ApplyProfileSwitchAndResetSession( session, profileA.Id, settings, out SavedProfileEntry? switchedA ) );
			Assert.Equal( pwaA2, switchedA!.PWAPathAbsolute );
			Assert.Equal( pwaA2, HackDefaults.Instance.PwaPathAbsolute );
		} finally {
			PdmConstants.TemporaryPath = previousTemp;
		}
	}

	[Fact]
	public void SyncActiveProfilePwa_DoesNotCreatePhantomProfile_AndRejectsInvalidPaths()
	{
		using ScopedOdooEnvironment env = new();
		(JsonFileSettingsProvider settings, string _) = CreateIsolatedSettings( _temp );
		string tempFolder = _temp.SubDir( "temp-overlap" );
		string validPwa = _temp.SubDir( "valid-pwa" );
		string previousTemp = PdmConstants.TemporaryPath;

		try {
			PdmConstants.TemporaryPath = tempFolder;
			_ = new HackDefaults( settings );
			_ = new OdooDefaults( settings );

			OdooDefaults.Instance.Connection.ApplyConnectionSettings( "odoo.example.com", "443", "prod", true, null );
			OdooDefaults.Instance.OdooUser = "alice";

			// No saved profile exists yet -> returns null and does not insert a phantom profile
			Assert.Null( ProfileStatusRules.SyncActiveProfilePwa( validPwa, OdooDefaults.Instance.Connection, settings ) );
			Assert.Empty( ProfileStore.GetSavedProfiles( settings ) );

			// Save a profile, then verify relative/overlapping paths are rejected without mutating it
			HackDefaults.Instance.SetPwaPathCached( validPwa );
			SavedProfileEntry saved = ProfileStore.SaveCurrentProfile( settings: settings );
			Assert.Null( ProfileStatusRules.SyncActiveProfilePwa( "relative/path", OdooDefaults.Instance.Connection, settings ) );
			Assert.Null( ProfileStatusRules.SyncActiveProfilePwa( Path.Combine( tempFolder, "nested" ), OdooDefaults.Instance.Connection, settings ) );

			SavedProfileEntry? reloaded = ProfileStore.FindSavedProfile( saved.Id, settings );
			Assert.NotNull( reloaded );
			Assert.Equal( validPwa, reloaded!.PWAPathAbsolute );
		} finally {
			PdmConstants.TemporaryPath = previousTemp;
		}
	}

	[Fact]
	public void ApplyProfileSwitchAndResetSession_ClearsVersionMismatchAndAdmin_AndUpdatesMruOrder()
	{
		using ScopedOdooEnvironment env = new();
		(JsonFileSettingsProvider settings, string _) = CreateIsolatedSettings( _temp );
		string pwa1 = _temp.SubDir( "pwa-one" );
		string pwa2 = _temp.SubDir( "pwa-two" );
		string tempFolder = _temp.SubDir( "temp-dir" );
		string previousTemp = PdmConstants.TemporaryPath;

		try {
			PdmConstants.TemporaryPath = tempFolder;
			_ = new HackDefaults( settings );
			_ = new OdooDefaults( settings );

			SavedProfileEntry older = ProfileStore.UpsertSavedProfile( new SavedProfileEntry
			{
				OdooAddress = "server-one.example.com",
				OdooPort = "443",
				OdooUseHttps = true,
				OdooDb = "db_one",
				Username = "alice",
				PWAPathAbsolute = pwa1,
				OdooCredentialTarget = "HackPDM_One",
				LastUsedUtc = DateTimeOffset.UtcNow.AddHours( -2 ),
			}, settings );

			SavedProfileEntry newer = ProfileStore.UpsertSavedProfile( new SavedProfileEntry
			{
				OdooAddress = "server-two.example.com",
				OdooPort = "8069",
				OdooUseHttps = false,
				OdooDb = "db_two",
				Username = "bob",
				PWAPathAbsolute = pwa2,
				OdooCredentialTarget = "HackPDM_Two",
				LastUsedUtc = DateTimeOffset.UtcNow.AddMinutes( -1 ),
			}, settings );

			LoginSession session = new();
			session.LoggedInAs( "bob@db_two" );
			session.IsCurrentUserPdmAdmin = true;
			session.VersionMismatchMessage = "Server requires HackPDM >= 2.0.0";
			session.LastReadinessFingerprint = "stale-fingerprint";

			// Switching to unknown profile fails closed without resetting active session
			Assert.False( ProfileStatusRules.ApplyProfileSwitchAndResetSession( session, "missing-id", settings, out SavedProfileEntry? missing ) );
			Assert.Null( missing );
			Assert.True( session.IsLoggedIn );
			Assert.True( session.IsVersionMismatch );

			// Switching to a valid saved profile resets session (including version mismatch) and promotes to MRU head
			Assert.True( ProfileStatusRules.ApplyProfileSwitchAndResetSession( session, older.Id, settings, out SavedProfileEntry? switched ) );
			Assert.NotNull( switched );
			Assert.Equal( older.Id, switched!.Id );
			Assert.False( session.IsLoggedIn );
			Assert.False( session.IsCurrentUserPdmAdmin );
			Assert.False( session.IsVersionMismatch );
			Assert.Null( session.VersionMismatchMessage );
			Assert.Null( session.LastReadinessFingerprint );
			Assert.Equal( "server-one.example.com", OdooDefaults.Instance.OdooAddress );
			Assert.Equal( "db_one", OdooDefaults.Instance.OdooDb );
			Assert.Equal( pwa1, HackDefaults.Instance.PwaPathAbsolute );

			IReadOnlyList<SavedProfileEntry> mru = ProfileStore.GetSavedProfiles( settings );
			Assert.Equal( 2, mru.Count );
			Assert.Equal( older.Id, mru[ 0 ].Id );
			Assert.Equal( newer.Id, mru[ 1 ].Id );
		} finally {
			PdmConstants.TemporaryPath = previousTemp;
		}
	}

	[Fact]
	public void ApplyProfileDataAndResetSession_ClearsVersionMismatch_AndSavesMruWithoutPlaintextPassword()
	{
		using ScopedOdooEnvironment env = new();
		(JsonFileSettingsProvider settings, string settingsPath) = CreateIsolatedSettings( _temp );
		string pwa = _temp.SubDir( "json-vault" );
		string tempFolder = _temp.SubDir( "json-temp" );
		string previousTemp = PdmConstants.TemporaryPath;

		try {
			PdmConstants.TemporaryPath = tempFolder;
			_ = new HackDefaults( settings );
			_ = new OdooDefaults( settings );

			LoginSession session = new();
			session.LoggedInAs( "old@db" );
			session.IsCurrentUserPdmAdmin = true;
			session.VersionMismatchMessage = "Old server version mismatch";

			const string secretPassword = "SuperSecretProfilePassword_NeverOnDisk!";
			SavedProfileData loaded = new()
			{
				OdooAddress = "pdm.corp.example",
				OdooPort = "443",
				OdooUseHttps = true,
				OdooDb = "corp_pdm",
				PWAPathAbsolute = pwa,
				OdooCredentialTarget = "HackPDM_Corp",
				Username = "engineer",
				Password = secretPassword,
			};

			bool changed = ProfileStatusRules.ApplyProfileDataAndResetSession(
				session, loaded, saveToMru: true, settings, OdooDefaults.Instance, HackDefaults.Instance, out SavedProfileEntry? mruEntry );

			Assert.True( changed );
			Assert.NotNull( mruEntry );
			Assert.False( session.IsLoggedIn );
			Assert.False( session.IsCurrentUserPdmAdmin );
			Assert.False( session.IsVersionMismatch );
			Assert.Null( session.VersionMismatchMessage );
			Assert.Equal( secretPassword, OdooDefaults.Instance.OdooPass );

			string diskJson = Encoding.UTF8.GetString( File.ReadAllBytes( settingsPath ) );
			Assert.Contains( "pdm.corp.example", diskJson, StringComparison.Ordinal );
			Assert.DoesNotContain( secretPassword, diskJson, StringComparison.Ordinal );
		} finally {
			PdmConstants.TemporaryPath = previousTemp;
		}
	}

	[Fact]
	public void BuildKeyringWarning_AndSavedProfileSwitcherRules_BehaveDeterministically()
	{
		KeyringWarningBanner healthy = ProfileStatusRules.BuildKeyringWarning( isDegraded: false, "ignored" );
		Assert.False( healthy.IsVisible );
		Assert.Empty( healthy.Title );
		Assert.Empty( healthy.Message );

		KeyringWarningBanner defaultWarning = ProfileStatusRules.BuildKeyringWarning( isDegraded: true, null );
		Assert.True( defaultWarning.IsVisible );
		Assert.Equal( ProfileStatusRules.KeyringDegradedTitle, defaultWarning.Title );
		Assert.Equal( ProfileStatusRules.DefaultKeyringDegradedWarning, defaultWarning.Message );

		KeyringWarningBanner customWarning = ProfileStatusRules.BuildKeyringWarning( isDegraded: true, "  Keyring locked by OS.  " );
		Assert.True( customWarning.IsVisible );
		Assert.Equal( "Keyring locked by OS.", customWarning.Message );

		SavedProfileEntry entry = new()
		{
			Id = "https://pdm.example.com:443/main@alice",
			DisplayName = "alice @ main (pdm.example.com)",
			OdooAddress = "pdm.example.com",
			OdooPort = "443",
			OdooUseHttps = true,
			OdooDb = "main",
			Username = "alice",
			PWAPathAbsolute = @"C:\Vaults\Main",
		};

		Assert.True( ProfileStatusRules.CanSwitchToProfile( entry, "https://other:443/dev@bob", canMutateSession: true ) );
		Assert.False( ProfileStatusRules.CanSwitchToProfile( entry, entry.Id, canMutateSession: true ) );
		Assert.False( ProfileStatusRules.CanSwitchToProfile( entry, "https://other:443/dev@bob", canMutateSession: false ) );
		Assert.False( ProfileStatusRules.CanSwitchToProfile( null, "any", canMutateSession: true ) );

		Assert.True( ProfileStatusRules.CanSaveCurrentProfile( "pdm.example.com", "", canMutateSession: true ) );
		Assert.False( ProfileStatusRules.CanSaveCurrentProfile( " ", "", canMutateSession: true ) );
		Assert.False( ProfileStatusRules.CanSaveCurrentProfile( "pdm.example.com", "main", canMutateSession: false ) );

		string subtitle = ProfileStatusRules.FormatSavedProfileSubtitle( entry );
		Assert.Contains( "https://pdm.example.com:443", subtitle, StringComparison.Ordinal );
		Assert.Contains( @"C:\Vaults\Main", subtitle, StringComparison.Ordinal );
	}
}