using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.System;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>
/// Attached scrolling optimization and responsive VSync mini-tween wheel interpolation for
/// <see cref="TreeView"/>, <see cref="TableView"/>, <see cref="ListView"/>, and <see cref="ScrollViewer"/>.
/// <para>
/// Preserves native DirectManipulation for precision touchpads/touch, cancels immediately on scrollbar drags,
/// keyboard navigation, or programmatic scroll, and subscribes to <see cref="CompositionTarget.Rendering"/>
/// only while a tween is actively in flight (0% idle overhead).
/// </para>
/// </summary>
public static class SmoothScroll
{
	private const int MaxAttachLayoutAttempts = 32;
	private const double FirstImpulseKickMs = 6.0;
	private const long OsSettingsRefreshMs = 3000;

	private static readonly ConditionalWeakTable<FrameworkElement, Controller> Controllers = new();
	private static readonly List<Controller> ActiveControllers = [];
	private static readonly double TimestampToMs = 1000.0 / Stopwatch.Frequency;
	private static bool _renderingHooked;

#if WINDOWS
	private const uint SpiGetWheelScrollLines = 0x0068;
	private static long _lastOsQueryTick = long.MinValue / 2;
	private static int _cachedWheelLines = SmoothScrollRules.DefaultWheelScrollLines;
	private static bool _cachedAnimationsEnabled = true;
	private static Windows.UI.ViewManagement.UISettings? _uiSettings;

	[DllImport( "user32.dll", SetLastError = false )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static extern bool SystemParametersInfoW( uint uiAction, uint uiParam, out uint pvParam, uint fWinIni );
#endif

	public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
		"IsEnabled", typeof( bool ), typeof( SmoothScroll ),
		new PropertyMetadata( false, OnPropertyChanged ) );

	public static readonly DependencyProperty CacheLengthProperty = DependencyProperty.RegisterAttached(
		"CacheLength", typeof( double ), typeof( SmoothScroll ),
		new PropertyMetadata( double.NaN, OnPropertyChanged ) );

	public static readonly DependencyProperty DisableContainerTransitionsProperty = DependencyProperty.RegisterAttached(
		"DisableContainerTransitions", typeof( bool ), typeof( SmoothScroll ),
		new PropertyMetadata( false, OnPropertyChanged ) );

	public static bool GetIsEnabled( DependencyObject element ) => (bool)element.GetValue( IsEnabledProperty );
	public static void SetIsEnabled( DependencyObject element, bool value ) => element.SetValue( IsEnabledProperty, value );

	public static double GetCacheLength( DependencyObject element ) => (double)element.GetValue( CacheLengthProperty );
	public static void SetCacheLength( DependencyObject element, double value ) => element.SetValue( CacheLengthProperty, value );

	public static bool GetDisableContainerTransitions( DependencyObject element ) => (bool)element.GetValue( DisableContainerTransitionsProperty );
	public static void SetDisableContainerTransitions( DependencyObject element, bool value ) => element.SetValue( DisableContainerTransitionsProperty, value );

