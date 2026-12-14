using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace HackPDM.Core.Configuration;

public enum HackLogLevel
{
	Trace = 0,
	Debug = 1,
	Information = 2,
	Warning = 3,
	Error = 4,
	Critical = 5,
	None = 6,
}

/// <summary>Redacts secrets and large base64 payloads from log text.</summary>
public static partial class LogRedactor
{
	public const int Base64RedactionThreshold = 256;

	[GeneratedRegex(
		@"(?<prefix>[""']?(?:password|passwd|pass|pwd|odoo_?pass|admin_passwd|api_?key|secret|token|authorization|cookie|session_?id|swdocmgr_key|sw_?license_?key)[""']?\s*[:=]\s*)(?:""(?<qval>(?:\\.|[^""\\])*)""|'(?<sval>(?:\\.|[^'\\])*)'|(?<uval>[^\s,;\]\}""']+))",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex SecretFieldRegex();

	[GeneratedRegex(
		@"(?<prefix>\b(?:Bearer|Basic)\s+)[A-Za-z0-9\-._~+/]+=*",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex AuthHeaderRegex();

	[GeneratedRegex(
		@"://[^/\s:@]+:[^/\s@]+@",
		RegexOptions.CultureInvariant )]
	private static partial Regex UrlCredentialsRegex();

	[GeneratedRegex(
		@"(?:[A-Za-z0-9+/\-_]{256,}|(?:[A-Za-z0-9+/\-_]{64,}\r?\n)+[A-Za-z0-9+/\-_]+)={0,2}",
		RegexOptions.CultureInvariant )]
	private static partial Regex LargeBase64Regex();

	public static string Redact( string? input )
	{
		if( string.IsNullOrEmpty( input ) )
			return string.Empty;

		string result = UrlCredentialsRegex().Replace( input, "://[REDACTED]@" );
		result = AuthHeaderRegex().Replace( result, "${prefix}[REDACTED]" );
		result = SecretFieldRegex().Replace( result, static m => {
			string prefix = m.Groups[ "prefix" ].Value;
			if( m.Groups[ "qval" ].Success )
				return $"{prefix}\"[REDACTED]\"";
			if( m.Groups[ "sval" ].Success )
				return $"{prefix}'[REDACTED]'";
			return $"{prefix}[REDACTED]";
		} );
		return result.Length >= Base64RedactionThreshold
			? LargeBase64Regex().Replace( result, static m =>
				m.Length >= Base64RedactionThreshold ? $"[REDACTED_BASE64:{m.Length}chars]" : m.Value )
			: result;
	}
}

/// <summary>Structured, post-redaction log entry delivered to registered <see cref="IHackLogSink"/> subscribers.</summary>
public sealed record HackLogEntry(
	DateTimeOffset TimestampUtc,
	HackLogLevel Level,
	string Category,
	string RedactedMessage,
	string? RedactedException,
	string? CorrelationId,
	string FormattedLine );

/// <summary>Subscriber receiving post-redaction structured log entries from <see cref="HackLogger"/>.</summary>
public interface IHackLogSink
{
	string SinkId { get; }
	void Write( HackLogEntry entry );
}

/// <summary>Thread-safe rolling-file logger with secret redaction and crash dumps.</summary>
public static class HackLogger
{
	public const long DefaultMaxFileBytes = 10L * 1024 * 1024;
	public const int DefaultMaxRetainedFiles = 10;
	public const string LogLevelEnvVar = "HACKPDM_LOG_LEVEL";

	private sealed record LoggerConfig(
		string? LogDirectoryOverride,
		long MaxFileBytes,
		int MaxRetainedFiles,
		long Epoch );

	private sealed class SyncFlushSignal
	{
		private readonly Lock _gate = new();
		private readonly ManualResetEventSlim _event = new( initialState: false );
		private bool _disposed;

		public void Signal()
		{
			lock( this._gate ) {
				if( !this._disposed )
					this._event.Set();
			}
		}

		public void WaitAndDispose( int timeoutMs )
		{
			this._event.Wait( timeoutMs );
			lock( this._gate ) {
				if( !this._disposed ) {
					this._disposed = true;
					this._event.Dispose();
				}
			}
		}
	}

	private readonly record struct PendingLogEntry(
		long Epoch,
		DateTimeOffset TimestampUtc = default,
		HackLogLevel Level = HackLogLevel.None,
		string Category = "",
		string Message = "",
		Exception? Exception = null,
		string? CorrelationId = null,
		TaskCompletionSource? FlushBarrier = null,
		SyncFlushSignal? SyncBarrier = null );

	private const int MaxBatchLines = 64;
	private const int CrashDumpFlushTimeoutMs = 2000;

	private static readonly Lock Gate = new();
	private static readonly Lock s_sinksGate = new();
	private static IHackLogSink[] s_sinks = [];
	private static readonly Channel<PendingLogEntry> LogChannel = Channel.CreateUnbounded<PendingLogEntry>(
		new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false } );
	private static readonly Task WriterTask = StartWriterLoop();
	private static LoggerConfig s_config = new( null, DefaultMaxFileBytes, DefaultMaxRetainedFiles, 0 );
	private static string? _cachedLogDir;
	private static int _cachedDayKey;
	private static string? _cachedBasePath;
	private static long _cachedFileBytes;
	private static long _cachedEpoch = -1;
	private static int _recentErrorCount;
	private static bool _prunedOnStart;
	[ThreadStatic]
	private static bool t_isWriterThread;

	public static HackLogLevel MinimumLevel { get; set; } = ResolveDefaultLevel();
	public static string LogDirectory => ResolveLogDirectory( Volatile.Read( ref s_config ) );
	public static int RecentErrorCount => Volatile.Read( ref _recentErrorCount );

	/// <summary>Registers a post-redaction log sink by unique <see cref="IHackLogSink.SinkId"/>.</summary>
	public static void AddSink( IHackLogSink sink )
	{
		ArgumentNullException.ThrowIfNull( sink );
		ArgumentException.ThrowIfNullOrWhiteSpace( sink.SinkId );

		lock( s_sinksGate ) {
			for( int i = 0; i < s_sinks.Length; i++ ) {
				if( string.Equals( s_sinks[ i ].SinkId, sink.SinkId, StringComparison.Ordinal ) )
					throw new InvalidOperationException( $"Log sink '{sink.SinkId}' is already registered." );
			}
			s_sinks = [ .. s_sinks, sink ];
		}
	}

	/// <summary>Removes a previously registered log sink by <paramref name="sinkId"/>.</summary>
	public static bool RemoveSink( string sinkId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sinkId );

		lock( s_sinksGate ) {
			int idx = -1;
			for( int i = 0; i < s_sinks.Length; i++ ) {
				if( string.Equals( s_sinks[ i ].SinkId, sinkId, StringComparison.Ordinal ) ) {
					idx = i;
					break;
				}
			}
			if( idx < 0 )
				return false;

			IHackLogSink[] next = new IHackLogSink[ s_sinks.Length - 1 ];
			if( idx > 0 )
				Array.Copy( s_sinks, 0, next, 0, idx );
			if( idx < s_sinks.Length - 1 )
				Array.Copy( s_sinks, idx + 1, next, idx, s_sinks.Length - idx - 1 );
			s_sinks = next;
			return true;
		}
	}

	/// <summary>Returns the current immutable snapshot of registered post-redaction log sinks.</summary>
	public static IReadOnlyList<IHackLogSink> GetSinks()
	{
		return Volatile.Read( ref s_sinks );
	}

	private static string ResolveLogDirectory( LoggerConfig config )
		=> config.LogDirectoryOverride ?? Path.Combine( AppDataPaths.Data, "logs" );

	public static void Configure(
		string? logDirectory = null,
		HackLogLevel? minimumLevel = null,
		long maxFileBytes = DefaultMaxFileBytes,
		int maxRetainedFiles = DefaultMaxRetainedFiles )
	{
		lock( Gate )
			ResetConfigLocked( logDirectory, Math.Max( 1024, maxFileBytes ), Math.Max( 1, maxRetainedFiles ), minimumLevel );
	}

	public static void ResetToDefaults()
	{
		lock( Gate ) {
			ResetConfigLocked( null, DefaultMaxFileBytes, DefaultMaxRetainedFiles, ResolveDefaultLevel() );
			Volatile.Write( ref _recentErrorCount, 0 );
		}
	}

	private static void ResetConfigLocked( string? logDirectory, long maxFileBytes, int maxRetainedFiles, HackLogLevel? minimumLevel )
	{
		LoggerConfig next = new( logDirectory, maxFileBytes, maxRetainedFiles, s_config.Epoch + 1 );
		Volatile.Write( ref s_config, next );
		if( minimumLevel is { } level )
			MinimumLevel = level;
	}

	private static void InvalidateFileCache()
	{
		_cachedLogDir = null;
		_cachedDayKey = 0;
		_cachedBasePath = null;
		_cachedFileBytes = 0;
		_prunedOnStart = false;
	}

	public static Task FlushAsync( CancellationToken token = default )
	{
		TaskCompletionSource barrier = new( TaskCreationOptions.RunContinuationsAsynchronously );
		long epoch = Volatile.Read( ref s_config ).Epoch;
		if( !LogChannel.Writer.TryWrite( new PendingLogEntry( epoch, FlushBarrier: barrier ) ) )
			return Task.CompletedTask;
		return token.CanBeCanceled ? barrier.Task.WaitAsync( token ) : barrier.Task;
	}

	public static void Debug( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Debug, category, message, ex, correlationId );

	public static void Info( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Information, category, message, ex, correlationId );

	public static void Warn( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Warning, category, message, ex, correlationId );

	public static void Error( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Error, category, message, ex, correlationId );

	public static void Critical( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Critical, category, message, ex, correlationId );

	public static void Write(
		HackLogLevel level,
		string category,
		string message,
		Exception? ex = null,
		string? correlationId = null )
	{
		if( level >= HackLogLevel.Error )
			Interlocked.Increment( ref _recentErrorCount );
		if( level < MinimumLevel || MinimumLevel == HackLogLevel.None )
			return;

		LogChannel.Writer.TryWrite( new PendingLogEntry(
			Volatile.Read( ref s_config ).Epoch,
			DateTimeOffset.UtcNow,
			level,
			category,
			message,
			ex,
			correlationId ) );
	}

	public static string? WriteCrashDump( string source, Exception? exception, string? appVersion = null, string? context = null )
	{
		DateTimeOffset now = DateTimeOffset.UtcNow;
		StringBuilder sb = new();
		sb.AppendLine( "=== HackPDM Crash Dump ===" );
		sb.AppendLine( $"TimestampUtc: {now:O}" );
		sb.AppendLine( $"Source: {LogRedactor.Redact( source )}" );
		AppendIf( sb, "ClientVersion", appVersion );
		sb.AppendLine( $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})" );
		sb.AppendLine( $"Runtime: {RuntimeInformation.FrameworkDescription}" );
		AppendIf( sb, "Context", context, redact: true );
		sb.AppendLine( $"RecentErrorCount: {RecentErrorCount}" );
		sb.AppendLine();
		sb.AppendLine( "Exception:" );
		sb.AppendLine( exception is null ? "(none)" : LogRedactor.Redact( exception.ToString() ) );

		LoggerConfig config = Volatile.Read( ref s_config );
		Critical( source, $"Unhandled exception: {exception?.Message ?? "unknown"}", exception );
		if( !t_isWriterThread ) {
			SyncFlushSignal signal = new();
			if( LogChannel.Writer.TryWrite( new PendingLogEntry( config.Epoch, SyncBarrier: signal ) ) )
				signal.WaitAndDispose( CrashDumpFlushTimeoutMs );
			else
				signal.WaitAndDispose( 0 );
		}

		try {
			string dir = ResolveLogDirectory( config );
			Directory.CreateDirectory( dir );
			string path = Path.Combine( dir, $"crash-{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString( "N" )[ ..8 ]}.log" );
			File.WriteAllText( path, sb.ToString(), Encoding.UTF8 );
			PruneCrashDumps( dir, config.MaxRetainedFiles );
			return path;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException ) {
			return null;
		}
	}

	public static string BuildDiagnosticSummary(
		string? clientVersion = null,
		string? odooUrl = null,
		string? odooDb = null,
		string? credentialStore = null )
	{
		StringBuilder sb = new();
		sb.AppendLine( "HackPDM Diagnostic Summary" );
		sb.AppendLine( $"Timestamp (UTC): {DateTimeOffset.UtcNow:O}" );
		AppendIf( sb, "Client Version", clientVersion );
		sb.AppendLine( $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})" );
		sb.AppendLine( $"Runtime: {RuntimeInformation.FrameworkDescription}" );
		sb.AppendLine( $"Log Level: {MinimumLevel}" );
		sb.AppendLine( $"Logs Directory: {LogDirectory}" );
		sb.AppendLine( $"Session Errors Logged: {RecentErrorCount}" );
		AppendIf( sb, "Credential Store", credentialStore );
		AppendIf( sb, "Odoo URL", odooUrl, redact: true );
		AppendIf( sb, "Odoo DB", odooDb );
		return sb.ToString().TrimEnd();
	}

