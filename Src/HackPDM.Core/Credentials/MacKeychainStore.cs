using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace HackPDM.Core.Credentials;

/// <summary>
/// The macOS login keychain: one generic password per target (service "HackPDM", account = target), the
/// secret being the user name and password as JSON. Uses the modern <c>SecItem*</c> APIs of
/// Security.framework backed by CoreFoundation dictionaries.
/// </summary>
[SupportedOSPlatform( "macos" )]
internal sealed partial class MacKeychainStore : ICredentialStore
{
	private const string Security = "/System/Library/Frameworks/Security.framework/Security";
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
	private const uint CfStringEncodingUtf8 = 0x08000100;
	private const int ErrSecSuccess = 0;
	private const int ErrSecDuplicateItem = -25299;
	private const int ErrSecItemNotFound = -25300;
	private static readonly byte[] Service = Encoding.UTF8.GetBytes( "HackPDM" );
	private static readonly Lock SymbolsGate = new();
	private static SecSymbols? _symbols;

	public string Name => "macOS Keychain";

	public StoredCredential? Read( string target )
		=> RunWithQuery( "read", target, default( StoredCredential? ), ( symbols, query ) =>
		{
			CFDictionarySetValue( query, symbols.SecReturnData, symbols.CfBooleanTrue );
			CFDictionarySetValue( query, symbols.SecMatchLimit, symbols.SecMatchLimitOne );

			IntPtr result = IntPtr.Zero;
			try
			{
				int status = SecItemCopyMatching( query, out result );
				if( status == ErrSecItemNotFound || !CheckStatus( "read", status ) || result == IntPtr.Zero )
					return null;
				nint length = CFDataGetLength( result );
				IntPtr bytes = CFDataGetBytePtr( result );
				if( bytes == IntPtr.Zero || length <= 0 || length > int.MaxValue )
					return null;
				return CredentialSecret.Decode( Marshal.PtrToStringUTF8( bytes, (int)length ) );
			}
			finally
			{
				Release( result );
			}
		} );

	public bool Write( string target, string userName, string password )
	{
		if( string.IsNullOrEmpty( target ) || userName is null || password is null )
			return false;
		byte[] secret = Encoding.UTF8.GetBytes( CredentialSecret.Encode( userName, password ) );
		try
		{
			return RunWithQuery( "write", target, false, ( symbols, query ) =>
			{
				IntPtr secretData = IntPtr.Zero;
				IntPtr updateDict = IntPtr.Zero;
				IntPtr addDict = IntPtr.Zero;
				try
				{
					secretData = CFDataCreate( IntPtr.Zero, secret, secret.Length );
					updateDict = CreateDictionary( symbols );
					if( secretData == IntPtr.Zero || updateDict == IntPtr.Zero )
						return false;
					CFDictionarySetValue( updateDict, symbols.SecValueData, secretData );

					int status = SecItemUpdate( query, updateDict );
					if( status == ErrSecItemNotFound )
					{
						addDict = CreateBaseQuery( symbols, target, out IntPtr addService, out IntPtr addAccount );
						try
						{
							if( addDict == IntPtr.Zero )
								return false;
							CFDictionarySetValue( addDict, symbols.SecValueData, secretData );
							status = SecItemAdd( addDict, IntPtr.Zero );
							if( status == ErrSecDuplicateItem )
								status = SecItemUpdate( query, updateDict );
						}
						finally
						{
							Release( addService );
							Release( addAccount );
						}
					}
					return CheckStatus( "write", status );
				}
				finally
				{
					Release( addDict );
					Release( updateDict );
					Release( secretData );
				}
			} );
		}
		finally
		{
			Array.Clear( secret );
		}
	}

	public bool Delete( string target )
		=> RunWithQuery( "delete", target, false, ( _, query ) =>
		{
			int status = SecItemDelete( query );
			return status == ErrSecItemNotFound || CheckStatus( "delete", status );
		} );

	private bool CheckStatus( string action, int status )
	{
		if( status != ErrSecSuccess )
			CredentialLog.Warn( Name, action, $"OSStatus {status}" );
		return status == ErrSecSuccess;
	}

	private T RunWithQuery<T>( string action, string target, T failureResult, Func<SecSymbols, IntPtr, T> handler )
	{
		if( string.IsNullOrEmpty( target ) )
			return failureResult;
		try
		{
			SecSymbols symbols = ResolveSymbols();
			IntPtr query = CreateBaseQuery( symbols, target, out IntPtr serviceStr, out IntPtr accountStr );
			try
			{
				if( query == IntPtr.Zero )
					return failureResult;
				return handler( symbols, query );
			}
			finally
			{
				Release( query );
				Release( serviceStr );
				Release( accountStr );
			}
		}
		catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
		{
			CredentialLog.Warn( Name, action, e.Message );
			return failureResult;
		}
	}

	private static IntPtr CreateDictionary( SecSymbols symbols )
		=> CFDictionaryCreateMutable( IntPtr.Zero, 0, symbols.CfTypeDictionaryKeyCallBacks, symbols.CfTypeDictionaryValueCallBacks );

