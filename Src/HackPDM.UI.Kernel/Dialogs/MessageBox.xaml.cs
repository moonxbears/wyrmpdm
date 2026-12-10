using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Dialogs;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Dialogs;

public sealed partial class MessageBox : Page
{
	private const int ButtonRow = 3;

#if SMOKE_TESTS
	internal static Action<MessageBox, MessageBoxButtons>? TestOpenedCallback;
	internal Button? DefaultButtonForTest => _defaultButton;
	internal CheckBox OptionCheckBoxForTest => OptionCheckBox;
	internal void CloseForTest( DialogResult result ) => Close( result );
#endif

	public sealed record OpenDialog(
		int Id, string Caption, string Message, MessageBoxButtons Buttons, DateTimeOffset OpenedAt, MessageBox Page );

	private static readonly Lock OpenGate = new();
	private static readonly List<OpenDialog> Open = [];
	private static int _nextDialogId;

	private TaskCompletionSource<(DialogResult Result, bool OptionChecked)>? _result;
	private Window? _window;
	private Button? _defaultButton;

	public static event Action<OpenDialog, bool, DialogResult?>? DialogChanged;
	public static IReadOnlyList<OpenDialog> OpenDialogs
	{
		get
		{
			lock( OpenGate )
				return [ .. Open ];
		}
	}

	public static IReadOnlyList<DialogResult> ResultsFor( MessageBoxButtons buttons ) => LayoutFor( buttons ).Results;
	public void RespondForAutomation( DialogResult result ) => Close( result );

	public MessageBox() => InitializeComponent();

	private static (DialogResult[] Results, int DefaultIndex) LayoutFor( MessageBoxButtons buttons ) => buttons switch
	{
		MessageBoxButtons.OKCancel => ( [ DialogResult.Cancel, DialogResult.OK ], 1 ),
		MessageBoxButtons.AbortRetryIgnore => ( [ DialogResult.Abort, DialogResult.Retry, DialogResult.Ignore ], 1 ),
		MessageBoxButtons.YesNoCancel => ( [ DialogResult.Cancel, DialogResult.No, DialogResult.Yes ], 2 ),
		MessageBoxButtons.YesNo => ( [ DialogResult.No, DialogResult.Yes ], 1 ),
		MessageBoxButtons.RetryCancel => ( [ DialogResult.Cancel, DialogResult.Retry ], 1 ),
		MessageBoxButtons.CancelTryContinue => ( [ DialogResult.Cancel, DialogResult.TryAgain, DialogResult.Continue ], 2 ),
		_ => ( [ DialogResult.OK ], 0 ),
	};

	private void Populate(
		string message, MessageBoxButtons buttons, MessageBoxIcon icon,
		Window window, TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result, string caption,
		string? optionLabel, bool defaultOptionChecked )
	{
		_window = window;
		_result = result;
		TrackOpenDialog( caption, message, buttons, result );
		ApplyBody( message, icon, optionLabel, defaultOptionChecked );
		DialogResult defaultResult = BuildButtons( buttons );
		WireFocusAndKeyboard( buttons, defaultResult );
	}

	private void TrackOpenDialog(
		string caption, string message, MessageBoxButtons buttons,
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result )
	{
		OpenDialog entry = new(
			Interlocked.Increment( ref _nextDialogId ), caption, message, buttons, DateTimeOffset.Now, this );
		lock( OpenGate )
			Open.Add( entry );
		NotifyDialogChanged( entry, true, null );
		_ = result.Task.ContinueWith( t =>
		{
			lock( OpenGate )
				Open.Remove( entry );
			DialogResult? answer = t.IsCompletedSuccessfully ? t.Result.Result : null;
			UiDispatcher.RunOrPost( () => NotifyDialogChanged( entry, false, answer ) );
		}, TaskScheduler.Default );
	}

	private void ApplyBody( string message, MessageBoxIcon icon, string? optionLabel, bool defaultOptionChecked )
	{
		MessageText.Text = message;
		if( !string.IsNullOrWhiteSpace( optionLabel ) )
		{
			OptionCheckBox.Content = optionLabel;
			OptionCheckBox.IsChecked = defaultOptionChecked;
			OptionCheckBox.Visibility = Visibility.Visible;
		}
		else
		{
			OptionCheckBox.Content = null;
			OptionCheckBox.IsChecked = false;
			OptionCheckBox.Visibility = Visibility.Collapsed;
		}

		(string glyph, string brushKey)? spec = icon switch
		{
			MessageBoxIcon.Error => ( "\uEA39", "ErrorBrush" ),
			MessageBoxIcon.Warning => ( "\uE7BA", "TertiaryBrush" ),
			MessageBoxIcon.Question => ( "\uE9CE", "PrimaryBrush" ),
			MessageBoxIcon.Information => ( "\uE946", "PrimaryBrush" ),
			_ => null,
		};
		if( spec is not (string glyph, string brushKey) )
			return;
		IconGlyph.Glyph = glyph;
		if( ThemeResources.TryGetBrush<Brush>( brushKey ) is { } fg )
			IconGlyph.Foreground = fg;
		IconGlyph.Visibility = Visibility.Visible;
	}