	private static void AppendIf( StringBuilder sb, string label, string? value, bool redact = false )
	{
		if( !string.IsNullOrWhiteSpace( value ) )
			sb.AppendLine( $"{label}: {( redact ? LogRedactor.Redact( value ) : value )}" );
	}

	internal static string FormatLine(
		DateTimeOffset timestampUtc,
		HackLogLevel level,
		string category,
		string message,
		Exception? ex,
		string? correlationId )
	{
		return FormatLine( timestampUtc, level, category, message, ex, correlationId, out _, out _, out _ );
	}

	private static string FormatLine(
		DateTimeOffset timestampUtc,
		HackLogLevel level,
		string category,
		string message,
		Exception? ex,
		string? correlationId,
		out string safeCategory,
		out string safeMessage,
		out string? safeException )
	{
		string lvl = level switch
		{
			HackLogLevel.Trace => "TRC",
			HackLogLevel.Debug => "DBG",
			HackLogLevel.Information => "INF",
			HackLogLevel.Warning => "WRN",
			HackLogLevel.Error => "ERR",
			HackLogLevel.Critical => "CRT",
			_ => "LOG",
		};
		safeCategory = string.IsNullOrWhiteSpace( category ) ? "General" : category;
		safeMessage = LogRedactor.Redact( message );
		safeException = ex is null ? null : LogRedactor.Redact( ex.ToString() );
		string corr = string.IsNullOrWhiteSpace( correlationId ) ? "-" : correlationId;
		string header = string.Create( CultureInfo.InvariantCulture,
			$"[{timestampUtc:yyyy-MM-ddTHH:mm:ss.fffZ}] [{lvl}] [{safeCategory}] [{corr}] {safeMessage}" );
		return safeException is null
			? header
			: $"{header}{Environment.NewLine}  {safeException.Replace( "\n", "\n  " )}";
	}

