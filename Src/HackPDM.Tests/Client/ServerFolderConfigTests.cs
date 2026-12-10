using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Client;

/// <summary>
/// Behavioral tests for dynamic Odoo server root folder resolution in <see cref="PwaPaths"/> / <see cref="OdooDefaults"/>,
/// lookup refresh &amp; directory restore RPC contracts, and <see cref="LoginSession.ResetSessionState"/>.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class ServerFolderConfigTests
{
	[Fact]
	public void PwaPaths_DynamicServerRoot_FollowsOdooDirectoryRoot_AndFallsBackToDefaultRoot()
	{
		using PwaScope pwa = new( create: true );
		OdooLookupCache previousLookups = OdooDefaults.Instance.Lookups;
		try
		{
			OdooDefaults.Instance.Lookups = OdooLookupCache.Empty;
			Assert.Equal( PwaPaths.DefaultRoot, PwaPaths.Root );
			Assert.Equal( PwaPaths.DefaultRoot, OdooDefaults.Instance.ServerRootName );

			OdooDefaults.Instance.Lookups = new OdooLookupCache
			{
				HpDirectoryRoot = new HpDirectory { id = 5, name = "Engineering", IsRecord = true },
			};

			Assert.Equal( "Engineering", PwaPaths.Root );
			Assert.Equal( "Engineering", OdooDefaults.Instance.ServerRootName );

			string localFolder = Path.Combine( pwa.Absolute, "Projects", "Parts" );
			string localFile = Path.Combine( localFolder, "bracket.sldprt" );
			Assert.Equal( "Engineering / Projects / Parts", PwaPaths.ToServerDirectory( localFolder ) );
			Assert.Equal( @"Engineering\Projects\Parts\bracket.sldprt", PwaPaths.ToServerName( localFile ) );
			Assert.Equal( "Engineering", PwaPaths.ToServerName( pwa.Absolute ) );
			Assert.Equal( Path.Combine( "Projects", "Parts" ), PwaPaths.ToRelative( "Engineering / Projects / Parts" ) );
			Assert.Equal( Path.Combine( "Projects", "Parts" ), PwaPaths.ToRelative( @"Engineering\Projects\Parts" ) );
			Assert.Equal( Path.Combine( "Projects", "Parts" ), PwaPaths.ToRelative( "root / Projects / Parts" ) );
			Assert.Equal( localFolder, PwaPaths.ToAbsolute( "Engineering / Projects / Parts" ) );

			OdooDefaults.Instance.Lookups = OdooLookupCache.Empty;
			Assert.Equal( PwaPaths.DefaultRoot, PwaPaths.Root );
		}
		finally
		{
			OdooDefaults.Instance.Lookups = previousLookups;
		}
	}

	[Fact]
	public async Task OdooDefaults_RefreshLookupsAsync_DiscoversCustomRoot_CachesAdminAndSandbox_AndPreservesOnFailure()
	{
		bool failSettings = false;
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpNode.ModelName, "search_read", new { id = 7, name = Environment.MachineName.ToLowerInvariant() } )
			.On( HpDirectory.ModelName, "search_read", _ => new object[]
			{
				new { id = 5, name = "VaultRoot", parent_id = false, deleted = false },
			} )
			.On( HpSetting.ModelName, "search_read", _ => failSettings
				? JsonRpc.Error( "UserError", "transient settings failure" )
				: new object[]
				{
					new { id = 1, name = PdmConstants.RestrictTypesKey, type = "bool", bool_value = true },
					new { id = 2, name = PdmConstants.EnforceSandboxIsolationKey, type = "bool", bool_value = false },
				} )
			.On( "res.users", "has_group", _ => true )
			.Host();

		Result<OdooLookupCache> refreshed = await OdooDefaults.Instance.RefreshLookupsAsync();
		Assert.True( refreshed.Ok );
		Assert.Equal( 5, OdooDefaults.Instance.HpDirectoryRoot?.id );
		Assert.Equal( "VaultRoot", OdooDefaults.Instance.ServerRootName );
		Assert.Equal( "VaultRoot", PwaPaths.Root );
		Assert.True( OdooDefaults.Instance.IsCurrentUserPdmAdmin );
		Assert.False( OdooDefaults.Instance.EnforceSandboxIsolation );

		// Failed refresh must return Failure and leave previous valid Lookups intact
		OdooLookupCache beforeFailure = OdooDefaults.Instance.Lookups;
		failSettings = true;
		Result<OdooLookupCache> failed = await OdooDefaults.Instance.RefreshLookupsAsync();
		Assert.False( failed.Ok );
		Assert.Same( beforeFailure, OdooDefaults.Instance.Lookups );
		Assert.Equal( "VaultRoot", PwaPaths.Root );
	}

	[Fact]
	public async Task HpDirectory_RestoreAsync_AndGetSubdirectoriesIncludeDeleted_CallExpectedRpcs()
	{
		bool? observedRecursive = null;
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", call =>
			{
				observedRecursive = call.Args[ 6 ].GetBoolean();
				return new { restored_dir_ids = new[] { 10, 11 } };
			} )
			.On( HpDirectory.ModelName, "search_read", _ => new object[]
			{
				new { id = 1, name = "Engineering", parent_id = false, deleted = false },
				new { id = 10, name = "Archived", parent_id = new object[] { 1, "Engineering" }, deleted = true },
				new { id = 11, name = "Sub", parent_id = new object[] { 10, "Engineering / Archived" }, deleted = true },
			} )
			.Host();

		Result<IReadOnlyList<int>> restored = await HpDirectory.RestoreAsync( [ 10, 10, 0 ], recursive: true );
		Assert.True( restored.Ok );
		Assert.Equal<int>( [ 10, 11 ], restored.Value! );
		Assert.True( observedRecursive );

		HpDirectory root = new() { id = 1, name = "Engineering", IsRecord = true };
		Result<SubdirectoryDto> tree = await root.GetSubdirectoriesAsync( withEntries: false, includeDeleted: true );
		Assert.True( tree.Ok );
		Assert.Equal( "Engineering", tree.Value!.Name );
		Assert.False( tree.Value.IsDeleted );
		SubdirectoryDto archived = Assert.Single( tree.Value.Directories );
		Assert.Equal( 10, archived.Id );
		Assert.True( archived.IsDeleted );
		SubdirectoryDto sub = Assert.Single( archived.Directories );
		Assert.Equal( 11, sub.Id );
		Assert.True( sub.IsDeleted );
	}

	[Fact]
	public void LoginSession_ResetSessionState_ClearsAuthAdminAndOptionalVersionMismatch_AndSurfacesInSnapshot()
	{
		using ScopedOdooEnvironment env = new();
		LoginSession session = new();
		DefaultPdmSessionContext context = new( loginSession: session );

		session.LoggedInAs( "alice@odoo" );
		session.IsCurrentUserPdmAdmin = true;
		session.VersionMismatchMessage = "Server requires 1.3.0";
		session.LastReadinessFingerprint = "fp-1";

		PdmSessionSnapshot signedIn = context.Current;
		Assert.True( signedIn.IsAuthenticated );
		Assert.True( signedIn.IsPdmAdmin );
		Assert.Equal( "Server requires 1.3.0", signedIn.VersionMismatchMessage );
		Assert.Equal( CrossPlatformCredentialManager.IsDegraded, signedIn.CredentialStoreDegraded );
		Assert.Equal( CrossPlatformCredentialManager.IsDegraded, session.CredentialStoreDegraded );

		// Reset preserving version mismatch (e.g., failed login on mismatched server)
		session.ResetSessionState( clearVersionMismatch: false );
		Assert.False( session.IsLoggedIn );
		Assert.Null( session.Account );
		Assert.False( session.IsCurrentUserPdmAdmin );
		Assert.Null( session.LastReadinessFingerprint );
		Assert.True( session.IsVersionMismatch );
		Assert.Equal( "Server requires 1.3.0", session.VersionMismatchMessage );

		PdmSessionSnapshot afterSoftReset = context.Current;
		Assert.False( afterSoftReset.IsAuthenticated );
		Assert.False( afterSoftReset.IsPdmAdmin );
		Assert.Equal( "Server requires 1.3.0", afterSoftReset.VersionMismatchMessage );

		// Reset clearing version mismatch (e.g., switching profile/server)
		session.ResetSessionState( clearVersionMismatch: true );
		Assert.False( session.IsVersionMismatch );
		Assert.Null( session.VersionMismatchMessage );
		Assert.Null( context.Current.VersionMismatchMessage );
	}
}
