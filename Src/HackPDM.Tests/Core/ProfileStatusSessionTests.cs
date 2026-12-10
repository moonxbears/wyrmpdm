using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

public sealed class ProfileStatusSessionTests
{
	[Fact]
	public void LogHelpers_RecordCategoryStatusAndFireEvents()
	{
		LoginSession session = new();
		List<BasicStatusMessage> observed = [];
		bool cleared = false;
		session.MessageLogged += observed.Add;
		session.MessagesCleared += () => cleared = true;

		session.LogInfo( ProfileStatusCategory.Configuration, "Saved Odoo endpoint" );
		session.LogError( ProfileStatusCategory.Connection, "TCP port 8069 refused connection" );
		session.LogWarning( ProfileStatusCategory.Settings, "Restart required for theme style" );
		session.LogSuccess( ProfileStatusCategory.Login, "Signed in as admin (uid 2)" );

		Assert.Equal( 4, observed.Count );
		Assert.Equal( 4, session.LastErrors.Count );
		Assert.Equal( [ ProfileStatusCategory.Configuration, ProfileStatusCategory.Connection,
			ProfileStatusCategory.Settings, ProfileStatusCategory.Login ],
			session.LastErrors.Select( m => m.Category ).ToArray() );
		Assert.Equal( [ StatusMessage.INFO, StatusMessage.ERROR, StatusMessage.WARNING, StatusMessage.SUCCESS ],
			session.LastErrors.Select( m => m.Status ).ToArray() );
		Assert.All( session.LastErrors, m => Assert.False( string.IsNullOrEmpty( m.TimestampText ) ) );

		session.ClearMessages();
		Assert.True( cleared );
		Assert.Empty( session.LastErrors );
	}

	[Fact]
	public void AddStatus_BoundsStoredHistoryToPreventUnboundedGrowth()
	{
		LoginSession session = new();
		for( int i = 0; i < 230; i++ )
			session.LogInfo( ProfileStatusCategory.Connection, $"Check {i}" );

		Assert.Equal( 200, session.LastErrors.Count );
		Assert.Equal( "Check 30", session.LastErrors[ 0 ].Message );
		Assert.Equal( "Check 229", session.LastErrors[ ^1 ].Message );
	}

	[Fact]
	public void Logout_ClearsAccount_WhilePreservingAccountSwitchDetectionAcrossReLogin()
	{
		LoginSession session = new();
		Assert.False( session.LoggedInAs( "alice@db1" ) );
		Assert.True( session.IsLoggedIn );
		Assert.Equal( "alice@db1", session.Account );

		session.IsLoggedIn = false;
		Assert.False( session.IsLoggedIn );
		Assert.Null( session.Account );

		Assert.False( session.LoggedInAs( "alice@db1" ) );
		Assert.Equal( "alice@db1", session.Account );

		session.LoggedOut();
		Assert.False( session.IsLoggedIn );
		Assert.Null( session.Account );

		Assert.True( session.LoggedInAs( "bob@db1" ) );
		Assert.True( session.IsLoggedIn );
		Assert.Equal( "bob@db1", session.Account );
	}
}

[Collection( SharedStateCollection.Name )]
public sealed class ProfileStoreTests
{
	[Fact]
	public void Apply_ClearsOdooPassWhenPasswordOmitted_AndAppliesExplicitPassword()
	{
		using ScopedOdooEnvironment env = new();
		string isolatedTarget = $"HackPDM-Test-NoCreds-{Guid.NewGuid():N}";
		OdooDefaults.Instance.OdooCredentialTarget = isolatedTarget;
		OdooDefaults.Instance.OdooUser = "alice";
		OdooDefaults.Instance.OdooPass = "stale-password";

		ProfileStore.Apply( new SavedProfileData
		{
			OdooAddress = "10.0.0.2",
			OdooDb = "db2",
			OdooCredentialTarget = isolatedTarget,
			Username = "bob",
			Password = null,
		} );

		Assert.Equal( "bob", OdooDefaults.Instance.OdooUser );
		Assert.True( string.IsNullOrEmpty( OdooDefaults.Instance.OdooPass ) );

		OdooDefaults.Instance.OdooPass = "stale-password-2";
		ProfileStore.Apply( new SavedProfileData
		{
			OdooAddress = "10.0.0.3",
			OdooDb = "db3",
			OdooCredentialTarget = isolatedTarget,
			Username = "carol",
			Password = "",
		} );
		Assert.True( string.IsNullOrEmpty( OdooDefaults.Instance.OdooPass ) );

		ProfileStore.Apply( new SavedProfileData
		{
			OdooAddress = "10.0.0.4",
			OdooDb = "db4",
			OdooCredentialTarget = isolatedTarget,
			Username = "dave",
			Password = "fresh-password",
		} );
		Assert.Equal( "fresh-password", OdooDefaults.Instance.OdooPass );
	}

