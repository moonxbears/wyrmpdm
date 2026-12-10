using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.UI.Contracts;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Windowing;

/// <summary>
/// Concrete <see cref="IWindowFactory"/> wrapping <see cref="WindowHelper"/>, activating pages via
/// <see cref="IPageActivator"/>, notifying <see cref="IWindowLifecycleHook"/>s, publishing cancellable
/// <see cref="WindowClosingEventPayload"/> events, and detaching theme/typography hooks on window close.
/// </summary>
internal sealed class WindowFactory(
	IPageActivator pageActivator,
	ILifecycleHookRegistry lifecycleHooks,
	IUiEventBus eventBus,
	IEditionServiceProvider services ) : IWindowFactory
{
	public Window CreateWindow( WindowCreationOptions? options = null )
	{
		WindowCreationOptions opts = options ?? new WindowCreationOptions();
		string presetKey = opts.PresetKey ?? "TemplateWindow";
		Window window = WindowHelper.CreateWindow<Window>(
			presetName: presetKey,
			activated: false,
			withFrame: opts.WithFrame,
			persistBounds: opts.PersistBounds );

		if( !string.IsNullOrWhiteSpace( opts.TitleOverride ) ) {
			window.Title = opts.TitleOverride;
		}

		this.WireLifecycleHooks( window, presetKey );
		this.NotifyCreated( presetKey, window );

		if( opts.Activate ) {
			window.Activate();
			WindowHelper.FinishActivation( window, WindowHelper.Preset( presetKey ) );
			this.NotifyActivated( presetKey, window );
		}

		return window;
	}

	public Window CreateWindowForPage( Page page, WindowCreationOptions? options = null )
	{
		ArgumentNullException.ThrowIfNull( page );
		WindowCreationOptions opts = options ?? new WindowCreationOptions();
		string presetKey = opts.PresetKey ?? services.WindowPresets.ResolveKeyForPage( page.GetType() );

		Window window = WindowHelper.CreateWindowForExistingPage(
			page,
			activated: false,
			presetName: presetKey,
			persistBounds: opts.PersistBounds );

		if( !string.IsNullOrWhiteSpace( opts.TitleOverride ) ) {
			window.Title = opts.TitleOverride;
		}

		this.WireLifecycleHooks( window, presetKey );
		this.NotifyCreated( presetKey, window );

		if( opts.Activate ) {
			window.Activate();
			WindowHelper.FinishActivation( window, WindowHelper.Preset( presetKey ) );
			this.NotifyActivated( presetKey, window );
		}

		return window;
	}

	public async Task<(TPage Page, Window Window)?> TryCreateWindowAndPageAsync<TPage>(
		WindowCreationOptions? options = null,
		CancellationToken ct = default )
		where TPage : Page
	{
		WindowCreationOptions opts = options ?? new WindowCreationOptions();
		Page activated = pageActivator.Activate( typeof( TPage ), new PageActivationContext( null, typeof( TPage ), null, services ) );
		if( activated is not TPage page ) {
			throw new InvalidOperationException( $"Activated page was '{activated.GetType().FullName}' instead of '{typeof( TPage ).FullName}'." );
		}

		if( !await UiDispatcher.TryYieldSliceAsync( ct ) ) {
			return null;
		}

		string presetKey = opts.PresetKey ?? services.WindowPresets.ResolveKeyForPage( typeof( TPage ) );
		Window window = WindowHelper.CreateWindowForExistingPage(
			page,
			activated: false,
			presetName: presetKey,
			persistBounds: opts.PersistBounds );

		if( !string.IsNullOrWhiteSpace( opts.TitleOverride ) ) {
			window.Title = opts.TitleOverride;
		}

		this.WireLifecycleHooks( window, presetKey );
		this.NotifyCreated( presetKey, window );

		if( !await UiDispatcher.TryYieldSliceAsync( ct ) ) {
			window.Close();
			return null;
		}

		if( opts.Activate ) {
			window.Activate();
			if( !await UiDispatcher.TryYieldSliceAsync( ct ) ) {
				window.Close();
				return null;
			}
			WindowHelper.FinishActivation( window, WindowHelper.Preset( presetKey ) );
			this.NotifyActivated( presetKey, window );
		}

		return (page, window);
	}

	public Window? GetWindowOf( Page page )
	{
		ArgumentNullException.ThrowIfNull( page );
		return WindowHelper.WindowOf( page );
	}

	private void WireLifecycleHooks( Window window, string presetKey )
	{
		bool closingApproved = false;
		AppWindow? hookedAppWindow = window.AppWindow;
		Windows.Foundation.TypedEventHandler<AppWindow, AppWindowClosingEventArgs>? onClosing = null;

		if( hookedAppWindow is not null ) {
			onClosing = async ( _, args ) => {
				if( closingApproved ) {
					return;
				}
				IReadOnlyList<IWindowLifecycleHook> hooks = lifecycleHooks.GetWindowHooks();
				args.Cancel = true;

				bool allowed = true;
				try {
					UiEventEnvelope<WindowClosingEventPayload> envelope = await eventBus.PublishAsync(
						new WindowClosingEventPayload( presetKey, window.GetType().Name ) );
					if( envelope.IsCancelled ) {
						allowed = false;
					}

					for( int i = 0; allowed && i < hooks.Count; i++ ) {
						if( !await hooks[ i ].OnWindowClosingAsync( presetKey, window ) ) {
							allowed = false;
						}
					}
				} catch( Exception ex ) {
					HackLogger.Warn( nameof( WindowFactory ), $"Window closing hook failed for '{presetKey}': {ex.Message}", ex );
				}

				if( allowed ) {
					closingApproved = true;
					hookedAppWindow.Closing -= onClosing;
					window.Close();
				}
			};
			hookedAppWindow.Closing += onClosing;
		}

		Windows.Foundation.TypedEventHandler<object, WindowEventArgs>? onClosed = null;
		onClosed = ( _, _ ) => {
			window.Closed -= onClosed;
			if( hookedAppWindow is not null && onClosing is not null ) {
				try {
					hookedAppWindow.Closing -= onClosing;
				} catch {
				}
			}
			services.GetOptional<IThemeController>()?.Detach( window );
			services.GetOptional<ITypographyController>()?.Detach( window );
			this.NotifyClosed( presetKey, window );
		};
		window.Closed += onClosed;
	}

	private void NotifyCreated( string presetKey, Window window )
	{
		IReadOnlyList<IWindowLifecycleHook> hooks = lifecycleHooks.GetWindowHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				hooks[ i ].OnWindowCreated( presetKey, window );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( WindowFactory ), $"Window hook '{hooks[ i ].HookId}' OnWindowCreated failed: {ex.Message}", ex );
			}
		}
	}

	private void NotifyActivated( string presetKey, Window window )
	{
		IReadOnlyList<IWindowLifecycleHook> hooks = lifecycleHooks.GetWindowHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				hooks[ i ].OnWindowActivated( presetKey, window );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( WindowFactory ), $"Window hook '{hooks[ i ].HookId}' OnWindowActivated failed: {ex.Message}", ex );
			}
		}
	}

	private void NotifyClosed( string presetKey, Window window )
	{
		IReadOnlyList<IWindowLifecycleHook> hooks = lifecycleHooks.GetWindowHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				hooks[ i ].OnWindowClosed( presetKey, window );
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( WindowFactory ), $"Window hook '{hooks[ i ].HookId}' OnWindowClosed failed: {ex.Message}", ex );
			}
		}
	}
}