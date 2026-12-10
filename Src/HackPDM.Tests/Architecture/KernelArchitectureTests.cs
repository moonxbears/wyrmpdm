using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;

using NetArchTest.Rules;

namespace HackPDM.Tests.Architecture;

public sealed class KernelArchitectureTests
{
	private static readonly Assembly CoreAssembly = typeof( AsyncDelay ).Assembly;
	private static readonly Assembly PresentationAssembly = typeof( AppUiConfig ).Assembly;

	[Fact]
	public void Core_AssemblyReferences_MustMatchStrictAllowlist()
	{
		string[] disallowed = CoreAssembly.GetReferencedAssemblies()
			.Select( static a => a.Name! )
			.Where( static name =>
				!name.StartsWith( "System.", StringComparison.Ordinal )
				&& !string.Equals( name, "System", StringComparison.Ordinal )
				&& !string.Equals( name, "netstandard", StringComparison.Ordinal )
				&& !string.Equals( name, "mscorlib", StringComparison.Ordinal )
				&& !name.StartsWith( "Microsoft.Win32.", StringComparison.Ordinal )
				&& !string.Equals( name, "Meziantou.Framework.Win32.CredentialManager", StringComparison.Ordinal ) )
			.ToArray();

		Assert.Empty( disallowed );
	}

	[Fact]
	public void Core_MustNotGrantInternalsVisibleToUi()
	{
		string[] ivtTargets = CoreAssembly.GetCustomAttributes<InternalsVisibleToAttribute>()
			.Select( static a => a.AssemblyName.Split( ',' )[ 0 ].Trim() )
			.ToArray();

		Assert.Equal( [ "HackPDM.Tests" ], ivtTargets );
	}

	[Fact]
	public void Core_OdooTransportAndOps_MustBeInternal()
	{
		string[] expectedInternalTypes =
		[
			"HackPDM.Core.Odoo.OdooRpc",
			"HackPDM.Core.Odoo.OdooTransport",
			"HackPDM.Core.Odoo.JsonRpcRequest",
			"HackPDM.Core.Odoo.JsonRpcResponse",
			"HackPDM.Core.Odoo.Repository`1",
			"HackPDM.Core.Ops.OpCommit",
			"HackPDM.Core.Ops.OpCommitStaging",
			"HackPDM.Core.Ops.OpCheckout",
			"HackPDM.Core.Ops.OpDownload",
			"HackPDM.Core.Ops.OpDelete",
			"HackPDM.Core.Ops.OpRunner",
		];

		foreach( string fullName in expectedInternalTypes ) {
			Type? t = CoreAssembly.GetType( fullName, throwOnError: false );
			Assert.True( t is not null, $"Expected internal type '{fullName}' was not found in HackPDM.Core." );
			Assert.False( t!.IsPublic, $"Type '{fullName}' must NOT be public in HackPDM.Core." );
		}
	}

	[Fact]
	public void Core_Namespaces_MustBeAcyclic()
	{
		Dictionary<string, HashSet<string>> graph = BuildNamespaceDependencyGraph( CoreAssembly, "HackPDM.Core." );
		List<List<string>> cycles = FindStronglyConnectedComponents( graph )
			.Where( static scc => scc.Count > 1 )
			.ToList();

		Assert.True(
			cycles.Count == 0,
			"HackPDM.Core namespaces contain cyclic dependencies: "
			+ string.Join( "; ", cycles.Select( static c => string.Join( " <-> ", c ) ) ) );
	}

