using System.Threading.Channels;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

/// <summary>Debounces and merges rapid OS file events per path before dispatching.</summary>
public sealed class LocalChangeBatcher( TimeSpan quiet )
{
	private readonly Dictionary<string, (LocalChangeKind? Kind, DateTime Due, bool IsDirectory)> _pending =
		new( PwaPaths.PathComparer );
	private readonly List<string> _dueKeys = [];

	public int PendingCount => _pending.Count;

	public void Clear()
	{
		_pending.Clear();
		_dueKeys.Clear();
	}

	public void Add( string path, LocalChangeKind kind, DateTime now, bool isDirectory = false )
	{
		(LocalChangeKind? merged, bool knownDir) = _pending.TryGetValue( path, out var earlier )
			? (Merge( earlier.Kind, kind ), earlier.IsDirectory || isDirectory)
			: (( LocalChangeKind? )kind, isDirectory);
		_pending[ path ] = (merged, now + quiet, knownDir);
	}

	public static LocalChangeKind? Merge( LocalChangeKind? earlier, LocalChangeKind later ) => (earlier, later) switch {
		(null, _ ) => later,
		(LocalChangeKind.Created, LocalChangeKind.Deleted ) => null,
		(LocalChangeKind.Created, _ ) => LocalChangeKind.Created,
		(LocalChangeKind.Updated, LocalChangeKind.Created ) => LocalChangeKind.Created,
		(LocalChangeKind.Deleted, LocalChangeKind.Created ) => LocalChangeKind.Updated,
		(_, LocalChangeKind.Deleted ) => LocalChangeKind.Deleted,
		_ => LocalChangeKind.Updated,
	};

	public List<LocalFileChange> TakeDue( DateTime now )
	{
		if( _pending.Count == 0 )
			return [];
		_dueKeys.Clear();
		List<LocalFileChange>? due = null;
		foreach( var (path, (kind, dueAt, isDir)) in _pending ) {
			if( dueAt > now )
				continue;
			_dueKeys.Add( path );
			if( kind is { } k )
				( due ??= [] ).Add( new( path, k, isDir ) );
		}
		foreach( string key in _dueKeys )
			_pending.Remove( key );
		_dueKeys.Clear();
		return due ?? [];
	}
}

/// <summary>Watches the local workspace folder and emits debounced change batches.</summary>
public sealed class LocalFileWatcher : ILocalFileWatcher, IDisposable
{
	private const int MaxScannedInNewFolder = 1000;
	internal const int MaxPendingChanges = 200;
	private const int OverflowCooldownMs = 1500;
	private const int BurstSettleMs = 800;
	private const int MaxRecoveryAttempts = 5;
	private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds( 400 );

	private readonly Lock _gate = new();
	private readonly Lock _flushDispatchLock = new();
	private readonly LocalChangeBatcher _batcher = new( Quiet );
	private readonly IWatcherNoiseFilterRegistry _noiseFilters;
	private readonly Timer _flush;
	private readonly Timer _burstSettle;
	private readonly CancellationTokenSource _lifecycleCts = new();
	private readonly Channel<(string Path, long Generation)> _folderScanChannel = Channel.CreateBounded<(string Path, long Generation)>(
		new BoundedChannelOptions( MaxPendingChanges )
		{
			SingleReader = true,
			SingleWriter = false,
			FullMode = BoundedChannelFullMode.DropOldest,
		} );
	private Task? _folderScanTask;
	private Task? _recoveryTask;
	private CancellationTokenSource? _watchCts;
	private FileSystemWatcher? _watcher;
	private string? _folder;
	private long _watchGeneration;
	private bool _folderScanStarted;
	private bool _flushArmed;
	private bool _burstActive;
	private bool _trailingOverflowNeeded;
	private bool _disposed;
	private long _lastOverflowEmitTick = long.MinValue / 2;
	private int _consecutiveOverflows;
	private long _recoveryGeneration;
	private int _suspendCount;

	public event Action<IReadOnlyList<LocalFileChange>>? Changed;
	public event Action? Overflowed;

