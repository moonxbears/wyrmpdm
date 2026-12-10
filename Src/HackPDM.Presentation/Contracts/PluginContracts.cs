using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Presentation.Configuration;

namespace HackPDM.Presentation.Contracts;

/// <summary>Capabilities declared by a feature module for host inspection and policy diagnostics.</summary>
[Flags]
public enum PluginCapability
{
	None = 0,
	UiSlots = 1 << 0,
	UiCustomComponents = 1 << 1,
	CommandsAndShortcuts = 1 << 2,
	ReadOnlyQueries = 1 << 3,
	WorkflowInterceptors = 1 << 4,
	PolicyEvaluators = 1 << 5,
	DocumentParsers = 1 << 6,
	ThemeAndResources = 1 << 7,
	AutomationCommands = 1 << 8,
}

/// <summary>Runtime lifecycle state of a registered <see cref="IFeatureModule"/>.</summary>
public enum PluginLoadState
{
	Registered,
	Configured,
	Active,
	Disabled,
	DisabledPendingRestart,
	Faulted,
	Disposed,
}

/// <summary>Declared dependency on another feature module with optional minimum version.</summary>
public sealed record PluginDependency( string ModuleId, Version? MinVersion = null, bool Optional = false )
{
	public string ModuleId { get; init => field = ValidateId( value, nameof( ModuleId ) ); } = ValidateId( ModuleId, nameof( ModuleId ) );

	private static string ValidateId( string value, string paramName )
	{
		if( string.IsNullOrWhiteSpace( value ) ) {
			throw new ArgumentException( "Dependency module ID must not be empty.", paramName );
		}
		return value.Trim();
	}
}

/// <summary>Immutable identity, capability, and dependency metadata for a feature module.</summary>
public sealed record PluginManifest(
	string Id,
	string DisplayName,
	Version Version,
	Version TargetApiVersion,
	PluginCapability Capabilities = PluginCapability.UiSlots,
	IReadOnlyList<PluginDependency>? Dependencies = null,
	IReadOnlyList<string>? After = null,
	IReadOnlyList<string>? Before = null,
	int FallbackOrder = 500,
	bool IsBuiltIn = false )
{
	public string Id { get; init => field = ValidateNonEmpty( value, nameof( Id ) ); } = ValidateNonEmpty( Id, nameof( Id ) );
	public string DisplayName { get; init => field = ValidateNonEmpty( value, nameof( DisplayName ) ); } = ValidateNonEmpty( DisplayName, nameof( DisplayName ) );
	public Version Version { get; init => field = value ?? throw new ArgumentNullException( nameof( Version ) ); } = Version ?? throw new ArgumentNullException( nameof( Version ) );
	public Version TargetApiVersion { get; init => field = value ?? throw new ArgumentNullException( nameof( TargetApiVersion ) ); } = TargetApiVersion ?? throw new ArgumentNullException( nameof( TargetApiVersion ) );

	private static string ValidateNonEmpty( string value, string paramName )
	{
		if( string.IsNullOrWhiteSpace( value ) ) {
			throw new ArgumentException( $"{paramName} must not be null or whitespace.", paramName );
		}
		return value.Trim();
	}
}

/// <summary>Structured diagnostic recorded while composing, starting, disabling, or revoking a feature module.</summary>
public sealed record PluginDiagnostic(
	string ModuleId,
	string Phase,
	string Severity,
	string Message,
	Exception? Error = null );

/// <summary>Point-in-time status snapshot for a registered feature module.</summary>
public sealed record PluginStatusSnapshot(
	PluginManifest Manifest,
	PluginLoadState State,
	string? LastError = null );

/// <summary>
/// Phase 0 pre-settings registration surface executed before <c>settings.json</c> preload starts.
/// Replaces static <c>[ModuleInitializer]</c> hooks and duplicated preset initializers.
/// </summary>
public interface ISchemaRegistry
{
	ISettingsSchemaRegistry SettingsSchemas { get; }
	IWindowPresetRegistry WindowPresets { get; }
	void RegisterJsonTypeInfoResolver( IJsonTypeInfoResolver resolver );
	void RegisterUiConfigSectionRecoverer( string sectionName, Action<AppUiConfig, JsonElement> recover );
}

/// <summary>
/// Unified 4-phase feature module contract implemented by KernelModule, LiteDefaultModule, Full modules, and opt-in modules.
/// </summary>
public interface IFeatureModule : IAsyncDisposable
{
	PluginManifest Manifest { get; }