	[Fact]
	public void Presentation_AssemblyReferences_MustMatchPureNet10Allowlist()
	{
		string[] disallowed = PresentationAssembly.GetReferencedAssemblies()
			.Select( static a => a.Name! )
			.Where( static name =>
				!name.StartsWith( "System.", StringComparison.Ordinal )
				&& !string.Equals( name, "System", StringComparison.Ordinal )
				&& !string.Equals( name, "netstandard", StringComparison.Ordinal )
				&& !string.Equals( name, "mscorlib", StringComparison.Ordinal )
				&& !string.Equals( name, "HackPDM.Core", StringComparison.Ordinal )
				&& !string.Equals( name, "CommunityToolkit.Mvvm", StringComparison.Ordinal ) )
			.ToArray();

		Assert.Empty( disallowed );

		TestResult uiDepResult = Types.InAssembly( PresentationAssembly )
			.Should()
			.NotHaveDependencyOnAny( "Microsoft.UI", "Windows", "Uno", "HackPDM.UI.Contracts", "HackPDM.Full", "HackPDM.Full.Presentation" )
			.GetResult();
		Assert.True( uiDepResult.IsSuccessful, "HackPDM.Presentation must not depend on UI or Full assemblies." );

		string[] forbiddenTokens = [ "DependencyGraph", "ThemeSettings", "AccessibilitySettings", "PipWindow", "SmoothScroll", "TreeBranchGuides" ];
		foreach( Type t in PresentationAssembly.GetTypes() ) {
			string fullName = t.FullName ?? t.Name;
			foreach( string token in forbiddenTokens )
				Assert.DoesNotContain( token, fullName, StringComparison.Ordinal );
		}
	}

	[Fact]
	public void Core_MustRetainMandatoryResilienceTypes()
	{
		Assert.NotNull( CoreAssembly.GetType( "HackPDM.Core.Primitives.AsyncDelay", throwOnError: false ) );
		Assert.NotNull( CoreAssembly.GetType( "HackPDM.Core.Ops.OpDownloadResume", throwOnError: false ) );
	}

	[Fact]
	public void UiContracts_HasZeroFullKnowledge_ZeroCorePortImplementations_AndZeroBannedSymbols()
	{
		string? liteRoot = TryLocateLiteRoot();
		Assert.NotNull( liteRoot );

		string uiContractsBin = Path.Combine( liteRoot!, "Src", "HackPDM.UI.Contracts", "bin" );
		Assert.True(
			Directory.Exists( uiContractsBin ),
			$"Built HackPDM.UI.Contracts output directory not found at '{uiContractsBin}'. Build HackPDM.Lite.sln before running HackPDM.Tests." );

#if DEBUG
		const string ActiveConfiguration = "Debug";
#else
		const string ActiveConfiguration = "Release";
#endif
		string configSegment = $"{Path.DirectorySeparatorChar}{ActiveConfiguration}{Path.DirectorySeparatorChar}";
		string refSegment = $"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}";
		string[] contractDlls = Directory.GetFiles( uiContractsBin, "HackPDM.UI.Contracts.dll", SearchOption.AllDirectories )
			.Where( path => path.Contains( configSegment, StringComparison.OrdinalIgnoreCase )
				&& !path.Contains( refSegment, StringComparison.OrdinalIgnoreCase ) )
			.ToArray();

		Assert.True(
			contractDlls.Length > 0,
			$"Built HackPDM.UI.Contracts assembly (HackPDM.UI.Contracts.dll) was not found under '{uiContractsBin}' for configuration '{ActiveConfiguration}'. Build HackPDM.Lite.sln -c {ActiveConfiguration} before running HackPDM.Tests." );

		foreach( string dll in contractDlls ) {
			AssertUiContractsMetadataInvariants( dll );
		}
	}

