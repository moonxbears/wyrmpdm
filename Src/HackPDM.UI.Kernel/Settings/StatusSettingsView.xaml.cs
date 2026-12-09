using HackPDM.Infrastructure;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

public sealed partial class StatusSettingsView : Page
{
	public StatusSettingsViewModel ViewModel { get; } = KernelModule.CreateStatusSettings( HackAppHost.Services );

	public StatusSettingsView()
	{
		InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, ViewModel, disposeOnUnload: true );
	}
}
