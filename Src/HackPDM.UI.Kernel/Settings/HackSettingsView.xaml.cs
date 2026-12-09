using HackPDM.Infrastructure;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

public sealed partial class HackSettingsView : Page
{
	public HackSettingsViewModel ViewModel { get; } = KernelModule.CreateHackSettings( HackAppHost.Services );

	public HackSettingsView()
	{
		InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, ViewModel );
	}
}
