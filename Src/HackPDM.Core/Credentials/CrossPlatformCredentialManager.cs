using System.Runtime.Versioning;

using HackPDM.Core.Configuration;

using Meziantou.Framework.Win32;

namespace HackPDM.Core.Credentials;

/// <summary>
/// Saves and reads the login in the operating system's keychain:
/// <list type="bullet">
/// <item>Windows: Credential Manager (same targets as before, so saved logins keep working).</item>
/// <item>Linux: the Secret Service (GNOME Keyring, KWallet, ...) through libsecret.</item>
/// <item>macOS: the login keychain via Security.framework SecItem APIs.</item>
/// </list>
/// When there is no keychain (headless machines, CI, no Secret Service running), or
/// <c>HACKPDM_CREDENTIAL_STORE=memory</c> (also accepting legacy <c>file</c> as an alias for CI),
/// the manager fails closed to an in-memory session-only store and sets <see cref="IsDegraded"/> and
/// <see cref="DegradedWarning"/> instead of writing credentials to disk.
/// <para>A login held in the in-memory session store while a keychain becomes available is migrated into the keychain on read.</para>
/// </summary>
public static class CrossPlatformCredentialManager
{
	/// <summary>"memory" (or legacy alias "file") uses the in-memory session-only store; anything else, or unset, uses the OS keychain.</summary>
	public const string StoreVariable = "HACKPDM_CREDENTIAL_STORE";

	private const string DisabledStoreWarning =
		"OS credential store is disabled or unavailable. Credentials are kept in memory for this session only and will not persist after restart.";

	private static readonly Lock SessionGate = new();
	private static readonly Dictionary<string, StoredCredential> SessionStore = new( StringComparer.Ordinal );
	private static ICredentialStore? _platformStore = CreatePlatformStore();
	private static bool _platformStoreFailed;
	private static string? _platformFailureWarning;

	/// <summary>The keychain of this platform; null when running in session-only memory mode.</summary>
	internal static ICredentialStore? PlatformStore
	{
		get
		{
			lock( SessionGate )
			{
				return _platformStore;
			}
		}
		set
		{
			lock( SessionGate )
			{
				_platformStore = value;
				_platformStoreFailed = false;
				_platformFailureWarning = null;
			}
		}
	}

	/// <summary>Which store saves logins, for messages.</summary>
	public static string StoreName => PlatformStore?.Name ?? "in-memory (session only)";

	/// <summary>
	/// True when credentials cannot be persisted to an OS keychain (either disabled/unsupported or the last keychain write failed)
	/// and are instead held in memory for the current session only.
	/// </summary>
	public static bool IsDegraded
	{
		get
		{
			lock( SessionGate )
			{
				return _platformStore is null || _platformStoreFailed || SessionStore.Count > 0;
			}
		}
	}

	/// <summary>
	/// User-facing warning when <see cref="IsDegraded"/> is true; null when credentials are persisted in the OS keychain.
	/// </summary>
	public static string? DegradedWarning
	{
		get
		{
			lock( SessionGate )
			{
				if( _platformFailureWarning is not null )
					return _platformFailureWarning;
				if( _platformStore is null || _platformStoreFailed || SessionStore.Count > 0 )
					return DisabledStoreWarning;
				return null;
			}
		}
	}

	private static ICredentialStore? CreatePlatformStore()
	{
		string? configured = Environment.GetEnvironmentVariable( StoreVariable );
		if( string.Equals( configured, "memory", StringComparison.OrdinalIgnoreCase )
			|| string.Equals( configured, "file", StringComparison.OrdinalIgnoreCase ) )
			return null;
		if( OperatingSystem.IsWindowsVersionAtLeast( 5, 1, 2600 ) )
			return new WindowsCredentialStore();
		if( OperatingSystem.IsMacOS() )
			return new MacKeychainStore();
		if( OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD() )
			return new SecretServiceStore();
		return null;
	}

	/// <summary>Reads the login saved under <paramref name="target"/>, from the platform keychain first and then from the in-memory session store.</summary>
	/// <param name="target">The credential name, such as the profile's OdooCredentialTarget.</param>
	/// <returns>The saved user name and password, or null when nothing is saved under <paramref name="target"/>.</returns>
	/// <remarks>
	/// Side effect: a login held in the in-memory session store while a keychain is available is written to the keychain
	/// and removed from the in-memory store. Keychain errors are logged and swallowed, not thrown.
	/// </remarks>
	public static (string? UserName, string? Password)? ReadCredential( string target )
		=> ReadCredential( target, forceSessionOnly: false );

	internal static (string? UserName, string? Password)? ReadCredential( string target, bool forceSessionOnly )
	{
		if( string.IsNullOrEmpty( target ) )
			return null;
		ICredentialStore? store = forceSessionOnly ? null : PlatformStore;
		if( store?.Read( target ) is { } saved )
			return (saved.UserName, saved.Password);

		(string? UserName, string? Password)? fromSession = ReadSession( target );
		// held in memory while the keychain was unreachable: migrate it into the keychain once available
		if( fromSession is { UserName: { } user, Password: { } password } && store is not null && store.Write( target, user, password ) )
			RemoveSessionAndClearFailureIfEmpty( target );
		return fromSession;
	}

