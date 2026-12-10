using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Contracts;
using HackPDM.Core.Primitives;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Navigation;

namespace HackPDM.Presentation.Contracts;

public enum ScrollProfile
{
	Standard,
	EntryList,
	FolderTree,
	DetailTable,
}

public readonly record struct ConfirmWithOptionResult( bool Confirmed, bool OptionChecked );

public interface IDialogService
{
	Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information );

	Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question );

	Task<ConfirmWithOptionResult> ConfirmWithOptionAsync(
		string message,
		string caption,
		string optionLabel,
		bool defaultOptionChecked = false,
		MessageBoxIcon icon = MessageBoxIcon.Question )
	{
		return this.ConfirmWithOptionFallbackAsync( message, caption, defaultOptionChecked, icon );
	}

	Task ShowErrorAsync( PdmError error )
	{
		ArgumentNullException.ThrowIfNull( error );
		return this.ShowMessageAsync( error.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error );
	}

	private async Task<ConfirmWithOptionResult> ConfirmWithOptionFallbackAsync(
		string message,
		string caption,
		bool defaultOptionChecked,
		MessageBoxIcon icon )
	{
		bool confirmed = await this.ConfirmAsync( message, caption, icon ).ConfigureAwait( false );
		return new ConfirmWithOptionResult( confirmed, confirmed && defaultOptionChecked );
	}
}

/// <summary>Controls docking, detaching, and minimal mode for open <see cref="DockPanelId"/> panels.</summary>
public interface IDockablePanelService
{
	void Show( DockPanelId panelId );
	void Toggle( DockPanelId panelId );
	void Close( DockPanelId panelId );
	void Detach( DockPanelId panelId );
	Task DetachAsync( DockPanelId panelId, CancellationToken ct = default );
	void Dock( DockPanelId panelId );
	void SetMinimalMode( DockPanelId panelId, bool minimal );
	void ShowFull( DockPanelId panelId );
}

public interface IFilePickerService
{
	Task<string?> PickOpenFileAsync( string extension );
	Task<string?> PickOpenFileAsync( IReadOnlyList<string> extensions );
	Task<string?> PickSaveFileAsync( string typeLabel, string extension, string suggestedName );
	Task<string?> PickFolderAsync();
}

public interface INavigationService
{
	void NavigateTo( NavPageId page );
}

public interface ISettingsNavigationService
{
	void OpenSettingsSection( string sectionKey );
}

public interface IDesktopShellService
{
	bool OpenFile( string path );
	bool OpenFolder( string path );
	bool OpenUrl( string url );
}

public interface IUiAutomationBootstrap
{
	void Initialize( object mainWindow );
	void Stop();
	Task StopAsync( CancellationToken ct = default );
}

public interface IWindowTracker
{
	void Track( object window );
}

public interface ISmokeTestBootstrap
{
	bool IsEnabled { get; }
	void Start();
}

public interface IClipboardService
{
	bool TrySetText( string text, string? logContext = null );
}

public interface IDisplayScaleProvider
{
	double GetCurrentDpiScale();
}

public interface IUiConfigStore
{
	bool IsLoaded { get; }
	AppUiConfig GlobalData { get; set; }
	void Save();
	Task SaveAsync( CancellationToken ct = default );
	Task FlushAsync( CancellationToken ct = default );
	void SaveSafe();
}

public interface IThemeState
{
	bool IsDarkActive { get; }
	bool HighContrastText { get; }
	ArgbColor AlternateRowColor { get; }
	event Action? ThemeChanged;
}

public interface ITypographyState
{
	double EffectiveListFontSize { get; }
	double EffectiveChromeFontSize { get; }
	double EffectiveCellPadX { get; }
	int CharacterSpacing { get; }
	double ColumnScale { get; }
	event Action? TypographyChanged;
	double ComputeRowHeight( double baseHeight );
	double ComputeTreeRowHeight();
}

/// <summary>Shared no-op and idempotent callback <see cref="IDisposable"/> handle for UI behaviors and subscriptions.</summary>
public sealed class DisposeAction : IDisposable
{
	public static readonly DisposeAction NoOp = new( null );

	private Action? _onDispose;

	private DisposeAction( Action? onDispose )
	{
		this._onDispose = onDispose;
	}

	public static IDisposable Create( Action onDispose )
	{
		ArgumentNullException.ThrowIfNull( onDispose );
		return new DisposeAction( onDispose );
	}

	public void Dispose()
	{
		Action? action = Interlocked.Exchange( ref this._onDispose, null );
		action?.Invoke();
	}
}