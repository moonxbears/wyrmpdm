namespace HackPDM.Tests.Core;

public sealed class UiSettingsTests
{
	private static AppUiConfig Deserialize( string json ) => JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions )!;
	private static AppUiConfig RoundTrip( AppUiConfig config )
		=> Deserialize( JsonSerializer.Serialize( config, AppUiConfig.JsonOptions ) );

	[Fact]
	public void WindowPresetKeys_MatchDefaultPresetWindowConfigEntries()
	{
		WindowSettingsData defaults = new();
		string[] expectedKeys =
		[
			WindowPresetKeys.MainWindow, WindowPresetKeys.ProfileManager, WindowPresetKeys.OdooSettings, WindowPresetKeys.OdooSettingsView,
			WindowPresetKeys.HackSettings, WindowPresetKeys.HackSettingsView, WindowPresetKeys.ConfigSettings, WindowPresetKeys.HackFileManager,
			WindowPresetKeys.NotLoggedIn, WindowPresetKeys.MessageBox, WindowPresetKeys.StatusDialogView,
			WindowPresetKeys.StatusDialogViewMinimal, WindowPresetKeys.SearchOdooView, WindowPresetKeys.SearchOdooViewMinimal,
			WindowPresetKeys.ApplicationSettingsView, WindowPresetKeys.AppSettings,
		];

		Assert.All( expectedKeys, key => Assert.True( defaults.PresetWindowConfig.ContainsKey( key ), $"Missing preset '{key}'" ) );
		Assert.Equal( expectedKeys.Length, defaults.PresetWindowConfig.Count );
		Assert.Equal( "OdooSettings", WindowPresetKeys.OdooSettings );
		Assert.Equal( "OdooSettingsView", WindowPresetKeys.OdooSettingsView );
		Assert.Equal( "HackSettings", WindowPresetKeys.HackSettings );
		Assert.Equal( "HackSettingsView", WindowPresetKeys.HackSettingsView );
	}

	[Fact]
	public void AppUiConfig_RoundTripsViaSourceGeneratedOptions()
	{
		AppUiConfig config = new();
		config.WorkspaceLayout.ApplyPreset( WorkspaceLayoutPreset.RightInspector );

		AppUiConfig parsed = RoundTrip( config );
		Assert.Equal( DetailsDockPosition.Right, parsed.WorkspaceLayout.DetailsDock );
		Assert.Equal( PreviewDockPlacement.BeforeDetails, parsed.WorkspaceLayout.PreviewPlacement );
		Assert.Equal( config.EColors.OrangeEntry, parsed.EColors.OrangeEntry );
		Assert.Equal( config.Win.PresetWindowConfig[ WindowPresetKeys.HackFileManager ].PositionAndSize,
			parsed.Win.PresetWindowConfig[ WindowPresetKeys.HackFileManager ].PositionAndSize );
	}

	[Fact]
	public void OutOfRangeEnumNumbersAndUnknownNames_FallBackSafelyOnDeserialization()
	{
		AppUiConfig parsed = Deserialize( """
			{"ColumnSettings":{"GroupBy":{"FieldName":"Status","SortDirection":99}},
			 "WindowSettings":{"Windows":{"Custom":{"Title":"X","WindowKind":99}}},
			 "WorkspaceLayout":{"FoldersDock":99,"DetailsDock":"NotAValue","PreviewPlacement":"99","SearchDock":99}}
			""" );

		Assert.Equal( EntrySortDirection.Ascending, parsed.ColumnsSettings.GroupBy.SortDirection );
		Assert.Equal( WindowKind.Overlapped, parsed.Win.PresetWindowConfig[ "Custom" ].WindowKind );
		Assert.Equal( FolderDockSide.Left, parsed.WorkspaceLayout.FoldersDock );
		Assert.Equal( DetailsDockPosition.Bottom, parsed.WorkspaceLayout.DetailsDock );
		Assert.Equal( PreviewDockPlacement.AfterDetails, parsed.WorkspaceLayout.PreviewPlacement );
		Assert.Equal( FolderDockSide.Left, parsed.WorkspaceLayout.SearchDock );
	}

	[Fact]
	public void ExplicitJsonNulls_CoalesceToNonNullDefaults()
	{
		AppUiConfig parsed = Deserialize( """
			{"WindowSettings":null,"OdooEntryColors":null,"ColumnSettings":null,"WorkspaceLayout":null}
			""" );

		Assert.NotEmpty( parsed.Win.PresetWindowConfig );
		Assert.NotNull( parsed.EColors );
		Assert.NotNull( parsed.ColumnsSettings.Columns );
		Assert.NotNull( parsed.ColumnsSettings.GroupBy );
		Assert.NotNull( parsed.WorkspaceLayout );
	}

	[Fact]
	public void WorkspaceLayoutPresets_UpdateDockingAndDimensions()
	{
		WorkspaceLayoutSettings layout = new();
		layout.ApplyPreset( WorkspaceLayoutPreset.FocusEntries );
		Assert.False( layout.ShowFoldersPane );
		Assert.False( layout.ShowPreviewPane );
		Assert.Equal( 220, layout.DetailsPaneHeight );

		layout.ApplyPreset( WorkspaceLayoutPreset.RightSidebar );
		Assert.True( layout.ShowFoldersPane );
		Assert.Equal( FolderDockSide.Right, layout.FoldersDock );

		layout.ApplyPreset( WorkspaceLayoutPreset.Balanced );
		Assert.Equal( FolderDockSide.Left, layout.FoldersDock );
		Assert.Equal( DetailsDockPosition.Bottom, layout.DetailsDock );
	}

	[Fact]
	public void SanitizePresets_RepairsLegacyZeroDimensionsAndAddsMissingDefaults()
	{
		AppUiConfig parsed = Deserialize( """
			{"WindowSettings":{"Windows":{
			  "ProfileManager":{"Title":"Profile Manager","PositionAndSize":"(0, 0, 0, 0)","WindowKind":"Overlapped"},
			  "ConfigSettings":{"Title":"Configuration Settings","PositionAndSize":"(0, 0, 0, 0)","WindowKind":"Overlapped"},
			  "HackFileManager":{"Title":"Hack File Manager","PositionAndSize":"(0, 0, 0, 0)","WindowKind":"Overlapped"},
			  "NotLoggedIn":{"Title":"Not Logged In","PositionAndSize":"(0, 0, 0, 0)","WindowKind":"Overlapped"},
			  "MessageBox":{"Title":"Info","PositionAndSize":"(0, 0, 0, 0)","WindowKind":"CompactOverlay"},
			  "DynamicJsonForm":{"Title":"Json Editor","PositionAndSize":"(0, 0, 0, 0)","WindowKind":"Overlapped"}}}}
			""" );
		var windows = parsed.Win.PresetWindowConfig;
		foreach( var (key, w, h) in new[]
		{
			( WindowPresetKeys.ProfileManager, 1000, 600 ),
			( WindowPresetKeys.HackFileManager, 1480, 880 ),
			( WindowPresetKeys.MessageBox, 520, 280 ),
			( "DynamicJsonForm", 900, 620 ),
		} )
		{
			Assert.Equal( w, windows[ key ].PositionAndSize.z );
			Assert.Equal( h, windows[ key ].PositionAndSize.w );
		}
		Assert.Equal( WindowKind.Overlapped, windows[ WindowPresetKeys.MessageBox ].WindowKind );
		Assert.False( windows[ WindowPresetKeys.HackFileManager ].HasSavedSize );
		Assert.False( windows[ WindowPresetKeys.HackFileManager ].HasSavedPosition );
		Assert.False( windows[ WindowPresetKeys.HackFileManager ].IsMaximized );

		foreach( string key in new[]
		{
			WindowPresetKeys.MainWindow, WindowPresetKeys.AppSettings,
			WindowPresetKeys.StatusDialogViewMinimal, WindowPresetKeys.SearchOdooViewMinimal,
		} )
			Assert.True( windows.ContainsKey( key ) );
	}

	[Fact]
	public void WindowConfigData_NegativeMultiMonitorCoordinatesAndState_RoundTrip()
	{
		AppUiConfig config = new();
		WindowConfigData main = config.Win.PresetWindowConfig[ WindowPresetKeys.MainWindow ];
		main.PositionAndSize = ( -1920, -349, 1600, 950 );
		main.HasSavedPosition = main.HasSavedSize = main.IsMaximized = true;

		WindowConfigData restored = RoundTrip( config ).Win.PresetWindowConfig[ WindowPresetKeys.MainWindow ];
		var rect = restored.PositionAndSize;
		Assert.Equal( -1920, rect.x );
		Assert.Equal( -349, rect.y );
		Assert.Equal( 1600, rect.z );
		Assert.Equal( 950, rect.w );
		Assert.True( restored.HasSavedPosition );
		Assert.True( restored.HasSavedSize );
		Assert.True( restored.IsMaximized );
	}

	[Fact]
	public void WorkspaceLayoutSettings_StatusSplits_ClampAndRoundTrip()
	{
		WorkspaceLayoutSettings defaults = new();
		Assert.Equal( 0.6, defaults.StatusTopSplitRatio );
		Assert.Equal( 0.5, defaults.StatusLeftSplitRatio );

		foreach( var (input, expected) in new[] { ( 0.01, 0.2 ), ( 0.99, 0.8 ), ( double.NaN, 0.6 ) } )
		{
			defaults.StatusTopSplitRatio = input;
			Assert.Equal( expected, defaults.StatusTopSplitRatio );
		}
		defaults.StatusLeftSplitRatio = double.PositiveInfinity;
		Assert.Equal( 0.5, defaults.StatusLeftSplitRatio );

		AppUiConfig config = new();
		config.WorkspaceLayout.StatusTopSplitRatio = 0.72;
		config.WorkspaceLayout.StatusLeftSplitRatio = 0.38;

		AppUiConfig parsed = RoundTrip( config );
		Assert.Equal( 0.72, parsed.WorkspaceLayout.StatusTopSplitRatio, 3 );
		Assert.Equal( 0.38, parsed.WorkspaceLayout.StatusLeftSplitRatio, 3 );
	}

	[Fact]
	public void JsonExtensionData_RoundTripsUnknownEditionAndModuleSectionsUnmodified()
	{
		const string inputJson = """
			{
			  "Theme": { "Mode": "Dark", "Palette": "NavyBlue", "Form": "Modern", "CustomKey": 42 },
			  "Accessibility": { "TextSize": "Large", "FontFamily": "Barlow" },
			  "CustomModuleSection": { "Flag": true, "Items": [ "a", "b" ], "Nested": { "Count": 7 } },
			  "WorkspaceLayout": {
			    "ShowFoldersPane": false,
			    "ShowGraphFoldersPane": false,
			    "GraphMaxDepth": 5,
			    "FutureLayoutFlag": "keep-me"
			  }
			}
			""";

		AppUiConfig config = Deserialize( inputJson );
		// Mutate only a Kernel property without touching Full extension wrappers
		config.WorkspaceLayout.FoldersPaneWidth = 312;

		string reserialized = JsonSerializer.Serialize( config, AppUiConfig.JsonOptions );
		using JsonDocument doc = JsonDocument.Parse( reserialized );
		JsonElement root = doc.RootElement;

		Assert.Equal( 42, root.GetProperty( "Theme" ).GetProperty( "CustomKey" ).GetInt32() );
		Assert.Equal( "Barlow", root.GetProperty( "Accessibility" ).GetProperty( "FontFamily" ).GetString() );
		Assert.True( root.GetProperty( "CustomModuleSection" ).GetProperty( "Flag" ).GetBoolean() );
		Assert.Equal( 7, root.GetProperty( "CustomModuleSection" ).GetProperty( "Nested" ).GetProperty( "Count" ).GetInt32() );
		Assert.Equal( 312, root.GetProperty( "WorkspaceLayout" ).GetProperty( "FoldersPaneWidth" ).GetDouble() );
		Assert.False( root.GetProperty( "WorkspaceLayout" ).GetProperty( "ShowGraphFoldersPane" ).GetBoolean() );
		Assert.Equal( 5, root.GetProperty( "WorkspaceLayout" ).GetProperty( "GraphMaxDepth" ).GetInt32() );
		Assert.Equal( "keep-me", root.GetProperty( "WorkspaceLayout" ).GetProperty( "FutureLayoutFlag" ).GetString() );
	}
}
