using HackPDM.Presentation.Configuration;

namespace HackPDM.Presentation.Windowing;

public enum WindowLockPolicy
{
	PartialMainShell,
	Exempt,
	LockEntireWindow,
}

public enum ShellShortcutKind
{
	None,
	ToggleStatus,
	GoBack,
	ToggleSearch,
	NavigatePage,
}

/// <summary>Pure WinUI-free policy rules governing which UI surfaces and shortcuts remain interactive during an operation lock.</summary>
public static class UiLockRules
{
	public static WindowLockPolicy ClassifyWindow(
		string? presetKey,
		string? windowTypeName,
		string? contentPageTypeName )
	{
		if( string.Equals( windowTypeName, "MainWindow", StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.MainWindow, StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "HomeView", StringComparison.Ordinal ) )
		{
			return WindowLockPolicy.PartialMainShell;
		}

		if( IsExemptPreset( presetKey ) || IsExemptPage( contentPageTypeName ) )
			return WindowLockPolicy.Exempt;

		return WindowLockPolicy.LockEntireWindow;
	}

	public static bool IsNavRailItemEnabled( bool isUiLocked, bool isStatusItem, bool baseEnabled = true )
		=> isStatusItem ? baseEnabled : !isUiLocked && baseEnabled;

	public static bool IsShortcutAllowed( ShellShortcutKind shortcut, bool isUiLocked ) => shortcut switch
	{
		ShellShortcutKind.None or ShellShortcutKind.ToggleStatus => true,
		_ => !isUiLocked,
	};

	public static string FormatLockTooltip( string? activeOperation )
	{
		string active = string.IsNullOrWhiteSpace( activeOperation ) ? "An operation" : activeOperation.Trim();
		return $"{active} is in progress. Use the Status Dialog to monitor or cancel.";
	}

	private static bool IsExemptPreset( string? presetKey )
		=> string.Equals( presetKey, WindowPresetKeys.StatusDialogView, StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.StatusDialogViewMinimal, StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.MessageBox, StringComparison.Ordinal );

	private static bool IsExemptPage( string? contentPageTypeName )
		=> string.Equals( contentPageTypeName, "StatusDialogView", StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "MessageBox", StringComparison.Ordinal );
}
