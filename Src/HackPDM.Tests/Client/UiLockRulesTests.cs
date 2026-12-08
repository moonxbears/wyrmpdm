using HackPDM.Windowing;

namespace HackPDM.Tests.Client;

public sealed class UiLockRulesTests
{
	[Theory]
	[InlineData( WindowPresetKeys.MainWindow, "MainWindow", "HomeView" )]
	[InlineData( WindowPresetKeys.HackFileManager, "MainWindow", "HomeView" )]
	[InlineData( null, "Window", "HomeView" )]
	public void ClassifyWindow_MainShellUsesPartialLock( string? presetKey, string? windowType, string? contentType )
		=> Assert.Equal( WindowLockPolicy.PartialMainShell, UiLockRules.ClassifyWindow( presetKey, windowType, contentType ) );

	[Theory]
	[InlineData( WindowPresetKeys.StatusDialogView, "Window", "StatusDialogView" )]
	[InlineData( WindowPresetKeys.StatusDialogViewMinimal, "Window", "StatusDialogView" )]
	[InlineData( WindowPresetKeys.StatusDialogView, "Window", null )]
	[InlineData( null, "Window", "StatusDialogView" )]
	[InlineData( WindowPresetKeys.MessageBox, "Window", "MessageBox" )]
	[InlineData( WindowPresetKeys.MessageBox, "Window", null )]
	[InlineData( null, "Window", "MessageBox" )]
	public void ClassifyWindow_StatusDialogAndMessageBoxAreExempt( string? presetKey, string? windowType, string? contentType )
		=> Assert.Equal( WindowLockPolicy.Exempt, UiLockRules.ClassifyWindow( presetKey, windowType, contentType ) );

	[Theory]
	[InlineData( WindowPresetKeys.SearchOdooView, "Window", "SearchOdooView" )]
	[InlineData( WindowPresetKeys.SearchOdooViewMinimal, "Window", "SearchOdooView" )]
	[InlineData( WindowPresetKeys.OdooFileTypeManagerView, "Window", "OdooFileTypeManagerView" )]
	[InlineData( WindowPresetKeys.AppSettings, "Window", "ApplicationSettingsView" )]
	[InlineData( WindowPresetKeys.PipWindow, "PipWindow", "Grid" )]
	[InlineData( "TemplateWindow", "Window", null )]
	public void ClassifyWindow_OtherSecondaryWindowsAreLockedEntirely( string? presetKey, string? windowType, string? contentType )
		=> Assert.Equal( WindowLockPolicy.LockEntireWindow, UiLockRules.ClassifyWindow( presetKey, windowType, contentType ) );

	[Fact]
	public void NavRailItems_OnlyStatusRemainsEnabledWhenLocked()
	{
		Assert.True( UiLockRules.IsNavRailItemEnabled( isUiLocked: true, isStatusItem: true ) );
		Assert.False( UiLockRules.IsNavRailItemEnabled( isUiLocked: true, isStatusItem: true, baseEnabled: false ) );
		Assert.False( UiLockRules.IsNavRailItemEnabled( isUiLocked: true, isStatusItem: false ) );
		Assert.False( UiLockRules.IsNavRailItemEnabled( isUiLocked: true, isStatusItem: false, baseEnabled: true ) );

		Assert.True( UiLockRules.IsNavRailItemEnabled( isUiLocked: false, isStatusItem: false, baseEnabled: true ) );
		Assert.False( UiLockRules.IsNavRailItemEnabled( isUiLocked: false, isStatusItem: false, baseEnabled: false ) );
	}

	[Fact]
	public void Shortcuts_OnlyStatusToggleAllowedWhenLocked()
	{
		Assert.True( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleStatus, isUiLocked: true ) );
		Assert.True( UiLockRules.IsShortcutAllowed( ShellShortcutKind.None, isUiLocked: true ) );
		Assert.False( UiLockRules.IsShortcutAllowed( ShellShortcutKind.GoBack, isUiLocked: true ) );
		Assert.False( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleSearch, isUiLocked: true ) );
		Assert.False( UiLockRules.IsShortcutAllowed( ShellShortcutKind.NavigatePage, isUiLocked: true ) );

		foreach( ShellShortcutKind kind in Enum.GetValues<ShellShortcutKind>() )
			Assert.True( UiLockRules.IsShortcutAllowed( kind, isUiLocked: false ) );
	}

	[Fact]
	public void FormatLockTooltip_IncludesActiveOperationOrSafeFallback()
	{
		Assert.Contains( "Commit", UiLockRules.FormatLockTooltip( "Commit" ) );
		Assert.Contains( "Status Dialog", UiLockRules.FormatLockTooltip( "Commit" ) );
		Assert.StartsWith( "An operation is in progress.", UiLockRules.FormatLockTooltip( "   " ) );
		Assert.StartsWith( "An operation is in progress.", UiLockRules.FormatLockTooltip( null ) );
	}
}
