using System;

using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Local vault and temporary workspace folder configuration view.</summary>
public sealed partial class HackSettingsView : Page
{
	public HackSettingsViewModel ViewModel { get; }

	public HackSettingsView( HackSettingsViewModel viewModel )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		this.ViewModel = viewModel;

		this.InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, this.ViewModel, disposeOnUnload: true );
	}
}