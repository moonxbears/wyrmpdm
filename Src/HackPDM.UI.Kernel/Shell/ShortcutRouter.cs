using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

using Windows.System;

namespace HackPDM.Shell;

/// <summary>
/// Centralized WinUI/Uno keyboard shortcut router mapping <see cref="VirtualKey"/> chords to
/// <see cref="IShortcutReader"/> and dispatching matched commands through <see cref="ICommandDispatcher"/>.
/// </summary>
internal static class ShortcutRouter
{
	public static IDisposable Attach(
		UIElement target,
		IShortcutReader shortcuts,
		ICommandDispatcher commands,
		Func<ShortcutContext> createContext,
		bool handledEventsToo = false )
	{
		ArgumentNullException.ThrowIfNull( target );
		ArgumentNullException.ThrowIfNull( shortcuts );
		ArgumentNullException.ThrowIfNull( commands );
		ArgumentNullException.ThrowIfNull( createContext );

		KeyEventHandler handler = ( _, e ) => {
			if( e.Handled ) {
				return;
			}
			ShortcutContext ctx = createContext();
			if( TryDispatch( e.Key, shortcuts, commands, ctx ) ) {
				e.Handled = true;
			}
		};

		if( handledEventsToo ) {
			target.AddHandler( UIElement.KeyDownEvent, handler, true );
			return DisposeAction.Create( () => target.RemoveHandler( UIElement.KeyDownEvent, handler ) );
		}

		target.KeyDown += handler;
		return DisposeAction.Create( () => target.KeyDown -= handler );
	}

	public static bool TryDispatch(
		VirtualKey key,
		IShortcutReader shortcuts,
		ICommandDispatcher commands,
		ShortcutContext context )
	{
		ArgumentNullException.ThrowIfNull( shortcuts );
		ArgumentNullException.ThrowIfNull( commands );
		ArgumentNullException.ThrowIfNull( context );

		if( !TryBuildChord( key, out KeyChord chord ) ) {
			return false;
		}

		ShortcutDescriptor? descriptor = shortcuts.Resolve( chord, context );
		if( descriptor is null ) {
			return false;
		}

		if( !UiLockRules.IsShortcutAllowed( descriptor, context.IsUiLocked ) ) {
			return true;
		}

		if( !commands.CanExecute( descriptor.CommandId, context.CommandParameter ) ) {
			return false;
		}

		_ = ExecuteSafeAsync( commands, descriptor, context.CommandParameter );
		return true;
	}

	public static bool TryBuildChord( VirtualKey key, out KeyChord chord )
	{
		if( !TryMapKeyName( key, out string keyName ) ) {
			chord = default;
			return false;
		}

		KeyModifiers modifiers = KeyModifiers.None;
		if( KeyboardHelper.IsDown( VirtualKey.Control ) ) {
			modifiers |= KeyModifiers.Control;
		}
		if( KeyboardHelper.IsDown( VirtualKey.Menu ) ) {
			modifiers |= KeyModifiers.Alt;
		}
		if( KeyboardHelper.IsDown( VirtualKey.Shift ) ) {
			modifiers |= KeyModifiers.Shift;
		}
		if( KeyboardHelper.IsDown( VirtualKey.LeftWindows ) || KeyboardHelper.IsDown( VirtualKey.RightWindows ) ) {
			modifiers |= KeyModifiers.Meta;
		}

		chord = new KeyChord( keyName, modifiers );
		return true;
	}

	private static async Task ExecuteSafeAsync(
		ICommandDispatcher commands,
		ShortcutDescriptor descriptor,
		object? parameter )
	{
		try {
			await commands.ExecuteAsync( descriptor.CommandId, parameter, CancellationToken.None );
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( ShortcutRouter ), $"Shortcut '{descriptor.ShortcutId}' failed: {ex.Message}", ex );
		}
	}

	private static bool TryMapKeyName( VirtualKey key, out string name )
	{
		if( key is >= VirtualKey.A and <= VirtualKey.Z ) {
			name = key.ToString();
			return true;
		}
		if( key is >= VirtualKey.Number0 and <= VirtualKey.Number9 ) {
			name = ( ( int )( key - VirtualKey.Number0 ) ).ToString();
			return true;
		}
		if( key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 ) {
			name = ( ( int )( key - VirtualKey.NumberPad0 ) ).ToString();
			return true;
		}
		if( key is >= VirtualKey.F1 and <= VirtualKey.F12 ) {
			name = key.ToString();
			return true;
		}

		name = key switch {
			VirtualKey.Escape => "Escape",
			VirtualKey.Enter => "Enter",
			VirtualKey.Left => "Left",
			VirtualKey.Right => "Right",
			VirtualKey.Up => "Up",
			VirtualKey.Down => "Down",
			VirtualKey.Tab => "Tab",
			VirtualKey.Space => "Space",
			VirtualKey.Delete => "Delete",
			VirtualKey.Back => "Back",
			_ => string.Empty,
		};
		return name.Length > 0;
	}
}