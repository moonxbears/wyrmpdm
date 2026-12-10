using System.Runtime.CompilerServices;

using HackPDM.Core.Primitives;

namespace HackPDM.Core.Configuration;

/// <summary>
/// Wires vault and log callbacks into <see cref="HackPDM.Core.Primitives"/>.
/// The dynamic Odoo server root provider is wired separately in <c>HackPDM.Core.Odoo</c>
/// so <c>Configuration</c> remains acyclic with respect to <c>Odoo</c>.
/// </summary>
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
