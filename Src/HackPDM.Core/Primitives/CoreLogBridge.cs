namespace HackPDM.Core.Primitives;

/// <summary>
/// Allows leaf primitives (e.g. Checksums) to emit warnings without creating an upward dependency on HackPDM.Core.Configuration.
/// Wired at module initialization by HackLogger.
/// </summary>
internal static class CoreLogBridge
{
	private static Action<string, string, Exception?>? _warn;

	public static void ConfigureWarn( Action<string, string, Exception?> warn )
		=> Volatile.Write( ref _warn, warn );

	public static void Warn( string source, string message, Exception? ex = null )
		=> Volatile.Read( ref _warn )?.Invoke( source, message, ex );
}
