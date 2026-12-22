using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;

using Microsoft.UI.Xaml;

using Windows.Foundation;

namespace HackPDM.Common;

/// <summary>X11 window interop on Linux where window managers ignore post-map frame resizes or Uno's render child lags behind.</summary>
internal static partial class X11WindowInterop
{
	internal const byte XErrorBadWindow = 3;
	internal const byte XErrorBadMatch = 8;
	internal const byte XErrorBadDrawable = 9;

	internal static bool IsBenignWindowError( byte errorCode )
		=> errorCode is XErrorBadWindow or XErrorBadMatch or XErrorBadDrawable;

#if HAS_UNO
	[StructLayout( LayoutKind.Sequential )]
	private struct XErrorEvent
	{
		public int Type;
		public IntPtr Display;
		public nuint ResourceId;
		public nuint Serial;
		public byte ErrorCode;
		public byte RequestCode;
		public byte MinorCode;
	}

	private sealed class RenderChildWatchState
	{
		public CancellationTokenSource? Cts;
		public WindowSizeChangedEventHandler? SizeChangedHandler;
		public TypedEventHandler<object, WindowEventArgs>? ClosedHandler;
		public volatile bool Closed;
	}

	private static readonly Lock Gate = new();
	private static IntPtr _display;
	private static bool _unavailable;
	private static bool _processExitHooked;
	private static IntPtr _prevErrorHandler;
	private static IntPtr _activeDisplay;
	private static byte _lastErrorCode;
	private static byte _lastRequestCode;
	private static readonly ConditionalWeakTable<Window, RenderChildWatchState> RenderChildWatched = new();
#endif

	public static bool TryResize( Window window, int width, int height )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() || width <= 0 || height <= 0 )
			return false;
		IntPtr id = GetNativeWindowId( window );
		if( id == IntPtr.Zero )
			return false;
		byte err = 0;
		byte req = 0;
		bool ok;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return false;
				EnterErrorGuardLocked();
				try
				{
					_ = XResizeWindow( _display, id, (uint)width, (uint)height );
				}
				finally
				{
					ExitErrorGuardLocked( syncAfter: true );
				}
				err = Volatile.Read( ref _lastErrorCode );
				req = Volatile.Read( ref _lastRequestCode );
				ok = err == 0;
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return false;
			}
		}
		if( err != 0 )
			LogXError( nameof( TryResize ), err, req );
		return ok;
#else
		_ = ( window, width, height );
		return false;
#endif
	}

	/// <summary>
	/// The window's client size on Linux X11, else <paramref name="fallback"/>. Uno's <c>AppWindow.Size</c> there
	/// includes the window manager's frame (borders and title bar), while <see cref="TryResize"/> sets the client
	/// size; saving the frame size and restoring it as the client size made windows grow by a frame on every launch.
	/// </summary>
	public static Windows.Graphics.SizeInt32 ClientSize( Window window, Windows.Graphics.SizeInt32 fallback )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return fallback;
		IntPtr id = GetNativeWindowId( window );
		if( id == IntPtr.Zero )
			return fallback;
		byte err = 0;
		byte req = 0;
		int status;
		uint w;
		uint h;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return fallback;
				EnterErrorGuardLocked();
				try
				{
					status = XGetGeometry( _display, id, out _, out _, out _, out w, out h, out _, out _ );
				}
				finally
				{
					ExitErrorGuardLocked( syncAfter: false );
				}
				err = Volatile.Read( ref _lastErrorCode );
				req = Volatile.Read( ref _lastRequestCode );
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return fallback;
			}
		}
		if( err != 0 )
		{
			LogXError( nameof( ClientSize ), err, req );
			return fallback;
		}
		if( status == 0 || w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue )
			return fallback;
		return new Windows.Graphics.SizeInt32 { Width = (int)w, Height = (int)h };
#else
		_ = window;
		return fallback;
#endif
	}

	/// <summary>
	/// Resizes Uno's render window to match the window after a resize, if it didn't follow. Uno (6.7) draws into a
	/// child of the top-level window and resizes that child when the top-level changes size, but about one resize in
	/// four the child kept the old size: every frame was then stretched into the old size until the next resize.
	/// </summary>
	/// <returns>Whether a child was resized without an X11 error.</returns>
	public static bool SyncRenderChild( Window window )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return false;
		IntPtr id = GetNativeWindowId( window );
		if( id == IntPtr.Zero )
			return false;
		return SyncRenderChildById( id );
#else
		_ = window;
		return false;
#endif
	}

