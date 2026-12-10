
namespace HackPDM.Tests.Client;

public sealed class M3_2LoginUpdaterTests
{
	private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

	[Fact]
	public void AppendCapped_CapsAt200Messages_UpdatesCounts_EvictsFiltered_AndClearsSelected()
	{
		List<BasicStatusMessage> oStatus = [];
		List<BasicStatusMessage> filtered = [];
		StatusCounts counts = default;
		BasicStatusMessage? firstEvictedTarget = null;
		StatusMessage[] cycle = [ StatusMessage.ERROR, StatusMessage.WARNING, StatusMessage.INFO ];

		for( int i = 0; i < 250; i++ )
		{
			BasicStatusMessage entry = new()
				{ Status = cycle[ i % 3 ], Category = ProfileStatusCategory.Login, Message = $"msg-{i}" };
			firstEvictedTarget ??= entry;
			ProfileStatusRules.AppendCapped(
				oStatus, filtered, ref counts, entry, static _ => true,
				i == 200 ? firstEvictedTarget : null, out bool clearSelected );
			if( i == 200 )
				Assert.True( clearSelected );
		}

		Assert.Equal( ProfileStatusRules.MaxStatusMessages, oStatus.Count );
		Assert.Equal( ProfileStatusRules.MaxStatusMessages, filtered.Count );
		Assert.Equal( "msg-50", oStatus[ 0 ].Message );
		Assert.Equal( "msg-249", oStatus[ ^1 ].Message );
		Assert.Equal( "msg-249", filtered[ 0 ].Message );
		Assert.Equal( "msg-50", filtered[ ^1 ].Message );
		Assert.Equal( ProfileStatusRules.MaxStatusMessages, counts.Error + counts.Warning + counts.Info );
		Assert.Equal( Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 0 ), counts.Error );
		Assert.Equal( Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 1 ), counts.Warning );
		Assert.Equal( Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 2 ), counts.Info );
	}

	[Fact]
	public void SyncCapped_RetainsLatest200_AndClearsMissingSelectedMessage()
	{
		List<BasicStatusMessage> source = [ .. Enumerable.Range( 0, 230 ).Select( i => new BasicStatusMessage
		{
			Status = i % 2 == 0 ? StatusMessage.ERROR : StatusMessage.INFO,
			Category = ProfileStatusCategory.Connection, Message = $"sync-{i}",
		} ) ];
		static void ReplaceAll( List<BasicStatusMessage> target, IEnumerable<BasicStatusMessage> items )
		{
			target.Clear();
			target.AddRange( items );
		}

		List<BasicStatusMessage> oStatus = [];
		List<BasicStatusMessage> filtered = [];
		StatusCounts counts = ProfileStatusRules.SyncCapped(
			source, capped => ReplaceAll( oStatus, capped ), filt => ReplaceAll( filtered, filt ),
			static m => m.Status == StatusMessage.ERROR, selectedMessage: source[ 0 ], out bool clearSelected );

		Assert.True( clearSelected );
		Assert.Equal( 200, oStatus.Count );
		Assert.Equal( "sync-30", oStatus[ 0 ].Message );
		Assert.Equal( 100, counts.Error );
		Assert.Equal( 100, counts.Info );
		Assert.Equal( 100, filtered.Count );
		Assert.Equal( "sync-228", filtered[ 0 ].Message );
	}

	[Theory]
	[InlineData( "1.0.0", ">=2.0.0", "1.2.0", "https://example.com/hackpdm-1.2.0.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "not-a-version", "https://example.com/hackpdm.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "2.1 .0", "https://example.com/hackpdm-2.1.0.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "2.1.0", "https://example.com/hackpdm-2.1.0.exe", ValidSha, true, "2.1.0", false )]
	[InlineData( "1.0.0", ">=2.0.0", null, "https://example.com/hackpdm-2.0.0.exe", ValidSha, true, ">=2.0.0", false )]
	[InlineData( "1.2.0", ">=1.1.0, <2.0.0", "2.0.0", "https://example.com/hackpdm-2.0.0.exe", ValidSha, false, null, true )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", null, ValidSha, false, null, false )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", "https://example.com/a.exe", "bad-sha", false, null, false )]
	public void ResolveServerUpdateInfo_ValidatesCompatibilityAndMetadata(
		string currentVersion, string requirement, string? latestVersion, string? downloadUrl,
		string rawSha256, bool isMandatory, string? expectedVersion, bool expectReason )
	{
		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			Version.Parse( currentVersion ), requirement, latestVersion,
			downloadUrl, rawSha256, isMandatory, out string? reason );

		if( expectedVersion is not null )
		{
			Assert.Null( reason );
			Assert.NotNull( info );
			Assert.Equal( isMandatory, info.IsMandatory );
			Assert.Equal( expectedVersion, info.Version );
		}
		else
		{
			Assert.Null( info );
			if( expectReason )
				Assert.NotNull( reason );
		}
	}

	[Fact]
	public void ClientUpdate_FindReleaseAssets_DistinguishesLiteVsFullWithoutCollision()
	{
		const string releaseJson = """
			{
			  "tag_name": "v1.2.3",
			  "assets": [
			    { "name": "HackPDM-1.2.3-win-x64-setup.exe", "browser_download_url": "https://example.com/legacy.exe" },
			    { "name": "HackPDM-1.2.3-win-x64-setup.exe.sha256", "browser_download_url": "https://example.com/legacy.sha256" },
			    { "name": "HackPDM-Lite-1.2.3-win-x64-setup.exe", "browser_download_url": "https://example.com/lite.exe" },
			    { "name": "HackPDM-Lite-1.2.3-win-x64-setup.exe.sha256", "browser_download_url": "https://example.com/lite.sha256" },
			    { "name": "HackPDM-Full-1.2.3-win-x64-setup.exe", "browser_download_url": "https://example.com/full.exe" },
			    { "name": "HackPDM-Full-1.2.3-win-x64-setup.exe.sha256", "browser_download_url": "https://example.com/full.sha256" }
			  ]
			}
			""";
		using JsonDocument doc = JsonDocument.Parse( releaseJson );

		var lite = ClientUpdate.FindReleaseAssets( doc.RootElement, "HackPDM-Lite-", "1.2.3", "-win-x64-setup.exe" );
		var full = ClientUpdate.FindReleaseAssets( doc.RootElement, "HackPDM-Full-", "1.2.3", "-win-x64-setup.exe" );

		Assert.Equal( "https://example.com/lite.exe", lite.DownloadUrl );
		Assert.Equal( "https://example.com/lite.sha256", lite.ShaUrl );
		Assert.Equal( "https://example.com/full.exe", full.DownloadUrl );
		Assert.Equal( "https://example.com/full.sha256", full.ShaUrl );
	}

	[Fact]
	public void ResolveServerUpdateInfo_SelectsEditionAndRidFromClientReleasesJson()
	{
		const string manifestJson = $$"""
			{
			  "required_version": ">=1.0.0",
			  "editions": {
			    "lite": {
			      "latest_version": "1.3.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/lite-win-1.3.0.exe", "sha256": "{{ValidSha}}" },
			        "linux-x64": { "url": "https://example.com/lite-linux-1.3.0.tar.gz", "sha256": "{{ValidSha}}" }
			      }
			    },
			    "full": {
			      "latest_version": "2.0.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/full-win-2.0.0.exe", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? liteInfo = UpdateRules.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ), requiredRequirement: null,
			latestVersion: null, downloadUrl: null, rawSha256: null,
			clientReleasesJson: manifestJson, isMandatory: false, out string? liteReason,
			edition: "lite", runtimeIdentifier: "linux-x64", allowLegacyScalarFallback: false, isWindows: false );

		Assert.Null( liteReason );
		Assert.NotNull( liteInfo );
		Assert.Equal( "1.3.0", liteInfo.Version );
		Assert.Equal( "https://example.com/lite-linux-1.3.0.tar.gz", liteInfo.DownloadUrl );

		UpdateInfo? fullInfo = UpdateRules.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ), ">=1.0.0",
			latestVersion: null, downloadUrl: null, rawSha256: null,
			clientReleasesJson: manifestJson, isMandatory: true, out string? fullReason,
			edition: "full", runtimeIdentifier: "win-x64", allowLegacyScalarFallback: false, isWindows: true );

		Assert.Null( fullReason );
		Assert.NotNull( fullInfo );
		Assert.Equal( "2.0.0", fullInfo.Version );
		Assert.Equal( "https://example.com/full-win-2.0.0.exe", fullInfo.DownloadUrl );
		Assert.True( fullInfo.IsMandatory );
	}

	[Fact]
	public void ResolveServerUpdateInfo_DoesNotFallBackToLegacyScalars_WhenManifestAlreadyShowsEditionUpToDate()
	{
		const string manifestJson = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.0.0",
			  "editions": {
			    "full": {
			      "latest_version": "1.2.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/HackPDM-1.2.0-win-x64-setup.exe", "sha256": "{{ValidSha}}" }
			      }
			    },
			    "lite": {
			      "latest_version": "1.3.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/HackPDM-Lite-1.3.0-win-x64-setup.exe", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			new Version( 1, 2, 0 ),
			requiredRequirement: ">=1.0.0",
			latestVersion: "1.3.0",
			downloadUrl: "https://example.com/HackPDM-Lite-1.3.0-win-x64-setup.exe",
			rawSha256: ValidSha,
			clientReleasesJson: manifestJson,
			isMandatory: false,
			out string? rejectionReason,
			edition: "full",
			runtimeIdentifier: "win-x64",
			allowLegacyScalarFallback: true,
			isWindows: true );

		Assert.Null( rejectionReason );
		Assert.Null( info );
	}

	[Theory]
	[InlineData( "https://example.com/HackPDM-Lite-1.3.0-win-x64-setup.exe", true, UpdateDownloadAction.LaunchWindowsInstaller )]
	[InlineData( "https://example.com/HackPDM-Lite-1.3.0-linux-x64.tar.gz", false, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/HackPDM-Lite-1.3.0-osx-arm64.tar.gz?token=abc", false, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/HackPDM-Lite-1.3.0-linux-x64.tar.gz", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "/tmp/updates/HackPDM-Lite-1.3.0-linux-x64.tgz", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/HackPDM-Lite-1.3.0-win-x64-setup.exe", false, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	public void UpdateRules_GetDownloadAction_DistinguishesWindowsInstallerVsUnixArchive(
		string packageUrlOrPath,
		bool isWindows,
		UpdateDownloadAction expected )
	{
		UpdateDownloadAction actual = UpdateRules.GetDownloadAction( packageUrlOrPath, isWindows );
		Assert.Equal( expected, actual );
	}

	[Fact]
	public void UpdateRules_FormatInstallButtonTextAndLockName_ArePlatformAware()
	{
		Assert.Equal(
			"Download & Install 1.3.0",
			UpdateRules.FormatInstallButtonText( "1.3.0", "https://example.com/setup.exe", isWindows: true ) );
		Assert.Equal(
			"Download & Install",
			UpdateRules.FormatInstallButtonText( null, "https://example.com/setup.exe", isWindows: true ) );
		Assert.Equal(
			"Install Update",
			UpdateRules.FormatOperationLockName( "https://example.com/setup.exe", isWindows: true ) );

		string unixBtn = UpdateRules.FormatInstallButtonText( "1.3.0", "https://example.com/hackpdm-1.3.0-linux-x64.tar.gz", isWindows: false );
		Assert.Equal( "Download Update 1.3.0", unixBtn );
		Assert.DoesNotContain( "Install", unixBtn, StringComparison.OrdinalIgnoreCase );
		Assert.Equal(
			"Download Update",
			UpdateRules.FormatInstallButtonText( null, "https://example.com/hackpdm-1.3.0-osx-arm64.tar.gz", isWindows: false ) );
		Assert.Equal(
			"Download Update",
			UpdateRules.FormatOperationLockName( "https://example.com/hackpdm-1.3.0-linux-x64.tar.gz", isWindows: false ) );
	}

	[Fact]
	public void UpdateRules_UnixPromptsAndManualExtractCopy_ExplainTarGzAndFolderOpen()
	{
		UpdateInfo unixUpdate = new(
			"1.3.0",
			"https://example.com/HackPDM-Lite-1.3.0-linux-x64.tar.gz",
			ValidSha,
			UpdateRules.DefaultReleaseNotesUrl,
			"GitHub Releases",
			IsMandatory: false );
		UpdateInfo winUpdate = unixUpdate with { DownloadUrl = "https://example.com/HackPDM-Lite-1.3.0-win-x64-setup.exe" };

		string winRecommended = UpdateRules.FormatRecommendedUpdatePrompt( winUpdate, "1.2.0", isWindows: true );
		Assert.Contains( "Download and install", winRecommended, StringComparison.OrdinalIgnoreCase );

		string unixRecommended = UpdateRules.FormatRecommendedUpdatePrompt( unixUpdate, "1.2.0", isWindows: false );
		Assert.DoesNotContain( "Download and install", unixRecommended, StringComparison.OrdinalIgnoreCase );
		Assert.Contains( ".tar.gz", unixRecommended, StringComparison.OrdinalIgnoreCase );
		Assert.Contains( "download folder", unixRecommended, StringComparison.OrdinalIgnoreCase );

		string unixMandatory = UpdateRules.FormatMandatoryUpdatePrompt( unixUpdate, "Requires >=1.3.0", isWindows: false );
		Assert.Contains( "Requires >=1.3.0", unixMandatory, StringComparison.Ordinal );
		Assert.Contains( ".tar.gz", unixMandatory, StringComparison.OrdinalIgnoreCase );
		Assert.DoesNotContain( "Download and install", unixMandatory, StringComparison.OrdinalIgnoreCase );

		const string archivePath = "/tmp/hackpdm-updates/HackPDM-Lite-1.3.0-linux-x64.tar.gz";
		string openedMsg = UpdateRules.FormatManualExtractMessage( archivePath, folderOpened: true );
		Assert.Contains( "HackPDM-Lite-1.3.0-linux-x64.tar.gz", openedMsg, StringComparison.Ordinal );
		Assert.Contains( archivePath, openedMsg, StringComparison.Ordinal );
		Assert.Contains( "download folder has been opened", openedMsg, StringComparison.OrdinalIgnoreCase );
		Assert.Contains( "Close HackPDM", openedMsg, StringComparison.Ordinal );
		Assert.Contains( ".tar.gz", openedMsg, StringComparison.OrdinalIgnoreCase );

		string fallbackMsg = UpdateRules.FormatManualExtractMessage( archivePath, folderOpened: false );
		Assert.Contains( "/tmp/hackpdm-updates", fallbackMsg, StringComparison.Ordinal );
		Assert.Contains( "Could not open the download folder", fallbackMsg, StringComparison.OrdinalIgnoreCase );
		Assert.Contains( ".tar.gz", fallbackMsg, StringComparison.OrdinalIgnoreCase );

		string unixStatusOk = UpdateRules.FormatPostUpdateStatus( true, unixUpdate.DownloadUrl, isWindows: false );
		Assert.Contains( ".tar.gz", unixStatusOk, StringComparison.OrdinalIgnoreCase );
		Assert.Equal( "Update archive was not downloaded.", UpdateRules.FormatPostUpdateStatus( false, unixUpdate.DownloadUrl, isWindows: false ) );
		Assert.Equal( "Update package downloaded.", UpdateRules.FormatPostUpdateStatus( true, winUpdate.DownloadUrl, isWindows: true ) );
		Assert.Equal( "Update was not installed.", UpdateRules.FormatPostUpdateStatus( false, winUpdate.DownloadUrl, isWindows: true ) );

		Assert.Equal( string.Empty, UpdateRules.FormatPlatformUpdateHint( isWindows: true ) );
		Assert.Contains( ".tar.gz", UpdateRules.FormatPlatformUpdateHint( isWindows: false ), StringComparison.OrdinalIgnoreCase );
	}

	[Theory]
	[InlineData( "/tmp/hackpdm/HackPDM-Lite-1.3.0-linux-x64.tar.gz", "/tmp/hackpdm" )]
	[InlineData( "/HackPDM-Lite-1.3.0-linux-x64.tar.gz", "/" )]
	[InlineData( @"C:\Users\dev\AppData\Local\Temp\HackPDM\setup.exe", @"C:\Users\dev\AppData\Local\Temp\HackPDM" )]
	[InlineData( "archive.tar.gz", null )]
	[InlineData( "   ", null )]
	[InlineData( null, null )]
	public void UpdateRules_ResolveDownloadFolderPath_HandlesWindowsAndPosixPaths( string? packagePath, string? expectedFolder )
	{
		string? actual = UpdateRules.ResolveDownloadFolderPath( packagePath );
		Assert.Equal( expectedFolder, actual );
	}

	[Theory]
	[InlineData( "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.3.0", true )]
	[InlineData( "http://intranet.local/releases/v1.3.0", true )]
	[InlineData( "file:///C:/Windows/System32/calc.exe", false )]
	[InlineData( @"\\evil\share\run.exe", false )]
	[InlineData( "javascript:alert(1)", false )]
	[InlineData( "ms-msdt:/id", false )]
	[InlineData( "cmd.exe", false )]
	[InlineData( "", false )]
	[InlineData( null, false )]
	public void UpdateRules_TryNormalizeHttpUrl_AllowsStrictlyHttpAndHttps( string? raw, bool expectedAllowed )
	{
		bool ok = UpdateRules.TryNormalizeHttpUrl( raw, out string? safeUrl );
		Assert.Equal( expectedAllowed, ok );
		if( expectedAllowed )
			Assert.NotNull( safeUrl );
		else
			Assert.Null( safeUrl );
	}

	[Fact]
	public void ResolveServerUpdateInfo_DropsNonHttpReleaseNotesUrlFromManifest()
	{
		const string manifestJson = $$"""
			{
			  "required_version": ">=1.0.0",
			  "release_notes_url": "file:///C:/Windows/System32/calc.exe",
			  "editions": {
			    "lite": {
			      "latest_version": "1.3.0",
			      "packages": {
			        "linux-x64": { "url": "https://example.com/lite-linux-1.3.0.tar.gz", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ), requiredRequirement: null,
			latestVersion: null, downloadUrl: null, rawSha256: null,
			clientReleasesJson: manifestJson, isMandatory: false, out string? rejectionReason,
			edition: "lite", runtimeIdentifier: "linux-x64", allowLegacyScalarFallback: false, isWindows: false );

		Assert.Null( rejectionReason );
		Assert.NotNull( info );
		Assert.Equal( UpdateRules.DefaultReleaseNotesUrl, info.ReleaseNotesUrl );
	}
}
