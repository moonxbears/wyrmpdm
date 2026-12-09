using HackPDM.Core.Primitives;
using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Navigation;

/// <summary>Open, strongly-typed page identifier replacing the closed NavigatePageMenu enum in Core.</summary>
public readonly record struct NavPageId( string Value )
{
	public static readonly NavPageId FileManager = new( "FileManager" );
	public static readonly NavPageId ProfileManager = new( "ProfileManager" );
	public static readonly NavPageId Configuration = new( "Configuration" );
	public static readonly NavPageId Settings = new( "Settings" );

	public override string ToString() => Value ?? string.Empty;
}

public sealed record NavIconColors(
	ArgbColor DarkUnselected,
	ArgbColor DarkSelected,
	ArgbColor LightUnselected,
	ArgbColor LightSelected );

public sealed record NavPageContribution(
	string ContributionId,
	NavPageId PageId,
	Type PageType,
	string WindowPresetKey,
	int Order,
	string RailAutomationName,
	string Glyph,
	string Label,
	string Tooltip,
	NavIconColors Colors,
	bool RequiresActiveSession = false,
	bool AllowOnVersionMismatch = false,
	bool PinToBottom = false ) : IUiSlotContribution;
