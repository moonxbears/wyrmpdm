using System;
using System.Runtime.CompilerServices;

using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;

namespace HackPDM.Controls;

/// <summary>
/// Attached-property host for <see cref="IScrollBehavior"/>.
/// Allows Kernel XAML styles to request a <see cref="ScrollProfile"/> without referencing SmoothScroll directly.
/// </summary>
public static class ScrollBehaviorHost
{
	private static readonly ConditionalWeakTable<FrameworkElement, AttachedState> Attachments = new();

	public static readonly DependencyProperty ProfileProperty = DependencyProperty.RegisterAttached(
		"Profile",
		typeof( ScrollProfile ),
		typeof( ScrollBehaviorHost ),
		new PropertyMetadata( ScrollProfile.Standard, OnProfileChanged ) );

	public static ScrollProfile GetProfile( DependencyObject element )
		=> (ScrollProfile)element.GetValue( ProfileProperty );

	public static void SetProfile( DependencyObject element, ScrollProfile value )
		=> element.SetValue( ProfileProperty, value );

	private static void OnProfileChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		if( d is not FrameworkElement element )
			return;

		ScrollProfile profile = (ScrollProfile)e.NewValue;
		AttachedState state = Attachments.GetOrCreateValue( element );
		state.Update( element, profile );
	}

	private sealed class AttachedState
	{
		private FrameworkElement? _element;
		private ScrollProfile _profile;
		private IDisposable? _subscription;
		private bool _hooked;

		public void Update( FrameworkElement element, ScrollProfile profile )
		{
			_element = element;
			_profile = profile;
			if( !_hooked )
			{
				_hooked = true;
				element.Loaded += OnLoaded;
				element.Unloaded += OnUnloaded;
			}
			Reattach();
		}

		private void OnLoaded( object sender, RoutedEventArgs e ) => Reattach();

		private void OnUnloaded( object sender, RoutedEventArgs e ) => Detach();

		private void Reattach()
		{
			Detach();
			if( _element is null || !HackAppHost.TryGetServices( out IEditionServiceProvider? sp ) || sp is null )
				return;
			if( sp.GetOptional<IScrollBehavior>() is { } behavior )
				_subscription = behavior.Attach( _element, _profile );
		}

		private void Detach()
		{
			_subscription?.Dispose();
			_subscription = null;
		}
	}
}