	/// <summary>Phase 0 (pre-settings preload): register AOT JsonTypeInfo resolvers, settings schemas, and default window presets.</summary>
	void RegisterSchema( ISchemaRegistry schema )
	{
	}

	/// <summary>Phase 1 (host composition): register UI services, slots, commands, shortcuts, pipelines, and Core hooks.</summary>
	void Configure( IEditionServices services );

	/// <summary>Phase 2 (post-build): run async module startup after the service provider and settings are ready.</summary>
	Task StartAsync( IEditionServiceProvider services, CancellationToken ct = default )
	{
		return Task.CompletedTask;
	}

	/// <summary>Phase 3 (UI thread, post-MainWindow): attach shell hooks after MainWindow and HomeView are mounted.</summary>
	Task OnShellReadyAsync( IEditionServiceProvider services, CancellationToken ct = default )
	{
		return Task.CompletedTask;
	}

	/// <summary>Stops active timers, background work, or owned windows before scope revocation or shutdown.</summary>
	Task StopAsync( CancellationToken ct = default )
	{
		return Task.CompletedTask;
	}

	ValueTask IAsyncDisposable.DisposeAsync()
	{
		return ValueTask.CompletedTask;
	}
}

/// <summary>Host controller exposing module status, diagnostics, runtime enable/disable/revocation, and deterministic shutdown.</summary>
public interface IPluginManager
{
	event Action<PluginStatusSnapshot>? ModuleStateChanged;
	IReadOnlyList<PluginStatusSnapshot> GetModules();
	PluginStatusSnapshot? GetModule( string moduleId );
	IReadOnlyList<PluginDiagnostic> GetDiagnostics( string? moduleId = null );
	Task<bool> DisableAsync( string moduleId, bool cascade = false, CancellationToken ct = default );
	Task<bool> EnableAsync( string moduleId, CancellationToken ct = default );
	Task<bool> RevokeAsync( string moduleId, bool cascade = false, CancellationToken ct = default );
	Task ShutdownAsync( CancellationToken ct = default );
}

/// <summary>
/// Transactional per-module lease scope recording revocation and disposal callbacks so failed startup
/// or runtime revocation atomically undoes every registration in reverse order.
/// </summary>
public sealed class PluginRegistrationScope : IAsyncDisposable
{
	private readonly Lock _gate = new();
	private readonly List<Func<ValueTask>> _revokers = [];
	private bool _isRevoked;

	public PluginRegistrationScope( string moduleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( moduleId );
		this.ModuleId = moduleId.Trim();
	}

	public string ModuleId { get; }

	public bool IsRevoked {
		get {
			lock( this._gate ) {
				return this._isRevoked;
			}
		}
	}

	public void Track( Action revoke )
	{
		ArgumentNullException.ThrowIfNull( revoke );
		this.TrackAsync( () => {
			revoke();
			return ValueTask.CompletedTask;
		} );
	}

	public void TrackAsync( Func<ValueTask> revokeAsync )
	{
		ArgumentNullException.ThrowIfNull( revokeAsync );
		lock( this._gate ) {
			if( this._isRevoked ) {
				throw new ObjectDisposedException( $"Registration scope for module '{this.ModuleId}' has already been revoked." );
			}
			this._revokers.Add( revokeAsync );
		}
	}

	public void TrackDisposable( IDisposable resource )
	{
		ArgumentNullException.ThrowIfNull( resource );
		this.Track( resource.Dispose );
	}

	public void TrackAsyncDisposable( IAsyncDisposable resource )
	{
		ArgumentNullException.ThrowIfNull( resource );
		this.TrackAsync( resource.DisposeAsync );
	}

	public async ValueTask RevokeAllAsync()
	{
		Func<ValueTask>[] toRun;
		lock( this._gate ) {
			if( this._isRevoked ) {
				return;
			}
			this._isRevoked = true;
			toRun = [ .. this._revokers ];
			this._revokers.Clear();
		}

		List<Exception>? errors = null;
		for( int i = toRun.Length - 1; i >= 0; i-- ) {
			try {
				await toRun[ i ]().ConfigureAwait( false );
			} catch( Exception ex ) {
				errors ??= [];
				errors.Add( ex );
			}
		}

		if( errors is { Count: > 0 } ) {
			throw new AggregateException( $"One or more errors occurred while revoking module '{this.ModuleId}'.", errors );
		}
	}

	public ValueTask DisposeAsync()
	{
		return this.RevokeAllAsync();
	}
}