	private static void DispatchToSinksSafe(
		DateTimeOffset timestampUtc,
		HackLogLevel level,
		string safeCategory,
		string safeMessage,
		string? safeException,
		string? correlationId,
		string formattedLine )
	{
		IHackLogSink[] sinks = Volatile.Read( ref s_sinks );
		if( sinks.Length == 0 )
			return;

		HackLogEntry redactedEntry = new(
			timestampUtc,
			level,
			safeCategory,
			safeMessage,
			safeException,
			correlationId,
			formattedLine );

		for( int i = 0; i < sinks.Length; i++ ) {
			try {
				sinks[ i ].Write( redactedEntry );
			} catch {
				// Sink failures must never interrupt file logging or other sinks.
			}
		}
	}

	private static Task StartWriterLoop()
		=> Task.Factory.StartNew(
			ProcessQueueAsync,
			CancellationToken.None,
			TaskCreationOptions.LongRunning,
			TaskScheduler.Default ).Unwrap();

	private static async Task ProcessQueueAsync()
	{
		t_isWriterThread = true;
		ChannelReader<PendingLogEntry> reader = LogChannel.Reader;
		StringBuilder batch = new( 4096 );
		int batchLines = 0;
		long batchByteCount = 0;
		DateTimeOffset batchTimestamp = default;
		long batchEpoch = -1;

		void FlushBatch()
		{
			if( batchLines == 0 )
				return;
			string payload = batch.ToString();
			long payloadBytes = batchByteCount;
			batch.Clear();
			if( batch.Capacity > 64 * 1024 )
				batch.Capacity = 4096;
			batchLines = 0;
			batchByteCount = 0;
			AppendPayloadSafe( batchTimestamp, batchEpoch, payload, payloadBytes );
		}

		while( await reader.WaitToReadAsync().ConfigureAwait( false ) ) {
			while( reader.TryRead( out PendingLogEntry entry ) ) {
				if( entry.FlushBarrier is { } barrier ) {
					FlushBatch();
					barrier.TrySetResult();
					continue;
				}
				if( entry.SyncBarrier is { } syncBarrier ) {
					FlushBatch();
					syncBarrier.Signal();
					continue;
				}
				LoggerConfig config = Volatile.Read( ref s_config );
				if( entry.Epoch != config.Epoch )
					continue;

				string line = FormatLine(
					entry.TimestampUtc, entry.Level, entry.Category, entry.Message, entry.Exception, entry.CorrelationId,
					out string safeCategory, out string safeMessage, out string? safeException );
				DispatchToSinksSafe( entry.TimestampUtc, entry.Level, safeCategory, safeMessage, safeException, entry.CorrelationId, line );
				int lineBytes = Encoding.UTF8.GetByteCount( line ) + Encoding.UTF8.GetByteCount( Environment.NewLine );

				if( batchLines > 0
					&& ( batchEpoch != entry.Epoch
						|| DayKey( batchTimestamp ) != DayKey( entry.TimestampUtc )
						|| batchLines >= MaxBatchLines
						|| ( _cachedFileBytes + batchByteCount + lineBytes > config.MaxFileBytes && batchByteCount > 0 ) ) )
					FlushBatch();

				if( batchLines == 0 ) {
					batchTimestamp = entry.TimestampUtc;
					batchEpoch = entry.Epoch;
				}
				batch.Append( line ).AppendLine();
				batchLines++;
				batchByteCount += lineBytes;
			}
			FlushBatch();
		}
	}