	private static void AssertUiContractsMetadataInvariants( string assemblyPath )
	{
		string[] forbiddenAssemblyPrefixes =
		[
			"System.Net.Http",
			"HackPDM.Full",
			"HackPDM.Adapters",
			"HackPDM.Lite",
			"Microsoft.AspNetCore",
			"Grpc.",
			"HotChocolate",
			"ModelContextProtocol",
		];

		string[] forbiddenCoreInterfaces =
		[
			typeof( IPdmWorkflowService ).FullName!,
			typeof( IPdmReadClient ).FullName!,
			typeof( IOdooReadOnlyGateway ).FullName!,
		];

		string[] forbiddenFullTokens =
		[
			"DependencyGraph",
			"ThemeSettings",
			"AccessibilitySettings",
			"PipWindow",
			"SmoothScroll",
			"TreeBranchGuides",
			"HackPDM.Full",
			"HackPDM.Adapters",
		];

		string[] forbiddenTypeRefTokens =
		[
			"HackPDM.Core.Ops",
			"OdooRpc",
			"OdooTransport",
			"System.Net.Http.HttpClient",
			"System.Net.Http.HttpMessageInvoker",
			"System.Net.Http.SocketsHttpHandler",
			"System.Net.Http.HttpClientHandler",
			"System.Net.WebClient",
			"System.Net.WebRequest",
			"System.Net.Sockets.TcpClient",
			"HackPDM.Full",
			"HackPDM.Adapters",
		];

		using FileStream stream = File.OpenRead( assemblyPath );
		using PEReader peReader = new( stream );
		MetadataReader reader = peReader.GetMetadataReader();
		string assemblyName = reader.GetString( reader.GetAssemblyDefinition().Name );

		foreach( AssemblyReferenceHandle handle in reader.AssemblyReferences ) {
			string refName = reader.GetString( reader.GetAssemblyReference( handle ).Name );
			foreach( string prefix in forbiddenAssemblyPrefixes ) {
				bool matched = prefix.EndsWith( '.' )
					? refName.StartsWith( prefix, StringComparison.OrdinalIgnoreCase )
					: string.Equals( refName, prefix, StringComparison.OrdinalIgnoreCase )
						|| refName.StartsWith( prefix + ".", StringComparison.OrdinalIgnoreCase );
				Assert.False( matched, $"{assemblyName} ({assemblyPath}) references forbidden assembly '{refName}' (matched '{prefix}')." );
			}
		}

		foreach( TypeDefinitionHandle tdHandle in reader.TypeDefinitions ) {
			TypeDefinition td = reader.GetTypeDefinition( tdHandle );
			string typeName = GetMetadataFullName( reader, td.Namespace, td.Name );
			foreach( string token in forbiddenFullTokens ) {
				Assert.DoesNotContain( token, typeName, StringComparison.Ordinal );
			}

			foreach( InterfaceImplementationHandle iiHandle in td.GetInterfaceImplementations() ) {
				string? ifaceName = ResolveMetadataEntityName( reader, reader.GetInterfaceImplementation( iiHandle ).Interface );
				if( ifaceName is not null ) {
					Assert.False(
						forbiddenCoreInterfaces.Contains( ifaceName, StringComparer.Ordinal ),
						$"{assemblyName}: type '{typeName}' must not implement sealed Core port '{ifaceName}'." );
				}
			}
		}

		foreach( TypeReferenceHandle trHandle in reader.TypeReferences ) {
			TypeReference tr = reader.GetTypeReference( trHandle );
			string fullName = GetMetadataFullName( reader, tr.Namespace, tr.Name );
			foreach( string token in forbiddenTypeRefTokens ) {
				Assert.False(
					fullName.Contains( token, StringComparison.Ordinal ),
					$"{assemblyName}: references forbidden type '{fullName}' (matched '{token}')." );
			}
		}
	}

	private static string? ResolveMetadataEntityName( MetadataReader reader, EntityHandle handle )
	{
		return handle.Kind switch {
			HandleKind.TypeReference => GetTypeRefFullName( reader, ( TypeReferenceHandle )handle ),
			HandleKind.TypeDefinition => GetTypeDefFullName( reader, ( TypeDefinitionHandle )handle ),
			_ => null,
		};
	}

	private static string GetTypeRefFullName( MetadataReader reader, TypeReferenceHandle handle )
	{
		TypeReference tr = reader.GetTypeReference( handle );
		return GetMetadataFullName( reader, tr.Namespace, tr.Name );
	}

	private static string GetTypeDefFullName( MetadataReader reader, TypeDefinitionHandle handle )
	{
		TypeDefinition td = reader.GetTypeDefinition( handle );
		return GetMetadataFullName( reader, td.Namespace, td.Name );
	}

	private static string GetMetadataFullName( MetadataReader reader, StringHandle nsHandle, StringHandle nameHandle )
	{
		string ns = reader.GetString( nsHandle );
		string name = reader.GetString( nameHandle );
		return string.IsNullOrEmpty( ns ) ? name : $"{ns}.{name}";
	}

