using System.Runtime.CompilerServices;

using HackPDM.Core.Primitives;

namespace HackPDM.Core.Configuration;

internal static class CorePrimitivesWiring
{
#pragma warning disable CA2255
	[ModuleInitializer]
	internal static void Initialize()
#pragma warning restore CA2255
	{
		PwaPaths.ConfigureVaultProvider(
			static () => HackDefaults.Instance.PwaPathAbsolute,
			static () => HackDefaults.Instance.PwaPathRelative );
		CoreLogBridge.ConfigureWarn(
			static ( category, message, ex ) => HackLogger.Warn( category, message, ex ) );
	}
}