	/// <summary>Saves a login under <paramref name="target"/> in the platform keychain, failing closed to the in-memory session store when unavailable.</summary>
	/// <param name="target">The credential name, such as the profile's OdooCredentialTarget.</param>
	/// <param name="username">The Odoo user name.</param>
	/// <param name="password">The Odoo password.</param>
	/// <remarks>
	/// After a successful keychain write, any copy in the in-memory session store is removed. If the keychain write fails,
	/// a warning is logged, <see cref="IsDegraded"/> becomes true, and the login is kept in memory for this session only
	/// (never written to disk).
	/// </remarks>
	public static void WriteCredential( string target, string username, string password )
		=> WriteCredential( target, username, password, forceSessionOnly: false );

	internal static void WriteCredential( string target, string username, string password, bool forceSessionOnly )
	{
		if( string.IsNullOrEmpty( target ) || username is null || password is null )
			return;
		ICredentialStore? store = forceSessionOnly ? null : PlatformStore;
		if( store is not null && store.Write( target, username, password ) )
		{
			RemoveSessionAndClearFailureIfEmpty( target );
			return;
		}
		if( store is not null )
		{
			string warning = $"{store.Name} is unavailable. Credentials are kept in memory for this session only and will not persist after restart.";
			HackLogger.Warn( "Credentials", warning );
			lock( SessionGate )
			{
				_platformStoreFailed = true;
				_platformFailureWarning = warning;
				SessionStore[ target ] = new( username, password );
			}
			return;
		}
		WriteSession( target, username, password );
	}

	/// <summary>Forgets the login saved under <paramref name="target"/>, in the keychain and in the in-memory session store.</summary>
	/// <param name="target">The credential name to delete.</param>
	/// <remarks>Deleting a login that isn't saved does nothing.</remarks>
	public static void DeleteCredential( string target )
	{
		if( string.IsNullOrEmpty( target ) )
			return;
		PlatformStore?.Delete( target );
		RemoveSession( target );
	}

	// ---------------------------------------------------------------- in-memory session store

	internal static (string? UserName, string? Password)? ReadSession( string target )
	{
		if( string.IsNullOrEmpty( target ) )
			return null;
		lock( SessionGate )
		{
			return SessionStore.TryGetValue( target, out StoredCredential? entry )
				? (entry.UserName, entry.Password)
				: null;
		}
	}

	internal static void WriteSession( string target, string username, string password )
	{
		if( string.IsNullOrEmpty( target ) || username is null || password is null )
			return;
		lock( SessionGate )
		{
			SessionStore[ target ] = new( username, password );
		}
	}

	internal static void RemoveSession( string target )
	{
		if( string.IsNullOrEmpty( target ) )
			return;
		lock( SessionGate )
		{
			_ = SessionStore.Remove( target );
		}
	}

	internal static void ClearSessionStore()
	{
		lock( SessionGate )
		{
			SessionStore.Clear();
			_platformStoreFailed = false;
			_platformFailureWarning = null;
		}
	}

	private static void RemoveSessionAndClearFailureIfEmpty( string target )
	{
		lock( SessionGate )
		{
			_ = SessionStore.Remove( target );
			if( SessionStore.Count == 0 )
			{
				_platformStoreFailed = false;
				_platformFailureWarning = null;
			}
		}
	}
}

/// <summary>
/// The Windows Credential Manager (generic credentials, target name as given). Works for packaged and
/// unpackaged apps; credentials saved by earlier versions are found under the same target.
/// </summary>
[SupportedOSPlatform( "windows5.1.2600" )]
internal sealed class WindowsCredentialStore : ICredentialStore
{
	public string Name => "Windows Credential Manager";

	public StoredCredential? Read( string target )
		=> string.IsNullOrEmpty( target )
			? null
			: TryRun( "read", default( StoredCredential? ), () =>
				CredentialManager.ReadCredential( target, CredentialType.Generic ) is { } c ? new( c.UserName, c.Password ) : null );

	public bool Write( string target, string userName, string password )
		=> !string.IsNullOrEmpty( target ) && userName is not null && password is not null
			&& TryRun( "write", false, () =>
			{
				CredentialManager.WriteCredential( target, userName, password, CredentialPersistence.LocalMachine );
				return true;
			} );

	public bool Delete( string target )
		=> !string.IsNullOrEmpty( target )
			&& TryRun( "delete", false, () =>
			{
				if( CredentialManager.ReadCredential( target, CredentialType.Generic ) is not null )
					CredentialManager.DeleteCredential( target, CredentialType.Generic );
				return true;
			} );

	private T TryRun<T>( string action, T fallback, Func<T> work )
	{
		try
		{
			return work();
		}
		catch( Exception e )
		{
			CredentialLog.Warn( Name, action, e.Message );
			return fallback;
		}
	}
}

internal static class CredentialLog
{
	public static void Warn( string store, string action, string message )
		=> HackLogger.Warn( "Credentials", $"{store} could not {action}: {message}" );
}