	public LocalFileWatcher() : this( noiseFilters: null )
	{
	}

	public LocalFileWatcher( IWatcherNoiseFilterRegistry? noiseFilters )
	{
		this._noiseFilters = noiseFilters ?? new WatcherNoiseFilterRegistry();
		this._flush = new Timer( _ => this.Flush(), null, Timeout.Infinite, Timeout.Infinite );
		this._burstSettle = new Timer( _ => this.EndBurst(), null, Timeout.Infinite, Timeout.Infinite );
	}

	private bool IsSuspended => Volatile.Read( ref _suspendCount ) > 0;

	public IDisposable Suspend()
	{
		// Lock ordering is always _flushDispatchLock -> _gate (matching Flush/Dispose)
		// so Suspend waits for any in-flight Changed dispatch to finish before returning
		// and pauses timers without dropping already-queued _batcher events.
		lock( _flushDispatchLock ) {
			lock( _gate ) {
				if( Interlocked.Increment( ref _suspendCount ) == 1 ) {
					if( _watcher is not null ) {
						try {
							_watcher.EnableRaisingEvents = false;
						} catch( ObjectDisposedException ) {
						}
					}
					PauseTimersLocked();
				}
			}
		}
		return new DisposeAction( ResumeFromSuspend );
	}

	public void Watch( string? folder )
	{
		string? normalized = null;
		if( !string.IsNullOrWhiteSpace( folder ) ) {
			try {
				normalized = Path.GetFullPath( folder.Trim() );
			} catch( Exception e ) {
				HackLogger.Warn( "FileWatcher", $"Invalid watch folder '{folder}': {e.Message}", e );
				return;
			}
		}

		lock( _gate ) {
			if( _disposed || ( string.Equals( normalized, _folder, PwaPaths.PathComparison ) && _watcher is not null ) )
				return;
			StopWatchingLocked();
			if( !string.IsNullOrEmpty( normalized ) )
				StartWatchingLocked( normalized, createIfMissing: true );
		}
	}

	public static bool IsNoise( string path )
	{
		ReadOnlySpan<char> name = Path.GetFileName( path.AsSpan() );
		return name.IsEmpty
			|| name.StartsWith( "~$", StringComparison.Ordinal )
			|| name.StartsWith( ".~lock", StringComparison.Ordinal )
			|| name[ ^1 ] == '~'
			|| name.EndsWith( ".tmp", StringComparison.OrdinalIgnoreCase )
			|| name.EndsWith( ".swp", StringComparison.OrdinalIgnoreCase );
	}

	public void Dispose()
	{
		CancellationTokenSource? watchCts;
		lock( this._flushDispatchLock ) {
			lock( this._gate ) {
				if( this._disposed )
					return;
				this._disposed = true;
				watchCts = this._watchCts;
				this._watchCts = null;
				this.StopWatchingLocked();
				this.ResetBatchAndTimersLocked();
				this._flush.Dispose();
				this._burstSettle.Dispose();
			}
		}

		this._folderScanChannel.Writer.TryComplete();
		this._lifecycleCts.Cancel();
		if( watchCts is not null ) {
			try {
				watchCts.Cancel();
			} catch( ObjectDisposedException ) {
			}
			watchCts.Dispose();
		}
		this._lifecycleCts.Dispose();
	}

	internal bool HasActiveWatchCtsForTest => Volatile.Read( ref this._watchCts ) is not null;
	internal Action? OnWatcherInitForTest { get; set; }

	internal void SimulateChangeForTest( string path, LocalChangeKind kind, bool isDirectory = false )
		=> this.Add( path, kind, isDirectory );

	internal void TriggerFlushForTest() => this.Flush();

