using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Dialogs;
using HackPDM.UI.Contracts;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HackPDM.Dialogs;

/// <summary>
/// Kernel modal message, confirmation, and custom modal window host implementing both
/// <see cref="IDialogService"/> and <see cref="IModalHostService"/> on top of <see cref="IWindowFactory"/>.
/// </summary>
public sealed class DialogService : IDialogService, IModalHostService
{
	private readonly IWindowFactory _windowFactory;
	private readonly IShortcutReader? _shortcuts;
	private readonly ICommandDispatcher? _commands;

	public DialogService(
		IWindowFactory windowFactory,
		IShortcutReader? shortcuts = null,
		ICommandDispatcher? commands = null )
	{
		ArgumentNullException.ThrowIfNull( windowFactory );
		this._windowFactory = windowFactory;
		this._shortcuts = shortcuts;
		this._commands = commands;
	}

	public Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		return MessageBox.ShowAsync(
			message,
			caption,
			buttons,
			icon,
			this._windowFactory,
			this._shortcuts,
			this._commands );
	}

	public async Task<bool> ConfirmAsync(
		string message,
		string caption,
		MessageBoxIcon icon = MessageBoxIcon.Question )
	{
		DialogResult result = await this.ShowMessageAsync(
			message,
			caption,
			MessageBoxButtons.YesNoCancel,
			icon );
		return DialogRules.IsConfirmResultApproved( result );
	}

	public async Task<ConfirmWithOptionResult> ConfirmWithOptionAsync(
		string message,
		string caption,
		string optionLabel,
		bool defaultOptionChecked = false,
		MessageBoxIcon icon = MessageBoxIcon.Question )
	{
		(DialogResult result, bool optionChecked) = await MessageBox.ShowWithOptionAsync(
			message,
			caption,
			MessageBoxButtons.YesNoCancel,
			icon,
			optionLabel,
			defaultOptionChecked,
			this._windowFactory,
			this._shortcuts,
			this._commands );
		bool confirmed = DialogRules.IsConfirmResultApproved( result );
		return new ConfirmWithOptionResult( confirmed, confirmed && optionChecked );
	}

	public async Task<TResult?> ShowModalAsync<TResult>(
		UIElement content,
		ModalDialogOptions options,
		Func<Action<TResult?>, IDisposable>? bindCompletion = null,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( content );
		ArgumentNullException.ThrowIfNull( options );

		if( ct.IsCancellationRequested ) {
			return default;
		}

		TaskCompletionSource<TResult?> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );

		await UiDispatcher.Current.RunAsync( () =>
			this.OpenCustomModalWindow( content, options, bindCompletion, tcs, ct ) );

		return await tcs.Task.ConfigureAwait( false );
	}

	public async Task<bool> ShowModalAsync(
		UIElement content,
		ModalDialogOptions options,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( content );
		ArgumentNullException.ThrowIfNull( options );

		bool? result = await this.ShowModalAsync<bool?>(
			content,
			options,
			bindCompletion: null,
			ct ).ConfigureAwait( false );
		return result ?? !ct.IsCancellationRequested;
	}

	private void OpenCustomModalWindow<TResult>(
		UIElement content,
		ModalDialogOptions options,
		Func<Action<TResult?>, IDisposable>? bindCompletion,
		TaskCompletionSource<TResult?> tcs,
		CancellationToken ct )
	{
		string presetKey = string.IsNullOrWhiteSpace( options.PresetKey )
			? WindowPresetKeys.MessageBox
			: options.PresetKey;

		Window window = this._windowFactory.CreateWindow( new WindowCreationOptions(
			PresetKey: presetKey,
			Activate: false,
			WithFrame: false,
			PersistBounds: false,
			TitleOverride: options.Title ) );

		IDisposable? completionBinding = null;
		CancellationTokenRegistration ctRegistration = default;
		bool completedExplicitly = false;
		AppWindow? appWindow = window.AppWindow;
		Windows.Foundation.TypedEventHandler<AppWindow, AppWindowClosingEventArgs>? onClosing = null;

		try {
			if( appWindow?.Presenter is OverlappedPresenter presenter ) {
				try {
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
				} catch {
				}
			}

			int width = Math.Max( 360, (int)Math.Ceiling( options.MinWidth ) );
			int height = Math.Max( 180, (int)Math.Ceiling( options.MinHeight ) );
			WindowHelper.ResizeWindow( window, width, height );
			window.Content = content;

			if( !options.AllowClose && appWindow is not null ) {
				onClosing = ( _, args ) => {
					if( !completedExplicitly ) {
						args.Cancel = true;
					}
				};
				appWindow.Closing += onClosing;
			}

			Action<TResult?> complete = value =>
			{
				completedExplicitly = true;
				tcs.TrySetResult( value );
				UiDispatcher.RunOrPost( () =>
				{
					try {
						window.Close();
					} catch {
					}
				} );
			};

			if( bindCompletion is not null ) {
				completionBinding = bindCompletion( complete );
			}

			if( ct.CanBeCanceled ) {
				ctRegistration = ct.Register( () => {
					completedExplicitly = true;
					tcs.TrySetResult( default );
					UiDispatcher.RunOrPost( () => {
						try {
							window.Close();
						} catch {
						}
					} );
				} );
			}

			Windows.Foundation.TypedEventHandler<object, WindowEventArgs>? onClosed = null;
			onClosed = ( _, _ ) => {
				window.Closed -= onClosed;
				if( appWindow is not null && onClosing is not null ) {
					try {
						appWindow.Closing -= onClosing;
					} catch {
					}
				}
				ctRegistration.Dispose();
				completionBinding?.Dispose();
				tcs.TrySetResult( default );
			};
			window.Closed += onClosed;

			window.Activate();
			WindowHelper.FinishActivation( window, WindowHelper.Preset( presetKey ) with {
				Title = window.Title,
				Width = width,
				Height = height,
				IsMaximized = false,
			} );
		} catch {
			ctRegistration.Dispose();
			completionBinding?.Dispose();
			try {
				window.Close();
			} catch {
			}
			throw;
		}
	}
}