	private static void AppendPayloadSafe( DateTimeOffset nowUtc, long epoch, string payload, long payloadBytes )
	{
		LoggerConfig config = Volatile.Read( ref s_config );
		if( epoch != config.Epoch )
			return;
		if( _cachedEpoch != epoch ) {
			InvalidateFileCache();
			_cachedEpoch = epoch;
		}
		try {
			string dir = ResolveLogDirectory( config );
			bool dirChanged = !string.Equals( _cachedLogDir, dir, StringComparison.Ordinal );
			if( dirChanged ) {
				Directory.CreateDirectory( dir );
				InvalidateFileCache();
				_cachedLogDir = dir;
			}
			bool needsPrune = false;
			if( !_prunedOnStart ) {
				_prunedOnStart = true;
				needsPrune = true;
			}

			int dayKey = DayKey( nowUtc );
			if( _cachedDayKey != dayKey || _cachedBasePath is null ) {
				_cachedDayKey = dayKey;
				_cachedBasePath = Path.Combine( dir, $"hackpdm-{nowUtc:yyyyMMdd}.log" );
				FileInfo info = new( _cachedBasePath );
				_cachedFileBytes = info.Exists ? info.Length : 0;
				if( !info.Exists )
					needsPrune = true;
			}

			if( _cachedFileBytes >= config.MaxFileBytes && TryRotateLogFile( dir, _cachedBasePath ) ) {
				_cachedFileBytes = 0;
				needsPrune = true;
			}

			File.AppendAllText( _cachedBasePath, payload, Encoding.UTF8 );
			_cachedFileBytes += payloadBytes;

			if( needsPrune )
				PruneOldLogs( dir, config.MaxRetainedFiles );
		} catch {
			InvalidateFileCache();
		}
	}