	private void ResumeFromSuspend()
	{
		lock( _gate ) {
			if( Interlocked.Decrement( ref _suspendCount ) != 0 || _disposed )
				return;

			bool resumed = false;
			if( _watcher is not null ) {
				try {
					_watcher.EnableRaisingEvents = true;
					resumed = true;
				} catch( Exception e ) {
					HackLogger.Warn( "FileWatcher", $"Could not resume watcher for '{_folder}': {e.Message}", e );
					DisposeWatcherLocked();
				}
			}
			if( !resumed && !string.IsNullOrEmpty( _folder ) )
				StartWatchingLocked( _folder, createIfMissing: false );

			if( _burstActive ) {
				_burstSettle.Change( BurstSettleMs, Timeout.Infinite );
			} else if( _batcher.PendingCount > 0 && !_flushArmed ) {
				_flushArmed = true;
				_flush.Change( Quiet / 2, Quiet / 2 );
			}
		}
	}

	private void StartWatchingLocked( string folder, bool createIfMissing )
	{
		FileSystemWatcher? watcher = null;
		CancellationTokenSource? watchCts = null;
		try {
			if( createIfMissing )
				Directory.CreateDirectory( folder );
			else if( !Directory.Exists( folder ) )
				return;

			long gen = Interlocked.Increment( ref this._watchGeneration );
			watchCts = CancellationTokenSource.CreateLinkedTokenSource( this._lifecycleCts.Token );
			watcher = new( folder ) {
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
					| NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime,
				InternalBufferSize = 64 * 1024,
			};
			watcher.Created += ( _, e ) => this.HandlePathEvent( e.FullPath, LocalChangeKind.Created, gen );
			watcher.Changed += ( _, e ) => this.HandlePathEvent( e.FullPath, LocalChangeKind.Updated, gen );
			watcher.Deleted += ( _, e ) => this.HandlePathEvent( e.FullPath, LocalChangeKind.Deleted, gen );
			watcher.Renamed += ( _, e ) => this.HandleRenamedEvent( e.OldFullPath, e.FullPath, gen );
			watcher.Error += ( _, e ) => this.OnWatcherError( folder, watcher, e.GetException() );
			this.OnWatcherInitForTest?.Invoke();
			watcher.EnableRaisingEvents = !this.IsSuspended;
			this._watchCts = watchCts;
			this._watcher = watcher;
			this._folder = folder;
		} catch( Exception e ) {
			watcher?.Dispose();
			watchCts?.Dispose();
			HackLogger.Warn( "FileWatcher", $"File watcher could not watch '{folder}': {e.Message}", e );
		}
	}

	private void HandleRenamedEvent( string oldPath, string newPath, long gen )
	{
		if( this.ShouldIgnoreEvent( gen ) )
			return;
		bool isDir = Directory.Exists( newPath );
		this.Add( oldPath, LocalChangeKind.Deleted, isDir, gen );
		this.Add( newPath, LocalChangeKind.Created, isDir, gen );
		if( isDir )
			this.EnqueueFolderScan( newPath, gen );
	}

	private void HandlePathEvent( string path, LocalChangeKind kind, long gen )
	{
		if( this.ShouldIgnoreEvent( gen ) )
			return;
		bool isDir = kind != LocalChangeKind.Deleted && Directory.Exists( path );
		if( kind == LocalChangeKind.Updated && isDir )
			return;
		this.Add( path, kind, isDir, gen );
		if( kind == LocalChangeKind.Created && isDir )
			this.EnqueueFolderScan( path, gen );
	}

	private void OnWatcherError( string folder, FileSystemWatcher failedWatcher, Exception ex )
	{
		bool suspended;
		bool shouldRecover = false;
		bool emitOverflowNow = false;
		int recoveryDelayMs = 1000;
		long recoveryGen = 0;
		CancellationToken watchToken = CancellationToken.None;
		lock( this._gate ) {
			if( this._disposed || !ReferenceEquals( this._watcher, failedWatcher ) )
				return;

			suspended = this.IsSuspended;
			this.DisposeWatcherLocked();
			if( !suspended ) {
				long currentGen = Volatile.Read( ref this._watchGeneration );
				if( this._watchCts is not null && this._recoveryGeneration != currentGen ) {
					this._recoveryGeneration = currentGen;
					recoveryGen = currentGen;
					watchToken = this._watchCts.Token;
					shouldRecover = true;
				}
				this._consecutiveOverflows = Math.Min( this._consecutiveOverflows + 1, 4 );
				recoveryDelayMs = Math.Min( 3000, 1000 * ( 1 << Math.Min( this._consecutiveOverflows - 1, 2 ) ) );
				this.EnterBurstLocked( Math.Max( BurstSettleMs, recoveryDelayMs + 250 ), out emitOverflowNow );
			}
		}

		if( suspended )
			return;
		if( emitOverflowNow ) {
			HackLogger.Warn( "FileWatcher",
				$"File watcher error for '{folder}': {ex.Message}; triggering resync and restarting watch", ex );
			this.Overflowed?.Invoke();
		}
		if( shouldRecover ) {
			Task recovery = this.RecoverWatcherAsync( folder, recoveryDelayMs, recoveryGen, watchToken );
			lock( this._gate ) {
				if( !this._disposed )
					this._recoveryTask = recovery;
			}
		}
	}