/// <summary>
/// Pure deterministic topological module order resolver enforcing unique IDs, required dependency versions,
/// After/Before constraints, cycle detection, and reverse-dependent discovery.
/// </summary>
public static class PluginModuleOrderResolver
{
	private readonly record struct ModuleSortKey( int FallbackOrder, string Id ) : IComparable<ModuleSortKey>
	{
		public int CompareTo( ModuleSortKey other )
		{
			int cmp = this.FallbackOrder.CompareTo( other.FallbackOrder );
			return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( this.Id, other.Id );
		}
	}

	public static IReadOnlyList<IFeatureModule> ResolveOrder( IReadOnlyList<IFeatureModule> modules )
	{
		ArgumentNullException.ThrowIfNull( modules );
		if( modules.Count == 0 ) {
			return [];
		}

		Dictionary<string, IFeatureModule> byId = IndexAndValidateUnique( modules );
		ValidateRequiredDependencies( modules, byId );

		Dictionary<string, List<string>> outgoing = new( byId.Count, StringComparer.OrdinalIgnoreCase );
		Dictionary<string, int> inDegree = new( byId.Count, StringComparer.OrdinalIgnoreCase );
		foreach( string id in byId.Keys ) {
			outgoing[ id ] = [];
			inDegree[ id ] = 0;
		}

		BuildPrecedenceGraph( modules, byId, outgoing, inDegree );

		PriorityQueue<string, ModuleSortKey> ready = new();
		foreach( KeyValuePair<string, int> kv in inDegree ) {
			if( kv.Value == 0 ) {
				PluginManifest m = byId[ kv.Key ].Manifest;
				ready.Enqueue( m.Id, new ModuleSortKey( m.FallbackOrder, m.Id ) );
			}
		}

		List<IFeatureModule> ordered = new( modules.Count );
		while( ready.Count > 0 ) {
			string id = ready.Dequeue();
			ordered.Add( byId[ id ] );
			List<string> dependents = outgoing[ id ];
			for( int i = 0; i < dependents.Count; i++ ) {
				string nextId = dependents[ i ];
				int remaining = inDegree[ nextId ] - 1;
				inDegree[ nextId ] = remaining;
				if( remaining == 0 ) {
					PluginManifest m = byId[ nextId ].Manifest;
					ready.Enqueue( m.Id, new ModuleSortKey( m.FallbackOrder, m.Id ) );
				}
			}
		}

		if( ordered.Count != modules.Count ) {
			HashSet<string> placed = new( ordered.Select( static m => m.Manifest.Id ), StringComparer.OrdinalIgnoreCase );
			string cyclic = string.Join( ", ", modules.Where( m => !placed.Contains( m.Manifest.Id ) ).Select( static m => m.Manifest.Id ) );
			throw new InvalidOperationException( $"Cyclic module dependency detected involving: {cyclic}." );
		}

		return ordered;
	}

	public static IReadOnlySet<string> GetDeclaredDependencySet( IFeatureModule module )
	{
		ArgumentNullException.ThrowIfNull( module );
		HashSet<string> deps = new( StringComparer.OrdinalIgnoreCase );
		PluginManifest manifest = module.Manifest;
		if( manifest.Dependencies is not null ) {
			for( int i = 0; i < manifest.Dependencies.Count; i++ ) {
				deps.Add( manifest.Dependencies[ i ].ModuleId );
			}
		}
		if( manifest.After is not null ) {
			for( int i = 0; i < manifest.After.Count; i++ ) {
				if( !string.IsNullOrWhiteSpace( manifest.After[ i ] ) ) {
					deps.Add( manifest.After[ i ].Trim() );
				}
			}
		}
		return deps;
	}

	public static IReadOnlyList<string> GetActiveReverseDependents(
		string moduleId,
		IReadOnlyList<IFeatureModule> modules,
		IReadOnlySet<string> activeModuleIds )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( moduleId );
		ArgumentNullException.ThrowIfNull( modules );
		ArgumentNullException.ThrowIfNull( activeModuleIds );

