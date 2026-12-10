using System;

using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Status log diagnostics, log verbosity, and retention configuration view.</summary>
public sealed partial class StatusSettingsView : Page
{
	public StatusSettingsViewModel ViewModel { get; }

	public StatusSettingsView( StatusSettingsViewModel viewModel )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		this.ViewModel = viewModel;

		this.InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, this.ViewModel, disposeOnUnload: true );
	}
}