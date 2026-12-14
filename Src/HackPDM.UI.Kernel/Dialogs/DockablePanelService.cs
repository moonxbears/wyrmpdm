using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Dialogs;
using HackPDM.Search;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.UI.Contracts;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Dialogs;

/// <summary>
/// Open slot-driven dockable and detachable panel manager hosting any <see cref="DockPanelContribution"/>
/// registered in <see cref="UiSlotKeys.ShellDockPanels"/> across Left/Right/Bottom drawers or detached windows.
/// </summary>
public sealed class DockablePanelService : IDockablePanelService, IDisposable
{
	private readonly IEditionServiceProvider _services;
	private readonly IUiConfigStore _configStore;
	private readonly IPdmSessionContext _session;
	private readonly IUiSlotReader _slots;
	private readonly IUiComponentRegistry? _components;
	private readonly IWindowFactory? _windowFactory;
	private readonly Dictionary<DockPanelId, PanelController> _controllers = [];
	private bool _disposed;

	public DockablePanelService( IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( services );
		this._services = services;
		this._configStore = services.GetRequired<IUiConfigStore>();
		this._session = services.Pdm.Session;
		this._slots = services.Slots;
		this._components = services.GetOptional<IUiComponentRegistry>();
		this._windowFactory = services.GetOptional<IWindowFactory>();
		this._slots.SlotChanged += this.OnSlotChanged;
	}

	internal StatusDialogView? CurrentStatusPage =>
		this._controllers.TryGetValue( DockPanelId.Status, out PanelController? ctrl )
			? ctrl.CurrentElement as StatusDialogView
			: null;

	internal SearchOdooView? CurrentSearchPage =>
		this._controllers.TryGetValue( DockPanelId.Search, out PanelController? ctrl )
			? ctrl.CurrentElement as SearchOdooView
			: null;

	public void Show( DockPanelId panelId )
	{
		UiDispatcher.RunOrPost( () => this.GetOrCreateController( panelId )?.Show() );
	}

	public void Toggle( DockPanelId panelId )
	{
		UiDispatcher.RunOrPost( () => this.GetOrCreateController( panelId )?.Toggle() );
	}

	public void Close( DockPanelId panelId )
	{
		UiDispatcher.RunOrPost( () => {
			if( this._controllers.TryGetValue( panelId, out PanelController? ctrl ) ) {
				ctrl.Close();
			} else {
				HomeView.Current?.HideDrawerImmediate( panelId );
			}
		} );
	}

	public void Detach( DockPanelId panelId )
	{
		UiDispatcher.RunOrPost( () => {
			if( this.GetOrCreateController( panelId ) is { } ctrl ) {
				ObserveUiTask( ctrl.DetachOnUiAsync(), $"Detach:{panelId}" );
			}
		} );
	}

