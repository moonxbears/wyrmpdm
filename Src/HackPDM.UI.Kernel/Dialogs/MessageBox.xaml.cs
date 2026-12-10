using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Dialogs;
using HackPDM.Shell;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Dialogs;

/// <summary>Modal message and confirmation dialog page hosted via <see cref="IWindowFactory"/> with centralized shortcut routing.</summary>
public sealed partial class MessageBox : Page
{
	public const string ShortcutDialogId = "kernel.dialog.messageBox";

	private const int ButtonRow = 3;

#if SMOKE_TESTS
	internal static Action<MessageBox, MessageBoxButtons>? TestOpenedCallback;
	internal Button? DefaultButtonForTest => this._defaultButton;
	internal CheckBox OptionCheckBoxForTest => this.OptionCheckBox;
	internal void CloseForTest( DialogResult result )
	{
		this.Close( result );
	}
#endif

	public sealed record OpenDialog(
		int Id,
		string Caption,
		string Message,
		MessageBoxButtons Buttons,
		DateTimeOffset OpenedAt,
		MessageBox Page );

	private static readonly Lock s_openGate = new();
	private static readonly List<OpenDialog> s_open = [];
	private static int s_nextDialogId;

	private readonly UiSubscriptionScope _lifecycleScope = new();

	private TaskCompletionSource<(DialogResult Result, bool OptionChecked)>? _result;
	private Window? _window;
	private Button? _defaultButton;
	private DialogResult _defaultResult = DialogResult.OK;

	public static event Action<OpenDialog, bool, DialogResult?>? DialogChanged;

	public static IReadOnlyList<OpenDialog> OpenDialogs {
		get {
			lock( s_openGate ) {
				return [ .. s_open ];
			}
		}
	}

	public static IReadOnlyList<DialogResult> ResultsFor( MessageBoxButtons buttons )
	{
		return LayoutFor( buttons ).Results;
	}

	public void RespondForAutomation( DialogResult result )
	{
		this.Close( result );
	}

	public MessageBox()
	{
		this.InitializeComponent();
	}

	internal void CancelFromCommand()
	{
		this.Close( DialogResult.Cancel );
	}

	internal bool CanAcceptDefaultOnEnter()
	{
		return this.XamlRoot is null
			|| FocusManager.GetFocusedElement( this.XamlRoot ) is not Button focused
			|| ReferenceEquals( focused, this._defaultButton );
	}

	internal void AcceptDefaultFromCommand()
	{
		if( this.CanAcceptDefaultOnEnter() ) {
			this.Close( this._defaultResult );
		}
	}

	private static (DialogResult[] Results, int DefaultIndex) LayoutFor( MessageBoxButtons buttons )
	{
		return buttons switch {
			MessageBoxButtons.OKCancel => ([ DialogResult.Cancel, DialogResult.OK ], 1),
			MessageBoxButtons.AbortRetryIgnore => ([ DialogResult.Abort, DialogResult.Retry, DialogResult.Ignore ], 1),
			MessageBoxButtons.YesNoCancel => ([ DialogResult.Cancel, DialogResult.No, DialogResult.Yes ], 2),
			MessageBoxButtons.YesNo => ([ DialogResult.No, DialogResult.Yes ], 1),
			MessageBoxButtons.RetryCancel => ([ DialogResult.Cancel, DialogResult.Retry ], 1),
			MessageBoxButtons.CancelTryContinue => ([ DialogResult.Cancel, DialogResult.TryAgain, DialogResult.Continue ], 2),
			_ => ([ DialogResult.OK ], 0),
		};
	}

	private void Populate(
		string message,
		MessageBoxButtons buttons,
		MessageBoxIcon icon,
		Window window,
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result,
		string caption,
		string? optionLabel,
		bool defaultOptionChecked,
		IShortcutReader? shortcuts,
		ICommandDispatcher? commands )
	{
		this._window = window;
		this._result = result;
		this.TrackOpenDialog( caption, message, buttons, result );
		this.ApplyBody( message, icon, optionLabel, defaultOptionChecked );
		this._defaultResult = this.BuildButtons( buttons );
		this.WireFocusAndKeyboard( buttons, shortcuts, commands );
	}

	private void TrackOpenDialog(
		string caption,
		string message,
		MessageBoxButtons buttons,
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result )
	{
		OpenDialog entry = new(
			Interlocked.Increment( ref s_nextDialogId ),
			caption,
			message,
			buttons,
			DateTimeOffset.Now,
			this );
		lock( s_openGate ) {
			s_open.Add( entry );
		}
		NotifyDialogChanged( entry, true, null );
		_ = result.Task.ContinueWith( t => {
			lock( s_openGate ) {
				s_open.Remove( entry );
			}
			DialogResult? answer = t.IsCompletedSuccessfully ? t.Result.Result : null;
			UiDispatcher.RunOrPost( () => NotifyDialogChanged( entry, false, answer ) );
		}, TaskScheduler.Default );
	}