	private static bool TryRotateLogFile( string dir, string basePath )
	{
		string stem = Path.GetFileNameWithoutExtension( basePath );
		int suffix = 1;
		for( int attempt = 0; attempt < 16; attempt++ ) {
			string rotated;
			do {
				rotated = Path.Combine( dir, $"{stem}.{suffix++}.log" );
			}
			while( File.Exists( rotated ) );

			try {
				File.Move( basePath, rotated );
				return true;
			} catch( IOException ) when( File.Exists( rotated ) ) {
				// Another writer/process claimed that suffix; try the next one.
			} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
				return false;
			}
		}
		return false;
	}

	private static int DayKey( DateTimeOffset ts ) => ( ts.Year * 10000 ) + ( ts.Month * 100 ) + ts.Day;

	private static void PruneOldLogs( string dir, int maxRetainedFiles )
		=> PruneFiles( new DirectoryInfo( dir )
			.GetFiles( "hackpdm-*.log" )
			.OrderByDescending( static f => f.LastWriteTimeUtc )
			.ThenByDescending( static f => ParseLogSortKey( f.Name ) )
			.ThenByDescending( static f => f.Name, StringComparer.Ordinal ), maxRetainedFiles );

	private static void PruneCrashDumps( string dir, int maxRetainedFiles )
		=> PruneFiles( new DirectoryInfo( dir )
			.GetFiles( "crash-*.log" )
			.OrderByDescending( static f => f.LastWriteTimeUtc )
			.ThenByDescending( static f => f.Name, StringComparer.Ordinal ), maxRetainedFiles );

	private static void PruneFiles( IEnumerable<FileInfo> orderedFiles, int maxRetainedFiles )
	{
		foreach( FileInfo file in orderedFiles.Skip( maxRetainedFiles ) )
			AtomicFileStore.TryDelete( file.FullName );
	}

	private static (int DateKey, int Rotation) ParseLogSortKey( string fileName )
	{
		const string prefix = "hackpdm-";
		const string ext = ".log";
		if( !fileName.StartsWith( prefix, StringComparison.Ordinal ) || !fileName.EndsWith( ext, StringComparison.Ordinal ) )
			return (0, 0);

		ReadOnlySpan<char> stem = fileName.AsSpan( prefix.Length, fileName.Length - prefix.Length - ext.Length );
		int dot = stem.IndexOf( '.' );
		if( dot < 0 )
			return int.TryParse( stem, NumberStyles.None, CultureInfo.InvariantCulture, out int day ) ? (day, int.MaxValue) : (0, 0);

		ReadOnlySpan<char> dayPart = stem[ ..dot ];
		ReadOnlySpan<char> rotPart = stem[ ( dot + 1 ).. ];
		if( int.TryParse( dayPart, NumberStyles.None, CultureInfo.InvariantCulture, out int d )
			&& int.TryParse( rotPart, NumberStyles.None, CultureInfo.InvariantCulture, out int r ) )
			return (d, r);
		return (0, 0);
	}

	private static HackLogLevel ResolveDefaultLevel()
	{
		if( Environment.GetEnvironmentVariable( LogLevelEnvVar ) is { Length: > 0 } env
			&& Enum.TryParse<HackLogLevel>( env, ignoreCase: true, out var parsed ) )
			return parsed;
#if DEBUG
		return HackLogLevel.Debug;
#else
		return HackLogLevel.Information;
#endif
	}
}