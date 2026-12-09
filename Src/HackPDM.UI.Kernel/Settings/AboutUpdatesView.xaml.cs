using HackPDM.Infrastructure;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Displays application version, server update policy, and on-demand update checks.</summary>
public sealed partial class AboutUpdatesView : Page
{
	public AboutUpdatesViewModel ViewModel { get; } = KernelModule.CreateAboutUpdates( HackAppHost.Services );

	public AboutUpdatesView()
	{
		InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, ViewModel );
	}
}