#if HAS_UNO
	private static bool SyncRenderChildById( IntPtr id )
	{
		bool resized = false;
		System.Collections.Generic.List<(byte Error, byte Request, string Step)>? errors = null;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return false;
				EnterErrorGuardLocked();
				bool pendingSync = false;
				try
				{
					if( XGetGeometry( _display, id, out _, out _, out _, out uint w, out uint h, out _, out _ ) == 0 || RecordErrorLocked( ref errors, "XGetGeometry(parent)" ) || w == 0 || h == 0 )
						return false;
					IntPtr children = IntPtr.Zero;
					uint count = 0;
					if( XQueryTree( _display, id, out _, out _, out children, out count ) == 0 || RecordErrorLocked( ref errors, "XQueryTree" ) )
					{
						if( children != IntPtr.Zero )
							_ = XFree( children );
						return false;
					}
					try
					{
						if( children == IntPtr.Zero || count == 0 || count > int.MaxValue )
							return false;
						int childCount = (int)count;
						for( int i = 0; i < childCount; i++ )
						{
							IntPtr child = Marshal.ReadIntPtr( children, i * IntPtr.Size );
							if( child == IntPtr.Zero )
								continue;
							Volatile.Write( ref _lastErrorCode, 0 );
							Volatile.Write( ref _lastRequestCode, 0 );
							if( XGetGeometry( _display, child, out _, out int x, out int y, out uint cw, out uint ch, out _, out _ ) == 0 || RecordErrorLocked( ref errors, "XGetGeometry(child)" ) )
								continue;
							// Only Uno's render window: it sits at the origin and normally has the window's size.
							if( x != 0 || y != 0 || ( cw == w && ch == h ) )
								continue;
							Volatile.Write( ref _lastErrorCode, 0 );
							Volatile.Write( ref _lastRequestCode, 0 );
							pendingSync = true;
							_ = XResizeWindow( _display, child, w, h );
							_ = XSync( _display, false );
							pendingSync = false;
							if( !RecordErrorLocked( ref errors, "XResizeWindow(child)" ) )
								resized = true;
						}
					}
					finally
					{
						if( children != IntPtr.Zero )
							_ = XFree( children );
					}
				}
				finally
				{
					ExitErrorGuardLocked( syncAfter: pendingSync );
				}
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return false;
			}
		}
		if( errors is not null )
		{
			foreach( var (err, req, step) in errors )
				LogXError( step, err, req );
		}
		return resized;
	}
#endif

	/// <summary>Calls <see cref="SyncRenderChild"/> shortly after each size change of <paramref name="window"/>.</summary>
	public static void KeepRenderChildInSync( Window window )
	{
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return;
		RenderChildWatchState state = new();
		if( !RenderChildWatched.TryAdd( window, state ) )
			return;

		state.SizeChangedHandler = ( _, _ ) =>
		{
			if( state.Closed )
				return;
			// Capture the native X11 WindowId on the UI thread; never call GetNativeWindow off-thread.
			IntPtr windowId = GetNativeWindowId( window );
			if( windowId == IntPtr.Zero )
				return;
			CancellationToken token = CtsHelper.Replace( ref state.Cts ).Token;
			_ = SyncAfterResizeAsync( windowId, state, token );
		};
		state.ClosedHandler = ( _, _ ) =>
		{
			state.Closed = true;
			CtsHelper.CancelAndDispose( ref state.Cts );
			if( state.SizeChangedHandler is { } onSizeChanged )
				window.SizeChanged -= onSizeChanged;
			if( state.ClosedHandler is { } onClosed )
				window.Closed -= onClosed;
		};
		window.SizeChanged += state.SizeChangedHandler;
		window.Closed += state.ClosedHandler;
#else
		_ = window;
#endif
	}

#if HAS_UNO
	private static async Task SyncAfterResizeAsync( IntPtr windowId, RenderChildWatchState state, CancellationToken token )
	{
		try
		{
			// Uno resizes its child a moment after the size change; check after that, and once more for a late one.
			foreach( int delayMs in (int[])[ 120, 400 ] )
			{
				await Task.Delay( delayMs, token );
				if( state.Closed || token.IsCancellationRequested )
					return;
				SyncRenderChildById( windowId );
			}
		}
		catch( OperationCanceledException )
		{
		}
		catch( ObjectDisposedException ) when( state.Closed )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( X11WindowInterop ), $"Failed to sync X11 render child after resize: {ex.Message}", ex );
		}
	}
#endif

	public static bool TryGetScreenSize( out int width, out int height )
	{
		width = 0;
		height = 0;
#if HAS_UNO
		if( !OperatingSystem.IsLinux() )
			return false;
		lock( Gate )
		{
			try
			{
				if( !EnsureDisplayLocked() )
					return false;
				int screen = XDefaultScreen( _display );
				width = XDisplayWidth( _display, screen );
				height = XDisplayHeight( _display, screen );
				return width > 0 && height > 0;
			}
			catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
			{
				_unavailable = true;
				return false;
			}
		}
#else
		return false;
#endif
	}

