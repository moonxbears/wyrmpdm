using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using HackPDM.Presentation.Contracts;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;

namespace HackPDM.Controls;

/// <summary>
/// Attached-property host for <see cref="IScrollBehavior"/>.
/// Allows Kernel XAML styles to request a <see cref="ScrollProfile"/> without ambient service-locator lookups.
/// </summary>
public static class ScrollBehaviorHost
{
	private static readonly ConditionalWeakTable<FrameworkElement, AttachedState> s_attachments = new();
	private static readonly List<WeakReference<AttachedState>> s_activeStates = [];
	private static Func<IScrollBehavior?>? s_behaviorResolver;

	public static readonly DependencyProperty ProfileProperty = DependencyProperty.RegisterAttached(
		"Profile",
		typeof( ScrollProfile ),
		typeof( ScrollBehaviorHost ),
		new PropertyMetadata( ScrollProfile.Standard, OnProfileChanged ) );

	public static ScrollProfile GetProfile( DependencyObject element )
	{
		ArgumentNullException.ThrowIfNull( element );
		return ( ScrollProfile )element.GetValue( ProfileProperty );
	}

	public static void SetProfile( DependencyObject element, ScrollProfile value )
	{
		ArgumentNullException.ThrowIfNull( element );
		element.SetValue( ProfileProperty, value );
	}

	/// <summary>Configures the scroll-behavior resolver supplied by the composition root and reattaches live hosts.</summary>
	public static void Configure( Func<IScrollBehavior?>? behaviorResolver )
	{
		s_behaviorResolver = behaviorResolver;
		s_activeStates.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		for( int i = 0; i < s_activeStates.Count; i++ ) {
			if( s_activeStates[ i ].TryGetTarget( out AttachedState? state ) ) {
				state.ReattachIfLoaded();
			}
		}
	}

	private static void OnProfileChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement element ) {
			return;
		}

		ScrollProfile profile = (ScrollProfile)e.NewValue;
		AttachedState state = s_attachments.GetOrCreateValue( element );
		if( state.TrackRegistration() ) {
			s_activeStates.RemoveAll( static r => !r.TryGetTarget( out _ ) );
			s_activeStates.Add( new WeakReference<AttachedState>( state ) );
		}
		state.Update( element, profile );
	}

	private sealed class AttachedState
	{
		private FrameworkElement? _element;
		private ScrollProfile _profile;
		private IDisposable? _subscription;
		private bool _hooked;
		private bool _tracked;

		public bool TrackRegistration()
		{
			if( this._tracked ) {
				return false;
			}
			this._tracked = true;
			return true;
		}

		public void Update( FrameworkElement element, ScrollProfile profile )
		{
			this._element = element;
			this._profile = profile;
			if( !this._hooked ) {
				this._hooked = true;
				element.Loaded += this.OnLoaded;
				element.Unloaded += this.OnUnloaded;
			}
			this.Reattach();
		}

		public void ReattachIfLoaded()
		{
			if( this._element is { IsLoaded: true } ) {
				this.Reattach();
			}
		}

		private void OnLoaded( object sender, RoutedEventArgs e )
		{
			this.Reattach();
		}

		private void OnUnloaded( object sender, RoutedEventArgs e )
		{
			this.Detach();
		}

		private void Reattach()
		{
			this.Detach();
			if( this._element is null || s_behaviorResolver?.Invoke() is not { } behavior ) {
				return;
			}
			this._subscription = behavior.Attach( this._element, this._profile );
		}

		private void Detach()
		{
			this._subscription?.Dispose();
			this._subscription = null;
		}
	}
}