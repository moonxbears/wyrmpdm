using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Login;
using HackPDM.Presentation.Settings;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

[Bindable]
public sealed partial class HackSettingsViewModel : OperationLockedViewModelBase
{
	private const string LogCategory = "HackSettings";

	private static readonly PathLinkProbe s_linkProbe = new(
		static path => Directory.Exists( path ) || File.Exists( path ),
		static path => ResolveLinkTarget( path ) );

	private readonly IDialogService _dialogs;
	private readonly IFilePickerService? _pickers;
	private readonly LoginSession? _session;
	private readonly Func<Task>? _onVaultPathChanged;
	private readonly ISettingsProvider? _settings;
	private readonly ILifecycleHookRegistry? _lifecycleHooks;

	[ObservableProperty] public partial string PwaPath { get; set; }
	[ObservableProperty] public partial string TempFolderPath { get; set; }

	public HackSettingsViewModel(
		IDialogService dialogs,
		IFilePickerService? pickers = null,
		LoginSession? session = null,
		Func<Task>? onVaultPathChanged = null,
		IPdmOperationLock? operationLock = null,
		ISettingsProvider? settings = null,
		ILifecycleHookRegistry? lifecycleHooks = null )
		: base( operationLock )
	{
		ArgumentNullException.ThrowIfNull( dialogs );
		this._dialogs = dialogs;
		this._pickers = pickers;
		this._session = session;
		this._onVaultPathChanged = onVaultPathChanged;
		this._settings = settings;
		this._lifecycleHooks = lifecycleHooks;
		this.PwaPath = HackDefaults.Instance.PwaPathAbsolute is { Length: > 0 } pwa
			? pwa
			: Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments ), PdmConstants.AppName, "pwa" );
		this.TempFolderPath = PdmConstants.TemporaryPath;
	}

	protected override void OnOperationLockChanged()
	{
		this.SubmitCommand.NotifyCanExecuteChanged();
	}

	private bool CanSubmit()
	{
		return !this.IsOperationLocked;
	}

	[RelayCommand]
	private Task BrowsePwaAsync()
	{
		return this.BrowseFolderAsync( "PWA", path => this.PwaPath = path );
	}

	[RelayCommand]
	private Task BrowseTempAsync()
	{
		return this.BrowseFolderAsync( "temporary", path => this.TempFolderPath = path );
	}

	private async Task BrowseFolderAsync( string label, Action<string> apply )
	{
		try {
			if( this._pickers is not null && await this._pickers.PickFolderAsync() is { Length: > 0 } chosen ) {
				apply( chosen );
			}
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Browsing for {label} folder failed: {ex.Message}", ex );
			this._session?.LogError( ProfileStatusCategory.Configuration, $"Unable to select {label} folder: {ex.Message}" );
			await ShowErrorSafeAsync( this._dialogs, LogCategory, "Local Folders", $"Unable to open folder picker: {ex.Message}" );
		}
	}

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( !await this.LockGate.EnsureNotLockedAsync( this._dialogs, "Save Local Folders" ) ) {
			return;
		}
		try {
			string rawPwa = this.PwaPath;
			string rawTemp = this.TempFolderPath;
			(string pwa, string temp, List<string> errors) = await Task.Run( () => {
				(string validatedPwa, string validatedTemp, List<string> validationErrors) =
					HackSettingsRules.ValidateFolders( rawPwa, rawTemp, s_linkProbe );
				if( validationErrors.Count == 0 ) {
					if( !TryCreateDirectory( validatedPwa ) ) {
						validationErrors.Add( "invalid pwa directory path" );
					}
					if( !TryCreateDirectory( validatedTemp ) ) {
						validationErrors.Add( "invalid temporary directory path" );
					}
				}
				return (validatedPwa, validatedTemp, validationErrors);
			} );
			this.PwaPath = pwa;
			this.TempFolderPath = temp;
			if( errors.Count > 0 ) {
				this._session?.LogError( ProfileStatusCategory.Configuration, $"Local folder configuration error: {string.Join( "; ", errors )}; changes were not saved." );
				errors.Add( "changes were not saved" );
				await this._dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
				return;
			}

			bool saved = await this.RunWithLockAsync( this._dialogs, "Save Local Folders", async () => {
				(bool vaultChanged, string? previousPwa) = await Task.Run( () => this.ApplyFolderSettings( pwa, temp ) );
				if( vaultChanged ) {
					if( this._onVaultPathChanged is not null ) {
						await this._onVaultPathChanged();
					}
					await this.NotifyVaultPathChangedHooksAsync( previousPwa, pwa );
				}
			} );
			if( !saved ) {
				return;
			}

			this._session?.LogInfo( ProfileStatusCategory.Configuration, $"Saved local workspace folders: PWA '{pwa}', Temp '{temp}'." );
			await this._dialogs.ShowMessageAsync( "Local folder settings saved." );
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Saving local folder settings failed: {ex.Message}", ex );
			this._session?.LogError( ProfileStatusCategory.Configuration, $"Failed saving local folder settings: {ex.Message}" );
			await ShowErrorSafeAsync( this._dialogs, LogCategory, "Local Folders", $"Unable to save local folder settings: {ex.Message}" );
		}
	}

	private (bool VaultChanged, string? PreviousPwa) ApplyFolderSettings( string pwa, string temp )
	{
		string previousPwa = HackDefaults.Instance.PwaPathAbsolute;
		HackDefaults.Instance.SetPwaPathCached( pwa );
		HackDefaults.Instance.PwaPathRelative = new DirectoryInfo( pwa ).Name;
		PdmConstants.TemporaryPath = temp;
		ISettingsProvider? settings = this._settings ?? HackDefaults.Instance.SettingsProvider;
		settings?.SetMany(
		[
			new( nameof( SavedProfileData.PWAPathAbsolute ), pwa ),
			new( nameof( PdmConstants.TemporaryPath ), temp ),
		] );
		_ = ProfileStatusRules.SyncActiveProfilePwa( pwa, OdooDefaults.Instance.Connection, settings ?? OdooDefaults.Instance.Connection.Settings );
		bool changed = HackSettingsRules.HasVaultPathChanged( previousPwa, pwa, s_linkProbe );
		return (changed, previousPwa);
	}

	private async Task NotifyVaultPathChangedHooksAsync( string? previousPwa, string newPwa )
	{
		if( this._lifecycleHooks is null ) {
			return;
		}
		IReadOnlyList<ISessionLifecycleHook> hooks = this._lifecycleHooks.GetSessionHooks();
		for( int i = 0; i < hooks.Count; i++ ) {
			try {
				await hooks[ i ].OnVaultPathChangedAsync( previousPwa, newPwa );
			} catch( Exception ex ) {
				HackLogger.Warn( LogCategory, $"Session hook '{hooks[ i ].HookId}' failed on vault path change: {ex.Message}", ex );
			}
		}
	}

	private static string? ResolveLinkTarget( string path )
	{
		if( Directory.Exists( path ) ) {
			return new DirectoryInfo( path ).ResolveLinkTarget( returnFinalTarget: true )?.FullName;
		}
		if( File.Exists( path ) ) {
			return new FileInfo( path ).ResolveLinkTarget( returnFinalTarget: true )?.FullName;
		}
		return null;
	}

	private static bool TryCreateDirectory( string path )
	{
		if( !HackSettingsRules.IsValidDirectoryPath( path ) ) {
			return false;
		}
		try {
			Directory.CreateDirectory( path );
			return true;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException ) {
			HackLogger.Warn( LogCategory, $"Invalid or inaccessible directory '{path}': {ex.Message}", ex );
			return false;
		}
	}
}