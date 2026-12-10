using System;
using System.Collections.Generic;

using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Windowing;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Windowing;

/// <summary>Implemented by windows that apply a custom non-interactive state while an operation lock is active.</summary>
internal interface IUiLockableWindow
{
	void SetUiLocked( bool isLocked, string? activeOperation );
}

/// <summary>
/// Enforces UI non-interactability on non-Status secondary windows while <see cref="IPdmOperationLock"/> is held,
/// leaving Status Dialog windows and modal message boxes interactive.
/// </summary>
internal static class UiLockCoordinator
{
	private const double LockedSecondaryWindowOpacity = 0.65;

	private sealed class TrackedWindow( Window window, string? presetKey )
	{
		public WeakReference<Window> Window { get; } = new( window );
		public string? PresetKey { get; } = presetKey;
		public WeakReference<UIElement>? HookedContent { get; set; }
		public bool WasLocked { get; set; }
	}

	private static readonly List<TrackedWindow> Tracked = [];
	private static OperationLockGate? _gate;

	private static IPdmOperationLock? OperationLock
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) ? sp?.Pdm.OperationLock : null;

	private static IReadOnlyList<IWindowLockPolicyContributor>? PolicyContributors
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			? sp?.LifecycleHooks.GetWindowLockPolicyContributors()
			: null;

	public static void TrackWindow( Window window, string? presetKey )
	{
		WindowLockPolicy policy = UiLockRules.ClassifyWindow(
			presetKey, window.GetType().Name, GetContentPageTypeName( window ), PolicyContributors );
		if( policy != WindowLockPolicy.LockEntireWindow )
			return;

		PruneDeadEntries();
		for( int i = 0; i < Tracked.Count; i++ ) {
			if( Tracked[ i ].Window.TryGetTarget( out Window? existing ) && ReferenceEquals( existing, window ) ) {
				ApplyCurrentState( Tracked[ i ], window );
				return;
			}
		}

		TrackedWindow entry = new( window, presetKey );
		Tracked.Add( entry );
		window.Closed += OnTrackedWindowClosed;
		EnsureGateAttached();
		ApplyCurrentState( entry, window );
	}

	public static void CloseOpenPopups( XamlRoot? root )
	{
		if( root is null )
			return;
		try {
			IReadOnlyList<Popup> popups = VisualTreeHelper.GetOpenPopupsForXamlRoot( root );
			Popup[] snapshot = new Popup[ popups.Count ];
			for( int i = 0; i < popups.Count; i++ )
				snapshot[ i ] = popups[ i ];
			for( int i = 0; i < snapshot.Length; i++ ) {
				Popup popup = snapshot[ i ];
				if( popup.Child is ContentDialog dialog )
					dialog.Hide();
				else
					popup.IsOpen = false;
			}
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( UiLockCoordinator ), $"Failed closing open popups: {ex.Message}", ex );
		}
	}

	public static bool IsDescendantOf( DependencyObject? node, DependencyObject? ancestor )
	{
		if( node is null || ancestor is null )
			return false;
		try {
			DependencyObject? current = node;
			while( current is not null ) {
				if( ReferenceEquals( current, ancestor ) )
					return true;
				current = VisualTreeHelper.GetParent( current );
			}
		} catch { }
		return false;
	}

	private static void EnsureGateAttached()
	{
		if( OperationLock is not { } opLock )
			return;
		_gate ??= new OperationLockGate( opLock, OnLockStateChanged );
		_gate.Attach();
	}

	private static void DetachGateIfUnused()
	{
		if( Tracked.Count == 0 )
			_gate?.Detach();
	}

	private static void OnLockStateChanged()
	{
		IPdmOperationLock? opLock = OperationLock;
		bool isLocked = opLock?.IsLocked == true;
		string? activeOp = opLock?.ActiveOperation;

		for( int i = Tracked.Count - 1; i >= 0; i-- ) {
			TrackedWindow entry = Tracked[ i ];
			if( !entry.Window.TryGetTarget( out Window? window ) ) {
				UnhookPreviewKeyDown( entry );
				Tracked.RemoveAt( i );
				continue;
			}
			ApplyToWindow( entry, window, isLocked, activeOp );
		}
		DetachGateIfUnused();
	}

	private static void OnTrackedWindowClosed( object sender, WindowEventArgs args )
	{
		if( sender is not Window closed )
			return;
		closed.Closed -= OnTrackedWindowClosed;
		for( int i = Tracked.Count - 1; i >= 0; i-- ) {
			if( !Tracked[ i ].Window.TryGetTarget( out Window? w ) || ReferenceEquals( w, closed ) ) {
				UnhookPreviewKeyDown( Tracked[ i ] );
				Tracked.RemoveAt( i );
			}
		}
		DetachGateIfUnused();
	}

	private static void PruneDeadEntries()
	{
		for( int i = Tracked.Count - 1; i >= 0; i-- ) {
			if( !Tracked[ i ].Window.TryGetTarget( out _ ) ) {
				UnhookPreviewKeyDown( Tracked[ i ] );
				Tracked.RemoveAt( i );
			}
		}
	}

	private static void ApplyCurrentState( TrackedWindow entry, Window window )
	{
		IPdmOperationLock? opLock = OperationLock;
		ApplyToWindow( entry, window, opLock?.IsLocked == true, opLock?.ActiveOperation );
	}

	private static void ApplyToWindow( TrackedWindow entry, Window window, bool isLocked, string? activeOperation )
	{
		try {
			WindowLockPolicy livePolicy = UiLockRules.ClassifyWindow(
				entry.PresetKey, window.GetType().Name, GetContentPageTypeName( window ), PolicyContributors );
			if( livePolicy != WindowLockPolicy.LockEntireWindow ) {
				if( entry.WasLocked )
					ApplyLockVisuals( entry, window, isLocked: false, activeOperation: null );
				return;
			}

			ApplyLockVisuals( entry, window, isLocked, activeOperation );
		} catch( Exception ex ) {
			HackLogger.Warn(
				nameof( UiLockCoordinator ),
				$"Failed to apply UI lock state (locked={isLocked}) to '{entry.PresetKey ?? window.GetType().Name}': {ex.Message}",
				ex );
		}
	}

	private static void ApplyLockVisuals( TrackedWindow entry, Window window, bool isLocked, string? activeOperation )
	{
		bool newlyLocked = isLocked && !entry.WasLocked;
		entry.WasLocked = isLocked;

		if( window is IUiLockableWindow custom ) {
			custom.SetUiLocked( isLocked, activeOperation );
			if( newlyLocked )
				CloseOpenPopups( ( window.Content as UIElement )?.XamlRoot );
			return;
		}

		if( window.Content is not UIElement content )
			return;

		EnsurePreviewKeyDownHooked( entry, content );
		if( content is Control control )
			control.IsEnabled = !isLocked;
		content.IsHitTestVisible = !isLocked;
		content.Opacity = isLocked ? LockedSecondaryWindowOpacity : 1.0;

		if( newlyLocked )
			CloseOpenPopups( content.XamlRoot );
	}

	private static void EnsurePreviewKeyDownHooked( TrackedWindow entry, UIElement content )
	{
		if( entry.HookedContent is { } existingRef && existingRef.TryGetTarget( out UIElement? existing ) ) {
			if( ReferenceEquals( existing, content ) )
				return;
			existing.PreviewKeyDown -= OnLockedContentPreviewKeyDown;
		}
		content.PreviewKeyDown += OnLockedContentPreviewKeyDown;
		entry.HookedContent = new WeakReference<UIElement>( content );
	}

	private static void UnhookPreviewKeyDown( TrackedWindow entry )
	{
		if( entry.HookedContent is { } existingRef && existingRef.TryGetTarget( out UIElement? existing ) )
			existing.PreviewKeyDown -= OnLockedContentPreviewKeyDown;
		entry.HookedContent = null;
	}

	private static void OnLockedContentPreviewKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( OperationLock?.IsLocked == true )
			e.Handled = true;
	}

	private static string? GetContentPageTypeName( Window window )
	{
		try {
			return ( window.Content as Frame )?.Content?.GetType().Name ?? window.Content?.GetType().Name;
		} catch {
			return null;
		}
	}
}