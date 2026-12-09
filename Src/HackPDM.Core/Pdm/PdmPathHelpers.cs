using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

internal static class PdmPathHelpers
{
	public static string[] DirectorySegments( HackFile hack )
		=> PwaPaths.LocalSegments( hack.FullPath is { Length: > 0 } full ? Path.GetDirectoryName( full ) : hack.DirectoryName ) ?? [];

	public static string ServerWindowsName( HackFile hack )
		=> PwaPaths.ToServerName( [ .. DirectorySegments( hack ), hack.Name ?? "" ] );
}
