using System.Diagnostics;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Services;

/// <summary>Opens files, folders, and URLs with the desktop's default application.</summary>
public static class ShellLauncher
{
	public static bool OpenFile( string path ) => File.Exists( path ) && Launch( path );
	public static bool OpenFolder( string path ) => Directory.Exists( path ) && Launch( path );
	public static bool OpenUrl( string url ) => Launch( url );

	private static bool Launch( string target )
	{
		try
		{
			using Process? _ = OperatingSystem.IsLinux()
				? Process.Start( "xdg-open", target )
				: OperatingSystem.IsMacOS()
					? Process.Start( "open", target )
					: Process.Start( new ProcessStartInfo( target ) { UseShellExecute = true } );
			return true;
		}
		catch( Exception e )
		{
			HackLogger.Warn( nameof( ShellLauncher ), $"Could not open '{target}': {e.Message}", e );
			return false;
		}
	}
}
