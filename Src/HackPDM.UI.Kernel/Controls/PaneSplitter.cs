using System;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.UI;

namespace HackPDM.Controls;

/// <summary>Cross-platform vertical or horizontal pane splitter.</summary>
public sealed partial class PaneSplitter : UserControl
{
	private const double HitThickness = 8;
	private const double GripThickness = 2;

	public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
		nameof( Orientation ), typeof( Orientation ), typeof( PaneSplitter ),
		new PropertyMetadata( Orientation.Vertical, static ( d, _ ) => ( (PaneSplitter)d ).ApplyOrientation() ) );

	private static readonly SolidColorBrush s_fallbackIdleThumbBrush = new( Color.FromArgb( 110, 140, 140, 140 ) );
	private static readonly SolidColorBrush s_fallbackHoverThumbBrush = new( Color.FromArgb( 200, 180, 180, 180 ) );
	private static readonly SolidColorBrush s_hitSurfaceBrush = new( Color.FromArgb( 1, 0, 0, 0 ) );

	private readonly Border _gripBar;
	private readonly UiSubscriptionScope _loadedScope = new();
	private bool _dragging;
	private bool _hovered;
	private Point _lastPoint;

	public Orientation Orientation {
		get => ( Orientation )this.GetValue( OrientationProperty );
		set => this.SetValue( OrientationProperty, value );
	}

	public event Action<double>? DragDelta;
	public event Action? DragCompleted;

	public PaneSplitter()
	{
		this._gripBar = new Border {
			CornerRadius = new( GripThickness ),
			Background = s_fallbackIdleThumbBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false,
		};

		Grid root = new() { Background = s_hitSurfaceBrush };
		root.Children.Add( this._gripBar );
		this.Content = root;
		this.HorizontalAlignment = HorizontalAlignment.Stretch;
		this.VerticalAlignment = VerticalAlignment.Stretch;

		this.ApplyOrientation();

		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
		this.ActualThemeChanged += this.OnActualThemeChanged;
		this.PointerEntered += this.OnPointerEntered;
		this.PointerExited += this.OnPointerExited;
		this.PointerPressed += this.OnPointerPressed;
		this.PointerMoved += this.OnPointerMoved;
		this.PointerReleased += this.OnPointerReleased;
		this.PointerCaptureLost += this.OnPointerReleased;
		this.IsEnabledChanged += this.OnIsEnabledChanged;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			_ = this._loadedScope.Add( cache.Subscribe( this.UpdateVisualState ) );
		}
		this.UpdateVisualState();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
	}

	private void OnActualThemeChanged( FrameworkElement sender, object args )
	{
		this.UpdateVisualState();
	}

	private void OnPointerEntered( object sender, PointerRoutedEventArgs e )
	{
		this.SetHovered( true );
	}

	private void OnPointerExited( object sender, PointerRoutedEventArgs e )
	{
		this.SetHovered( false );
	}

	private void OnIsEnabledChanged( object sender, DependencyPropertyChangedEventArgs e )
	{
		if( this.IsEnabled ) {
			return;
		}
		this._hovered = false;
		if( this._dragging ) {
			this._dragging = false;
			this.ReleasePointerCaptures();
		}
		this.UpdateVisualState();
	}

	private void SetHovered( bool hovered )
	{
		this._hovered = hovered && this.IsEnabled;
		this.UpdateVisualState();
	}

	private void ApplyOrientation()
	{
		bool isVertical = this.Orientation == Orientation.Vertical;
		this.Width = isVertical ? HitThickness : double.NaN;
		this.Height = isVertical ? double.NaN : HitThickness;
		this._gripBar.Width = isVertical ? GripThickness : 32;
		this._gripBar.Height = isVertical ? 32 : GripThickness;
		try {
			this.ProtectedCursor = InputSystemCursor.Create(
				isVertical ? InputSystemCursorShape.SizeWestEast : InputSystemCursorShape.SizeNorthSouth );
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( PaneSplitter ), $"Could not assign ProtectedCursor: {ex.Message}", ex );
		}
		this.UpdateVisualState();
	}

	private void UpdateVisualState()
	{
		ThemeBrushCache? cache = ThemeBrushCache.ActiveInstance;
		bool isDark = cache?.IsDarkActive ?? KernelThemeBrushes.IsDarkActive( this );
		this._gripBar.Background = this._dragging || this._hovered
			? this.ResolveSolid( cache, "AccentFillColorDefaultBrush", isDark )
				?? this.ResolveSolid( cache, "PrimaryBrush", isDark )
				?? this.ResolveSolid( cache, "HackSplitterHoverThumbBrush", isDark )
				?? s_fallbackHoverThumbBrush
			: this.ResolveSolid( cache, "HackSplitterIdleThumbBrush", isDark )
				?? this.ResolveSolid( cache, "OutlineVariantBrush", isDark )
				?? s_fallbackIdleThumbBrush;
		this._gripBar.Opacity = this._dragging ? 1.0 : this._hovered ? 0.85 : 0.65;
		double length = this._dragging ? 56 : this._hovered ? 46 : 32;
		if( this.Orientation == Orientation.Vertical ) {
			this._gripBar.Height = length;
		} else {
			this._gripBar.Width = length;
		}
	}

	private SolidColorBrush? ResolveSolid( ThemeBrushCache? cache, string key, bool isDark )
	{
		return cache is not null
			? cache.TryGetSolid( key, isDark, this )
			: KernelThemeBrushes.TryGetSolid( key, isDark, this );
	}

	private void OnPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		if( !this.IsEnabled || !e.GetCurrentPoint( this ).Properties.IsLeftButtonPressed ) {
			return;
		}
		this._dragging = true;
		this._lastPoint = e.GetCurrentPoint( null ).Position;
		this.CapturePointer( e.Pointer );
		this.UpdateVisualState();
		e.Handled = true;
	}

	private void OnPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( !this._dragging ) {
			return;
		}
		Point current = e.GetCurrentPoint( null ).Position;
		double delta = this.Orientation == Orientation.Vertical ? current.X - this._lastPoint.X : current.Y - this._lastPoint.Y;
		if( Math.Abs( delta ) >= 0.5 ) {
			this._lastPoint = current;
			this.DragDelta?.Invoke( delta );
		}
		e.Handled = true;
	}

	private void OnPointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( !this._dragging ) {
			return;
		}
		this._dragging = false;
		this.ReleasePointerCaptures();
		this.UpdateVisualState();
		this.DragCompleted?.Invoke();
		e.Handled = true;
	}
}