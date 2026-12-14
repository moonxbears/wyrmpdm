using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;
using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Configuration;

/// <summary>
/// Pure C# settings persistence backend: off-UI-thread preload, UI-thread snapshot serialization,
/// monotonic serialized disk writes, unreadable-file protection, and per-section recovery.
/// </summary>
public sealed class AppSettingsBackend(
	string settingsFilePath,
	Func<bool> isConfigOverridden,
	Func<bool> hasUiThreadAccess,
	Func<Action, CancellationToken, Task> runOnUiThreadAsync,
	Action<JsonFileSettingsProvider>? importPackagedSettings = null,
	Action? onGlobalDataChanged = null,
	int debounceMs = 250,
	Func<string, bool>? fileExists = null,
	IReadOnlyDictionary<string, Action<AppUiConfig, JsonElement>>? additionalSectionRecoverers = null ) : IDisposable, IAsyncDisposable
{
	public const string UiConfigKey = "UiConfig";

	private static readonly Dictionary<string, Action<AppUiConfig, JsonElement>> s_defaultSectionRecoverers =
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

	private readonly string _settingsFilePath = settingsFilePath;
	private readonly Func<bool> _isConfigOverridden = isConfigOverridden;
	private readonly Func<bool> _hasUiThreadAccess = hasUiThreadAccess;
	private readonly Func<Action, CancellationToken, Task> _runOnUiThreadAsync = runOnUiThreadAsync;
	private readonly Action<JsonFileSettingsProvider>? _importPackagedSettings = importPackagedSettings;
	private readonly Action? _onGlobalDataChanged = onGlobalDataChanged;
	private readonly Func<string, bool>? _fileExists = fileExists;
	private readonly IReadOnlyDictionary<string, Action<AppUiConfig, JsonElement>>? _additionalSectionRecoverers = additionalSectionRecoverers;
	private readonly int _debounceMs = Math.Max( 0, debounceMs );
	private readonly Lock _openGate = new();
	private readonly Lock _preloadGate = new();
	private readonly Lock _saveGate = new();
	private readonly Lock _tasksGate = new();
	private readonly SemaphoreSlim _writeSemaphore = new( 1, 1 );
	private readonly CancellationTokenSource _lifetimeCts = new();
	private readonly HashSet<Task> _backgroundTasks = [];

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
	private int _disposed;
	private int _resourceRefs = 1;
	private int _resourcesDisposed;
	private readonly TaskCompletionSource _resourcesReleasedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );

	/// <summary>Phase 0 schema registration helper called by KernelModule prior to settings preload (replaces [ModuleInitializer]).</summary>
	public static void RegisterSchema( ISchemaRegistry schema )
	{
		ArgumentNullException.ThrowIfNull( schema );
		schema.RegisterJsonTypeInfoResolver( AppUiConfigJsonContext.Default );

		if( !schema.SettingsSchemas.TryGet( UiConfigKey, out _ ) ) {
			schema.SettingsSchemas.Add( new SettingsSectionDescriptor<AppUiConfig>(
				UiConfigKey,
				AppUiConfigJsonContext.Default.AppUiConfig,
				static () => new AppUiConfig(),
				recoverCorrupt: raw => RecoverUiConfigSections( raw, extraRecoverers: null ) ) );
		}

		foreach( KeyValuePair<string, Action<AppUiConfig, JsonElement>> pair in s_defaultSectionRecoverers ) {
			schema.RegisterUiConfigSectionRecoverer( pair.Key, pair.Value );
		}
	}

	public string FilePath => this._settingsFilePath;
	public bool IsPreloaded => Volatile.Read( ref this._settings ) is not null && Volatile.Read( ref this._globalData ) is not null;
	public bool IsUiConfigLoaded => Volatile.Read( ref this._globalData ) is not null;
	public bool IsUnreadableFileProtected => this._unreadableFileProtected;

	public AppUiConfig GlobalData {
		get => Volatile.Read( ref this._globalData ) ?? this.EnsureUiConfigLoaded( this.GetOrOpen() );
		set {
			Volatile.Write( ref this._globalData, value ?? new AppUiConfig() );
			this._onGlobalDataChanged?.Invoke();
		}
	}

	public void StartPreload()
	{
		if( !this.TryEnterActiveCall() ) {
			return;
		}
		try {
			Task<JsonFileSettingsProvider> preload = this.PreloadCoreAsync( this._lifetimeCts.Token, throwIfDisposed: false );
			this.TrackBackgroundTask( ObservePreloadAsync( preload ) );
		} finally {
			this.ReleaseResourceRef();
		}
	}

	public Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default )
	{
		return this.PreloadAsync( ct );
	}

	public Task<JsonFileSettingsProvider> PreloadAsync( CancellationToken ct = default )
	{
		return this.PreloadCoreAsync( ct, throwIfDisposed: true );
	}

	private Task<JsonFileSettingsProvider> PreloadCoreAsync( CancellationToken ct, bool throwIfDisposed )
	{
		if( !this.TryEnterActiveCall() ) {
			if( throwIfDisposed ) {
				throw new ObjectDisposedException( this.GetType().FullName );
			}
			return Task.FromCanceled<JsonFileSettingsProvider>( new CancellationToken( canceled: true ) );
		}
		try {
			if( ct.IsCancellationRequested ) {
				return Task.FromCanceled<JsonFileSettingsProvider>( ct );
			}

			Task<JsonFileSettingsProvider> task;
			lock( this._preloadGate ) {
				if( this._preloadTask is { IsFaulted: false, IsCanceled: false } existing ) {
					task = existing;
				} else {
					task = this.StartPreloadCoreAsync();
					this._preloadTask = task;
				}
			}
			return ct.CanBeCanceled ? task.WaitAsync( ct ) : task;
		} finally {
			this.ReleaseResourceRef();
		}
	}

	public JsonFileSettingsProvider GetOrOpen()
	{
		if( Volatile.Read( ref this._settings ) is { } existing ) {
			return existing;
		}
		lock( this._openGate ) {
			if( this._settings is { } existingLocked ) {
				return existingLocked;
			}
			JsonFileSettingsProvider opened = this.OpenCore();
			Volatile.Write( ref this._settings, opened );
			return opened;
		}
	}

	public AppUiConfig LoadUiConfig()
	{
		return this.LoadUiConfig( this.GetOrOpen() );
	}

	/// <summary>Reloads settings.json and UiConfig from disk, discarding any unsaved debounced snapshot.</summary>
	public bool Reload()
	{
		ObjectDisposedException.ThrowIf( !this.TryEnterActiveCall(), this );
		try {
			this.CancelPendingDebounce();

			this._writeSemaphore.Wait( this._lifetimeCts.Token );
			try {
				return this.ReloadCoreLocked();
			} finally {
				this._writeSemaphore.Release();
			}
		} finally {
			this.ReleaseResourceRef();
		}
	}

	/// <summary>Asynchronously reloads settings.json and UiConfig from disk, discarding any unsaved debounced snapshot.</summary>
	public async Task<bool> ReloadAsync( CancellationToken ct = default )
	{
		ObjectDisposedException.ThrowIf( !this.TryEnterActiveCall(), this );
		try {
			this.CancelPendingDebounce();

			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( this._lifetimeCts.Token, ct );
			await this._writeSemaphore.WaitAsync( linkedCts.Token ).ConfigureAwait( false );
			try {
				return this.ReloadCoreLocked();
			} finally {
				this._writeSemaphore.Release();
			}
		} finally {
			this.ReleaseResourceRef();
		}
	}

	private void CancelPendingDebounce()
	{
		CancellationTokenSource? debounceToCancel;
		lock( this._saveGate ) {
			this._pendingUiConfig = null;
			this._debounceDeadlineTick = 0;
			debounceToCancel = this._debounceCts;
			this._debounceCts = null;
		}
		if( debounceToCancel is not null ) {
			try {
				debounceToCancel.Cancel();
			} catch( ObjectDisposedException ) {
			}
		}
	}

	private bool ReloadCoreLocked()
	{
		JsonFileSettingsProvider settings = this.GetOrOpen();
		if( !settings.Reload() ) {
			this._unreadableFileProtected = settings.IsWriteProtected;
			return false;
		}
		this._unreadableFileProtected = settings.IsWriteProtected;
		Interlocked.Exchange( ref this._unreadableWarnLogged, 0 );
		Interlocked.Exchange( ref this._corruptBackupCreated, 0 );
		AppUiConfig reloaded = this.LoadUiConfig( settings );
		Volatile.Write( ref this._globalData, reloaded );
		this._onGlobalDataChanged?.Invoke();
		return true;
	}

	public AppUiConfig LoadUiConfig( JsonFileSettingsProvider settings )
	{
		ArgumentNullException.ThrowIfNull( settings );
		JsonElement raw = settings.Get<JsonElement>( UiConfigKey );
		if( raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ) {
			return new AppUiConfig();
		}
		if( raw.ValueKind != JsonValueKind.Object ) {
			HackLogger.Warn( "Settings", $"Unexpected JSON kind '{raw.ValueKind}' for {UiConfigKey}; using defaults." );
			this.CreateUiConfigCorruptBackupOnce();
			return new AppUiConfig();
		}

		try {
			if( raw.Deserialize<AppUiConfig>( AppUiConfig.JsonOptions ) is { } parsed ) {
				parsed.IsLoadedFromFile = true;
				return parsed;
			}
		} catch( Exception e ) when( e is JsonException or NotSupportedException ) {
			HackLogger.Warn(
				"Settings", $"Could not deserialize {UiConfigKey}; attempting per-section recovery: {e.Message}", e );
			this.CreateUiConfigCorruptBackupOnce();
			return RecoverUiConfigSections( raw, this._additionalSectionRecoverers );
		}
		return new AppUiConfig();
	}

	public void SaveUiConfig( AppUiConfig config )
	{
		ArgumentNullException.ThrowIfNull( config );
		ObjectDisposedException.ThrowIf( !this.TryEnterActiveCall(), this );
		try {
			this.RecordSnapshot( config, startWorker: false, cancelDebounce: true );
			this._writeSemaphore.Wait( this._lifetimeCts.Token );
			try {
				_ = this.TryDrainPendingLocked();
			} finally {
				this._writeSemaphore.Release();
			}
		} finally {
			this.ReleaseResourceRef();
		}
	}

	public void FlushUiConfig( AppUiConfig config )
	{
		this.SaveUiConfig( config );
	}

	public Task SaveUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
	{
		return this.FlushUiConfigAsync( config, ct );
	}

	public async Task FlushUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( config );
		ObjectDisposedException.ThrowIf( !this.TryEnterActiveCall(), this );
		try {
			await this.CaptureSnapshotOnOwnerAsync( config, startWorker: false, cancelDebounce: true, ct ).ConfigureAwait( false );
			await this.DrainPendingToDiskAsync( ct ).ConfigureAwait( false );
		} finally {
			this.ReleaseResourceRef();
		}
	}

	public async Task BeginFlushFromUiThread( AppUiConfig config, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( config );
		ObjectDisposedException.ThrowIf( !this.TryEnterActiveCall(), this );
		try {
			this.RecordSnapshot( config, startWorker: false, cancelDebounce: true );
			await this.DrainPendingToDiskAsync( ct ).ConfigureAwait( false );
		} finally {
			this.ReleaseResourceRef();
		}
	}

	public void QueueSaveUiConfig( AppUiConfig config )
	{
		ArgumentNullException.ThrowIfNull( config );
		if( !this.TryEnterActiveCall() ) {
			return;
		}
		try {
			if( this._hasUiThreadAccess() ) {
				this.RecordSnapshot( config, startWorker: true, cancelDebounce: false );
			} else {
				this.TrackBackgroundTask( this.CaptureSnapshotOnOwnerAsync(
					config, startWorker: true, cancelDebounce: false, this._lifetimeCts.Token, warnOnError: true ) );
			}
		} finally {
			this.ReleaseResourceRef();
		}
	}

	public void Dispose()
	{
		if( Interlocked.Exchange( ref this._disposed, 1 ) != 0 ) {
			return;
		}

		this.CancelPendingDebounce();
		this._lifetimeCts.Cancel();
		this.ReleaseResourceRef();
	}

	public async ValueTask DisposeAsync()
	{
		if( Interlocked.Exchange( ref this._disposed, 1 ) == 0 ) {
			this.CancelPendingDebounce();
			this._lifetimeCts.Cancel();
			this.ReleaseResourceRef();
		}

		await this._resourcesReleasedTcs.Task.ConfigureAwait( false );
	}

	public static string? TryBackUpFile( string filePath, string suffix )
	{
		return AtomicFileStore.TryBackUp( filePath, suffix, useUtcTimestamp: true );
	}

	public static object? UnwrapLocalSettingValue( object? value )
	{
		if( value is not string raw ) {
			return value;
		}
		int sep = raw.IndexOf( ':' );
		if( sep <= 0 ) {
			return raw;
		}

		ReadOnlySpan<char> payload = raw.AsSpan( sep + 1 );
		const NumberStyles FloatStyle = NumberStyles.Float | NumberStyles.AllowThousands;
		CultureInfo inv = CultureInfo.InvariantCulture;
		return raw.AsSpan( 0, sep ) switch {
			"System.String" => payload.ToString(),
			"System.Boolean" when bool.TryParse( payload, out bool b ) => b,
			"System.Int32" when int.TryParse( payload, NumberStyles.Integer, inv, out int i ) => i,
			"System.Int64" when long.TryParse( payload, NumberStyles.Integer, inv, out long l ) => l,
			"System.Double" when double.TryParse( payload, FloatStyle, inv, out double d ) => d,
			"System.Single" when float.TryParse( payload, FloatStyle, inv, out float f ) => f,
			"System.Decimal" when decimal.TryParse( payload, NumberStyles.Number, inv, out decimal m ) => m,
			_ => raw,
		};
	}

	private Task<JsonFileSettingsProvider> StartPreloadCoreAsync()
	{
		if( !this.TryRetainResources() ) {
			return Task.FromCanceled<JsonFileSettingsProvider>( new CancellationToken( canceled: true ) );
		}

		TaskCompletionSource<JsonFileSettingsProvider> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Task<JsonFileSettingsProvider> task = tcs.Task;
		CancellationToken lifetimeToken = this._lifetimeCts.Token;

		try {
			ThreadPool.UnsafeQueueUserWorkItem(
				state => {
					(AppSettingsBackend backend, TaskCompletionSource<JsonFileSettingsProvider> completion, Task<JsonFileSettingsProvider> tracked, CancellationToken token) = state;
					try {
						if( token.IsCancellationRequested ) {
							lock( backend._preloadGate ) {
								if( ReferenceEquals( backend._preloadTask, tracked ) ) {
									backend._preloadTask = null;
								}
							}
							completion.TrySetCanceled( token );
							return;
						}
						try {
							JsonFileSettingsProvider opened = backend.GetOrOpen();
							_ = backend.EnsureUiConfigLoaded( opened );
							completion.TrySetResult( opened );
						} catch( Exception ex ) {
							lock( backend._preloadGate ) {
								if( ReferenceEquals( backend._preloadTask, tracked ) ) {
									backend._preloadTask = null;
								}
							}
							completion.TrySetException( ex );
						}
					} finally {
						backend.ReleaseResourceRef();
					}
				},
				(this, tcs, task, lifetimeToken),
				preferLocal: false );
		} catch {
			this.ReleaseResourceRef();
			throw;
		}

		return task;
	}

	private JsonFileSettingsProvider OpenCore()
	{
		JsonFileSettingsProvider settings = new( this._settingsFilePath );
		bool filePresent = this._fileExists is not null ? this._fileExists( this._settingsFilePath ) : settings.Existed;
		if( settings.Errors.Count > 0 && filePresent ) {
			if( !HasUnreadableBackup( this._settingsFilePath ) ) {
				if( TryBackUpFile( this._settingsFilePath, AtomicFileStore.UnreadableBackupSuffix ) is { } backupPath ) {
					HackLogger.Warn( "Settings", $"Backed up unreadable settings file to '{backupPath}'." );
				} else {
					this._unreadableFileProtected = true;
					HackLogger.Warn(
						"Settings", $"Protecting unreadable settings file '{this._settingsFilePath}' because no backup exists." );
				}
			}
			return settings;
		}

		if( !settings.Existed && !this._isConfigOverridden() ) {
			this._importPackagedSettings?.Invoke( settings );
		}
		return settings;
	}

	private AppUiConfig EnsureUiConfigLoaded( JsonFileSettingsProvider settings )
	{
		if( Volatile.Read( ref this._globalData ) is { } existing ) {
			return existing;
		}
		AppUiConfig loaded = this.LoadUiConfig( settings );
		return Interlocked.CompareExchange( ref this._globalData, loaded, null ) ?? loaded;
	}

	private async Task CaptureSnapshotOnOwnerAsync(
		AppUiConfig config,
		bool startWorker,
		bool cancelDebounce,
		CancellationToken ct,
		bool warnOnError = false )
	{
		if( !this.TryRetainResources() ) {
			return;
		}
		try {
			if( this._hasUiThreadAccess() ) {
				this.RecordSnapshot( config, startWorker, cancelDebounce );
				return;
			}
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( this._lifetimeCts.Token, ct );
			try {
				await this._runOnUiThreadAsync( () => this.RecordSnapshot( config, startWorker, cancelDebounce ), linkedCts.Token )
					.ConfigureAwait( false );
			} catch( InvalidOperationException ) when( !warnOnError ) {
				this.RecordSnapshot( config, startWorker, cancelDebounce );
			} catch( OperationCanceledException ) when( warnOnError && linkedCts.IsCancellationRequested ) {
				// Expected on backend disposal or caller cancellation.
			} catch( Exception e ) when( warnOnError ) {
				HackLogger.Warn( "Settings", $"Could not enqueue UI config save from background thread: {e.Message}", e );
			}
		} finally {
			this.ReleaseResourceRef();
		}
	}

	private void RecordSnapshot( AppUiConfig config, bool startWorker, bool cancelDebounce )
	{
		CancellationTokenSource? debounceToCancel = null;
		JsonElement snapshot = JsonSerializer.SerializeToElement( config, AppUiConfig.JsonOptions );
		lock( this._saveGate ) {
			this._pendingUiConfig = (++this._latestSaveSeq, snapshot);
			config.IsLoadedFromFile = true;
			if( cancelDebounce ) {
				this._debounceDeadlineTick = 0;
				debounceToCancel = this._debounceCts;
				this._debounceCts = null;
			} else if( startWorker && Volatile.Read( ref this._disposed ) == 0 ) {
				this._debounceDeadlineTick = this._debounceMs > 0 ? Environment.TickCount64 + this._debounceMs : 0;
				if( ( this._scheduledWorkerTask is null || this._scheduledWorkerTask.IsCompleted ) && this.TryRetainResources() ) {
					this._scheduledWorkerTask = this.RunDebouncedWorkerAsync( this._lifetimeCts.Token );
				}
			}
		}
		if( debounceToCancel is not null ) {
			try {
				debounceToCancel.Cancel();
			} catch( ObjectDisposedException ) {
			}
		}
	}

	private async Task RunDebouncedWorkerAsync( CancellationToken lifetimeToken )
	{
		try {
			while( !lifetimeToken.IsCancellationRequested ) {
				await this.WaitForDebounceDeadlineAsync( lifetimeToken ).ConfigureAwait( false );
				await this._writeSemaphore.WaitAsync( lifetimeToken ).ConfigureAwait( false );
				try {
					if( this.TryDrainPendingLocked() ) {
						continue;
					}
					lock( this._saveGate ) {
						if( this._pendingUiConfig is null ) {
							this._scheduledWorkerTask = null;
							return;
						}
					}
				} finally {
					this._writeSemaphore.Release();
				}
			}
		} catch( OperationCanceledException ) when( lifetimeToken.IsCancellationRequested ) {
			lock( this._saveGate ) {
				this._scheduledWorkerTask = null;
			}
		} catch( Exception e ) {
			lock( this._saveGate ) {
				this._scheduledWorkerTask = null;
			}
			HackLogger.Warn( "Settings", $"Could not flush queued UI config: {e.Message}", e );
		} finally {
			this.ReleaseResourceRef();
		}
	}

	private async Task WaitForDebounceDeadlineAsync( CancellationToken lifetimeToken )
	{
		while( !lifetimeToken.IsCancellationRequested ) {
			int waitMs;
			CancellationTokenSource cts;
			lock( this._saveGate ) {
				if( this._pendingUiConfig is null ) {
					return;
				}
				long remaining = this._debounceDeadlineTick - Environment.TickCount64;
				if( remaining <= 0 ) {
					return;
				}
				waitMs = ( int )Math.Min( remaining, int.MaxValue );
				cts = CancellationTokenSource.CreateLinkedTokenSource( lifetimeToken );
				this._debounceCts = cts;
			}
			try {
				if( !await AsyncDelay.WaitAsync( waitMs, cts.Token ).ConfigureAwait( false ) ) {
					return;
				}
			} finally {
				lock( this._saveGate ) {
					if( ReferenceEquals( this._debounceCts, cts ) ) {
						this._debounceCts = null;
					}
				}
				cts.Dispose();
			}
		}
	}

	private async Task DrainPendingToDiskAsync( CancellationToken ct )
	{
		if( !this.TryRetainResources() ) {
			throw new ObjectDisposedException( this.GetType().FullName );
		}
		try {
			using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( this._lifetimeCts.Token, ct );
			await this._writeSemaphore.WaitAsync( linkedCts.Token ).ConfigureAwait( false );
			try {
				_ = this.TryDrainPendingLocked();
			} finally {
				this._writeSemaphore.Release();
			}
		} finally {
			this.ReleaseResourceRef();
		}
	}

	private void TrackBackgroundTask( Task task )
	{
		if( task.IsCompleted || !this.TryRetainResources() ) {
			return;
		}
		lock( this._tasksGate ) {
			this._backgroundTasks.Add( task );
		}
		_ = task.ContinueWith(
			static ( completed, state ) => {
				AppSettingsBackend owner = ( AppSettingsBackend )state!;
				lock( owner._tasksGate ) {
					owner._backgroundTasks.Remove( completed );
				}
				owner.ReleaseResourceRef();
			},
			this,
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default );
	}

	private bool TryEnterActiveCall()
	{
		if( !this.TryRetainResources() ) {
			return false;
		}
		if( Volatile.Read( ref this._disposed ) != 0 ) {
			this.ReleaseResourceRef();
			return false;
		}
		return true;
	}

	private bool TryRetainResources()
	{
		while( true ) {
			int current = Volatile.Read( ref this._resourceRefs );
			if( current <= 0 ) {
				return false;
			}
			if( Interlocked.CompareExchange( ref this._resourceRefs, current + 1, current ) == current ) {
				return true;
			}
		}
	}

	private void ReleaseResourceRef()
	{
		if( Interlocked.Decrement( ref this._resourceRefs ) == 0 ) {
			this.DisposeResourcesOnce();
		}
	}

	private void DisposeResourcesOnce()
	{
		if( Interlocked.Exchange( ref this._resourcesDisposed, 1 ) != 0 ) {
			return;
		}
		this._writeSemaphore.Dispose();
		this._lifetimeCts.Dispose();
		this._resourcesReleasedTcs.TrySetResult();
	}

	private static async Task ObservePreloadAsync( Task<JsonFileSettingsProvider> preload )
	{
		try {
			_ = await preload.ConfigureAwait( false );
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "Settings", $"Background settings preload failed: {ex.Message}", ex );
		}
	}

	private bool TryDrainPendingLocked()
	{
		(long Seq, JsonElement Snapshot)? work;
		lock( this._saveGate ) {
			work = this._pendingUiConfig;
			this._pendingUiConfig = null;
		}
		if( work is not { Seq: long seq, Snapshot: JsonElement snapshot } ) {
			return false;
		}
		if( seq > Volatile.Read( ref this._lastWrittenSeq ) ) {
			this.WriteUiConfigLocked( this.GetOrOpen(), snapshot );
			Volatile.Write( ref this._lastWrittenSeq, seq );
		}
		return true;
	}

	private void WriteUiConfigLocked( JsonFileSettingsProvider settings, JsonElement element )
	{
		bool filePresent = this._fileExists is not null ? this._fileExists( this._settingsFilePath ) : settings.Existed;
		if( this._unreadableFileProtected && filePresent ) {
			if( Interlocked.Exchange( ref this._unreadableWarnLogged, 1 ) == 0 ) {
				HackLogger.Warn(
					"Settings", $"Skipping UiConfig save because unreadable '{this._settingsFilePath}' could not be backed up." );
			}
			return;
		}
		settings.Set( UiConfigKey, element );
	}

	private static AppUiConfig RecoverUiConfigSections(
		JsonElement raw,
		IReadOnlyDictionary<string, Action<AppUiConfig, JsonElement>>? extraRecoverers )
	{
		AppUiConfig recovered = new() { IsLoadedFromFile = true };
		foreach( JsonProperty prop in raw.EnumerateObject() ) {
			Action<AppUiConfig, JsonElement>? apply = null;
			if( extraRecoverers is null || !extraRecoverers.TryGetValue( prop.Name, out apply ) ) {
				s_defaultSectionRecoverers.TryGetValue( prop.Name, out apply );
			}
			if( apply is null ) {
				( recovered.ExtensionData ??= new( StringComparer.Ordinal ) )[ prop.Name ] = prop.Value.Clone();
				continue;
			}
			try {
				apply( recovered, prop.Value );
			} catch( Exception ex ) when( ex is JsonException or NotSupportedException ) {
				HackLogger.Warn(
					"Settings", $"Resetting corrupt {UiConfigKey} section '{prop.Name}' to defaults: {ex.Message}", ex );
			}
		}
		return recovered;
	}

	private static Action<AppUiConfig, JsonElement> Section<T>( Action<AppUiConfig, T> assign ) where T : class
	{
		return ( cfg, el ) => {
			if( el.Deserialize<T>( AppUiConfig.JsonOptions ) is { } val ) {
				assign( cfg, val );
			}
		};
	}

	private void CreateUiConfigCorruptBackupOnce()
	{
		if( Interlocked.Exchange( ref this._corruptBackupCreated, 1 ) == 0
			&& TryBackUpFile( this._settingsFilePath, AtomicFileStore.CorruptUiConfigBackupSuffix ) is { } backupPath ) {
			HackLogger.Warn( "Settings", $"Backed up settings with corrupt {UiConfigKey} to '{backupPath}'." );
		}
	}

	private static bool HasUnreadableBackup( string filePath )
	{
		return AtomicFileStore.HasBackup( filePath, AtomicFileStore.UnreadableBackupSuffix );
	}
}