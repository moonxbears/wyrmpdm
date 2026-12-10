using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Pipelines;

namespace HackPDM.Presentation.Windowing;

public enum WindowLockPolicy
{
	PartialMainShell,
	Exempt,
	LockEntireWindow,
}

/// <summary>
/// Pure WinUI-free policy rules governing which UI surfaces, windows, and shortcuts remain interactive during an operation lock.
/// Consumes <see cref="IWindowLockPolicyContributor"/> extensions instead of hardcoded exempt names.
/// </summary>
public static class UiLockRules
{
	private static readonly DefaultKernelWindowLockPolicyContributor s_defaultContributor = new();

	public static WindowLockPolicy ClassifyWindow(
		string? presetKey,
		string? windowTypeName,
		string? contentPageTypeName,
		IEnumerable<IWindowLockPolicyContributor>? contributors = null )
	{
		if( contributors is not null ) {
			foreach( IWindowLockPolicyContributor contributor in contributors.OrderBy( static c => c.Priority ) ) {
				if( contributor.ClassifyWindow( presetKey, windowTypeName, contentPageTypeName ) is { } custom ) {
					return custom;
				}
			}
		}

		return s_defaultContributor.ClassifyWindow( presetKey, windowTypeName, contentPageTypeName )
			?? WindowLockPolicy.LockEntireWindow;
	}

	public static bool IsNavRailItemEnabled( bool isUiLocked, bool isStatusItem, bool baseEnabled = true )
	{
		return isStatusItem ? baseEnabled : !isUiLocked && baseEnabled;
	}

	public static bool IsShortcutAllowed( ShortcutDescriptor shortcut, bool isUiLocked )
	{
		ArgumentNullException.ThrowIfNull( shortcut );
		return IsCommandAllowedWhileLocked( shortcut.AllowWhileUiLocked, isUiLocked );
	}

	public static bool IsCommandAllowedWhileLocked( bool allowWhileUiLocked, bool isUiLocked )
	{
		return !isUiLocked || allowWhileUiLocked;
	}

	public static string FormatLockTooltip( string? activeOperation )
	{
		string active = string.IsNullOrWhiteSpace( activeOperation ) ? "An operation" : activeOperation.Trim();
		return $"{active} is in progress. Use the Status Dialog to monitor or cancel.";
	}
}