using HackPDM.Core.Contracts;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace HackPDM.Shell;

public sealed partial class NotLoggedInView : Page
{
	private const string DefaultTitle = "Not Logged In";
	private const string DefaultMessage =
		"Configure your Odoo server and local folder settings, then sign in through Profile Manager.";
	private const string VersionMismatchTitle = "Client Update Required";
	private const string DefaultVersionMismatchMessage =
		"Your HackPDM client version is not compatible with the server. Open Settings to check for updates.";

	public NotLoggedInView()
	{
		InitializeComponent();
		Loaded += ( _, _ ) => RefreshMessage();
	}

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		RefreshMessage();
	}

	internal void RefreshMessage()
	{
		IPdmSessionContext session = HackAppHost.Services.Pdm.Session;
		string? custom = session.Current.VersionMismatchMessage;
		bool mismatch = custom is not null;
		TitleText.Text = mismatch ? VersionMismatchTitle : DefaultTitle;
		MessageText.Text = !mismatch
			? DefaultMessage
			: string.IsNullOrWhiteSpace( custom ) ? DefaultVersionMismatchMessage : custom;
	}

	private void OpenProfile_Click( object sender, RoutedEventArgs e )
		=> HackAppHost.Services.GetRequired<INavigationService>().NavigateTo( NavPageId.ProfileManager );

	private void OpenConfig_Click( object sender, RoutedEventArgs e )
		=> HackAppHost.Services.GetRequired<INavigationService>().NavigateTo( NavPageId.Configuration );
}