	[Fact]
	public void Apply_RejectsInvalidOrOverlappingPwaPath_WithoutMutatingActiveSettings()
	{
		using ScopedOdooEnvironment env = new();
		string originalAddress = OdooDefaults.Instance.OdooAddress!;
		string originalVault = HackDefaults.Instance.PwaPathAbsolute;
		string tempParent = Path.GetDirectoryName( Path.TrimEndingDirectorySeparator( PdmConstants.TemporaryPath ) )!;
		string[] invalidPaths =
		[
			"relative/vault",
			"   ",
			PdmConstants.TemporaryPath,
			Path.Combine( PdmConstants.TemporaryPath, "nested-vault" ),
			tempParent,
		];

		foreach( string badPath in invalidPaths )
		{
			Assert.Throws<ArgumentException>( () => ProfileStore.Apply( new SavedProfileData
			{
				OdooAddress = "10.0.0.99",
				PWAPathAbsolute = badPath,
			} ) );
			Assert.Equal( originalAddress, OdooDefaults.Instance.OdooAddress );
			Assert.Equal( originalVault, HackDefaults.Instance.PwaPathAbsolute );
		}

		string validVault = Path.Combine( env.Vault, "SubVault" );
		ProfileStore.Apply( new SavedProfileData
		{
			OdooAddress = "10.0.0.88",
			PWAPathAbsolute = validVault,
		} );
		Assert.Equal( "10.0.0.88", OdooDefaults.Instance.OdooAddress );
		Assert.Equal( Path.TrimEndingDirectorySeparator( Path.GetFullPath( validVault ) ), HackDefaults.Instance.PwaPathAbsolute );
	}

	[Fact]
	public void SavedMruProfiles_PersistsWithoutPasswords_AndSwitchesByIdOrDisplayName()
	{
		using ScopedOdooEnvironment env = new();
		using TempDir configDir = new( "profile-mru" );
		string settingsPath = configDir.Combine( "settings.json" );
		JsonFileSettingsProvider settings = new( settingsPath );
		OdooDefaults.Instance.Settings = settings;
		HackDefaults.Instance.SettingsProvider = settings;

		string vaultA = configDir.SubDir( "VaultA" );
		string vaultB = configDir.SubDir( "VaultB" );
		string targetA = $"HackPDM-Prod-{Guid.NewGuid():N}";
		string targetB = $"HackPDM-Stage-{Guid.NewGuid():N}";

		OdooDefaults.Instance.OdooAddress = "prod.example.com";
		OdooDefaults.Instance.OdooPort = "443";
		OdooDefaults.Instance.OdooUseHttps = true;
		OdooDefaults.Instance.OdooDb = "prod_db";
		OdooDefaults.Instance.OdooCredentialTarget = targetA;
		OdooDefaults.Instance.OdooUser = "alice";
		OdooDefaults.Instance.OdooPass = "super-secret-never-persist";
		HackDefaults.Instance.PwaPathAbsolute = vaultA;

		SavedProfileEntry prod = ProfileStore.SaveCurrentProfile( displayName: "Production", profileId: "prod", settings: settings );
		Assert.Equal( "prod", prod.Id );
		Assert.Equal( "Production", prod.DisplayName );

		string rawJson = File.ReadAllText( settingsPath );
		Assert.DoesNotContain( "super-secret-never-persist", rawJson, StringComparison.Ordinal );
		Assert.DoesNotContain( "\"Password\"", rawJson, StringComparison.OrdinalIgnoreCase );

		// Backdate both entries strictly into the past so MRU promotion on switch is deterministic.
		DateTimeOffset pastProd = DateTimeOffset.UtcNow.AddMinutes( -10 );
		DateTimeOffset pastStage = DateTimeOffset.UtcNow.AddMinutes( -5 );
		_ = ProfileStore.UpsertSavedProfile( prod with { LastUsedUtc = pastProd }, settings );
		_ = ProfileStore.UpsertSavedProfile( new SavedProfileEntry
		{
			Id = "staging",
			DisplayName = "Staging Server",
			OdooAddress = "staging.example.com",
			OdooPort = "8443",
			OdooUseHttps = true,
			OdooDb = "stage_db",
			PWAPathAbsolute = vaultB,
			OdooCredentialTarget = targetB,
			Username = "bob",
			LastUsedUtc = pastStage,
		}, settings );

		JsonFileSettingsProvider reopened = new( settingsPath );
		OdooDefaults.Instance.Settings = reopened;
		HackDefaults.Instance.SettingsProvider = reopened;

		IReadOnlyList<SavedProfileEntry> loaded = ProfileStore.GetSavedProfiles( reopened );
		Assert.Equal( 2, loaded.Count );
		Assert.Equal( "staging", loaded[ 0 ].Id );
		Assert.Equal( "prod", loaded[ 1 ].Id );

		SavedProfileEntry? switched = ProfileStore.SwitchToSavedProfile( "prod", reopened );
		Assert.NotNull( switched );
		Assert.Equal( "prod", switched!.Id );
		Assert.Equal( "prod.example.com", OdooDefaults.Instance.OdooAddress );
		Assert.Equal( "prod_db", OdooDefaults.Instance.OdooDb );
		Assert.Equal( "alice", OdooDefaults.Instance.OdooUser );
		Assert.Equal( targetA, OdooDefaults.Instance.OdooCredentialTarget );
		Assert.Equal( Path.TrimEndingDirectorySeparator( Path.GetFullPath( vaultA ) ), HackDefaults.Instance.PwaPathAbsolute );
		Assert.True( string.IsNullOrEmpty( OdooDefaults.Instance.OdooPass ) );
		Assert.Equal( "prod", ProfileStore.GetSavedProfiles( reopened )[ 0 ].Id );

		// Switching by display name also works and refreshes MRU order.
		Assert.True( ProfileStore.TrySwitchToSavedProfile( "Staging Server", out SavedProfileEntry? byName, reopened ) );
		Assert.NotNull( byName );
		Assert.Equal( "staging", byName!.Id );
		Assert.Equal( "staging.example.com", OdooDefaults.Instance.OdooAddress );

		Assert.Null( ProfileStore.SwitchToSavedProfile( "unknown-profile", reopened ) );
		Assert.True( ProfileStore.RemoveSavedProfile( "staging", reopened ) );
		Assert.False( ProfileStore.RemoveSavedProfile( "staging", reopened ) );
		Assert.Single( ProfileStore.GetSavedProfiles( reopened ) );
	}
}