	private static IntPtr CreateBaseQuery( SecSymbols symbols, string target, out IntPtr serviceStr, out IntPtr accountStr )
	{
		serviceStr = IntPtr.Zero;
		accountStr = IntPtr.Zero;
		IntPtr query = CreateDictionary( symbols );
		if( query == IntPtr.Zero )
			return IntPtr.Zero;

		serviceStr = CreateCfString( Service );
		accountStr = CreateCfString( Encoding.UTF8.GetBytes( target ) );
		if( serviceStr == IntPtr.Zero || accountStr == IntPtr.Zero )
		{
			Release( query );
			return IntPtr.Zero;
		}

		CFDictionarySetValue( query, symbols.SecClass, symbols.SecClassGenericPassword );
		CFDictionarySetValue( query, symbols.SecAttrService, serviceStr );
		CFDictionarySetValue( query, symbols.SecAttrAccount, accountStr );
		return query;
	}

	private static IntPtr CreateCfString( byte[] utf8Bytes )
		=> CFStringCreateWithBytes( IntPtr.Zero, utf8Bytes, utf8Bytes.Length, CfStringEncodingUtf8, isExternalRepresentation: 0 );

	private static void Release( IntPtr handle )
	{
		if( handle != IntPtr.Zero )
			CFRelease( handle );
	}

	private static SecSymbols ResolveSymbols()
	{
		lock( SymbolsGate )
		{
			if( _symbols is not null )
				return _symbols;

			IntPtr sec = NativeLibrary.Load( Security );
			IntPtr cf = NativeLibrary.Load( CoreFoundation );
			_symbols = new(
				SecClass: ReadCfConstant( sec, "kSecClass" ),
				SecClassGenericPassword: ReadCfConstant( sec, "kSecClassGenericPassword" ),
				SecAttrService: ReadCfConstant( sec, "kSecAttrService" ),
				SecAttrAccount: ReadCfConstant( sec, "kSecAttrAccount" ),
				SecValueData: ReadCfConstant( sec, "kSecValueData" ),
				SecReturnData: ReadCfConstant( sec, "kSecReturnData" ),
				SecMatchLimit: ReadCfConstant( sec, "kSecMatchLimit" ),
				SecMatchLimitOne: ReadCfConstant( sec, "kSecMatchLimitOne" ),
				CfBooleanTrue: ReadCfConstant( cf, "kCFBooleanTrue" ),
				CfTypeDictionaryKeyCallBacks: NativeLibrary.GetExport( cf, "kCFTypeDictionaryKeyCallBacks" ),
				CfTypeDictionaryValueCallBacks: NativeLibrary.GetExport( cf, "kCFTypeDictionaryValueCallBacks" ) );
			return _symbols;
		}
	}

	private static IntPtr ReadCfConstant( IntPtr library, string symbol )
		=> Marshal.ReadIntPtr( NativeLibrary.GetExport( library, symbol ) );

	private sealed record SecSymbols(
		IntPtr SecClass,
		IntPtr SecClassGenericPassword,
		IntPtr SecAttrService,
		IntPtr SecAttrAccount,
		IntPtr SecValueData,
		IntPtr SecReturnData,
		IntPtr SecMatchLimit,
		IntPtr SecMatchLimitOne,
		IntPtr CfBooleanTrue,
		IntPtr CfTypeDictionaryKeyCallBacks,
		IntPtr CfTypeDictionaryValueCallBacks );

	[LibraryImport( Security )]
	private static partial int SecItemCopyMatching( IntPtr query, out IntPtr result );

	[LibraryImport( Security )]
	private static partial int SecItemAdd( IntPtr attributes, IntPtr result );

	[LibraryImport( Security )]
	private static partial int SecItemUpdate( IntPtr query, IntPtr attributesToUpdate );

	[LibraryImport( Security )]
	private static partial int SecItemDelete( IntPtr query );

	[LibraryImport( CoreFoundation )]
	private static partial IntPtr CFDictionaryCreateMutable( IntPtr allocator, nint capacity, IntPtr keyCallBacks, IntPtr valueCallBacks );

	[LibraryImport( CoreFoundation )]
	private static partial void CFDictionarySetValue( IntPtr dict, IntPtr key, IntPtr value );

	[LibraryImport( CoreFoundation )]
	private static partial IntPtr CFStringCreateWithBytes( IntPtr allocator, byte[] bytes, nint numBytes, uint encoding, byte isExternalRepresentation );

	[LibraryImport( CoreFoundation )]
	private static partial IntPtr CFDataCreate( IntPtr allocator, byte[] bytes, nint length );

	[LibraryImport( CoreFoundation )]
	private static partial nint CFDataGetLength( IntPtr data );

	[LibraryImport( CoreFoundation )]
	private static partial IntPtr CFDataGetBytePtr( IntPtr data );

	[LibraryImport( CoreFoundation )]
	private static partial void CFRelease( IntPtr cf );
}
