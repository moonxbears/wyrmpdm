#if !WINDOWS
using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.UI.Kernel.Hosting;

using Uno.UI.Hosting;

namespace HackPDM;

public sealed class Program
{
	[STAThread]
	public static async Task Main( string[] args )
	{
		try {
			ConfigureX11Renderer();
			UnoPlatformHostBuilder.Create()
				.App( static () => new HackApp() )
				.UseX11()
				.UseLinuxFrameBuffer()
				.UseMacOS()
				.UseWin32()
				.Build()
				.Run();
		} catch( Exception ex ) {
			try {
				HackLogger.Critical( "App", $"Unhandled exception in desktop host: {ex.Message}", ex );
				HackLogger.WriteCrashDump( "Program.Main", ex, ClientUpdate.CurrentText );
			} catch( Exception dumpEx ) {
				Console.Error.WriteLine( $"Failed to write crash dump: {dumpEx}" );
			}
			HackAppHost.ShutdownOnCrash();
			Environment.Exit( 1 );
		} finally {
			if( HackAppHost.IsBuilt ) {
				try {
					await HackAppHost.ShutdownAsync( CancellationToken.None ).WaitAsync( TimeSpan.FromSeconds( 4 ) ).ConfigureAwait( false );
				} catch( Exception ex ) {
					HackLogger.Warn( "App", $"Desktop host shutdown encountered an error: {ex.Message}", ex );
				}
			}
		}
	}

	/// <summary>
	/// Selects the X11 renderer (default software to avoid GLXBadContext and Uno Vulkan resize crashes).
	/// Overridable via HACKPDM_X11_RENDERER=software|opengl|vulkan or legacy HACKPDM_X11_OPENGL=1.
	/// </summary>
	private static void ConfigureX11Renderer()
	{
		string renderer = Environment.GetEnvironmentVariable( "HACKPDM_X11_RENDERER" )?.Trim().ToLowerInvariant()
			?? ( Environment.GetEnvironmentVariable( "HACKPDM_X11_OPENGL" ) == "1" ? "opengl" : "software" );
		Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnX11 = renderer == "opengl";
		Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnX11 = renderer == "vulkan";
	}
}
#endif