	private void ApplyBody( string message, MessageBoxIcon icon, string? optionLabel, bool defaultOptionChecked )
	{
		this.MessageText.Text = message;
		if( !string.IsNullOrWhiteSpace( optionLabel ) ) {
			this.OptionCheckBox.Content = optionLabel;
			this.OptionCheckBox.IsChecked = defaultOptionChecked;
			this.OptionCheckBox.Visibility = Visibility.Visible;
		} else {
			this.OptionCheckBox.Content = null;
			this.OptionCheckBox.IsChecked = false;
			this.OptionCheckBox.Visibility = Visibility.Collapsed;
		}

		(string glyph, string brushKey)? spec = icon switch
		{
			MessageBoxIcon.Error => ( "\uEA39", "ErrorBrush" ),
			MessageBoxIcon.Warning => ( "\uE7BA", "TertiaryBrush" ),
			MessageBoxIcon.Question => ( "\uE9CE", "PrimaryBrush" ),
			MessageBoxIcon.Information => ( "\uE946", "PrimaryBrush" ),
			_ => null,
		};
		if( spec is not (string iconGlyph, string fgKey ) ) {
			return;
		}

		this.IconGlyph.Glyph = iconGlyph;
		if( ThemeResources.TryGetBrush<Brush>( fgKey ) is { } fg ) {
			this.IconGlyph.Foreground = fg;
		}
		this.IconGlyph.Visibility = Visibility.Visible;
	}

	private DialogResult BuildButtons( MessageBoxButtons buttons )
	{
		(DialogResult[] results, int defaultIndex) = LayoutFor( buttons );
		ReadOnlySpan<int> cols = results.Length switch
		{
			1 => [ 3 ],
			2 => [ 2, 3 ],
			_ => [ 0, 2, 3 ],
		};

		for( int i = 0; i < results.Length; i++ ) {
			DialogResult res = results[ i ];
			bool isDefault = i == defaultIndex;
			Button btn = new()
			{
				Content = res == DialogResult.TryAgain ? "Try" : res.ToString(),
				Style = (Style)this.Resources[ isDefault ? "ChoiceDefaultButtonStyle" : "ChoiceButtonStyle" ],
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				Height = 32,
			};
			RoutedEventHandler onClick = ( _, _ ) => this.Close( res );
			btn.Click += onClick;
			this._lifecycleScope.Add( () => btn.Click -= onClick );
			btn.SetGrid( ButtonRow, cols[ i ] );
			this.RootGrid.Children.Add( btn );
			if( isDefault ) {
				this._defaultButton = btn;
			}
		}

		return results[ defaultIndex ];
	}

	private void WireFocusAndKeyboard(
		MessageBoxButtons buttons,
		IShortcutReader? shortcuts,
		ICommandDispatcher? commands )
	{
		void FocusDefault()
		{
			this._defaultButton?.Focus( FocusState.Programmatic );
#if SMOKE_TESTS
			TestOpenedCallback?.Invoke( this, buttons );
#endif
		}

		if( this.IsLoaded ) {
			FocusDefault();
		} else {
			RoutedEventHandler? onLoaded = null;
			onLoaded = ( _, _ ) => {
				this.Loaded -= onLoaded;
				FocusDefault();
			};
			this.Loaded += onLoaded;
			this._lifecycleScope.Add( () => this.Loaded -= onLoaded );
		}

		if( shortcuts is not null && commands is not null ) {
			this._lifecycleScope.Add( ShortcutRouter.Attach(
				this,
				shortcuts,
				commands,
				() => new ShortcutContext(
					ActivePage: null,
					FocusedContainerId: null,
					ActiveDialogId: ShortcutDialogId,
					IsUiLocked: false,
					CommandParameter: this ) ) );
		} else {
			KeyEventHandler onFallbackKeyDown = ( _, e ) =>
			{
				if( e.Handled ) {
					return;
				}
				if( e.Key == Windows.System.VirtualKey.Escape ) {
					e.Handled = true;
					this.CancelFromCommand();
				} else if( e.Key == Windows.System.VirtualKey.Enter && this.CanAcceptDefaultOnEnter() ) {
					e.Handled = true;
					this.AcceptDefaultFromCommand();
				}
			};
			this.KeyDown += onFallbackKeyDown;
			this._lifecycleScope.Add( () => this.KeyDown -= onFallbackKeyDown );
		}

		RoutedEventHandler? onUnloaded = null;
		onUnloaded = ( _, _ ) => {
			this.Unloaded -= onUnloaded;
			this._lifecycleScope.Clear();
		};
		this.Unloaded += onUnloaded;
		this._lifecycleScope.Add( () => this.Unloaded -= onUnloaded );
	}

	private void Close( DialogResult result )
	{
		bool optionChecked = this.OptionCheckBox.Visibility == Visibility.Visible && this.OptionCheckBox.IsChecked == true;
		this._lifecycleScope.Clear();
		this._result?.TrySetResult( (result, optionChecked) );
		this._window?.Close();
	}

