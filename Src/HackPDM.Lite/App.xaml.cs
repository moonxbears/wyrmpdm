using HackPDM.Lite;
using HackPDM.UI.Kernel.Hosting;

namespace HackPDM;

public sealed partial class HackApp
{
	partial void ConfigureEditionModules( HackAppHostBuilder builder )
		=> builder.AddModule( new LiteDefaultModule() );
}
