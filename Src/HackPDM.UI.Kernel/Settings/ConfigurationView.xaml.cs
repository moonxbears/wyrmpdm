using System;

using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Reactive configuration page rendering <see cref="SettingsCardContribution"/> cards from <see cref="UiSlotKeys.ConfigSections"/>.</summary>
public sealed partial class ConfigurationView : Page
{
	private readonly IEditionServiceProvider _services;
	private readonly UiSubscriptionScope _lifecycleScope = new();

	public ConfigurationView( IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( services );

		this._services = services;

		this.InitializeComponent();
		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleScope.Clear();
		SettingsCardHost host = SettingsCardHost.Attach(
			this.ConfigSectionsPanel,
			UiSlotKeys.ConfigSections,
			this._services );
		this._lifecycleScope.Add( host );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleScope.Clear();
	}
}