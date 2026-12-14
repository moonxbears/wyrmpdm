using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Hosting;

namespace HackPDM.Storage;

/// <summary>Opens unified settings.json in <see cref="AppDataPaths.Config"/>.</summary>
public static class AppSettingsStore
{
	public const string UiConfigKey = AppSettingsBackend.UiConfigKey;
	public static string FilePath => Path.Combine( AppDataPaths.Config, "settings.json" );

	private static readonly ConcurrentDictionary<string, Action<AppUiConfig, JsonElement>> s_sectionRecoverers = new( StringComparer.OrdinalIgnoreCase );

	internal static readonly AppSettingsBackend Backend = new(
		settingsFilePath: FilePath,
		isConfigOverridden: static () => AppDataPaths.IsConfigOverridden,
		hasUiThreadAccess: static () => UiDispatcher.Current.HasThreadAccess,
		runOnUiThreadAsync: static ( action, ct ) => UiDispatcher.Current.RunAsync( action, ct ),
		importPackagedSettings: ImportPackagedSettings,
		onGlobalDataChanged: OnGlobalDataChanged,
		fileExists: File.Exists,
		additionalSectionRecoverers: s_sectionRecoverers );

	public static void StartPreload()
	{
		Backend.StartPreload();
	}

	public static Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default )
	{
		return Backend.EnsureLoadedAsync( ct );
	}

	public static JsonFileSettingsProvider GetOrOpen()
	{
		return Backend.GetOrOpen();
	}

	public static bool Reload()
	{
		return Backend.Reload();
	}

	internal static void RegisterSectionRecoverer( string sectionName, Action<AppUiConfig, JsonElement> recover )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionName );
		ArgumentNullException.ThrowIfNull( recover );
		s_sectionRecoverers[ sectionName.Trim() ] = recover;
	}

	internal static bool UnregisterSectionRecoverer( string sectionName )
	{
		if( string.IsNullOrWhiteSpace( sectionName ) ) {
			return false;
		}
		return s_sectionRecoverers.TryRemove( sectionName.Trim(), out _ );
	}

	internal static AppUiConfig LoadUiConfig()
	{
		return Backend.LoadUiConfig();
	}

	internal static Task BeginFlushFromUiThread( CancellationToken ct = default )
	{
		return Backend.BeginFlushFromUiThread( Backend.GlobalData, ct );
	}

	internal static ValueTask DisposeAsync()
	{
		return Backend.DisposeAsync();
	}

	private static void OnGlobalDataChanged()
	{
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			cache.Invalidate( "AppSettingsStore.GlobalDataChanged" );
		} else {
			StatusBrushes.InvalidateCache();
		}
	}

	private static void ImportPackagedSettings( JsonFileSettingsProvider settings )
	{
		try {
			List<KeyValuePair<string, object?>> values = Windows.Storage.ApplicationData.Current.LocalSettings.Values
				.Where( static v => !v.Key.StartsWith( "__UNO__", StringComparison.Ordinal )
					&& !v.Key.StartsWith( "__Uno.", StringComparison.Ordinal ) )
				.Select( static v => new KeyValuePair<string, object?>(
					v.Key, AppSettingsBackend.UnwrapLocalSettingValue( v.Value ) ) )
				.ToList();
			int imported = settings.ImportMissing( values );
			if( imported > 0 ) {
				HackLogger.Info(
					"Settings", $"Imported {imported} value(s) from packaged app settings to '{settings.FilePath}'" );
			}
		} catch( Exception e ) {
			HackLogger.Debug( "Settings", $"No packaged settings to import: {e.Message}" );
		}
	}
}

/// <summary>Adapter exposing <see cref="AppSettingsStore.Backend"/> via <see cref="IUiConfigStore"/>.</summary>
public sealed class UiConfigStore : IUiConfigStore
{
	public bool IsLoaded => AppSettingsStore.Backend.IsUiConfigLoaded;

	public AppUiConfig GlobalData {
		get => AppSettingsStore.Backend.GlobalData;
		set => AppSettingsStore.Backend.GlobalData = value;
	}

	public void Save()
	{
		AppSettingsStore.Backend.SaveUiConfig( this.GlobalData );
	}

	public Task SaveAsync( CancellationToken ct = default )
	{
		return AppSettingsStore.Backend.SaveUiConfigAsync( this.GlobalData, ct );
	}

	public Task FlushAsync( CancellationToken ct = default )
	{
		return AppSettingsStore.Backend.FlushUiConfigAsync( this.GlobalData, ct );
	}

	public bool Reload()
	{
		return AppSettingsStore.Reload();
	}

	public void SaveSafe()
	{
		try {
			AppSettingsStore.Backend.QueueSaveUiConfig( this.GlobalData );
		} catch( Exception e ) {
			HackLogger.Warn( "Settings", $"Could not save UI config: {e.Message}", e );
		}
	}
}