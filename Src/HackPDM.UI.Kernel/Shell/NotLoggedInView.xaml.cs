using System;

using HackPDM.Core.Application;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace HackPDM.Shell;

/// <summary>Session and version-mismatch gate supporting <see cref="UiSlotKeys.ShellSessionGate"/> override and <see cref="UiSlotKeys.ShellSessionGateActions"/>.</summary>
public sealed partial class NotLoggedInView : Page
{
	private const string DefaultTitle = "Not Logged In";
	private const string DefaultMessage =
		"Configure your Odoo server and local folder settings, then sign in through Profile Manager.";
	private const string VersionMismatchTitle = "Client Update Required";
	private const string DefaultVersionMismatchMessage =
		"Your HackPDM client version is not compatible with the server. Open Settings to check for updates.";

	private readonly IEditionServiceProvider _services;
	private readonly IPdmSessionContext _session;
	private readonly IUiComponentRegistry? _components;
	private readonly UiSubscriptionScope _scope = new();
	private SlotToolbarHost<IEditionServiceProvider>? _actionsHost;

	public NotLoggedInView( IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( services );
		this._services = services;
		this._session = services.Pdm.Session;
		this._components = services.GetOptional<IUiComponentRegistry>();
		this.InitializeComponent();
		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
	}

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		this.RefreshMessage();
	}

	internal void RefreshMessage()
	{
		string? custom = this._session.Current.VersionMismatchMessage;
		bool mismatch = custom is not null;
		this.TitleText.Text = mismatch ? VersionMismatchTitle : DefaultTitle;
		this.MessageText.Text = !mismatch
			? DefaultMessage
			: string.IsNullOrWhiteSpace( custom ) ? DefaultVersionMismatchMessage : custom;
		this._actionsHost?.RefreshState();
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this._scope.Clear();
		this.ApplySessionGateContent();
		this.RefreshMessage();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this._scope.Clear();
		this._actionsHost = null;
		this.SessionGateRoot.Children.Clear();
		DetachFromVisualParent( this.DefaultGateContent );
	}

	private void ApplySessionGateContent()
	{
		this.SessionGateRoot.Children.Clear();
		DetachFromVisualParent( this.DefaultGateContent );
		if( this._components is not null
			&& this._components.TryCreateElement( UiSlotKeys.ShellSessionGate, this._services, out UIElement? customGate )
			&& customGate is not null ) {
			this.SessionGateRoot.Children.Add( this._components.ApplyDecorators( UiSlotKeys.ShellSessionGate, customGate, this._services ) );
			return;
		}

		UIElement decorated = this._components is not null
			? this._components.ApplyDecorators( UiSlotKeys.ShellSessionGate, this.DefaultGateContent, this._services )
			: this.DefaultGateContent;
		this.SessionGateRoot.Children.Add( decorated );

		Style? buttonStyle = Application.Current?.Resources.TryGetValue( "OutlinedButtonStyle", out object? val ) == true
			? val as Style
			: null;
		this._actionsHost = SlotToolbarHost.Attach(
			this.SessionGateActionsPanel,
			UiSlotKeys.ShellSessionGateActions,
			() => this._services,
			this._services,
			new SlotToolbarOptions( ButtonStyle: buttonStyle ) );
		this._scope.Add( this._actionsHost );
	}

	private static void DetachFromVisualParent( UIElement element )
	{
		DependencyObject? parent = VisualTreeHelper.GetParent( element );
		switch( parent ) {
			case Panel panel:
			panel.Children.Remove( element );
			break;
			case Border border when ReferenceEquals( border.Child, element ):
			border.Child = null;
			break;
			case ContentControl contentControl when ReferenceEquals( contentControl.Content, element ):
			contentControl.Content = null;
			break;
			case ContentPresenter contentPresenter when ReferenceEquals( contentPresenter.Content, element ):
			contentPresenter.Content = null;
			break;
		}
	}
}