	private static string? TryLocateLiteRoot()
	{
		for( DirectoryInfo? dir = new( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent ) {
			if( File.Exists( Path.Combine( dir.FullName, "HackPDM.Lite.sln" ) ) ) {
				return dir.FullName;
			}
		}

		return null;
	}

	private static Dictionary<string, HashSet<string>> BuildNamespaceDependencyGraph( Assembly assembly, string nsPrefix )
	{
		Dictionary<string, HashSet<string>> graph = new( StringComparer.Ordinal );
		const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

		foreach( Type type in assembly.GetTypes() ) {
			string? fromNs = NormalizeNs( type.Namespace, nsPrefix );
			if( fromNs is null )
				continue;

			if( !graph.TryGetValue( fromNs, out HashSet<string>? edges ) )
				graph[ fromNs ] = edges = new( StringComparer.Ordinal );

			HashSet<Type> visited = [];
			void AddTypeRef( Type? referenced )
			{
				if( referenced is null || !visited.Add( referenced ) )
					return;
				if( referenced.HasElementType )
					AddTypeRef( referenced.GetElementType() );
				if( referenced.IsGenericType ) {
					AddTypeRef( referenced.GetGenericTypeDefinition() );
					foreach( Type arg in referenced.GetGenericArguments() )
						AddTypeRef( arg );
				}
				if( referenced.IsGenericParameter ) {
					foreach( Type c in referenced.GetGenericParameterConstraints() )
						AddTypeRef( c );
					return;
				}
				if( referenced.Assembly != assembly )
					return;
				string? toNs = NormalizeNs( referenced.Namespace, nsPrefix );
				if( toNs is not null && !string.Equals( toNs, fromNs, StringComparison.Ordinal ) ) {
					edges.Add( toNs );
					if( !graph.ContainsKey( toNs ) )
						graph[ toNs ] = new( StringComparer.Ordinal );
				}
			}

			AddTypeRef( type.BaseType );
			foreach( Type iface in type.GetInterfaces() )
				AddTypeRef( iface );
			foreach( FieldInfo f in type.GetFields( AllMembers ) )
				AddTypeRef( f.FieldType );
			foreach( PropertyInfo p in type.GetProperties( AllMembers ) )
				AddTypeRef( p.PropertyType );
			foreach( EventInfo e in type.GetEvents( AllMembers ) )
				AddTypeRef( e.EventHandlerType );
			foreach( ConstructorInfo c in type.GetConstructors( AllMembers ) ) {
				foreach( ParameterInfo pi in c.GetParameters() )
					AddTypeRef( pi.ParameterType );
			}
			foreach( MethodInfo m in type.GetMethods( AllMembers ) ) {
				AddTypeRef( m.ReturnType );
				foreach( ParameterInfo pi in m.GetParameters() )
					AddTypeRef( pi.ParameterType );
				if( m.GetMethodBody() is { } body ) {
					foreach( LocalVariableInfo loc in body.LocalVariables )
						AddTypeRef( loc.LocalType );
				}
			}
		}
		return graph;

		static string? NormalizeNs( string? ns, string prefix )
			=> ns is not null && ns.StartsWith( prefix, StringComparison.Ordinal ) ? ns : null;
	}

	private static List<List<string>> FindStronglyConnectedComponents( Dictionary<string, HashSet<string>> graph )
	{
		int index = 0;
		Dictionary<string, int> indices = new( StringComparer.Ordinal );
		Dictionary<string, int> lowlink = new( StringComparer.Ordinal );
		HashSet<string> onStack = new( StringComparer.Ordinal );
		Stack<string> stack = new();
		List<List<string>> result = [];

		void StrongConnect( string v )
		{
			indices[ v ] = index;
			lowlink[ v ] = index;
			index++;
			stack.Push( v );
			onStack.Add( v );

			if( graph.TryGetValue( v, out HashSet<string>? neighbors ) ) {
				foreach( string w in neighbors ) {
					if( !indices.ContainsKey( w ) ) {
						StrongConnect( w );
						lowlink[ v ] = Math.Min( lowlink[ v ], lowlink[ w ] );
					} else if( onStack.Contains( w ) ) {
						lowlink[ v ] = Math.Min( lowlink[ v ], indices[ w ] );
					}
				}
			}

			if( lowlink[ v ] == indices[ v ] ) {
				List<string> scc = [];
				string w;
				do {
					w = stack.Pop();
					onStack.Remove( w );
					scc.Add( w );
				}
				while( !string.Equals( w, v, StringComparison.Ordinal ) );
				result.Add( scc );
			}
		}

		foreach( string v in graph.Keys ) {
			if( !indices.ContainsKey( v ) )
				StrongConnect( v );
		}
		return result;
	}
}