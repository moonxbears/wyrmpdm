using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;

namespace HackPDM.Presentation.Configuration;

/// <summary>
/// Pure C# settings persistence backend: off-UI-thread preload, UI-thread snapshot serialization,
/// monotonic serialized disk writes, unreadable-file protection, per-section recovery, and legacy migration.
/// </summary>
public sealed class AppSettingsBackend(
	string settingsFilePath,
	string legacyAppConfigPath,
	Func<bool> isConfigOverridden,
	Func<bool> hasUiThreadAccess,
	Func<Action, CancellationToken, Task> runOnUiThreadAsync,
	Action<JsonFileSettingsProvider>? importPackagedSettings = null,
	Action? onGlobalDataChanged = null,
	int debounceMs = 250 )
{
	public const string UiConfigKey = "UiConfig";

#pragma warning disable CA2255
	[ModuleInitializer]
	internal static void RegisterJsonContext()
		=> JsonFileSettingsProvider.RegisterTypeInfoResolver( AppUiConfigJsonContext.Default );
#pragma warning restore CA2255

	private static readonly Dictionary<string, Action<AppUiConfig, JsonElement>> SectionRecoverers =
		new( StringComparer.OrdinalIgnoreCase )
		{
			[ "WindowSettings" ] = Section<WindowSettingsData>( static ( c, v ) => c.Win = v ),
			[ "OdooEntryColors" ] = Section<ColorSettingsData>( static ( c, v ) => c.EColors = v ),
			[ "ColumnSettings" ] = Section<OdooEntryColumns>( static ( c, v ) => c.ColumnsSettings = v ),
			[ nameof( AppUiConfig.WorkspaceLayout ) ] =
				Section<WorkspaceLayoutSettings>( static ( c, v ) => c.WorkspaceLayout = v ),
			[ nameof( AppUiConfig.Display ) ] =
				Section<DisplaySettings>( static ( c, v ) => c.Display = v ),
		};

	private readonly int _debounceMs = Math.Max( 0, debounceMs );
	private readonly Lock _openGate = new();
	private readonly Lock _preloadGate = new();
	private readonly Lock _saveGate = new();
	private readonly SemaphoreSlim _writeSemaphore = new( 1, 1 );

	private JsonFileSettingsProvider? _settings;
	private Task<JsonFileSettingsProvider>? _preloadTask;
	private AppUiConfig? _globalData;
	private (long Seq, JsonElement Snapshot)? _pendingUiConfig;
	private long _latestSaveSeq;
	private long _lastWrittenSeq;
	private Task? _scheduledWorkerTask;
	private CancellationTokenSource? _debounceCts;
	private long _debounceDeadlineTick;
	private volatile bool _unreadableFileProtected;
	private int _unreadableWarnLogged;
	private int _corruptBackupCreated;

	public string FilePath => settingsFilePath;
	public bool IsPreloaded => Volatile.Read( ref _settings ) is not null && Volatile.Read( ref _globalData ) is not null;
	public bool IsUiConfigLoaded => Volatile.Read( ref _globalData ) is not null;
	public bool IsUnreadableFileProtected => _unreadableFileProtected;

	public AppUiConfig GlobalData
	{
		get => Volatile.Read( ref _globalData ) ?? EnsureUiConfigLoaded( GetOrOpen() );
		set
		{
			Volatile.Write( ref _globalData, value ?? new AppUiConfig() );
			onGlobalDataChanged?.Invoke();
		}
	}

	public void StartPreload() => _ = PreloadAsync();
	public Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default ) => PreloadAsync( ct );

	public Task<JsonFileSettingsProvider> PreloadAsync( CancellationToken ct = default )
	{
		if( ct.IsCancellationRequested )
			return Task.FromCanceled<JsonFileSettingsProvider>( ct );

		Task<JsonFileSettingsProvider> task;
		lock( _preloadGate )
		{
			if( _preloadTask is { IsFaulted: false, IsCanceled: false } existing )
				task = existing;
			else
			{
				task = StartPreloadCoreAsync();
				_preloadTask = task;
			}
		}
		return ct.CanBeCanceled ? task.WaitAsync( ct ) : task;
	}

	public JsonFileSettingsProvider GetOrOpen()
	{
		if( Volatile.Read( ref _settings ) is { } existing )
			return existing;
		lock( _openGate )
		{
			if( _settings is { } existingLocked )
				return existingLocked;
			JsonFileSettingsProvider opened = OpenCore();
			Volatile.Write( ref _settings, opened );
			return opened;
		}
	}

	public AppUiConfig LoadUiConfig() => LoadUiConfig( GetOrOpen() );

	/// <summary>Reloads settings.json and UiConfig from disk, discarding any unsaved debounced snapshot.</summary>
	public bool Reload()
	{
		CancellationTokenSource? debounceToCancel;
		lock( _saveGate )
		{
			_pendingUiConfig = null;
			_debounceDeadlineTick = 0;
			debounceToCancel = _debounceCts;
			_debounceCts = null;
		}
		if( debounceToCancel is not null )
		{
			debounceToCancel.Cancel();
			debounceToCancel.Dispose();
		}

		_writeSemaphore.Wait();
		try
		{
			JsonFileSettingsProvider settings = GetOrOpen();
			if( !settings.Reload() )
			{
				_unreadableFileProtected = settings.IsWriteProtected;
				return false;
			}
			_unreadableFileProtected = settings.IsWriteProtected;
			Interlocked.Exchange( ref _unreadableWarnLogged, 0 );
			Interlocked.Exchange( ref _corruptBackupCreated, 0 );
			AppUiConfig reloaded = LoadUiConfig( settings );
			Volatile.Write( ref _globalData, reloaded );
		}
		finally
		{
			_writeSemaphore.Release();
		}

		onGlobalDataChanged?.Invoke();
		return true;
	}

	public AppUiConfig LoadUiConfig( JsonFileSettingsProvider settings )
	{
		JsonElement raw = settings.Get<JsonElement>( UiConfigKey );
		if( raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null )
			return new AppUiConfig();
		if( raw.ValueKind != JsonValueKind.Object )
		{
			HackLogger.Warn( "Settings", $"Unexpected JSON kind '{raw.ValueKind}' for {UiConfigKey}; using defaults." );
			CreateUiConfigCorruptBackupOnce();
			return new AppUiConfig();
		}

		try
		{
			if( raw.Deserialize<AppUiConfig>( AppUiConfig.JsonOptions ) is { } parsed )
			{
				parsed.IsLoadedFromFile = true;
				return parsed;
			}
		}
		catch( Exception e ) when( e is JsonException or NotSupportedException )
		{
			HackLogger.Warn(
				"Settings", $"Could not deserialize {UiConfigKey}; attempting per-section recovery: {e.Message}", e );
			CreateUiConfigCorruptBackupOnce();
			return RecoverUiConfigSections( raw );
		}
		return new AppUiConfig();
	}

	public void SaveUiConfig( AppUiConfig config )
	{
		CaptureSnapshotOnOwnerAsync( config, startWorker: false, cancelDebounce: true, CancellationToken.None )
			.GetAwaiter().GetResult();
		DrainPendingToDiskAsync( CancellationToken.None ).GetAwaiter().GetResult();
	}

	public void FlushUiConfig( AppUiConfig config ) => SaveUiConfig( config );
	public Task SaveUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
		=> FlushUiConfigAsync( config, ct );

	public async Task FlushUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
	{
		await CaptureSnapshotOnOwnerAsync( config, startWorker: false, cancelDebounce: true, ct ).ConfigureAwait( false );
		await Task.Run( () => DrainPendingToDiskAsync( ct ), ct ).ConfigureAwait( false );
	}

	public Task BeginFlushFromUiThread( AppUiConfig config, CancellationToken ct = default )
	{
		RecordSnapshot( config, startWorker: false, cancelDebounce: true );
		return Task.Run( () => DrainPendingToDiskAsync( ct ), ct );
	}

	public void QueueSaveUiConfig( AppUiConfig config )
	{
		if( hasUiThreadAccess() )
			RecordSnapshot( config, startWorker: true, cancelDebounce: false );
		else
			_ = CaptureSnapshotOnOwnerAsync(
				config, startWorker: true, cancelDebounce: false, CancellationToken.None, warnOnError: true );
	}

	public static string? TryBackUpFile( string filePath, string suffix )
		=> AtomicFileStore.TryBackUp( filePath, suffix, useUtcTimestamp: true );

	public static object? UnwrapLocalSettingValue( object? value )
	{
		if( value is not string raw )
			return value;
		int sep = raw.IndexOf( ':' );
		if( sep <= 0 )
			return raw;

		ReadOnlySpan<char> payload = raw.AsSpan( sep + 1 );
		const NumberStyles floatStyle = NumberStyles.Float | NumberStyles.AllowThousands;
		CultureInfo inv = CultureInfo.InvariantCulture;
		return raw.AsSpan( 0, sep ) switch
		{
			"System.String" => payload.ToString(),
			"System.Boolean" when bool.TryParse( payload, out bool b ) => b,
			"System.Int32" when int.TryParse( payload, NumberStyles.Integer, inv, out int i ) => i,
			"System.Int64" when long.TryParse( payload, NumberStyles.Integer, inv, out long l ) => l,
			"System.Double" when double.TryParse( payload, floatStyle, inv, out double d ) => d,
			"System.Single" when float.TryParse( payload, floatStyle, inv, out float f ) => f,
			"System.Decimal" when decimal.TryParse( payload, NumberStyles.Number, inv, out decimal m ) => m,
			_ => raw,
		};
	}

	private Task<JsonFileSettingsProvider> StartPreloadCoreAsync()
	{
		Task<JsonFileSettingsProvider>? created = null;
		created = Task.Run( () =>
		{
			try
			{
				JsonFileSettingsProvider opened = GetOrOpen();
				_ = EnsureUiConfigLoaded( opened );
				return opened;
			}
			catch
			{
				lock( _preloadGate )
				{
					if( ReferenceEquals( _preloadTask, created ) )
						_preloadTask = null;
				}
				throw;
			}
		} );
		return created;
	}

	private JsonFileSettingsProvider OpenCore()
	{
		JsonFileSettingsProvider settings = new( settingsFilePath );
		if( settings.Errors.Count > 0 && File.Exists( settingsFilePath ) )
		{
			if( !HasUnreadableBackup( settingsFilePath ) )
			{
				if( TryBackUpFile( settingsFilePath, AtomicFileStore.UnreadableBackupSuffix ) is { } backupPath )
					HackLogger.Warn( "Settings", $"Backed up unreadable settings file to '{backupPath}'." );
				else
				{
					_unreadableFileProtected = true;
					HackLogger.Warn(
						"Settings", $"Protecting unreadable settings file '{settingsFilePath}' because no backup exists." );
				}
			}
			return settings;
		}

		if( !settings.Existed && !isConfigOverridden() )
			importPackagedSettings?.Invoke( settings );
		if( !settings.Existed && settings.Errors.Count == 0 && !settings.Contains( UiConfigKey ) )
			TryImportLegacyAppConfig( settings );
		return settings;
	}

	private AppUiConfig EnsureUiConfigLoaded( JsonFileSettingsProvider settings )
	{
		if( Volatile.Read( ref _globalData ) is { } existing )
			return existing;
		AppUiConfig loaded = LoadUiConfig( settings );
		return Interlocked.CompareExchange( ref _globalData, loaded, null ) ?? loaded;
	}

	private async Task CaptureSnapshotOnOwnerAsync(
		AppUiConfig config,
		bool startWorker,
		bool cancelDebounce,
		CancellationToken ct,
		bool warnOnError = false )
	{
		if( hasUiThreadAccess() )
		{
			RecordSnapshot( config, startWorker, cancelDebounce );
			return;
		}
		try
		{
			await runOnUiThreadAsync( () => RecordSnapshot( config, startWorker, cancelDebounce ), ct )
				.ConfigureAwait( false );
		}
		catch( InvalidOperationException ) when( !warnOnError )
		{
			RecordSnapshot( config, startWorker, cancelDebounce );
		}
		catch( Exception e ) when( warnOnError )
		{
			HackLogger.Warn( "Settings", $"Could not enqueue UI config save from background thread: {e.Message}", e );
		}
	}

	private void RecordSnapshot( AppUiConfig config, bool startWorker, bool cancelDebounce )
	{
		CancellationTokenSource? debounceToCancel = null;
		JsonElement snapshot = JsonSerializer.SerializeToElement( config, AppUiConfig.JsonOptions );
		lock( _saveGate )
		{
			_pendingUiConfig = ( ++_latestSaveSeq, snapshot );
			config.IsLoadedFromFile = true;
			if( cancelDebounce )
			{
				_debounceDeadlineTick = 0;
				debounceToCancel = _debounceCts;
				_debounceCts = null;
			}
			else if( startWorker )
			{
				_debounceDeadlineTick = _debounceMs > 0 ? Environment.TickCount64 + _debounceMs : 0;
				if( _scheduledWorkerTask is null || _scheduledWorkerTask.IsCompleted )
					_scheduledWorkerTask = Task.Run( RunDebouncedWorkerAsync );
			}
		}
		if( debounceToCancel is not null )
		{
			debounceToCancel.Cancel();
			debounceToCancel.Dispose();
		}
	}

	private async Task RunDebouncedWorkerAsync()
	{
		try
		{
			while( true )
			{
				await WaitForDebounceDeadlineAsync().ConfigureAwait( false );
				await _writeSemaphore.WaitAsync().ConfigureAwait( false );
				try
				{
					if( TryDrainPendingLocked() )
						continue;
					lock( _saveGate )
					{
						if( _pendingUiConfig is null )
						{
							_scheduledWorkerTask = null;
							return;
						}
					}
				}
				finally
				{
					_writeSemaphore.Release();
				}
			}
		}
		catch( Exception e )
		{
			lock( _saveGate )
				_scheduledWorkerTask = null;
			HackLogger.Warn( "Settings", $"Could not flush queued UI config: {e.Message}", e );
		}
	}

	private async Task WaitForDebounceDeadlineAsync()
	{
		while( true )
		{
			int waitMs;
			CancellationTokenSource cts;
			lock( _saveGate )
			{
				if( _pendingUiConfig is null )
					return;
				long remaining = _debounceDeadlineTick - Environment.TickCount64;
				if( remaining <= 0 )
					return;
				waitMs = (int)Math.Min( remaining, int.MaxValue );
				cts = new CancellationTokenSource();
				_debounceCts = cts;
			}
			try
			{
				if( !await AsyncDelay.WaitAsync( waitMs, cts.Token ).ConfigureAwait( false ) )
					return;
			}
			finally
			{
				bool shouldDispose;
				lock( _saveGate )
				{
					shouldDispose = ReferenceEquals( _debounceCts, cts );
					if( shouldDispose )
						_debounceCts = null;
				}
				if( shouldDispose )
					cts.Dispose();
			}
		}
	}

	private async Task DrainPendingToDiskAsync( CancellationToken ct )
	{
		await _writeSemaphore.WaitAsync( ct ).ConfigureAwait( false );
		try
		{
			_ = TryDrainPendingLocked();
		}
		finally
		{
			_writeSemaphore.Release();
		}
	}

	private bool TryDrainPendingLocked()
	{
		(long Seq, JsonElement Snapshot)? work;
		lock( _saveGate )
		{
			work = _pendingUiConfig;
			_pendingUiConfig = null;
		}
		if( work is not { Seq: long seq, Snapshot: JsonElement snapshot } )
			return false;
		if( seq > Volatile.Read( ref _lastWrittenSeq ) )
		{
			WriteUiConfigLocked( GetOrOpen(), snapshot );
			Volatile.Write( ref _lastWrittenSeq, seq );
		}
		return true;
	}

	private void WriteUiConfigLocked( JsonFileSettingsProvider settings, JsonElement element )
	{
		if( _unreadableFileProtected && File.Exists( settingsFilePath ) )
		{
			if( Interlocked.Exchange( ref _unreadableWarnLogged, 1 ) == 0 )
			{
				HackLogger.Warn(
					"Settings", $"Skipping UiConfig save because unreadable '{settingsFilePath}' could not be backed up." );
			}
			return;
		}
		settings.Set( UiConfigKey, element );
	}

	private static AppUiConfig RecoverUiConfigSections( JsonElement raw )
	{
		AppUiConfig recovered = new() { IsLoadedFromFile = true };
		foreach( JsonProperty prop in raw.EnumerateObject() )
		{
			if( !SectionRecoverers.TryGetValue( prop.Name, out var apply ) )
			{
				( recovered.ExtensionData ??= new( StringComparer.Ordinal ) )[ prop.Name ] = prop.Value.Clone();
				continue;
			}
			try
			{
				apply( recovered, prop.Value );
			}
			catch( Exception ex ) when( ex is JsonException or NotSupportedException )
			{
				HackLogger.Warn(
					"Settings", $"Resetting corrupt {UiConfigKey} section '{prop.Name}' to defaults: {ex.Message}", ex );
			}
		}
		return recovered;
	}

	private static Action<AppUiConfig, JsonElement> Section<T>( Action<AppUiConfig, T> assign ) where T : class
		=> ( cfg, el ) =>
		{
			if( el.Deserialize<T>( AppUiConfig.JsonOptions ) is { } val )
				assign( cfg, val );
		};

	private void CreateUiConfigCorruptBackupOnce()
	{
		if( Interlocked.Exchange( ref _corruptBackupCreated, 1 ) == 0
			&& TryBackUpFile( settingsFilePath, AtomicFileStore.CorruptUiConfigBackupSuffix ) is { } backupPath )
			HackLogger.Warn( "Settings", $"Backed up settings with corrupt {UiConfigKey} to '{backupPath}'." );
	}

	private static bool HasUnreadableBackup( string filePath )
		=> AtomicFileStore.HasBackup( filePath, AtomicFileStore.UnreadableBackupSuffix );

	private void TryImportLegacyAppConfig( JsonFileSettingsProvider settings )
	{
		try
		{
			if( !File.Exists( legacyAppConfigPath ) )
				return;
			string json = File.ReadAllText( legacyAppConfigPath );
			if( JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions ) is not { } legacy )
				return;
			settings.Set( UiConfigKey, JsonSerializer.SerializeToElement( legacy, AppUiConfig.JsonOptions ) );
			HackLogger.Info(
				"Settings", $"Migrated legacy UI config from '{legacyAppConfigPath}' into '{settings.FilePath}'." );

			string migratedPath = $"{legacyAppConfigPath}.migrated";
			if( File.Exists( migratedPath ) )
				migratedPath = UniquePath( $"{migratedPath}-{DateTime.UtcNow:yyyyMMdd-HHmmss}" );
			File.Move( legacyAppConfigPath, migratedPath );
		}
		catch( Exception e ) when( e is JsonException or IOException or UnauthorizedAccessException )
		{
			HackLogger.Warn( "Settings", $"Legacy AppConfig.json could not be migrated: {e.Message}", e );
		}
	}

	private static string UniquePath( string candidate )
		=> File.Exists( candidate ) ? $"{candidate}-{Guid.NewGuid():N}" : candidate;
}