	private DialogResult BuildButtons( MessageBoxButtons buttons )
	{
		var (results, defaultIndex) = LayoutFor( buttons );
		ReadOnlySpan<int> cols = results.Length switch { 1 => [ 3 ], 2 => [ 2, 3 ], _ => [ 0, 2, 3 ] };
		for( int i = 0; i < results.Length; i++ )
		{
			DialogResult res = results[ i ];
			bool isDefault = i == defaultIndex;
			Button btn = new()
			{
				Content = res == DialogResult.TryAgain ? "Try" : res.ToString(),
				Style = (Style)Resources[ isDefault ? "ChoiceDefaultButtonStyle" : "ChoiceButtonStyle" ],
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				Height = 32,
			};
			btn.Click += ( _, _ ) => Close( res );
			btn.SetGrid( ButtonRow, cols[ i ] );
			RootGrid.Children.Add( btn );
			if( isDefault )
				_defaultButton = btn;
		}
		return results[ defaultIndex ];
	}

	private void WireFocusAndKeyboard( MessageBoxButtons buttons, DialogResult defaultResult )
	{
		void FocusDefault()
		{
			_defaultButton?.Focus( FocusState.Programmatic );
#if SMOKE_TESTS
			TestOpenedCallback?.Invoke( this, buttons );
#endif
		}
		if( IsLoaded )
			FocusDefault();
		else
			Loaded += ( _, _ ) => FocusDefault();

		KeyDown += ( _, e ) =>
		{
			if( e.Handled )
				return;
			if( e.Key == Windows.System.VirtualKey.Escape )
			{
				e.Handled = true;
				Close( DialogResult.Cancel );
			}
			else if( e.Key == Windows.System.VirtualKey.Enter
				&& ( XamlRoot is null
					|| FocusManager.GetFocusedElement( XamlRoot ) is not Button focused
					|| ReferenceEquals( focused, _defaultButton ) ) )
			{
				e.Handled = true;
				Close( defaultResult );
			}
		};
	}

	private void Close( DialogResult result )
	{
		bool optionChecked = OptionCheckBox.Visibility == Visibility.Visible && OptionCheckBox.IsChecked == true;
		_result?.TrySetResult( ( result, optionChecked ) );
		_window?.Close();
	}

	private static void NotifyDialogChanged( OpenDialog entry, bool opened, DialogResult? answer )
	{
		try
		{
			DialogChanged?.Invoke( entry, opened, answer );
		}
		catch { }
	}

	internal static async Task<DialogResult> ShowAsync(
		string message, string? caption, MessageBoxButtons buttons, MessageBoxIcon icon )
		=> ( await ShowWithOptionAsync( message, caption, buttons, icon, optionLabel: null, defaultOptionChecked: false ) ).Result;

	internal static async Task<(DialogResult Result, bool OptionChecked)> ShowWithOptionAsync(
		string message,
		string? caption,
		MessageBoxButtons buttons,
		MessageBoxIcon icon,
		string? optionLabel,
		bool defaultOptionChecked = false )
	{
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result =
			new( TaskCreationOptions.RunContinuationsAsynchronously );
		try
		{
			await UiDispatcher.Current.RunAsync( () =>
				OpenDialogWindow( message, caption, buttons, icon, result, optionLabel, defaultOptionChecked ) );
		}
		catch( Exception ex )
		{
			HackLogger.Warn(
				nameof( MessageBox ), $"XAML MessageBox failed; falling back to native dialog: {ex.Message}", ex );
			DialogResult nativeResult = ShowNative( message, caption ?? "Information", (uint)buttons | (uint)icon | 0x00040000u );
			result.TrySetResult( ( nativeResult, false ) );
		}
		return await result.Task;
	}

	private static void OpenDialogWindow(
		string message, string? caption, MessageBoxButtons buttons, MessageBoxIcon icon,
		TaskCompletionSource<(DialogResult Result, bool OptionChecked)> result,
		string? optionLabel, bool defaultOptionChecked )
	{
		MessageBox page = new();
		Window window = WindowHelper.CreateWindow<Window>(
			WindowPresetKeys.MessageBox, activated: false, persistBounds: false );
		try
		{
			window.Title = string.IsNullOrWhiteSpace( caption ) ? "Info" : caption;
			if( window.AppWindow?.Presenter is OverlappedPresenter presenter )
			{
				try
				{
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
				}
				catch { }
			}
			(int width, int height) = DialogRules.ComputeDialogSize( message, icon != MessageBoxIcon.None );
			if( !string.IsNullOrWhiteSpace( optionLabel ) )
				height = Math.Min( 520, height + 36 );
			WindowHelper.ResizeWindow( window, width, height );
			if( window.Content is Frame frame )
				frame.Content = page;
			else
				window.Content = page;
			page.Populate( message, buttons, icon, window, result, window.Title, optionLabel, defaultOptionChecked );
			window.Activate();
			WindowHelper.FinishActivation( window, WindowHelper.Preset( WindowPresetKeys.MessageBox ) with
			{
				Title = window.Title,
				Width = width,
				Height = height,
				IsMaximized = false,
			} );
			window.Closed += ( _, _ ) => result.TrySetResult( ( DialogResult.Cancel, false ) );
		}
		catch
		{
			try
			{
				window.Close();
			}
			catch { }
			throw;
		}
	}

	private static DialogResult ShowNative( string message, string title, uint type )
	{
#if WINDOWS
		return (DialogResult)MsgBox( WindowHelper.MainWindow?.IntPtrHandle ?? 0, message, title, type );
#else
		HackLogger.Warn(
			nameof( MessageBox ), $"[Native MessageBox Fallback] XAML dialog unavailable for '{title}': {message}" );
		return DialogRules.FailClosedNativeResult();
#endif
	}

#if WINDOWS
	[LibraryImport( "User32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial int MsgBox( IntPtr hWnd, string lpText, string lpCaption, uint uType );
#endif
}
