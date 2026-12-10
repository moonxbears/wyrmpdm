using System;

using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Navigation;
using HackPDM.Shell;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Odoo endpoint, database, user, and keychain password configuration view.</summary>
public sealed partial class OdooSettingsView : Page
{
	public const string PasswordShortcutContainerId = "config.odoo.passwordInput";

	private readonly IShortcutReader _shortcuts;
	private readonly ICommandDispatcher _commands;
	private readonly UiSubscriptionScope _lifecycleScope = new();

	public OdooSettingsViewModel ViewModel { get; }

	public OdooSettingsView(
		OdooSettingsViewModel viewModel,
		IShortcutReader shortcuts,
		ICommandDispatcher commands )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		ArgumentNullException.ThrowIfNull( shortcuts );
		ArgumentNullException.ThrowIfNull( commands );

		this.ViewModel = viewModel;
		this._shortcuts = shortcuts;
		this._commands = commands;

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
		this._lifecycleScope.Add( ShortcutRouter.Attach(
			this.TxtOdooPass,
			this._shortcuts,
			this._commands,
			() => new ShortcutContext(
				NavPageId.Configuration,
				PasswordShortcutContainerId,
				ActiveDialogId: null,
				IsUiLocked: this.ViewModel.IsOperationLocked,
				CommandParameter: this.ViewModel ) ) );
		_ = this.ViewModel.LoadCredentialsAsync();
	}

	private void OnUnloaded()
	{
		this._lifecycleScope.Clear();
		this.ViewModel.CancelPendingLoads();
	}
}