		List<string> dependents = [];
		for( int i = 0; i < modules.Count; i++ ) {
			PluginManifest manifest = modules[ i ].Manifest;
			if( string.Equals( manifest.Id, moduleId, StringComparison.OrdinalIgnoreCase )
				|| !activeModuleIds.Contains( manifest.Id )
				|| manifest.Dependencies is null ) {
				continue;
			}
			for( int d = 0; d < manifest.Dependencies.Count; d++ ) {
				PluginDependency dep = manifest.Dependencies[ d ];
				if( !dep.Optional && string.Equals( dep.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase ) ) {
					dependents.Add( manifest.Id );
					break;
				}
			}
		}
		return dependents;
	}

	private static Dictionary<string, IFeatureModule> IndexAndValidateUnique( IReadOnlyList<IFeatureModule> modules )
	{
		Dictionary<string, IFeatureModule> byId = new( modules.Count, StringComparer.OrdinalIgnoreCase );
		for( int i = 0; i < modules.Count; i++ ) {
			IFeatureModule module = modules[ i ] ?? throw new ArgumentException( "Module list must not contain null elements.", nameof( modules ) );
			PluginManifest manifest = module.Manifest ?? throw new InvalidOperationException( $"Module '{module.GetType().FullName}' returned a null Manifest." );
			if( !byId.TryAdd( manifest.Id, module ) ) {
				throw new InvalidOperationException( $"Duplicate feature module ID '{manifest.Id}'." );
			}
		}
		return byId;
	}

	private static void ValidateRequiredDependencies(
		IReadOnlyList<IFeatureModule> modules,
		Dictionary<string, IFeatureModule> byId )
	{
		for( int i = 0; i < modules.Count; i++ ) {
			PluginManifest manifest = modules[ i ].Manifest;
			if( manifest.Dependencies is null ) {
				continue;
			}
			for( int d = 0; d < manifest.Dependencies.Count; d++ ) {
				PluginDependency dep = manifest.Dependencies[ d ];
				if( !byId.TryGetValue( dep.ModuleId, out IFeatureModule? target ) ) {
					if( !dep.Optional ) {
						throw new InvalidOperationException(
							$"Module '{manifest.Id}' requires missing dependency '{dep.ModuleId}'." );
					}
					continue;
				}
				if( dep.MinVersion is not null && target.Manifest.Version < dep.MinVersion ) {
					throw new InvalidOperationException(
						$"Module '{manifest.Id}' requires '{dep.ModuleId}' >= {dep.MinVersion}, but found {target.Manifest.Version}." );
				}
			}
		}
	}

	private static void BuildPrecedenceGraph(
		IReadOnlyList<IFeatureModule> modules,
		Dictionary<string, IFeatureModule> byId,
		Dictionary<string, List<string>> outgoing,
		Dictionary<string, int> inDegree )
	{
		HashSet<(string From, string To)> seen = [];
		for( int i = 0; i < modules.Count; i++ ) {
			PluginManifest manifest = modules[ i ].Manifest;
			if( manifest.Dependencies is not null ) {
				for( int d = 0; d < manifest.Dependencies.Count; d++ ) {
					AddEdgeIfPresent( manifest.Dependencies[ d ].ModuleId, manifest.Id, byId, outgoing, inDegree, seen );
				}
			}
			if( manifest.After is not null ) {
				for( int a = 0; a < manifest.After.Count; a++ ) {
					AddEdgeIfPresent( manifest.After[ a ], manifest.Id, byId, outgoing, inDegree, seen );
				}
			}
			if( manifest.Before is not null ) {
				for( int b = 0; b < manifest.Before.Count; b++ ) {
					AddEdgeIfPresent( manifest.Id, manifest.Before[ b ], byId, outgoing, inDegree, seen );
				}
			}
		}
	}

	private static void AddEdgeIfPresent(
		string? fromId,
		string? toId,
		Dictionary<string, IFeatureModule> byId,
		Dictionary<string, List<string>> outgoing,
		Dictionary<string, int> inDegree,
		HashSet<(string From, string To)> seen )
	{
		if( string.IsNullOrWhiteSpace( fromId ) || string.IsNullOrWhiteSpace( toId ) ) {
			return;
		}
		if( !byId.TryGetValue( fromId.Trim(), out IFeatureModule? fromMod )
			|| !byId.TryGetValue( toId.Trim(), out IFeatureModule? toMod ) ) {
			return;
		}
		string canonicalFrom = fromMod.Manifest.Id;
		string canonicalTo = toMod.Manifest.Id;
		if( string.Equals( canonicalFrom, canonicalTo, StringComparison.OrdinalIgnoreCase ) ) {
			throw new InvalidOperationException( $"Module '{canonicalFrom}' cannot depend on or order against itself." );
		}
		if( seen.Add( (canonicalFrom, canonicalTo) ) ) {
			outgoing[ canonicalFrom ].Add( canonicalTo );
			inDegree[ canonicalTo ]++;
		}
	}
}