	private static void NotifyDialogChanged( OpenDialog entry, bool opened, DialogResult? answer )
	{
		try {
			DialogChanged?.Invoke( entry, opened, answer );
		} catch {
		}
	}

	internal static async Task<DialogResult> ShowAsync(
		string message,
		string? caption,
		MessageBoxButtons buttons,
		MessageBoxIcon icon,
		IWindowFactory? windowFactory = null,
		IShortcutReader? shortcuts = null,
		ICommandDispatcher? commands = null )
	{
		(DialogResult result, _) = await ShowWithOptionAsync(
			message,
			caption,
			buttons,
			icon,
			optionLabel: null,
			defaultOptionChecked: false,
			windowFactory,
			shortcuts,
			commands );
		return result;
	}

	internal static async Task<(DialogResult Result, bool OptionChecked)> ShowWithOptionAsync(
		string message,
		string? caption,
		MessageBoxButtons buttons,
		MessageBoxIcon icon,
		string? optionLabel,
		bool defaultOptionChecked = false,
		IWindowFactory? windowFactory = null,
		IShortcutReader? shortcuts = null,
		ICommandDispatcher? commands = null )
	{
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result =
			new( TaskCreationOptions.RunContinuationsAsynchronously );
		try {
			await UiDispatcher.Current.RunAsync( () =>
				OpenDialogWindow(
					message,
					caption,
					buttons,
					icon,
					result,
					optionLabel,
					defaultOptionChecked,
					windowFactory,
					shortcuts,
					commands ) );
		} catch( Exception ex ) {
			HackLogger.Warn(
				nameof( MessageBox ),
				$"XAML MessageBox failed; falling back to native dialog: {ex.Message}",
				ex );
			DialogResult nativeResult = ShowNative(
				message,
				caption ?? "Information",
				(uint)buttons | (uint)icon | 0x00040000u );
			result.TrySetResult( (nativeResult, false) );
		}
		return await result.Task;
	}

	private static void OpenDialogWindow(
		string message,
		string? caption,
		MessageBoxButtons buttons,
		MessageBoxIcon icon,
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result,
		string? optionLabel,
		bool defaultOptionChecked,
		IWindowFactory? windowFactory,
		IShortcutReader? shortcuts,
		ICommandDispatcher? commands )
	{
		MessageBox page = new();
		string title = string.IsNullOrWhiteSpace( caption ) ? "Info" : caption;
		Window window = windowFactory is not null
			? windowFactory.CreateWindow( new WindowCreationOptions(
				PresetKey: WindowPresetKeys.MessageBox,
				Activate: false,
				WithFrame: true,
				PersistBounds: false,
				TitleOverride: title ) )
			: WindowHelper.CreateWindow<Window>(
				WindowPresetKeys.MessageBox,
				activated: false,
				persistBounds: false );

		try {
			window.Title = title;
			if( window.AppWindow?.Presenter is OverlappedPresenter presenter ) {
				try {
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
				} catch {
				}
			}

			(int width, int height) = DialogRules.ComputeDialogSize( message, icon != MessageBoxIcon.None );
			if( !string.IsNullOrWhiteSpace( optionLabel ) ) {
				height = Math.Min( 520, height + 36 );
			}
			WindowHelper.ResizeWindow( window, width, height );

			if( window.Content is Frame frame ) {
				frame.Content = page;
			} else {
				window.Content = page;
			}

			page.Populate(
				message,
				buttons,
				icon,
				window,
				result,
				window.Title,
				optionLabel,
				defaultOptionChecked,
				shortcuts,
				commands );

			window.Activate();
			WindowHelper.FinishActivation( window, WindowHelper.Preset( WindowPresetKeys.MessageBox ) with {
				Title = window.Title,
				Width = width,
				Height = height,
				IsMaximized = false,
			} );

			Windows.Foundation.TypedEventHandler<object, WindowEventArgs>? onClosed = null;
			onClosed = ( _, _ ) => {
				window.Closed -= onClosed;
				page._lifecycleScope.Clear();
				result.TrySetResult( (DialogResult.Cancel, false) );
			};
			window.Closed += onClosed;
		} catch {
			try {
				window.Close();
			} catch {
			}
			throw;
		}
	}

	private static DialogResult ShowNative( string message, string title, uint type )
	{
#if WINDOWS
		return ( DialogResult )MsgBox( WindowHelper.MainWindow?.IntPtrHandle ?? 0, message, title, type );
#else
		HackLogger.Warn(
			nameof( MessageBox ),
			$"[Native MessageBox Fallback] XAML dialog unavailable for '{title}': {message}" );
		return DialogRules.FailClosedNativeResult();
#endif
	}

#if WINDOWS
	[LibraryImport( "User32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial int MsgBox( IntPtr hWnd, string lpText, string lpCaption, uint uType );
#endif
}