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
			WindowPresetKeys.DependencyGraph, WindowPresetKeys.NotLoggedIn, WindowPresetKeys.MessageBox, WindowPresetKeys.StatusDialogView,
			WindowPresetKeys.StatusDialogViewMinimal, WindowPresetKeys.SearchOdooView, WindowPresetKeys.SearchOdooViewMinimal,
			WindowPresetKeys.OdooFileTypeManagerView, WindowPresetKeys.ApplicationSettingsView,
			WindowPresetKeys.AppSettings, WindowPresetKeys.PipWindow,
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
		config.Theme.Palette = PaletteName.NavyBlue;
		config.Theme.Form = FormName.Fancy;
		config.Theme.Mode = AppThemeMode.Dark;
		config.Theme.Dark[ "AccentFillColorDefaultBrush" ] = "#FFF2B134";
		config.WorkspaceLayout.ApplyPreset( WorkspaceLayoutPreset.RightInspector );
		config.Accessibility.HighContrastText = true;
		config.Accessibility.ComfortableRowSpacing = true;
		config.Accessibility.TextSize = TextSize.ExtraLarge;

		AppUiConfig parsed = RoundTrip( config );
		Assert.Equal( PaletteName.NavyBlue, parsed.Theme.Palette );
		Assert.Equal( FormName.Fancy, parsed.Theme.Form );
		Assert.Equal( "#FFF2B134", parsed.Theme.Dark[ "AccentFillColorDefaultBrush" ] );
		Assert.Equal( DetailsDockPosition.Right, parsed.WorkspaceLayout.DetailsDock );
		Assert.Equal( PreviewDockPlacement.BeforeDetails, parsed.WorkspaceLayout.PreviewPlacement );
		Assert.True( parsed.Accessibility.HighContrastText );
		Assert.True( parsed.Accessibility.ComfortableRowSpacing );
		Assert.Equal( TextSize.ExtraLarge, parsed.Accessibility.TextSize );
		Assert.Equal( TextSize.Medium, new AccessibilitySettings().TextSize );
		Assert.Equal( config.EColors.OrangeEntry, parsed.EColors.OrangeEntry );
		Assert.Equal( config.Win.PresetWindowConfig[ WindowPresetKeys.HackFileManager ].PositionAndSize,
			parsed.Win.PresetWindowConfig[ WindowPresetKeys.HackFileManager ].PositionAndSize );
	}

	[Fact]
	public void OutOfRangeEnumNumbersAndUnknownNames_FallBackSafelyOnDeserialization()
	{
		AppUiConfig parsed = Deserialize( """
			{"Theme":{"Mode":99,"Palette":99,"Form":99},
			 "ColumnSettings":{"GroupBy":{"FieldName":"Status","SortDirection":99}},
			 "WindowSettings":{"Windows":{"Custom":{"Title":"X","WindowKind":99}}},
			 "WorkspaceLayout":{"FoldersDock":99,"DetailsDock":"NotAValue","PreviewPlacement":"99","SearchDock":99}}
			""" );

		Assert.Equal( AppThemeMode.System, parsed.Theme.Mode );
		Assert.Null( parsed.Theme.Palette );
		Assert.Equal( FormName.Default, parsed.Theme.Form );
		Assert.Equal( EntrySortDirection.Ascending, parsed.ColumnsSettings.GroupBy.SortDirection );
		Assert.Equal( WindowKind.Overlapped, parsed.Win.PresetWindowConfig[ "Custom" ].WindowKind );
		Assert.Equal( FolderDockSide.Left, parsed.WorkspaceLayout.FoldersDock );
		Assert.Equal( DetailsDockPosition.Bottom, parsed.WorkspaceLayout.DetailsDock );
		Assert.Equal( PreviewDockPlacement.AfterDetails, parsed.WorkspaceLayout.PreviewPlacement );
		Assert.Equal( FolderDockSide.Left, parsed.WorkspaceLayout.SearchDock );
		Assert.NotNull( ThemePresets.Palette( parsed.Theme.ResolvePalette( systemIsDark: false ) ) );
		Assert.NotNull( ThemePresets.Form( parsed.Theme.Form ) );
		Assert.NotNull( GraphThemes.From( parsed.Theme.ResolvePalette( systemIsDark: false ), parsed.Theme.Form ) );
	}

	[Fact]
	public void ExplicitJsonNulls_CoalesceToNonNullDefaults()
	{
		AppUiConfig parsed = Deserialize( """
			{"WindowSettings":null,"OdooEntryColors":null,"ColumnSettings":null,
			 "Theme":{"Light":null,"Dark":null},"WorkspaceLayout":null}
			""" );

		Assert.NotEmpty( parsed.Win.PresetWindowConfig );
		Assert.NotNull( parsed.EColors );
		Assert.NotNull( parsed.ColumnsSettings.Columns );
		Assert.NotNull( parsed.ColumnsSettings.GroupBy );
		Assert.NotNull( parsed.Theme.Light );
		Assert.NotNull( parsed.Theme.Dark );
		Assert.NotNull( parsed.WorkspaceLayout );
	}

	[Fact]
	public void ProgrammaticOutOfRangeEnums_CoalesceInThemeSettingsSetters()
	{
		ThemeSettings ts = new() { Mode = (AppThemeMode)123, Palette = (PaletteName)123, Form = (FormName)123, Light = null!, Dark = null! };
		Assert.Equal( AppThemeMode.System, ts.Mode );
		Assert.Null( ts.Palette );
		Assert.Equal( FormName.Default, ts.Form );
		Assert.True( ts.FollowsSystem );
		Assert.Equal( PaletteName.Dark, ts.ResolvePalette( systemIsDark: true ) );
		Assert.Equal( PaletteName.Light, ts.ResolvePalette( systemIsDark: false ) );
		Assert.NotNull( ts.Light );
		Assert.NotNull( ts.Dark );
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
			WindowPresetKeys.MainWindow, WindowPresetKeys.DependencyGraph, WindowPresetKeys.AppSettings,
			WindowPresetKeys.PipWindow, WindowPresetKeys.StatusDialogViewMinimal, WindowPresetKeys.SearchOdooViewMinimal,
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
	public void WorkspaceLayoutSettings_GraphTogglesAndStatusSplits_ClampAndRoundTrip()
	{
		WorkspaceLayoutSettings defaults = new();
		Assert.True( defaults.ShowGraphFoldersPane );
		Assert.True( defaults.ShowGraphFilesPane );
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
		config.WorkspaceLayout.ShowGraphFoldersPane = false;
		config.WorkspaceLayout.ShowGraphFilesPane = false;
		config.WorkspaceLayout.StatusTopSplitRatio = 0.72;
		config.WorkspaceLayout.StatusLeftSplitRatio = 0.38;

		AppUiConfig parsed = RoundTrip( config );
		Assert.False( parsed.WorkspaceLayout.ShowGraphFoldersPane );
		Assert.False( parsed.WorkspaceLayout.ShowGraphFilesPane );
		Assert.Equal( 0.72, parsed.WorkspaceLayout.StatusTopSplitRatio, 3 );
		Assert.Equal( 0.38, parsed.WorkspaceLayout.StatusLeftSplitRatio, 3 );
	}

	[Fact]
	public void AccessibilitySettings_TextSizesScaleRowsAndText_MediumIsTheNormalSize()
	{
		AccessibilitySettings a = new();
		Assert.Equal( UiFontFamily.Inter, a.FontFamily );
		Assert.Equal( 36.0, a.RowHeight( 36 ) );
		Assert.Equal( 32.0, a.EffectiveTreeHeight() );
		Assert.Equal( 1.0, a.TextScale );
		Assert.Equal( 0.0, a.ListFontDelta );

		a.ComfortableRowSpacing = true;
		Assert.Equal( 36 + AccessibilitySettings.ComfortableRowExtra, a.RowHeight( 36 ) );

		double prevRow = 0, prevTree = 0, prevFont = 0, prevChrome = 0, prevPad = 0;
		foreach( TextSize size in new[] { TextSize.ExtraSmall, TextSize.Small, TextSize.Medium, TextSize.Large, TextSize.ExtraLarge } )
		{
			a.ApplyPreset( size );
			Assert.True( a.RowHeight( 36 ) > prevRow, $"{size} rows should be taller than previous" );
			Assert.True( a.EffectiveTreeHeight() > prevTree, $"{size} tree rows should be taller than previous" );
			Assert.True( a.EffectiveListFontSize > prevFont, $"{size} list font should be larger than previous" );
			Assert.True( a.EffectiveChromeFontSize > prevChrome, $"{size} chrome font should be larger than previous" );
			Assert.True( a.EffectiveCellPadX > prevPad, $"{size} cell padding should be wider than previous" );
			prevRow = a.RowHeight( 36 );
			prevTree = a.EffectiveTreeHeight();
			prevFont = a.EffectiveListFontSize;
			prevChrome = a.EffectiveChromeFontSize;
			prevPad = a.EffectiveCellPadX;
		}

		// ExtraSmall and ExtraLarge sit on the exact ends of the size/spacing constraints
		TypographyPreset xs = AccessibilitySettings.PresetFor( TextSize.ExtraSmall );
		TypographyPreset xl = AccessibilitySettings.PresetFor( TextSize.ExtraLarge );
		Assert.Equal( ( AccessibilitySettings.MinListFont, AccessibilitySettings.MinChromeFont, AccessibilitySettings.MinRowHeight, AccessibilitySettings.MinTreeRowHeight, AccessibilitySettings.MinCellPadX ),
			( xs.ListFont, xs.ChromeFont, xs.RowHeight, xs.TreeRowHeight, xs.CellPadX ) );
		Assert.Equal( ( AccessibilitySettings.MaxListFont, AccessibilitySettings.MaxChromeFont, AccessibilitySettings.MaxRowHeight, AccessibilitySettings.MaxTreeRowHeight, AccessibilitySettings.MaxCellPadX ),
			( xl.ListFont, xl.ChromeFont, xl.RowHeight, xl.TreeRowHeight, xl.CellPadX ) );

		Assert.True( AccessibilitySettings.TextScaleFor( TextSize.ExtraLarge ) > AccessibilitySettings.TextScaleFor( TextSize.Large ) );
		Assert.True( AccessibilitySettings.ListFontDeltaFor( TextSize.Small ) < 0 );
		Assert.True( AccessibilitySettings.ListFontDeltaFor( TextSize.ExtraSmall ) < AccessibilitySettings.ListFontDeltaFor( TextSize.Small ) );

		a.TextSize = (TextSize)99;
		Assert.Equal( TextSize.Medium, a.TextSize );
		a.FontFamily = (UiFontFamily)99;
		Assert.Equal( UiFontFamily.Inter, a.FontFamily );
	}

	[Fact]
	public void AccessibilitySettings_FontAndSliderOverrides_ClampRoundTripAndResetOnPreset()
	{
		AppUiConfig cfg = new();
		AccessibilitySettings a = cfg.Accessibility;
		a.FontFamily = UiFontFamily.IbmPlexSans;
		a.ListFontSize = 100;
		a.ChromeFontSize = 1;
		a.RowHeightOverride = 22;
		a.TreeRowHeight = 20;
		a.CellPadX = 99;
		a.Tracking = -0.5;

		Assert.Equal( AccessibilitySettings.MaxListFont, a.EffectiveListFontSize );
		Assert.Equal( AccessibilitySettings.MinChromeFont, a.EffectiveChromeFontSize );
		Assert.Equal( 22, a.EffectiveRowHeight );
		Assert.Equal( 20, a.EffectiveTreeRowHeight );
		Assert.Equal( AccessibilitySettings.MaxCellPadX, a.EffectiveCellPadX );
		Assert.Equal( AccessibilitySettings.MinTracking, a.EffectiveTracking );
		Assert.Equal( -20, a.CharacterSpacing );
		Assert.True( a.HasCustomOverrides );

		AccessibilitySettings parsed = RoundTrip( cfg ).Accessibility;
		Assert.Equal( UiFontFamily.IbmPlexSans, parsed.FontFamily );
		Assert.Equal( AccessibilitySettings.MaxListFont, parsed.EffectiveListFontSize );
		Assert.Equal( AccessibilitySettings.MinChromeFont, parsed.EffectiveChromeFontSize );
		Assert.Equal( 22, parsed.EffectiveRowHeight );
		Assert.Equal( 20, parsed.EffectiveTreeRowHeight );
		Assert.Equal( AccessibilitySettings.MaxCellPadX, parsed.EffectiveCellPadX );
		Assert.Equal( AccessibilitySettings.MinTracking, parsed.EffectiveTracking );

		parsed.ApplyPreset( TextSize.Small );
		Assert.False( parsed.HasCustomOverrides );
		Assert.Equal( 11.0, parsed.EffectiveListFontSize );
		Assert.Equal( 24, parsed.EffectiveRowHeight );
	}
}
