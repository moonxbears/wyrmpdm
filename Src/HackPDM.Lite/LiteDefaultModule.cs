using HackPDM.Core.Primitives;
using HackPDM.Lite.Defaults;
using HackPDM.Lite.Features;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;

namespace HackPDM.Lite;

/// <summary>Registers HackPDM Lite defaults: OS theme/typography, native scroll, no-op tree decorator, inline preview, and Lite Appearance settings.</summary>
public sealed class LiteDefaultModule : IFeatureModule
{
	public string Id => "lite.defaults";
	public int Order => 100;

	public void Configure( IEditionServices services )
	{
		services.Ui.Set<IThemeController>( sp => new SystemThemeController( sp.GetRequired<IUiConfigStore>() ) );
		services.Ui.Set<ITypographyController>( sp => new SystemTypographyController( sp.GetRequired<IUiConfigStore>() ) );
		services.Ui.Set<IScrollBehavior>( _ => new LiteScrollBehavior() );
		services.Ui.Set<IFolderTreeDecorator>( _ => new NoOpFolderTreeDecorator() );
		services.Ui.Set<IPreviewHost>( _ => new InlinePreviewHost() );

		services.Slots.Add( UiSlotKeys.SettingsSections, new SettingsSectionContribution(
			"settings.appearance.lite",
			"Appearance",
			"Appearance",
			"\uE790",
			ArgbColor.FromPacked( 0xFF_B59EE8 ),
			ArgbColor.FromPacked( 0xFF_674DA6 ),
			typeof( LiteDisplaySettingsView ),
			Order: 10 ) );

#if SMOKE_TESTS
		services.Ui.Set<ISmokeTestBootstrap>( _ => new HackPDM.SmokeTests.Core.CoreSmokeBootstrap() );
#endif
	}
}
