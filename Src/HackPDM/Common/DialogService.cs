using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Search;
using HackPDM.Shell;
using HackPDM.Status;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Common;

public interface IDialogService
{
	Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information );

	Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question );

	void ShowStatusWindow();
	void ToggleStatusWindow();
	void CloseStatusWindow();
	void DetachStatusWindow();
	Task DetachStatusWindowAsync( CancellationToken token = default );
	void DockStatusWindow();
	void SetStatusMinimalMode( bool minimal );
	void ShowFullStatusWindow();

	void ShowSearchWindow();
	void ToggleSearchWindow();
	void CloseSearchWindow();
	void DetachSearchWindow();
	Task DetachSearchWindowAsync( CancellationToken token = default );
	void DockSearchWindow();
	void SetSearchMinimalMode( bool minimal );
	void ShowFullSearchWindow();
}

/// <summary>Opens message boxes and manages dockable/detachable Status Log and Search Vault panels.</summary>
public sealed class DialogService : IDialogService
{
	private readonly DockablePanelController<StatusDialogView> _status;
	private readonly DockablePanelController<SearchOdooView> _search;

	public DialogService()
	{
		_status = new(
			presetKey: WindowHelper.Presets.StatusDialogView,
			minimalPresetKey: WindowHelper.Presets.StatusDialogViewMinimal,
#if WINDOWS
			minimalSize: ( 920, 170 ),
#else
			minimalSize: ( 920, 420 ),
#endif
			createPage: () => new StatusDialogView(),
			getMinimal: () => UIStorage.WorkspaceLayout.StatusMinimalMode,
			setMinimal: v => UIStorage.WorkspaceLayout.StatusMinimalMode = v,
			isDrawerOpen: h => h.IsStatusDrawerOpen,
			showDocked: ( h, p ) => h.ShowStatusPanel( p ),
			hideDocked: h => h.HideStatusPanelImmediate(),
			takeForDetach: h => h.TakeStatusPageForDetach(),
			refreshDocked: h => h.ApplyStatusDrawerMode() );

		_search = new(
			presetKey: WindowHelper.Presets.SearchOdooView,
			minimalPresetKey: WindowHelper.Presets.SearchOdooViewMinimal,
			minimalSize: ( 980, 320 ),
			createPage: () => new SearchOdooView(),
			getMinimal: () => UIStorage.WorkspaceLayout.SearchMinimalMode,
			setMinimal: v => UIStorage.WorkspaceLayout.SearchMinimalMode = v,
			isDrawerOpen: h => h.IsSearchDrawerOpen,
			showDocked: ( h, p ) => h.ShowSearchPanel( p ),
			hideDocked: h => h.HideSearchPanelImmediate(),
			takeForDetach: h => h.TakeSearchPageForDetach(),
			refreshDocked: h => h.ArrangeSearchDrawer(),
			canOpen: () => !AppComposition.Session.IsVersionMismatch );
	}

	internal StatusDialogView? CurrentStatusPage => _status.CurrentPage;
	internal SearchOdooView? CurrentSearchPage => _search.CurrentPage;

