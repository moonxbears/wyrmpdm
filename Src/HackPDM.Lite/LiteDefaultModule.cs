using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Primitives;
using HackPDM.Lite.Defaults;
using HackPDM.Lite.Features;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

namespace HackPDM.Lite;

/// <summary>
/// Registers HackPDM Lite defaults: OS Light/Dark theme controller, system typography controller,
/// Lite Appearance settings section, and opt-in smoke-test bootstrap.
/// </summary>
public sealed class LiteDefaultModule : IFeatureModule
{
	public const string ModuleId = "lite.defaults";

	private static readonly PluginManifest s_manifest = new(
		Id: ModuleId,
		DisplayName: "HackPDM Lite Defaults",
		Version: new Version( 1, 0, 0 ),
		TargetApiVersion: new Version( 1, 0, 0 ),
		Capabilities: PluginCapability.UiSlots | PluginCapability.UiCustomComponents | PluginCapability.ThemeAndResources,
		Dependencies: [ new PluginDependency( KernelModule.ModuleId ) ],
		FallbackOrder: 100,
		IsBuiltIn: true );

	public PluginManifest Manifest => s_manifest;

	public void Configure( IEditionServices services )
	{
		ArgumentNullException.ThrowIfNull( services );

		services.Ui.Set<IThemeController>( static sp => new SystemThemeController( sp.GetRequired<IUiConfigStore>() ) );
		services.Ui.Set<ITypographyController>( static sp => new SystemTypographyController( sp.GetRequired<IUiConfigStore>() ) );

		services.Slots.Add( UiSlotKeys.SettingsSections, new SettingsSectionContribution(
			ContributionId: "lite.settings.appearance",
			SectionKey: "Appearance",
			Header: "Appearance",
			Glyph: "\uE790",
			DarkTint: ArgbColor.FromPacked( 0xFF_B59EE8 ),
			LightTint: ArgbColor.FromPacked( 0xFF_674DA6 ),
			PageType: typeof( LiteDisplaySettingsView ),
			Anchor: SlotAnchor.InGroup( "general", 10 ) ) );

#if SMOKE_TESTS
		services.Ui.Set<ISmokeTestBootstrap>( static _ => new HackPDM.SmokeTests.Core.CoreSmokeBootstrap() );
#endif
	}

	public Task StartAsync( IEditionServiceProvider services, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		IPageActivator pages = services.GetRequired<IPageActivator>();
		pages.RegisterPage(
			static sp => new LiteDisplaySettingsView(
				sp.GetOptional<IThemeController>(),
				sp.GetOptional<ITypographyController>() as SystemTypographyController,
				sp.GetRequired<IUiConfigStore>() ),
			allowReplace: true );
		return Task.CompletedTask;
	}

	public Task OnShellReadyAsync( IEditionServiceProvider services, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( services );
		if( services.GetOptional<ISmokeTestBootstrap>() is { IsEnabled: true } smoke ) {
			smoke.Start();
		}
		return Task.CompletedTask;
	}
}