	private async Task RecoverWatcherAsync( string folder, int delayMs, long expectedGeneration, CancellationToken token )
	{
		try {
			for( int attempt = 0; attempt < MaxRecoveryAttempts; attempt++ ) {
				await Task.Delay( delayMs, token ).ConfigureAwait( false );
				lock( this._gate ) {
					if( this._disposed
						|| token.IsCancellationRequested
						|| Volatile.Read( ref this._watchGeneration ) != expectedGeneration
						|| !string.Equals( this._folder, folder, PwaPaths.PathComparison )
						|| this._watcher is not null )
						return;
					if( !this.IsSuspended ) {
						this.StartWatchingLocked( folder, createIfMissing: false );
						if( this._watcher is not null )
							return;
					}
				}
				delayMs = Math.Min( 3000, delayMs * 2 );
			}
		} catch( OperationCanceledException ) {
			// Watch stopped or watcher disposed during recovery backoff.
		} catch( Exception ex ) {
			HackLogger.Warn( "FileWatcher", $"File watcher recovery failed for '{folder}': {ex.Message}", ex );
		} finally {
			lock( this._gate ) {
				if( this._recoveryGeneration == expectedGeneration )
					this._recoveryGeneration = 0;
			}
		}
	}

	private bool ShouldIgnoreEvent( long generation )
		=> IsSuspended || Volatile.Read( ref _watchGeneration ) != generation;

	private void DisarmFlushLocked()
	{
		if( !_flushArmed )
			return;
		_flushArmed = false;
		if( !_disposed )
			_flush.Change( Timeout.Infinite, Timeout.Infinite );
	}

	private void PauseTimersLocked()
	{
		DisarmFlushLocked();
		if( !_disposed )
			_burstSettle.Change( Timeout.Infinite, Timeout.Infinite );
	}

	private void ResetBatchAndTimersLocked()
	{
		_batcher.Clear();
		_burstActive = false;
		_trailingOverflowNeeded = false;
		PauseTimersLocked();
	}

	private void EnqueueFolderScan( string path, long generation )
	{
		bool startScanner = false;
		CancellationToken token = CancellationToken.None;
		lock( this._gate ) {
			if( this._disposed || this.ShouldIgnoreEvent( generation ) )
				return;
			if( !this._folderScanStarted ) {
				this._folderScanStarted = true;
				startScanner = true;
				token = this._lifecycleCts.Token;
			}
		}
		if( startScanner )
			this._folderScanTask = this.ProcessFolderScansAsync( token );
		this._folderScanChannel.Writer.TryWrite( (path, generation) );
	}

	private async Task ProcessFolderScansAsync( CancellationToken token )
	{
		try {
			await foreach( (string path, long generation) in this._folderScanChannel.Reader.ReadAllAsync( token ).ConfigureAwait( false ) ) {
				this.AddContentsOfNewFolder( path, generation, token );
			}
		} catch( OperationCanceledException ) {
			// Watcher disposed.
		} catch( Exception ex ) {
			HackLogger.Warn( "FileWatcher", $"Folder scan loop faulted: {ex.Message}", ex );
		}
	}

