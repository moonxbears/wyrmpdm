using System;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Displays branded edition identity, server update policy, on-demand update checks, and extensible About sections.</summary>
public sealed partial class AboutUpdatesView : Page
{
	private readonly IEditionServiceProvider _services;
	private readonly UiSubscriptionScope _lifecycleScope = new();

	public AboutUpdatesViewModel ViewModel { get; }

	public AboutUpdatesView( AboutUpdatesViewModel viewModel, IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		ArgumentNullException.ThrowIfNull( services );

		this.ViewModel = viewModel;
		this._services = services;

		this.InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle(
			this,
			this.ViewModel,
			onLoaded: this.OnLoaded,
			onUnloaded: this.OnUnloaded,
			disposeOnUnload: true );
	}

	private void OnLoaded()
	{
		this._lifecycleScope.Clear();
		SettingsCardHost host = SettingsCardHost.Attach(
			this.AboutExtraSectionsPanel,
			UiSlotKeys.SettingsAboutSections,
			this._services );
		this._lifecycleScope.Add( host );
	}

	private void OnUnloaded()
	{
		this._lifecycleScope.Clear();
	}
}