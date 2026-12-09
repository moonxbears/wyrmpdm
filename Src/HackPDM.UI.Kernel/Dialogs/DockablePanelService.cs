using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Dialogs;
using HackPDM.Search;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Dialogs;

/// <summary>Manages dockable/detachable Status Log and Search Vault panels.</summary>
public sealed class DockablePanelService : IDockablePanelService
{
	private readonly DockablePanelController<StatusDialogView> _status;
	private readonly DockablePanelController<SearchOdooView> _search;

	public DockablePanelService( IUiConfigStore configStore, IPdmSessionContext session )
	{
		_status = new( new(
			DockPanelKind.Status,
			WindowPresetKeys.StatusDialogView,
			WindowPresetKeys.StatusDialogViewMinimal,
#if WINDOWS
			( 920, 170 ),
#else
			( 920, 420 ),
#endif
			() => configStore.GlobalData.WorkspaceLayout.StatusMinimalMode,
			v => configStore.GlobalData.WorkspaceLayout.StatusMinimalMode = v,
			configStore.SaveSafe,
			static () => new StatusDialogView() ) );

		_search = new( new(
			DockPanelKind.Search,
			WindowPresetKeys.SearchOdooView,
			WindowPresetKeys.SearchOdooViewMinimal,
			( 980, 320 ),
			() => configStore.GlobalData.WorkspaceLayout.SearchMinimalMode,
			v => configStore.GlobalData.WorkspaceLayout.SearchMinimalMode = v,
			configStore.SaveSafe,
			static () => new SearchOdooView(),
			() => session.Current.VersionMismatchMessage is null ) );
	}

	internal StatusDialogView? CurrentStatusPage => _status.CurrentPage;
	internal SearchOdooView? CurrentSearchPage => _search.CurrentPage;

	public void Show( DockPanelKind kind ) => UiDispatcher.RunOrPost( ControllerFor( kind ).Show );
	public void Toggle( DockPanelKind kind ) => UiDispatcher.RunOrPost( ControllerFor( kind ).Toggle );
	public void Close( DockPanelKind kind ) => UiDispatcher.RunOrPost( ControllerFor( kind ).Close );
	public void Detach( DockPanelKind kind ) => UiDispatcher.RunOrPost( () => _ = ControllerFor( kind ).DetachOnUiAsync() );
	public Task DetachAsync( DockPanelKind kind, CancellationToken ct = default ) => ControllerFor( kind ).DetachOnUiAsync( ct );
	public void Dock( DockPanelKind kind ) => UiDispatcher.RunOrPost( ControllerFor( kind ).Dock );
	public void SetMinimalMode( DockPanelKind kind, bool minimal ) => UiDispatcher.RunOrPost( () => ControllerFor( kind ).SetMinimal( minimal ) );
	public void ShowFull( DockPanelKind kind ) => UiDispatcher.RunOrPost( ControllerFor( kind ).ShowFull );

	private IDockablePanelController ControllerFor( DockPanelKind kind )
		=> kind == DockPanelKind.Status ? _status : _search;

	private interface IDockablePanelController
	{
		void Show();
		void Toggle();
		void Close();
		Task DetachOnUiAsync( CancellationToken token = default );
		void Dock();
		void SetMinimal( bool minimal );
		void ShowFull();
	}

	private sealed record PanelSpec<TPage>(
		DockPanelKind Kind,
		string PresetKey,
		string MinimalPresetKey,
		(int Width, int Height) MinimalSize,
		Func<bool> GetMinimal,
		Action<bool> SetMinimal,
		Action SaveConfig,
		Func<TPage> CreatePage,
		Func<bool>? CanOpen = null )
		where TPage : Page, IDockablePanel;

