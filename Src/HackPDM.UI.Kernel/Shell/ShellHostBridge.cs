using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.UI.Contracts;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;

namespace HackPDM.Shell;

/// <summary>
/// Singleton DI bridge exposing <see cref="IUiShellHost"/> and <see cref="IOverlayService"/> before
/// <see cref="HomeView"/> mounts and forwarding all calls cleanly once attached.
/// </summary>
internal sealed class ShellHostBridge : IUiShellHost, IOverlayService
{
	private WeakReference<HomeView>? _home;

	public event Action<NavPageId?, Type?>? Navigated;

	public Window MainWindow => this.TryGetHome()?.MainWindow
		?? WindowHelper.MainWindow
		?? throw new InvalidOperationException( "Main window is not initialized yet." );

	public NavPageId? CurrentPage => this.TryGetHome()?.CurrentPage;
	public Type? CurrentPageType => this.TryGetHome()?.CurrentPageType;
	public bool CanGoBack => this.TryGetHome()?.CanGoBack == true;

	internal void Attach( HomeView home )
	{
		ArgumentNullException.ThrowIfNull( home );
		if( this.TryGetHome() is { } previous && !ReferenceEquals( previous, home ) ) {
			previous.Navigated -= this.OnHomeNavigated;
		}
		this._home = new WeakReference<HomeView>( home );
		home.Navigated -= this.OnHomeNavigated;
		home.Navigated += this.OnHomeNavigated;
	}

	internal void Detach( HomeView home )
	{
		if( this.TryGetHome() is { } current && ReferenceEquals( current, home ) ) {
			home.Navigated -= this.OnHomeNavigated;
			this._home = null;
		}
	}

	public void NavigateTo( NavPageId page )
	{
		this.TryGetHome()?.NavigateTo( page );
	}

	public Task<bool> GoBackAsync( CancellationToken ct = default )
	{
		return this.TryGetHome() is { } home
			? home.GoBackAsync( ct )
			: Task.FromResult( false );
	}

	public bool IsDockPanelOpen( DockPanelId panelId )
	{
		return this.TryGetHome()?.IsDockPanelOpen( panelId ) == true;
	}

	public IDisposable ShowOverlay( string overlayKey, UIElement element, int zIndex = 0 )
	{
		return this.TryGetHome() is { } home
			? home.ShowOverlay( overlayKey, element, zIndex )
			: DisposeAction.NoOp;
	}

	public IDisposable ShowAnchoredOverlay(
		string overlayKey,
		UIElement element,
		FrameworkElement anchor,
		double width,
		double fallbackHeight,
		int zIndex = 0 )
	{
		return this.TryGetHome() is { } home
			? home.ShowAnchoredOverlay( overlayKey, element, anchor, width, fallbackHeight, zIndex )
			: DisposeAction.NoOp;
	}

	public bool HideOverlay( string overlayKey )
	{
		return this.TryGetHome()?.HideOverlay( overlayKey ) == true;
	}

	public bool IsOverlayVisible( string overlayKey )
	{
		return this.TryGetHome()?.IsOverlayVisible( overlayKey ) == true;
	}

	private HomeView? TryGetHome()
	{
		return this._home is not null && this._home.TryGetTarget( out HomeView? home ) ? home : null;
	}

	private void OnHomeNavigated( NavPageId? pageId, Type? pageType )
	{
		this.Navigated?.Invoke( pageId, pageType );
	}
}