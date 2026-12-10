using HackPDM.Presentation.Commands;

namespace HackPDM.Tests.Client;

public sealed class UiLockRulesTests
{
	[Theory]
	[InlineData( WindowPresetKeys.MainWindow, "MainWindow", "HomeView" )]
	[InlineData( WindowPresetKeys.HackFileManager, "MainWindow", "HomeView" )]
	[InlineData( null, "Window", "HomeView" )]
	public void ClassifyWindow_MainShellUsesPartialLock( string? presetKey, string? windowType, string? contentType )
	{
		Assert.Equal( WindowLockPolicy.PartialMainShell, UiLockRules.ClassifyWindow( presetKey, windowType, contentType ) );
	}

	[Theory]
	[InlineData( WindowPresetKeys.StatusDialogView, "Window", "StatusDialogView" )]
	[InlineData( WindowPresetKeys.StatusDialogViewMinimal, "Window", "StatusDialogView" )]
	[InlineData( WindowPresetKeys.StatusDialogView, "Window", null )]
	[InlineData( null, "Window", "StatusDialogView" )]
	[InlineData( WindowPresetKeys.MessageBox, "Window", "MessageBox" )]
	[InlineData( WindowPresetKeys.MessageBox, "Window", null )]
	[InlineData( null, "Window", "MessageBox" )]
	public void ClassifyWindow_StatusDialogAndMessageBoxAreExempt( string? presetKey, string? windowType, string? contentType )
	{
		Assert.Equal( WindowLockPolicy.Exempt, UiLockRules.ClassifyWindow( presetKey, windowType, contentType ) );
	}

	[Theory]
	[InlineData( WindowPresetKeys.SearchOdooView, "Window", "SearchOdooView" )]
	[InlineData( WindowPresetKeys.SearchOdooViewMinimal, "Window", "SearchOdooView" )]
	[InlineData( "CustomToolView", "Window", "CustomToolView" )]
	[InlineData( WindowPresetKeys.AppSettings, "Window", "ApplicationSettingsView" )]
	[InlineData( "SecondaryWindow", "SecondaryWindow", "Grid" )]
	[InlineData( "TemplateWindow", "Window", null )]
	public void ClassifyWindow_OtherSecondaryWindowsAreLockedEntirely( string? presetKey, string? windowType, string? contentType )
	{
		Assert.Equal( WindowLockPolicy.LockEntireWindow, UiLockRules.ClassifyWindow( presetKey, windowType, contentType ) );
	}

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
	public void Shortcuts_OnlyAllowWhileUiLockedShortcutsPermittedWhenLocked()
	{
		ShortcutDescriptor toggleStatus = new(
			"kernel.shortcut.shell.toggleStatus",
			new KeyChord( "S", KeyModifiers.Alt ),
			ShortcutScope.Global,
			"kernel.cmd.shell.toggleStatus",
			AllowWhileUiLocked: true );
		ShortcutDescriptor goBack = new(
			"kernel.shortcut.shell.goBack",
			new KeyChord( "Left", KeyModifiers.Alt ),
			ShortcutScope.Global,
			"kernel.cmd.shell.goBack",
			AllowWhileUiLocked: false );
		ShortcutDescriptor toggleSearch = new(
			"kernel.shortcut.shell.toggleSearch",
			new KeyChord( "F", KeyModifiers.Control ),
			ShortcutScope.Global,
			"kernel.cmd.shell.toggleSearch",
			AllowWhileUiLocked: false );

		Assert.True( UiLockRules.IsShortcutAllowed( toggleStatus, isUiLocked: true ) );
		Assert.False( UiLockRules.IsShortcutAllowed( goBack, isUiLocked: true ) );
		Assert.False( UiLockRules.IsShortcutAllowed( toggleSearch, isUiLocked: true ) );

		ShortcutDescriptor[] all = [ toggleStatus, goBack, toggleSearch ];
		for( int i = 0; i < all.Length; i++ ) {
			Assert.True( UiLockRules.IsShortcutAllowed( all[ i ], isUiLocked: false ) );
		}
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