	private sealed class DockablePanelController<TPage>( PanelSpec<TPage> spec ) : IDockablePanelController
		where TPage : Page, IDockablePanel
	{
		private Window? _window;
		private Task? _detachTask;
		private CancellationTokenSource? _detachCts;
		private bool _suppressDockRestore;

		public TPage? CurrentPage { get; private set; }

		public void ShowFull()
		{
			SetMinimal( false );
			Show();
		}

		public void Show()
		{
			if( !EnsureCanOpenOrActivate( cancelInFlightDetach: true ) )
				return;
			if( HomeView.Current is { } home )
			{
				home.ShowDrawer( spec.Kind, CurrentPage ??= spec.CreatePage() );
				WindowHelper.MainWindow?.Activate();
				return;
			}
			DetachSync();
		}

		public void Toggle()
		{
			bool isDockedOpen = HomeView.Current is { } home && home.IsDrawerOpen( spec.Kind );
			if( DialogRules.ResolveToggleAction( _window is not null, isDockedOpen ) == PanelToggleAction.Close )
				Close();
			else
				Show();
		}

		public void Close()
		{
			CancelInFlightDetach( suppressDockRestore: true );
			if( _window is { } win )
				win.Close();
			else
				HomeView.Current?.HideDrawerImmediate( spec.Kind );
		}

		public Task DetachOnUiAsync( CancellationToken token = default )
			=> UiDispatcher.RunAsync( () => DetachAsync( token ), token );

		private async Task DetachAsync( CancellationToken token = default )
		{
			while( _detachTask is { IsCompleted: false } inFlight )
			{
				try
				{
					await inFlight.WaitAsync( token );
				}
				catch when( !token.IsCancellationRequested ) { }
			}
			token.ThrowIfCancellationRequested();
			if( !EnsureCanOpenOrActivate() )
				return;

			CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			_suppressDockRestore = false;
			_detachCts = linkedCts;
			_detachTask = DetachCoreAsync( linkedCts.Token );
			try
			{
				await _detachTask;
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

		public void SetMinimal( bool minimal )
		{
			spec.SetMinimal( minimal );
			spec.SaveConfig();
			CurrentPage?.SetMinimalMode( minimal );
			if( _window is { } win )
			{
				WindowStateTracker.RetargetTrackedWindow( win, ActivePresetKey( minimal ) );
				WindowHelper.ApplyPreset( win, PresetFor( minimal ), forceRestoreIfMaximized: minimal );
			}
			else if( HomeView.Current is { } home && home.IsDrawerOpen( spec.Kind ) )
			{
				home.RefreshDrawer( spec.Kind );
			}
		}

		public void Dock()
		{
			CancelInFlightDetach( suppressDockRestore: false );
			if( _window is not { } win || CurrentPage is not { } page )
			{
				Show();
				return;
			}
			if( HomeView.Current is not { } home )
				return;
			CloseOpenPopups( page.XamlRoot );
			page.SetHostMode( isDocked: true );
			UnbindWindow( win, page, clearContent: true, closeWindow: true );
			home.ShowDrawer( spec.Kind, page );
			WindowHelper.MainWindow?.Activate();
		}

		private bool CanOpen() => spec.CanOpen?.Invoke() != false;
		private string ActivePresetKey( bool minimal ) => minimal ? spec.MinimalPresetKey : spec.PresetKey;

		private WindowPreset PresetFor( bool minimal )
		{
			WindowPreset preset = WindowHelper.Preset( ActivePresetKey( minimal ) );
			if( !minimal || preset.HasSavedSize )
				return preset;
			return preset with
			{
				Width = Math.Max( preset.Width, spec.MinimalSize.Width ),
				Height = Math.Max( preset.Height, spec.MinimalSize.Height ),
			};
		}

		private bool EnsureCanOpenOrActivate( bool cancelInFlightDetach = false )
		{
			if( !CanOpen() )
			{
				Close();
				return false;
			}
			if( cancelInFlightDetach )
				CancelInFlightDetach( suppressDockRestore: false );
			if( _window is { } open )
			{
				open.Activate();
				return false;
			}
			return true;
		}

		private void DetachSync()
		{
			TPage page = HomeView.Current?.TakeDrawerPageForDetach<TPage>( spec.Kind ) ?? CurrentPage ?? spec.CreatePage();
			CloseOpenPopups( page.XamlRoot );
			CurrentPage = page;
			bool minimal = spec.GetMinimal();
			Window window = WindowHelper.CreateWindowForExistingPage( page, presetName: ActivePresetKey( minimal ) );
			AttachPageToWindow( page, window, minimal, attachFrameContent: false );
			_window = window;
			window.Closed += OnClosed;
		}

		private async Task DetachCoreAsync( CancellationToken token )
		{
			HomeView? startHome = HomeView.Current;
			bool wasDockedOpen = startHome is not null && startHome.IsDrawerOpen( spec.Kind );
			TPage? detachedFromHome = startHome?.TakeDrawerPageForDetach<TPage>( spec.Kind );
			TPage? page = detachedFromHome ?? CurrentPage;
			Window? createdWindow = null;
			bool completed = false;

			try
			{
				CloseOpenPopups( page?.XamlRoot );
				bool minimal = spec.GetMinimal();
				string activeKey = ActivePresetKey( minimal );

				if( !await UiDispatcher.TryYieldSliceAsync( token ) || !CanOpen() )
					return;
				if( _window is { } alreadyOpen )
				{
					alreadyOpen.Activate();
					completed = true;
					return;
				}
				if( page is null )
				{
					page = spec.CreatePage();
					CurrentPage = page;
					CloseOpenPopups( page.XamlRoot );
					if( !await UiDispatcher.TryYieldSliceAsync( token ) || !CanOpen() )
						return;
				}
				else
				{
					CurrentPage = page;
				}

				Window window = WindowHelper.CreateWindow<Window>(
					presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				createdWindow = window;
				_window = window;
				window.Closed += OnClosed;
				if( !await YieldWhileActiveAsync( window, token ) )
					return;

				AttachPageToWindow( page, window, minimal, attachFrameContent: true );
				WindowHelper.RegisterPageWindow( page, window );
				if( !await YieldWhileActiveAsync( window, token ) )
					return;

				window.Activate();
				if( !await YieldWhileActiveAsync( window, token ) )
					return;

				WindowHelper.FinishActivation( window, PresetFor( minimal ) );
				completed = true;
			}
			finally
			{
				if( !completed )
					RollbackFailedDetach( createdWindow, page, detachedFromHome, wasDockedOpen );
			}
		}

		private async Task<bool> YieldWhileActiveAsync( Window window, CancellationToken token )
			=> await UiDispatcher.TryYieldSliceAsync( token ) && ReferenceEquals( _window, window );

		private void CancelInFlightDetach( bool suppressDockRestore )
		{
			if( _detachCts is not { } cts )
				return;
			_suppressDockRestore = suppressDockRestore;
			cts.Cancel();
		}

		private void RollbackFailedDetach(
			Window? createdWindow, TPage? page, TPage? detachedFromHome, bool wasDockedOpen )
		{
			if( createdWindow is not null )
				UnbindWindow( createdWindow, page, clearContent: true, closeWindow: true );
			if( detachedFromHome is not null
				&& wasDockedOpen
				&& !_suppressDockRestore
				&& CanOpen()
				&& HomeView.Current is { } home )
			{
				detachedFromHome.HostWindow = null;
				home.ShowDrawer( spec.Kind, detachedFromHome );
			}
		}

		private void UnbindWindow( Window window, TPage? page, bool clearContent, bool closeWindow )
		{
			window.Closed -= OnClosed;
			if( clearContent )
			{
				if( window.Content is Frame frame )
					frame.Content = null;
				window.Content = null;
			}
			if( page is not null )
			{
				page.HostWindow = null;
				WindowHelper.UnregisterPageWindow( page );
			}
			if( ReferenceEquals( _window, window ) )
				_window = null;
			if( closeWindow )
			{
				try
				{
					window.Close();
				}
				catch { }
			}
		}

		private void AttachPageToWindow( TPage page, Window window, bool minimal, bool attachFrameContent )
		{
			page.HostWindow = window;
			page.SetHostMode( isDocked: false );
			ConfigureDetachedPopups( page );
			page.SetMinimalMode( minimal );
			if( minimal )
				WindowHelper.ApplyPreset( window, PresetFor( minimal: true ), forceRestoreIfMaximized: true );
			if( attachFrameContent && window.Content is Frame frame )
				frame.Content = page;
		}

		private void OnClosed( object sender, WindowEventArgs args )
		{
			if( sender is Window win )
				UnbindWindow( win, CurrentPage, clearContent: false, closeWindow: false );
			CurrentPage = null;
			_window = null;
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
			catch { }
		}

		private static void ConfigureDetachedPopups( Page page )
		{
#if WINDOWS
			if( page.Content is not Panel root )
				return;
			foreach( UIElement child in root.Children )
			{
				if( child is Popup { IsOpen: false } popup )
					popup.ShouldConstrainToRootBounds = false;
			}
#else
			_ = page;
#endif
		}
	}
}