#if HAS_UNO
	private static IntPtr GetNativeWindowId( Window window )
		=> Uno.UI.Xaml.WindowHelper.GetNativeWindow( window ) is Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: var id }
			? id
			: IntPtr.Zero;

	private static bool EnsureDisplayLocked()
	{
		if( _unavailable )
			return false;
		if( _display != IntPtr.Zero )
			return true;
		_display = XOpenDisplay( null );
		if( _display == IntPtr.Zero )
		{
			_unavailable = true;
			return false;
		}
		if( !_processExitHooked )
		{
			_processExitHooked = true;
			AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
		}
		return true;
	}

	private static void OnProcessExit( object? sender, EventArgs e )
	{
		lock( Gate )
		{
			_unavailable = true;
			IntPtr display = _display;
			_display = IntPtr.Zero;
			if( display != IntPtr.Zero )
			{
				try { _ = XCloseDisplay( display ); }
				catch { }
			}
		}
	}

	private static unsafe void EnterErrorGuardLocked()
	{
		Volatile.Write( ref _lastErrorCode, 0 );
		Volatile.Write( ref _lastRequestCode, 0 );
		Volatile.Write( ref _activeDisplay, _display );
		try
		{
			delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int> self = &OnXError;
			IntPtr prev = XSetErrorHandler( self );
			if( prev != (IntPtr)self )
				Volatile.Write( ref _prevErrorHandler, prev );
		}
		catch
		{
			Volatile.Write( ref _activeDisplay, IntPtr.Zero );
			throw;
		}
	}

	private static unsafe void ExitErrorGuardLocked( bool syncAfter )
	{
		try
		{
			if( syncAfter && _display != IntPtr.Zero )
				_ = XSync( _display, false );
		}
		finally
		{
			// Residual caveat: Xlib's error handler pointer is process-global, so concurrent XSetErrorHandler
			// calls from unrelated native threads can interleave out of order with this scoped restore.
			IntPtr prev = Volatile.Read( ref _prevErrorHandler );
			_ = XSetErrorHandler( (delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int>)prev );
			Volatile.Write( ref _activeDisplay, IntPtr.Zero );
		}
	}

	private static bool RecordErrorLocked( ref System.Collections.Generic.List<(byte Error, byte Request, string Step)>? errors, string step )
	{
		byte err = Volatile.Read( ref _lastErrorCode );
		if( err == 0 )
			return false;
		byte req = Volatile.Read( ref _lastRequestCode );
		( errors ??= [] ).Add( ( err, req, step ) );
		Volatile.Write( ref _lastErrorCode, 0 );
		Volatile.Write( ref _lastRequestCode, 0 );
		return true;
	}

	private static void LogXError( string operation, byte errorCode, byte requestCode )
	{
		if( IsBenignWindowError( errorCode ) )
			HackLogger.Debug( nameof( X11WindowInterop ), $"Ignored benign X11 error {errorCode} (request {requestCode}) during {operation}" );
		else
			HackLogger.Warn( nameof( X11WindowInterop ), $"X11 error {errorCode} (request {requestCode}) during {operation}" );
	}

	[UnmanagedCallersOnly( CallConvs = [ typeof( CallConvCdecl ) ] )]
	private static unsafe int OnXError( IntPtr display, XErrorEvent* error )
	{
		if( error != null && display == Volatile.Read( ref _activeDisplay ) )
		{
			Volatile.Write( ref _lastErrorCode, error->ErrorCode );
			Volatile.Write( ref _lastRequestCode, error->RequestCode );
			return 0;
		}
		IntPtr prev = Volatile.Read( ref _prevErrorHandler );
		if( prev != IntPtr.Zero )
			return ( (delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int>)prev )( display, error );
		return 0;
	}

	[LibraryImport( "libX11.so.6", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial IntPtr XOpenDisplay( string? name );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XCloseDisplay( IntPtr display );

	[LibraryImport( "libX11.so.6" )]
	private static unsafe partial IntPtr XSetErrorHandler( delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int> handler );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XSync( IntPtr display, [MarshalAs( UnmanagedType.Bool )] bool discard );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XResizeWindow( IntPtr display, IntPtr window, uint width, uint height );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XGetGeometry( IntPtr display, IntPtr drawable, out IntPtr root, out int x, out int y,
		out uint width, out uint height, out uint borderWidth, out uint depth );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XQueryTree( IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent,
		out IntPtr children, out uint childCount );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XFree( IntPtr data );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XDefaultScreen( IntPtr display );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XDisplayWidth( IntPtr display, int screenNumber );

	[LibraryImport( "libX11.so.6" )]
	private static partial int XDisplayHeight( IntPtr display, int screenNumber );
#endif
}