	public Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		// an automation caller may have asked for dialogs raised by its operation to be answered without showing them
		if( AutomationDialogScope.TryAutoAnswer( message, caption, buttons, out DialogResult automated ) )
		{
			HackLogger.Info( "Automation", $"Auto-answered dialog '{caption}' with {automated}: {message}" );
			return Task.FromResult( automated );
		}
		return MessageBox.ShowAsync( message, caption, buttons, icon );
	}

	public async Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question )
		=> DialogPolicy.IsConfirmResultApproved( await ShowMessageAsync( message, caption, MessageBoxButtons.YesNoCancel, icon ) );

	public void ShowStatusWindow() => UiDispatcher.RunOrPost( _status.Show );
	public void ToggleStatusWindow() => UiDispatcher.RunOrPost( _status.Toggle );
	public void CloseStatusWindow() => UiDispatcher.RunOrPost( _status.Close );
	public void DetachStatusWindow() => UiDispatcher.RunOrPost( () => _ = _status.DetachAndObserveAsync() );
	public Task DetachStatusWindowAsync( CancellationToken token = default ) => _status.DetachOnUiAsync( token );
	public void DockStatusWindow() => UiDispatcher.RunOrPost( _status.Dock );
	public void SetStatusMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _status.SetMinimal( minimal ) );
	public void ShowFullStatusWindow() => UiDispatcher.RunOrPost( () => { _status.SetMinimal( false ); _status.Show(); } );

	public void ShowSearchWindow() => UiDispatcher.RunOrPost( _search.Show );
	public void ToggleSearchWindow() => UiDispatcher.RunOrPost( _search.Toggle );
	public void CloseSearchWindow() => UiDispatcher.RunOrPost( _search.Close );
	public void DetachSearchWindow() => UiDispatcher.RunOrPost( () => _ = _search.DetachAndObserveAsync() );
	public Task DetachSearchWindowAsync( CancellationToken token = default ) => _search.DetachOnUiAsync( token );
	public void DockSearchWindow() => UiDispatcher.RunOrPost( _search.Dock );
	public void SetSearchMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _search.SetMinimal( minimal ) );
	public void ShowFullSearchWindow() => UiDispatcher.RunOrPost( () => { _search.SetMinimal( false ); _search.Show(); } );

	private sealed class DockablePanelController<TPage>(
		string presetKey,
		string minimalPresetKey,
		(int Width, int Height) minimalSize,
		Func<TPage> createPage,
		Func<bool> getMinimal,
		Action<bool> setMinimal,
		Func<HomeView, bool> isDrawerOpen,
		Action<HomeView, TPage> showDocked,
		Action<HomeView> hideDocked,
		Func<HomeView, TPage?> takeForDetach,
		Action<HomeView> refreshDocked,
		Func<bool>? canOpen = null ) where TPage : Page, IDockablePanel
	{
		private PanelTransitionState _state;
		private Window? _window;
		private Window? _pendingWindow;
		private Task? _detachTask;
		private CancellationTokenSource? _detachCts;

		public TPage? CurrentPage { get; private set; }

		public void Show()
		{
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			if( _detachTask is not { IsCompleted: false } && _window is { } open )
			{
				open.Activate();
				return;
			}
			Supersede( PanelIntent.Docked );
			if( _window is { } halfBuilt )
			{
				_window = null;
				TeardownWindow( halfBuilt, CurrentPage, closeWindow: true );
			}
			if( HackApp.HomePage is { } home )
			{
				TPage page = CurrentPage ?? createPage();
				CurrentPage = page;
				page.HostWindow = null;
				page.SetHostMode( isDocked: true );
				showDocked( home, page );
				HackApp.Window?.Activate();
				return;
			}
			Detach();
		}

		public void Toggle()
		{
			bool isDetachedOpen = _window is not null;
			bool isDockedOpen = HackApp.HomePage is { } home && isDrawerOpen( home );
			if( DialogPolicy.ResolveToggleAction( isDetachedOpen, isDockedOpen ) == PanelToggleAction.Close )
				Close();
			else
				Show();
		}

		public void Close()
		{
			bool inFlight = _detachTask is { IsCompleted: false };
			Supersede( PanelIntent.Closed );
			if( _window is { } win )
			{
				if( inFlight )
				{
					TPage? page = CurrentPage;
					CurrentPage = null;
					_window = null;
					TeardownWindow( win, page, closeWindow: true );
				}
				else
				{
					win.Close();
				}
				return;
			}
			if( HackApp.HomePage is { } home )
				hideDocked( home );
		}

		public async Task DetachAndObserveAsync()
		{
			try
			{
				await DetachOnUiAsync();
			}
			catch( OperationCanceledException )
			{
			}
			catch( Exception ex )
			{
				HackLogger.Error( nameof( DialogService ), $"Failed to detach panel '{presetKey}': {ex.Message}", ex );
			}
		}

		public async Task DetachOnUiAsync( CancellationToken token = default )
		{
			if( UiDispatcher.Current.HasThreadAccess )
			{
				await DetachAsync( token );
				return;
			}
			Task inner = Task.CompletedTask;
			await UiDispatcher.Current.RunAsync( () => inner = DetachAsync( token ), token );
			await inner;
		}

		public async Task DetachAsync( CancellationToken token = default )
		{
			while( _detachTask is { IsCompleted: false } inFlight )
			{
				try
				{
					await inFlight.WaitAsync( token );
				}
				catch( OperationCanceledException ) when( !token.IsCancellationRequested )
				{
				}
				catch( Exception ex ) when( !token.IsCancellationRequested )
				{
					HackLogger.Warn( nameof( DialogService ), $"Previous detach for panel '{presetKey}' faulted: {ex.Message}", ex );
				}
			}

			token.ThrowIfCancellationRequested();
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			if( _window is { } open )
			{
				open.Activate();
				return;
			}

			long gen = Supersede( PanelIntent.Detached );
			CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			_detachCts = linkedCts;
			Task detachTask = DetachCoreAsync( gen, linkedCts.Token );
			_detachTask = detachTask;
			try
			{
				await detachTask;
			}
			finally
			{
				if( ReferenceEquals( _detachCts, linkedCts ) )
				{
					_detachCts = null;
					_detachTask = null;
				}
				linkedCts.Dispose();
			}
		}

		private async Task DetachCoreAsync( long gen, CancellationToken token )
		{
			HomeView? startHome = HackApp.HomePage;
			bool wasDockedOpen = startHome is not null && isDrawerOpen( startHome );
			TPage? detachedFromHome = startHome is not null ? takeForDetach( startHome ) : null;
			TPage? page = detachedFromHome ?? CurrentPage;
			if( page is not null )
				CurrentPage = page;
			Window? createdWindow = null;
			bool completed = false;

			try
			{
				if( page is not null )
					CloseOpenPopups( page.XamlRoot );
				bool minimal = getMinimal();
				string activeKey = DialogPolicy.ResolvePresetKey( minimal, presetKey, minimalPresetKey );

				await UiDispatcher.YieldSliceAsync( token );
				if( !_state.Owns( gen ) || token.IsCancellationRequested || canOpen?.Invoke() == false )
					return;
				if( _window is { } alreadyOpen )
				{
					alreadyOpen.Activate();
					completed = true;
					return;
				}

				if( page is null )
				{
					page = createPage();
					CurrentPage = page;
					CloseOpenPopups( page.XamlRoot );
					await UiDispatcher.YieldSliceAsync( token );
					if( !_state.Owns( gen ) || token.IsCancellationRequested || canOpen?.Invoke() == false )
						return;
				}

				Window window = WindowHelper.CreateWindow<Window>( presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				createdWindow = window;
				_pendingWindow = window;
				window.Closed += OnClosed;

				await UiDispatcher.YieldSliceAsync( token );
				if( !_state.Owns( gen ) || token.IsCancellationRequested || !ReferenceEquals( _pendingWindow, window ) )
					return;

				// Re-read minimal mode and recompute activeKey after yields in case SetMinimal ran mid-detach.
				bool latestMinimal = getMinimal();
				string latestKey = DialogPolicy.ResolvePresetKey( latestMinimal, presetKey, minimalPresetKey );
				bool presetChanged = latestKey != activeKey;
				if( presetChanged )
				{
					activeKey = latestKey;
					WindowHelper.RetargetTrackedWindow( window, activeKey );
				}
				minimal = latestMinimal;

				page.HostWindow = window;
				page.SetHostMode( isDocked: false );
				ConfigureDetachedPopups( page );
				page.SetMinimalMode( minimal );
				if( minimal )
					ApplyMinimalSize( window, activeKey );
				else if( presetChanged )
					WindowHelper.ApplyPreset( window, WindowHelper.Preset( activeKey ) );
				if( window.Content is Frame frame )
					frame.Content = page;
				WindowHelper.RegisterPageWindow( page, window );

				_pendingWindow = null;
				_window = window;

				await UiDispatcher.YieldSliceAsync( token );
				if( !_state.Owns( gen ) || token.IsCancellationRequested || !ReferenceEquals( _window, window ) )
					return;

				window.Activate();
				await UiDispatcher.YieldSliceAsync( token );
				if( !_state.Owns( gen ) || token.IsCancellationRequested || !ReferenceEquals( _window, window ) )
					return;

				WindowPreset activePreset = minimal ? ResolveMinimalPreset( activeKey ) : WindowHelper.Preset( activeKey );
				WindowHelper.FinishActivation( window, activePreset );
				completed = true;
			}
			finally
			{
				if( !completed )
				{
					if( _state.Owns( gen ) )
					{
						if( createdWindow is not null )
						{
							if( ReferenceEquals( _pendingWindow, createdWindow ) )
								_pendingWindow = null;
							if( ReferenceEquals( _window, createdWindow ) )
								_window = null;
							TeardownWindow( createdWindow, page, closeWindow: true );
						}
						ApplyFailedDetachCleanup( gen, detachedFromHome, wasDockedOpen, page );
					}
					else if( createdWindow is not null )
					{
						if( ReferenceEquals( _pendingWindow, createdWindow ) )
							_pendingWindow = null;
						TeardownWindow( createdWindow, page: null, closeWindow: true );
					}
				}
			}
		}

		private long Supersede( PanelIntent next )
		{
			long gen = _state.Next( next );
			if( _detachCts is { } cts )
				cts.Cancel();
			TeardownPendingWindow();
			return gen;
		}

		private void TeardownPendingWindow()
		{
			if( _pendingWindow is not { } pending )
				return;
			_pendingWindow = null;
			TeardownWindow( pending, CurrentPage, closeWindow: true );
		}

		private void TeardownWindow( Window window, TPage? page, bool closeWindow )
		{
			window.Closed -= OnClosed;
			if( window.Content is Frame frame && ( page is null || ReferenceEquals( frame.Content, page ) ) )
				frame.Content = null;
			window.Content = null;
			if( page is not null )
			{
				if( ReferenceEquals( page.HostWindow, window ) )
				{
					page.HostWindow = null;
					page.SetHostMode( isDocked: true );
				}
				if( ReferenceEquals( WindowHelper.WindowOf( page ), window ) )
					WindowHelper.UnregisterPageWindow( page );
			}
			if( closeWindow )
			{
				try { window.Close(); }
				catch { }
			}
		}

		private void ApplyFailedDetachCleanup( long gen, TPage? detachedFromHome, bool wasDockedOpen, TPage? page )
		{
			DetachCleanupAction action = _state.ResolveDetachCleanup(
				gen,
				completed: false,
				hasDetachedFromHome: detachedFromHome is not null,
				wasDockedOpen: wasDockedOpen,
				canOpen: canOpen?.Invoke() != false );
			if( action == DetachCleanupAction.RestoreDocked && detachedFromHome is not null )
			{
				detachedFromHome.HostWindow = null;
				detachedFromHome.SetHostMode( isDocked: true );
				if( HackApp.HomePage is { } restoreHome )
				{
					showDocked( restoreHome, detachedFromHome );
					_state.TrySetIntent( gen, PanelIntent.Docked );
					return;
				}
				_state.TrySetIntent( gen, PanelIntent.Closed );
				return;
			}
			if( action != DetachCleanupAction.None )
			{
				if( page is not null )
				{
					page.HostWindow = null;
					page.SetHostMode( isDocked: true );
				}
				_state.TrySetIntent( gen, PanelIntent.Closed );
			}
		}

		public void Detach()
		{
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			bool inFlight = _detachTask is { IsCompleted: false };
			if( !inFlight && _window is { } open )
			{
				open.Activate();
				return;
			}

			long gen = Supersede( PanelIntent.Detached );
			if( _window is { } halfBuilt )
			{
				_window = null;
				TeardownWindow( halfBuilt, CurrentPage, closeWindow: true );
			}

			HomeView? startHome = HackApp.HomePage;
			bool wasDockedOpen = startHome is not null && isDrawerOpen( startHome );
			TPage? detachedFromHome = startHome is not null ? takeForDetach( startHome ) : null;
			TPage page = detachedFromHome ?? CurrentPage ?? createPage();
			CurrentPage = page;
			CloseOpenPopups( page.XamlRoot );
			bool minimal = getMinimal();
			string activeKey = DialogPolicy.ResolvePresetKey( minimal, presetKey, minimalPresetKey );

			Window? window = null;
			bool completed = false;
			try
			{
				window = WindowHelper.CreateWindow<Window>( presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				_pendingWindow = window;
				window.Closed += OnClosed;

				page.HostWindow = window;
				page.SetHostMode( isDocked: false );
				ConfigureDetachedPopups( page );
				page.SetMinimalMode( minimal );
				if( minimal )
					ApplyMinimalSize( window, activeKey );
				if( window.Content is Frame frame )
					frame.Content = page;
				WindowHelper.RegisterPageWindow( page, window );

				if( !_state.Owns( gen ) || !ReferenceEquals( _pendingWindow, window ) )
					return;
				_pendingWindow = null;
				_window = window;

				window.Activate();
				if( _state.Owns( gen ) && ReferenceEquals( _window, window ) )
				{
					WindowPreset activePreset = minimal ? ResolveMinimalPreset( activeKey ) : WindowHelper.Preset( activeKey );
					WindowHelper.FinishActivation( window, activePreset );
				}
				completed = _state.Owns( gen ) && ReferenceEquals( _window, window );
			}
			finally
			{
				if( !completed )
				{
					if( window is not null )
					{
						if( ReferenceEquals( _pendingWindow, window ) )
							_pendingWindow = null;
						if( ReferenceEquals( _window, window ) )
							_window = null;
						TeardownWindow( window, page, closeWindow: true );
					}
					ApplyFailedDetachCleanup( gen, detachedFromHome, wasDockedOpen, page );
				}
			}
		}

		public void SetMinimal( bool minimal )
		{
			setMinimal( minimal );
			UIStorage.SaveSafe();
			CurrentPage?.SetMinimalMode( minimal );
			if( _window is { } win )
			{
				string targetKey = DialogPolicy.ResolvePresetKey( minimal, presetKey, minimalPresetKey );
				WindowHelper.RetargetTrackedWindow( win, targetKey );
				if( minimal )
					ApplyMinimalSize( win, targetKey );
				else
					WindowHelper.ApplyPreset( win, WindowHelper.Preset( targetKey ) );
			}
			else if( HackApp.HomePage is { } home && isDrawerOpen( home ) )
			{
				refreshDocked( home );
			}
		}

		public void Dock()
		{
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			TPage? page = CurrentPage;
			Window? open = _window;
			if( open is not null && page is not null && HackApp.HomePage is null )
				return;
			if( _detachTask is { IsCompleted: false } )
				Supersede( PanelIntent.Docked );
			if( open is null || page is null )
			{
				Show();
				return;
			}
			HomeView home = HackApp.HomePage!;

			_state.Next( PanelIntent.Docked );
			CloseOpenPopups( page.XamlRoot );
			_window = null;
			TeardownWindow( open, page, closeWindow: true );
			page.HostWindow = null;
			page.SetHostMode( isDocked: true );

			showDocked( home, page );
			HackApp.Window?.Activate();
		}

		private static void CloseOpenPopups( XamlRoot? root )
		{
			if( root is null )
				return;
			try
			{
				foreach( Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot( root ) )
					popup.IsOpen = false;
			}
			catch
			{
			}
		}

		private static void ConfigureDetachedPopups( Page page )
		{
#if WINDOWS
			if( page.Content is not Panel root )
				return;
			for( int i = 0; i < root.Children.Count; i++ )
			{
				if( root.Children[ i ] is Popup popup && !popup.IsOpen )
					popup.ShouldConstrainToRootBounds = false;
			}
#else
			_ = page;
#endif
		}

		private void OnClosed( object sender, WindowEventArgs args )
		{
			if( sender is Window win )
				win.Closed -= OnClosed;
			bool isLive = ReferenceEquals( sender, _window );
			bool isPending = ReferenceEquals( sender, _pendingWindow );
			if( !_state.TryHandleWindowClosed( isLive || isPending, out _ ) )
				return;

			if( _detachCts is { } cts )
				cts.Cancel();

			TPage? page = CurrentPage;
			CurrentPage = null;
			_window = null;
			Window? pendingToClose = isPending ? null : _pendingWindow;
			_pendingWindow = null;

			if( sender is Window closingWindow )
				TeardownWindow( closingWindow, page, closeWindow: false );
			if( pendingToClose is not null )
				TeardownWindow( pendingToClose, page, closeWindow: true );
			if( page is not null )
			{
				page.HostWindow = null;
				page.SetHostMode( isDocked: true );
				WindowHelper.UnregisterPageWindow( page );
			}
		}

		private WindowPreset ResolveMinimalPreset( string key )
		{
			WindowPreset preset = WindowHelper.Preset( key );
			return preset.HasSavedSize
				? preset
				: preset with
				{
					Width = Math.Max( preset.Width, minimalSize.Width ),
					Height = Math.Max( preset.Height, minimalSize.Height ),
				};
		}

		private void ApplyMinimalSize( Window window, string key )
			=> WindowHelper.ApplyPreset( window, ResolveMinimalPreset( key ), forceRestoreIfMaximized: true );
	}
}