	private static void ObserveUiTask( Task task, string operationName )
	{
		if( task.IsCompleted ) {
			if( task.IsFaulted && task.Exception is { } ex ) {
				HackLogger.Warn( "DockablePanel", $"{operationName} failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
			}
			return;
		}
		_ = task.ContinueWith(
			static ( t, state ) => {
				if( t.Exception is { } ex ) {
					HackLogger.Warn( "DockablePanel", $"{( string )state!} failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			},
			operationName,
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default );
	}

	public Task DetachAsync( DockPanelId panelId, CancellationToken ct = default )
	{
		return this.GetOrCreateController( panelId ) is { } ctrl
			? ctrl.DetachOnUiAsync( ct )
			: Task.CompletedTask;
	}

	public void Dock( DockPanelId panelId )
	{
		UiDispatcher.RunOrPost( () => this.GetOrCreateController( panelId )?.Dock() );
	}

	public void SetMinimalMode( DockPanelId panelId, bool minimal )
	{
		UiDispatcher.RunOrPost( () => this.GetOrCreateController( panelId )?.SetMinimal( minimal ) );
	}

	public void ShowFull( DockPanelId panelId )
	{
		UiDispatcher.RunOrPost( () => this.GetOrCreateController( panelId )?.ShowFull() );
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._slots.SlotChanged -= this.OnSlotChanged;
		PanelController[] snapshot = [ .. this._controllers.Values ];
		this._controllers.Clear();
		for( int i = 0; i < snapshot.Length; i++ ) {
			snapshot[ i ].Dispose();
		}
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( this._disposed || !string.Equals( change.SlotKey, UiSlotKeys.ShellDockPanels, StringComparison.Ordinal ) ) {
			return;
		}
		UiDispatcher.RunOrPost( this.ReconcileContributions );
	}

	private void ReconcileContributions()
	{
		if( this._disposed ) {
			return;
		}
		IReadOnlyList<DockPanelContribution> activeSpecs = this._slots.Get<DockPanelContribution>( UiSlotKeys.ShellDockPanels );
		Dictionary<DockPanelId, DockPanelContribution> byId = new( activeSpecs.Count );
		for( int i = 0; i < activeSpecs.Count; i++ ) {
			byId[ activeSpecs[ i ].PanelId ] = activeSpecs[ i ];
		}

		List<DockPanelId> removed = [];
		foreach( KeyValuePair<DockPanelId, PanelController> kvp in this._controllers ) {
			if( byId.TryGetValue( kvp.Key, out DockPanelContribution? updated ) ) {
				kvp.Value.UpdateSpec( updated );
			} else {
				removed.Add( kvp.Key );
			}
		}

		for( int i = 0; i < removed.Count; i++ ) {
			if( this._controllers.Remove( removed[ i ], out PanelController? ctrl ) ) {
				ctrl.Close();
				ctrl.Dispose();
			}
		}
	}

	private PanelController? GetOrCreateController( DockPanelId panelId )
	{
		if( this._disposed ) {
			return null;
		}
		if( this._controllers.TryGetValue( panelId, out PanelController? existing ) ) {
			if( this.FindContribution( panelId ) is { } latest ) {
				existing.UpdateSpec( latest );
			}
			return existing;
		}

		DockPanelContribution? spec = this.FindContribution( panelId );
		if( spec is null ) {
			HackLogger.Warn( nameof( DockablePanelService ), $"Dock panel '{panelId}' is not registered in '{UiSlotKeys.ShellDockPanels}'." );
			return null;
		}

		PanelController created = new( this, spec );
		this._controllers[ panelId ] = created;
		return created;
	}

	private DockPanelContribution? FindContribution( DockPanelId panelId )
	{
		IReadOnlyList<DockPanelContribution> specs = this._slots.Get<DockPanelContribution>( UiSlotKeys.ShellDockPanels );
		for( int i = 0; i < specs.Count; i++ ) {
			if( specs[ i ].PanelId == panelId ) {
				return specs[ i ];
			}
		}
		return null;
	}

	private UIElement CreatePanelElement( DockPanelContribution spec )
	{
		if( this._components is not null
			&& !string.IsNullOrWhiteSpace( spec.PanelComponentFactoryKey )
			&& this._components.TryCreateElement( spec.PanelComponentFactoryKey, this._services, out UIElement? created )
			&& created is not null ) {
			return this._components.ApplyDecorators( spec.ContributionId, created, this._services );
		}

		throw new InvalidOperationException(
			$"No component factory '{spec.PanelComponentFactoryKey}' registered for dock panel '{spec.PanelId}'." );
	}

	private bool CanOpenPanel( DockPanelId panelId )
	{
		return panelId != DockPanelId.Search || this._session.Current.VersionMismatchMessage is null;
	}

	private bool GetMinimalMode( DockPanelId panelId )
	{
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		if( panelId == DockPanelId.Status ) {
			return layout.StatusMinimalMode;
		}
		if( panelId == DockPanelId.Search ) {
			return layout.SearchMinimalMode;
		}
		return false;
	}

	private void SetMinimalModeConfig( DockPanelId panelId, bool minimal )
	{
		WorkspaceLayoutSettings layout = this._configStore.GlobalData.WorkspaceLayout;
		if( panelId == DockPanelId.Status ) {
			layout.StatusMinimalMode = minimal;
			this._configStore.SaveSafe();
		} else if( panelId == DockPanelId.Search ) {
			layout.SearchMinimalMode = minimal;
			this._configStore.SaveSafe();
		}
	}

	private static (string MinimalPresetKey, int MinWidth, int MinHeight) ResolveMinimalSpec( DockPanelContribution spec )
	{
		if( spec.PanelId == DockPanelId.Status ) {
#if WINDOWS
			return (WindowPresetKeys.StatusDialogViewMinimal, 920, 170);
#else
			return (WindowPresetKeys.StatusDialogViewMinimal, 920, 420);
#endif
		}
		if( spec.PanelId == DockPanelId.Search ) {
			return (WindowPresetKeys.SearchOdooViewMinimal, 980, 320);
		}
		return (spec.WindowPresetKey, 760, 220);
	}

	private sealed class PanelController( DockablePanelService owner, DockPanelContribution spec ) : IDisposable
	{
		private DockPanelContribution _spec = spec;
		private Window? _window;
		private Task? _detachTask;
		private CancellationTokenSource? _detachCts;
		private bool _suppressDockRestore;
		private bool _customMinimalMode;

		public UIElement? CurrentElement { get; private set; }

		public void UpdateSpec( DockPanelContribution updated )
		{
			this._spec = updated;
		}

		public void ShowFull()
		{
			this.SetMinimal( false );
			this.Show();
		}

		public void Show()
		{
			if( !this.EnsureCanOpenOrActivate( cancelInFlightDetach: true ) ) {
				return;
			}
			if( HomeView.Current is { } home ) {
				UIElement element = this.CurrentElement ??= owner.CreatePanelElement( this._spec );
				home.ShowDrawer( this._spec, element );
				WindowHelper.MainWindow?.Activate();
				return;
			}
			this.DetachSync();
		}

		public void Toggle()
		{
			bool isDockedOpen = HomeView.Current is { } home && home.IsDrawerOpen( this._spec.PanelId );
			if( DialogRules.ResolveToggleAction( this._window is not null, isDockedOpen ) == PanelToggleAction.Close ) {
				this.Close();
			} else {
				this.Show();
			}
		}

		public void Close()
		{
			this.CancelInFlightDetach( suppressDockRestore: true );
			if( this._window is { } win ) {
				win.Close();
			} else {
				HomeView.Current?.HideDrawerImmediate( this._spec.PanelId );
				( this.CurrentElement as StatusDialogView )?.CloseOwnedWindows();
			}
		}

		public Task DetachOnUiAsync( CancellationToken token = default )
		{
			return UiDispatcher.RunAsync( () => this.DetachAsync( token ), token );
		}

		public void SetMinimal( bool minimal )
		{
			if( !this._spec.SupportsMinimalMode ) {
				return;
			}
			this.SaveMinimalFlag( minimal );
			if( this.CurrentElement is IDockablePanel dockable ) {
				dockable.SetMinimalMode( minimal );
			}
			if( this._window is { } win ) {
				WindowStateTracker.RetargetTrackedWindow( win, this.ActivePresetKey( minimal ) );
				WindowHelper.ApplyPreset( win, this.PresetFor( minimal ), forceRestoreIfMaximized: minimal );
			} else if( HomeView.Current is { } home && home.IsDrawerOpen( this._spec.PanelId ) ) {
				home.RefreshDrawer( this._spec.PanelId );
			}
		}

		public void Dock()
		{
			this.CancelInFlightDetach( suppressDockRestore: false );
			if( this._window is not { } win || this.CurrentElement is not { } element ) {
				this.Show();
				return;
			}
			if( HomeView.Current is not { } home ) {
				return;
			}
			CloseOpenPopups( element.XamlRoot );
			if( element is IDockablePanel dockable ) {
				dockable.SetHostMode( isDocked: true );
			}
			this.UnbindWindow( win, element, clearContent: true, closeWindow: true );
			home.ShowDrawer( this._spec, element );
			WindowHelper.MainWindow?.Activate();
		}

		public void Dispose()
		{
			this.CancelInFlightDetach( suppressDockRestore: true );
			( this.CurrentElement as StatusDialogView )?.CloseOwnedWindows();
			if( this._window is { } win ) {
				this.UnbindWindow( win, this.CurrentElement, clearContent: true, closeWindow: true );
			}
			this.CurrentElement = null;
		}

		private bool GetMinimalFlag()
		{
			return this._spec.PanelId == DockPanelId.Status || this._spec.PanelId == DockPanelId.Search
				? owner.GetMinimalMode( this._spec.PanelId )
				: this._customMinimalMode;
		}

		private void SaveMinimalFlag( bool minimal )
		{
			this._customMinimalMode = minimal;
			owner.SetMinimalModeConfig( this._spec.PanelId, minimal );
		}

		private bool CanOpen()
		{
			return owner.CanOpenPanel( this._spec.PanelId );
		}

		private string ActivePresetKey( bool minimal )
		{
			if( !minimal ) {
				return this._spec.WindowPresetKey;
			}
			(string minPreset, _, _) = ResolveMinimalSpec( this._spec );
			return minPreset;
		}

		private WindowPreset PresetFor( bool minimal )
		{
			WindowPreset preset = WindowHelper.Preset( this.ActivePresetKey( minimal ) );
			if( !minimal || preset.HasSavedSize ) {
				return preset;
			}
			(_, int minW, int minH) = ResolveMinimalSpec( this._spec );
			return preset with {
				Width = Math.Max( preset.Width, minW ),
				Height = Math.Max( preset.Height, minH ),
			};
		}

		private bool EnsureCanOpenOrActivate( bool cancelInFlightDetach = false )
		{
			if( !this.CanOpen() ) {
				this.Close();
				return false;
			}
			if( cancelInFlightDetach ) {
				this.CancelInFlightDetach( suppressDockRestore: false );
			}
			if( this._window is { } open ) {
				open.Activate();
				return false;
			}
			return true;
		}

		private void DetachSync()
		{
			UIElement element = HomeView.Current?.TakeDrawerContentForDetach( this._spec.PanelId )
				?? this.CurrentElement
				?? owner.CreatePanelElement( this._spec );
			CloseOpenPopups( element.XamlRoot );
			this.CurrentElement = element;
			bool minimal = this.GetMinimalFlag();
			string presetKey = this.ActivePresetKey( minimal );

			Window window = this.CreateDetachedWindow( element, presetKey, activate: true );
			this.AttachElementToWindow( element, window, minimal, attachContent: element is not Page );
			this._window = window;
			window.Closed += this.OnClosed;
		}

		private async Task DetachAsync( CancellationToken token = default )
		{
			while( this._detachTask is { IsCompleted: false } inFlight ) {
				try {
					await inFlight.WaitAsync( token );
				} catch when( !token.IsCancellationRequested ) {
				}
			}
			token.ThrowIfCancellationRequested();
			if( !this.EnsureCanOpenOrActivate() ) {
				return;
			}

			CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			this._suppressDockRestore = false;
			this._detachCts = linkedCts;
			this._detachTask = this.DetachCoreAsync( linkedCts.Token );
			try {
				await this._detachTask;
			} finally {
				if( ReferenceEquals( this._detachCts, linkedCts ) ) {
					this._detachCts = null;
					this._detachTask = null;
				}
				linkedCts.Dispose();
			}
		}

		private async Task DetachCoreAsync( CancellationToken token )
		{
			HomeView? startHome = HomeView.Current;
			bool wasDockedOpen = startHome is not null && startHome.IsDrawerOpen( this._spec.PanelId );
			UIElement? detachedFromHome = startHome?.TakeDrawerContentForDetach( this._spec.PanelId );
			UIElement? element = detachedFromHome ?? this.CurrentElement;
			Window? createdWindow = null;
			bool completed = false;

			try {
				CloseOpenPopups( element?.XamlRoot );
				bool minimal = this.GetMinimalFlag();
				string activeKey = this.ActivePresetKey( minimal );

				if( !await UiDispatcher.TryYieldSliceAsync( token ) || !this.CanOpen() ) {
					return;
				}
				if( this._window is { } alreadyOpen ) {
					alreadyOpen.Activate();
					completed = true;
					return;
				}
				if( element is null ) {
					element = owner.CreatePanelElement( this._spec );
					this.CurrentElement = element;
					CloseOpenPopups( element.XamlRoot );
					if( !await UiDispatcher.TryYieldSliceAsync( token ) || !this.CanOpen() ) {
						return;
					}
				} else {
					this.CurrentElement = element;
				}

				Window window = this.CreateEmptyWindow( activeKey );
				createdWindow = window;
				this._window = window;
				window.Closed += this.OnClosed;
				if( !await this.YieldWhileActiveAsync( window, token ) ) {
					return;
				}

				this.AttachElementToWindow( element, window, minimal, attachContent: true );
				if( element is Page page ) {
					WindowHelper.RegisterPageWindow( page, window );
				}
				if( !await this.YieldWhileActiveAsync( window, token ) ) {
					return;
				}

				window.Activate();
				if( !await this.YieldWhileActiveAsync( window, token ) ) {
					return;
				}

				WindowHelper.FinishActivation( window, this.PresetFor( minimal ) );
				completed = true;
			} finally {
				if( !completed ) {
					this.RollbackFailedDetach( createdWindow, element, detachedFromHome, wasDockedOpen );
				}
			}
		}

		private Window CreateEmptyWindow( string presetKey )
		{
			if( owner._windowFactory is { } factory ) {
				return factory.CreateWindow( new WindowCreationOptions(
					PresetKey: presetKey,
					Activate: false,
					WithFrame: true,
					PersistBounds: true,
					TitleOverride: this._spec.Title ) );
			}
			return WindowHelper.CreateWindow<Window>(
				presetName: presetKey, activated: false, withFrame: true, persistBounds: true );
		}

		private Window CreateDetachedWindow( UIElement element, string presetKey, bool activate )
		{
			if( owner._windowFactory is { } factory ) {
				WindowCreationOptions opts = new(
					PresetKey: presetKey,
					Activate: activate,
					WithFrame: true,
					PersistBounds: true,
					TitleOverride: this._spec.Title );
				return element is Page page
					? factory.CreateWindowForPage( page, opts )
					: factory.CreateWindow( opts );
			}
			return element is Page fallbackPage
				? WindowHelper.CreateWindowForExistingPage( fallbackPage, activated: activate, presetName: presetKey )
				: WindowHelper.CreateWindow<Window>( presetName: presetKey, activated: activate, withFrame: true, persistBounds: true );
		}

		private async Task<bool> YieldWhileActiveAsync( Window window, CancellationToken token )
		{
			return await UiDispatcher.TryYieldSliceAsync( token ) && ReferenceEquals( this._window, window );
		}

		private void CancelInFlightDetach( bool suppressDockRestore )
		{
			if( this._detachCts is not { } cts ) {
				return;
			}
			this._suppressDockRestore = suppressDockRestore;
			cts.Cancel();
		}

		private void RollbackFailedDetach(
			Window? createdWindow, UIElement? element, UIElement? detachedFromHome, bool wasDockedOpen )
		{
			if( createdWindow is not null ) {
				this.UnbindWindow( createdWindow, element, clearContent: true, closeWindow: true );
			}
			if( detachedFromHome is not null
				&& wasDockedOpen
				&& !this._suppressDockRestore
				&& this.CanOpen()
				&& HomeView.Current is { } home ) {
				if( detachedFromHome is IDockablePanel dockable ) {
					dockable.HostWindow = null;
				}
				home.ShowDrawer( this._spec, detachedFromHome );
			}
		}

		private void UnbindWindow( Window window, UIElement? element, bool clearContent, bool closeWindow )
		{
			window.Closed -= this.OnClosed;
			if( clearContent ) {
				if( window.Content is Frame frame ) {
					frame.Content = null;
				}
				window.Content = null;
			}
			if( element is IDockablePanel dockable ) {
				dockable.HostWindow = null;
			}
			if( element is Page page ) {
				WindowHelper.UnregisterPageWindow( page );
			}
			if( ReferenceEquals( this._window, window ) ) {
				this._window = null;
			}
			if( closeWindow ) {
				try {
					window.Close();
				} catch {
				}
			}
		}

		private void AttachElementToWindow( UIElement element, Window window, bool minimal, bool attachContent )
		{
			if( element is IDockablePanel dockable ) {
				dockable.HostWindow = window;
				dockable.SetHostMode( isDocked: false );
				if( element is Page page ) {
					ConfigureDetachedPopups( page );
				}
				dockable.SetMinimalMode( minimal );
			}
			if( minimal ) {
				WindowHelper.ApplyPreset( window, this.PresetFor( minimal: true ), forceRestoreIfMaximized: true );
			}
			if( attachContent ) {
				if( window.Content is Frame frame ) {
					frame.Content = element;
				} else {
					window.Content = element;
				}
			}
		}

		private void OnClosed( object sender, WindowEventArgs args )
		{
			( this.CurrentElement as StatusDialogView )?.CloseOwnedWindows();
			if( sender is Window win ) {
				this.UnbindWindow( win, this.CurrentElement, clearContent: false, closeWindow: false );
			}
			this.CurrentElement = null;
			this._window = null;
		}

		private static void CloseOpenPopups( XamlRoot? root )
		{
			if( root is null ) {
				return;
			}
			try {
				foreach( Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot( root ) ) {
					popup.IsOpen = false;
				}
			} catch {
			}
		}

		private static void ConfigureDetachedPopups( Page page )
		{
#if WINDOWS
			if( page.Content is not Panel root ) {
				return;
			}
			foreach( UIElement child in root.Children ) {
				if( child is Popup { IsOpen: false } popup ) {
					popup.ShouldConstrainToRootBounds = false;
				}
			}
#else
			_ = page;
#endif
		}
	}
}