	private void AddContentsOfNewFolder( string path, long generation, CancellationToken token )
	{
		if( token.IsCancellationRequested || this.ShouldIgnoreEvent( generation ) )
			return;
		try {
			DirectoryInfo dir = new( path );
			if( !dir.Exists )
				return;
			int scanned = 0;
			foreach( FileSystemInfo entry in dir.EnumerateFileSystemInfos( "*", FileOps.RecursiveEnumOptions ) ) {
				if( token.IsCancellationRequested || this.ShouldIgnoreEvent( generation ) || scanned++ >= MaxScannedInNewFolder )
					break;
				bool isDir = ( entry.Attributes & FileAttributes.Directory ) != 0;
				this.Add( entry.FullName, LocalChangeKind.Created, isDir, generation );
			}
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			HackLogger.Debug( "FileWatcher", $"Could not scan new folder '{path}': {e.Message}" );
		}
	}

	private void Add( string path, LocalChangeKind kind, bool isDirectory, long? expectedGeneration = null )
	{
		if( this.IsSuspended || this._noiseFilters.IsNoise( path ) )
			return;
		bool emitOverflowNow = false;
		lock( _gate ) {
			if( _disposed || IsSuspended
				|| ( expectedGeneration is long gen && Volatile.Read( ref _watchGeneration ) != gen ) )
				return;
			if( _burstActive ) {
				_trailingOverflowNeeded = true;
				_burstSettle.Change( BurstSettleMs, Timeout.Infinite );
				return;
			}
			_batcher.Add( path, kind, DateTime.UtcNow, isDirectory );
			if( _batcher.PendingCount >= MaxPendingChanges )
				EnterBurstLocked( BurstSettleMs, out emitOverflowNow );
			else if( !_flushArmed ) {
				_flushArmed = true;
				_flush.Change( Quiet / 2, Quiet / 2 );
			}
		}
		if( emitOverflowNow )
			Overflowed?.Invoke();
	}

	private void EnterBurstLocked( int settleMs, out bool emitOverflowNow )
	{
		_batcher.Clear();
		DisarmFlushLocked();
		_burstActive = true;
		long now = Environment.TickCount64;
		emitOverflowNow = now - _lastOverflowEmitTick >= OverflowCooldownMs;
		if( emitOverflowNow )
			_lastOverflowEmitTick = now;
		_trailingOverflowNeeded = !emitOverflowNow;
		_burstSettle.Change( settleMs, Timeout.Infinite );
	}

	private void EndBurst()
	{
		bool emitOverflow = false;
		lock( _gate ) {
			if( _disposed || IsSuspended )
				return;
			_burstActive = false;
			_consecutiveOverflows = 0;
			if( _trailingOverflowNeeded ) {
				_trailingOverflowNeeded = false;
				_lastOverflowEmitTick = Environment.TickCount64;
				emitOverflow = true;
			}
		}
		if( emitOverflow )
			Overflowed?.Invoke();
	}

	private void Flush()
	{
		lock( _flushDispatchLock ) {
			List<LocalFileChange> due;
			lock( _gate ) {
				if( _disposed || IsSuspended || _burstActive )
					return;
				due = _batcher.TakeDue( DateTime.UtcNow );
				if( _batcher.PendingCount == 0 )
					DisarmFlushLocked();
				_consecutiveOverflows = 0;
			}
			if( due.Count > 0 )
				Changed?.Invoke( due );
		}
	}

	private void StopWatchingLocked()
	{
		Interlocked.Increment( ref this._watchGeneration );
		if( this._watchCts is { } watchCts ) {
			this._watchCts = null;
			try {
				watchCts.Cancel();
			} catch( ObjectDisposedException ) {
			}
			watchCts.Dispose();
		}
		this.ResetBatchAndTimersLocked();
		this._consecutiveOverflows = 0;
		this.DisposeWatcherLocked();
		this._folder = null;
	}

	private void DisposeWatcherLocked()
	{
		try {
			this._watcher?.Dispose();
		} catch( Exception ex ) {
			HackLogger.Debug( "FileWatcher", $"Error disposing FileSystemWatcher: {ex.Message}" );
		}
		this._watcher = null;
	}
}