	private static void OnPropertyChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement host )
			return;

		bool enabled = GetIsEnabled( host );
		double cacheLength = GetCacheLength( host );
		bool disableTransitions = GetDisableContainerTransitions( host );
		bool needsController = enabled || !double.IsNaN( cacheLength ) || disableTransitions;

		if( !needsController )
		{
			if( Controllers.TryGetValue( host, out Controller? existing ) )
			{
				existing.Dispose();
				Controllers.Remove( host );
			}
			return;
		}

		Controller controller = Controllers.GetValue( host, static h => new Controller( h ) );
		controller.Configure( enabled, cacheLength, disableTransitions );
	}

	private static void Activate( Controller controller )
	{
		if( !controller.IsInActiveList )
		{
			controller.IsInActiveList = true;
			ActiveControllers.Add( controller );
		}
		if( !_renderingHooked && ActiveControllers.Count > 0 )
		{
			_renderingHooked = true;
			CompositionTarget.Rendering += OnCompositionRendering;
		}
	}

	private static void Deactivate( Controller controller )
	{
		if( !controller.IsInActiveList )
			return;
		controller.IsInActiveList = false;
		ActiveControllers.Remove( controller );
		if( _renderingHooked && ActiveControllers.Count == 0 )
		{
			_renderingHooked = false;
			CompositionTarget.Rendering -= OnCompositionRendering;
		}
	}

	private static void OnCompositionRendering( object? sender, object e )
	{
		long now = Stopwatch.GetTimestamp();
		for( int i = ActiveControllers.Count - 1; i >= 0; i-- )
		{
			Controller controller = ActiveControllers[ i ];
			if( !controller.StepFrame( now ) )
				Deactivate( controller );
		}
	}

	private static (int WheelLines, bool AnimationsEnabled) ReadOsScrollSettings()
	{
#if WINDOWS
		long now = Environment.TickCount64;
		if( now - _lastOsQueryTick >= OsSettingsRefreshMs )
		{
			_lastOsQueryTick = now;
			try
			{
				if( SystemParametersInfoW( SpiGetWheelScrollLines, 0, out uint lines, 0 ) )
					_cachedWheelLines = lines == uint.MaxValue ? -1 : (int)lines;
			}
			catch
			{
				_cachedWheelLines = SmoothScrollRules.DefaultWheelScrollLines;
			}
			try
			{
				_uiSettings ??= new Windows.UI.ViewManagement.UISettings();
				_cachedAnimationsEnabled = _uiSettings.AnimationsEnabled;
			}
			catch
			{
				_cachedAnimationsEnabled = true;
			}
		}
		return (_cachedWheelLines, _cachedAnimationsEnabled);
#else
		return (SmoothScrollRules.DefaultWheelScrollLines, true);
#endif
	}

	private sealed class Controller
	{
		private readonly FrameworkElement _host;
		private readonly PointerEventHandler _wheelHandler;
		private readonly PointerEventHandler _scrollViewerPressedHandler;
		private readonly KeyEventHandler _keyDownHandler;

		private bool _smoothEnabled;
#if WINDOWS
		private double _desiredCacheLength = double.NaN;
		private bool _disableTransitions;
#endif

		private ScrollViewer? _scrollViewer;
		private UIElement? _wheelTarget;
#if WINDOWS
		private ItemsStackPanel? _itemsPanel;
		private bool _transitionsCleared;
#endif
		private EventHandler<object>? _layoutAttachHandler;
		private int _layoutAttachAttempts;
		private bool _hostEventsHooked;
		private bool _disposed;

		private bool _vActive;
		private bool _hActive;
		private double _vCurrent;
		private double _vTarget;
		private double _vLastApplied;
		private double _vLastObserved;
		private double _hCurrent;
		private double _hTarget;
		private double _hLastApplied;
		private double _hLastObserved;
		private long _lastTimestamp;

		public bool IsInActiveList;

		public Controller( FrameworkElement host )
		{
			_host = host;
			_wheelHandler = OnPointerWheelChanged;
			_scrollViewerPressedHandler = OnScrollViewerPointerPressed;
			_keyDownHandler = OnHostKeyDown;
			HookHostEvents();
		}

		public void Configure( bool smoothEnabled, double cacheLength, bool disableTransitions )
		{
			_smoothEnabled = smoothEnabled;
#if WINDOWS
			_desiredCacheLength = cacheLength;
			_disableTransitions = disableTransitions;
#endif
			if( !_smoothEnabled )
				CancelTween();

			if( _host.IsLoaded )
				EnsurePartsAttached();
		}

		public void Dispose()
		{
			if( _disposed )
				return;
			_disposed = true;
			CancelTween();
			StopLayoutAttachWatch();
			DetachInnerParts();
			UnhookHostEvents();
		}

		private void HookHostEvents()
		{
			if( _hostEventsHooked )
				return;
			_hostEventsHooked = true;
			_host.Loaded += OnHostLoaded;
			_host.Unloaded += OnHostUnloaded;
			_host.AddHandler( UIElement.KeyDownEvent, _keyDownHandler, handledEventsToo: true );
		}

		private void UnhookHostEvents()
		{
			if( !_hostEventsHooked )
				return;
			_hostEventsHooked = false;
			_host.Loaded -= OnHostLoaded;
			_host.Unloaded -= OnHostUnloaded;
			_host.RemoveHandler( UIElement.KeyDownEvent, _keyDownHandler );
		}

		private void OnHostLoaded( object sender, RoutedEventArgs e )
		{
			if( !_disposed )
				EnsurePartsAttached();
		}

		private void OnHostUnloaded( object sender, RoutedEventArgs e )
		{
			CancelTween();
			StopLayoutAttachWatch();
			DetachInnerParts();
		}

		private void EnsurePartsAttached()
		{
			if( TryAttachParts() )
			{
				StopLayoutAttachWatch();
				return;
			}
			StartLayoutAttachWatch();
		}

		private void StartLayoutAttachWatch()
		{
			if( _layoutAttachHandler is not null || _disposed )
				return;
			_layoutAttachAttempts = 0;
			_layoutAttachHandler = ( _, _ ) =>
			{
				if( _disposed || !_host.IsLoaded || TryAttachParts() || ++_layoutAttachAttempts >= MaxAttachLayoutAttempts )
					StopLayoutAttachWatch();
			};
			_host.LayoutUpdated += _layoutAttachHandler;
		}

		private void StopLayoutAttachWatch()
		{
			if( _layoutAttachHandler is { } handler )
			{
				_host.LayoutUpdated -= handler;
				_layoutAttachHandler = null;
			}
		}

		private bool TryAttachParts()
		{
			ScrollViewer? sv = _scrollViewer ?? ( _host as ScrollViewer ?? FindInnerDescendant<ScrollViewer>( _host ) );
			if( sv is not null && !ReferenceEquals( sv, _scrollViewer ) )
			{
				DetachInnerParts();
				_scrollViewer = sv;
				sv.AddHandler( UIElement.PointerPressedEvent, _scrollViewerPressedHandler, handledEventsToo: true );
#if WINDOWS
				sv.DirectManipulationStarted += OnDirectManipulationStarted;
#endif
			}

			if( _scrollViewer is not null && _wheelTarget is null )
			{
				UIElement target = (UIElement?)FindInnerDescendant<ScrollContentPresenter>( _scrollViewer ) ?? _scrollViewer;
				_wheelTarget = target;
				target.AddHandler( UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: false );
			}

#if WINDOWS
			if( _disableTransitions && !_transitionsCleared )
			{
				ListViewBase? list = _host as ListViewBase ?? FindInnerDescendant<ListViewBase>( _host );
				if( list is not null )
				{
					list.ItemContainerTransitions?.Clear();
					_transitionsCleared = true;
				}
			}

			if( !double.IsNaN( _desiredCacheLength ) && _desiredCacheLength > 0.0 )
			{
				ItemsStackPanel? panel = _itemsPanel ?? FindItemsStackPanel();
				if( panel is not null )
				{
					_itemsPanel = panel;
					if( Math.Abs( panel.CacheLength - _desiredCacheLength ) > 0.01 )
						panel.CacheLength = _desiredCacheLength;
				}
			}

			bool cacheReady = double.IsNaN( _desiredCacheLength ) || _itemsPanel is not null;
			bool transitionsReady = !_disableTransitions || _transitionsCleared;
#else
			bool cacheReady = true;
			bool transitionsReady = true;
#endif

			bool wheelReady = !_smoothEnabled || ( _scrollViewer is not null && _wheelTarget is not null );
			return wheelReady && cacheReady && transitionsReady;
		}

#if WINDOWS
		private ItemsStackPanel? FindItemsStackPanel()
		{
			if( _host is ListViewBase list && list.ItemsPanelRoot is ItemsStackPanel direct )
				return direct;
			if( _host is TreeView && FindInnerDescendant<ListViewBase>( _host ) is { ItemsPanelRoot: ItemsStackPanel treePanel } )
				return treePanel;
			return _scrollViewer is not null ? FindInnerDescendant<ItemsStackPanel>( _scrollViewer ) : null;
		}
#endif

		private void DetachInnerParts()
		{
			if( _wheelTarget is not null )
			{
				_wheelTarget.RemoveHandler( UIElement.PointerWheelChangedEvent, _wheelHandler );
				_wheelTarget = null;
			}
			if( _scrollViewer is not null )
			{
				_scrollViewer.RemoveHandler( UIElement.PointerPressedEvent, _scrollViewerPressedHandler );
#if WINDOWS
				_scrollViewer.DirectManipulationStarted -= OnDirectManipulationStarted;
#endif
				_scrollViewer = null;
			}
#if WINDOWS
			_itemsPanel = null;
			_transitionsCleared = false;
#endif
		}

#if WINDOWS
		private void OnDirectManipulationStarted( object? sender, object e ) => CancelTween();
#endif

		private void OnScrollViewerPointerPressed( object sender, PointerRoutedEventArgs e )
		{
			// Any click/drag on a scrollbar immediately yields control from the wheel tween.
			if( ( e.OriginalSource as DependencyObject ).FindAncestor<ScrollBar>( _scrollViewer ) is not null )
				CancelTween();
		}

		private void OnHostKeyDown( object sender, KeyRoutedEventArgs e )
		{
			if( e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown
				or VirtualKey.Home or VirtualKey.End or VirtualKey.Left or VirtualKey.Right )
			{
				CancelTween();
			}
		}

		private void OnPointerWheelChanged( object sender, PointerRoutedEventArgs e )
		{
			if( !_smoothEnabled || _disposed || _scrollViewer is not { } sv )
				return;

			// Let precision touchpads, touch, pen, and Ctrl+Wheel zoom pass through untouched.
			if( e.Pointer.PointerDeviceType != PointerDeviceType.Mouse )
				return;
			if( ( e.KeyModifiers & VirtualKeyModifiers.Control ) != 0 || KeyboardHelper.IsDown( VirtualKey.Control ) )
				return;

			PointerPointProperties props = e.GetCurrentPoint( sv ).Properties;
			int wheelDelta = props.MouseWheelDelta;
			if( wheelDelta == 0 )
				return;

			bool horizontal = props.IsHorizontalMouseWheel
				|| ( e.KeyModifiers & VirtualKeyModifiers.Shift ) != 0
				|| KeyboardHelper.IsDown( VirtualKey.Shift );

			// TableView manages its own horizontal scrollbar/offset for frozen columns; let TableView handle horizontal wheel.
			if( horizontal && _host is TableView )
				return;

			var (wheelLines, animationsEnabled) = ReadOsScrollSettings();
			double lineHeight = ResolveLineHeight();
			double scrollable = horizontal ? sv.ScrollableWidth : sv.ScrollableHeight;
			double viewport = horizontal ? sv.ViewportWidth : sv.ViewportHeight;
			double deltaPx = SmoothScrollRules.ComputeWheelDeltaPx( wheelDelta, lineHeight, wheelLines, viewport );

			double actualOffset = horizontal ? sv.HorizontalOffset : sv.VerticalOffset;
			bool axisActive = horizontal ? _hActive : _vActive;
			double lastObserved = horizontal ? _hLastObserved : _vLastObserved;
			double lastApplied = horizontal ? _hLastApplied : _vLastApplied;
			if( axisActive && SmoothScrollRules.HasExternalOverride( actualOffset, lastObserved, lastApplied ) )
				axisActive = false;

			double currentTarget = axisActive ? ( horizontal ? _hTarget : _vTarget ) : actualOffset;
			if( !SmoothScrollRules.CanConsumeWheelDelta( actualOffset, currentTarget, deltaPx, scrollable ) )
				return;

			double startCurrent = axisActive ? ( horizontal ? _hCurrent : _vCurrent ) : actualOffset;
			double nextTarget = SmoothScrollRules.AccumulateTarget( startCurrent, currentTarget, axisActive, deltaPx, scrollable );

			if( !animationsEnabled )
			{
				CancelAxis( horizontal );
				ApplyOffset( sv, horizontal, nextTarget );
				e.Handled = true;
				return;
			}

			if( !axisActive )
			{
				// Kick off a tiny immediate first step on the input frame for zero perceived latency.
				SmoothScrollStep kick = SmoothScrollRules.Advance( startCurrent, nextTarget, FirstImpulseKickMs );
				startCurrent = kick.NextOffset;
				ApplyOffset( sv, horizontal, startCurrent );
				if( kick.Settled )
				{
					CancelAxis( horizontal );
					e.Handled = true;
					return;
				}
			}

			if( horizontal )
			{
				_hCurrent = startCurrent;
				_hTarget = nextTarget;
				_hLastApplied = startCurrent;
				_hLastObserved = actualOffset;
				_hActive = true;
			}
			else
			{
				_vCurrent = startCurrent;
				_vTarget = nextTarget;
				_vLastApplied = startCurrent;
				_vLastObserved = actualOffset;
				_vActive = true;
			}

			if( !IsInActiveList )
				_lastTimestamp = Stopwatch.GetTimestamp();

			Activate( this );
			e.Handled = true;
		}

		public bool StepFrame( long nowTimestamp )
		{
			if( _disposed || !_host.IsLoaded || _scrollViewer is not { } sv || ( !_vActive && !_hActive ) )
			{
				_vActive = _hActive = false;
				return false;
			}

			double dtMs = ( nowTimestamp - _lastTimestamp ) * TimestampToMs;
			_lastTimestamp = nowTimestamp;
			if( dtMs <= 0.0 )
				return true;

			double? nextH = null;
			double? nextV = null;

			if( _vActive )
			{
				double actualV = sv.VerticalOffset;
				double maxV = Math.Max( 0.0, sv.ScrollableHeight );
				if( SmoothScrollRules.HasExternalOverride( actualV, _vLastObserved, _vLastApplied ) )
				{
					_vActive = false;
				}
				else
				{
					_vLastObserved = actualV;
					_vCurrent = Math.Clamp( _vCurrent, 0.0, maxV );
					_vTarget = Math.Clamp( _vTarget, 0.0, maxV );
					SmoothScrollStep step = SmoothScrollRules.Advance( _vCurrent, _vTarget, dtMs );
					_vCurrent = step.NextOffset;
					_vLastApplied = step.NextOffset;
					nextV = step.NextOffset;
					if( step.Settled )
						_vActive = false;
				}
			}

			if( _hActive )
			{
				double actualH = sv.HorizontalOffset;
				double maxH = Math.Max( 0.0, sv.ScrollableWidth );
				if( SmoothScrollRules.HasExternalOverride( actualH, _hLastObserved, _hLastApplied ) )
				{
					_hActive = false;
				}
				else
				{
					_hLastObserved = actualH;
					_hCurrent = Math.Clamp( _hCurrent, 0.0, maxH );
					_hTarget = Math.Clamp( _hTarget, 0.0, maxH );
					SmoothScrollStep step = SmoothScrollRules.Advance( _hCurrent, _hTarget, dtMs );
					_hCurrent = step.NextOffset;
					_hLastApplied = step.NextOffset;
					nextH = step.NextOffset;
					if( step.Settled )
						_hActive = false;
				}
			}

			if( nextH.HasValue || nextV.HasValue )
				sv.ChangeView( nextH, nextV, null, disableAnimation: true );

			return _vActive || _hActive;
		}

		private void CancelAxis( bool horizontal )
		{
			if( horizontal )
				_hActive = false;
			else
				_vActive = false;
			if( !_vActive && !_hActive )
				Deactivate( this );
		}

		private void CancelTween()
		{
			_vActive = false;
			_hActive = false;
			Deactivate( this );
		}

		private void ApplyOffset( ScrollViewer sv, bool horizontal, double offset )
		{
			if( horizontal )
			{
				_hLastApplied = offset;
				sv.ChangeView( offset, null, null, disableAnimation: true );
			}
			else
			{
				_vLastApplied = offset;
				sv.ChangeView( null, offset, null, disableAnimation: true );
			}
		}

		private double ResolveLineHeight()
		{
			if( _host is TableView { RowHeight: > 0 } tv )
				return tv.RowHeight;
			if( _host is TreeView )
				return UIStorage.GlobalData.Accessibility.EffectiveTreeHeight();
			return SmoothScrollRules.DefaultLineHeight;
		}
	}

	/// <summary>BFS descendant search that avoids descending into realized item rows.</summary>
	private static T? FindInnerDescendant<T>( DependencyObject root ) where T : DependencyObject
	{
		Queue<DependencyObject> queue = new();
		queue.Enqueue( root );
		while( queue.Count > 0 )
		{
			DependencyObject current = queue.Dequeue();
			int count = VisualTreeHelper.GetChildrenCount( current );
			for( int i = 0; i < count; i++ )
			{
				DependencyObject child = VisualTreeHelper.GetChild( current, i );
				if( child is T match )
					return match;
				if( child is TableViewRow or TreeViewItem or ListViewItem )
					continue;
				queue.Enqueue( child );
			}
		}
		return default;
	}
}
