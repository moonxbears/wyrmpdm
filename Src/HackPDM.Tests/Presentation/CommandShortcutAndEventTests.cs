using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.State;

namespace HackPDM.Tests.Presentation;

/// <summary>
/// High-signal behavioral tests for <see cref="CommandRegistry"/>, <see cref="ShortcutRegistry"/>,
/// <see cref="UiEventBus"/>, <see cref="PluginModuleOrderResolver"/>, <see cref="PluginRegistrationScope"/>,
/// and <see cref="SessionStateBag"/>.
/// </summary>
public sealed class CommandShortcutAndEventTests
{
	private sealed class RecordingCommandInterceptor(
		string interceptorId,
		int priority,
		List<string> trace,
		bool allow = true ) : ICommandInterceptor
	{
		private readonly List<string> _trace = trace;
		private readonly bool _allow = allow;

		public string InterceptorId { get; } = interceptorId;
		public int Priority { get; } = priority;
		public Exception? ObservedError { get; private set; }

		public ValueTask<bool> OnExecutingAsync( string commandId, object? parameter, CancellationToken ct )
		{
			_ = parameter;
			_ = ct;
			this._trace.Add( $"before:{this.InterceptorId}:{commandId}" );
			return ValueTask.FromResult( this._allow );
		}

		public ValueTask OnExecutedAsync( string commandId, object? parameter, Exception? error, CancellationToken ct )
		{
			_ = parameter;
			_ = ct;
			this.ObservedError = error;
			this._trace.Add( $"after:{this.InterceptorId}:{commandId}:{( error is null ? "ok" : error.GetType().Name )}" );
			return ValueTask.CompletedTask;
		}
	}

	private sealed class StubFeatureModule( PluginManifest manifest ) : IFeatureModule
	{
		public PluginManifest Manifest { get; } = manifest;

		public void Configure( IEditionServices services )
		{
			_ = services;
		}
	}

	private sealed class DisposableSpy( string name, List<string> trace ) : IDisposable
	{
		private readonly string _name = name;
		private readonly List<string> _trace = trace;

		public void Dispose()
		{
			this._trace.Add( $"dispose:{this._name}" );
		}
	}

	private sealed class AsyncDisposableSpy( string name, List<string> trace ) : IAsyncDisposable
	{
		private readonly string _name = name;
		private readonly List<string> _trace = trace;

		public ValueTask DisposeAsync()
		{
			this._trace.Add( $"disposeAsync:{this._name}" );
			return ValueTask.CompletedTask;
		}
	}

	[Fact]
	public async Task CommandRegistry_SupportsAddModifyReplaceRemove_AndInterceptorVetoAndErrorReporting()
	{
		CommandRegistry registry = new();
		ICommandRegistry kernel = registry.CreateScopedRegistry( "kernel" );
		ICommandRegistry pluginA = registry.CreateScopedRegistry( "plugin.a" );
		ICommandRegistry pluginB = registry.CreateScopedRegistry( "plugin.b" );

		List<string> trace = [];
		kernel.Add( new CommandDescriptor(
			"kernel.entry.commit",
			"Commit",
			static p => p is not string s || s != "disabled",
			( p, _ ) => {
				trace.Add( $"exec:kernel:{p}" );
				return Task.CompletedTask;
			} ) );

		// Modify preserves execution while updating title and tightening CanExecute.
		pluginA.Modify(
			"kernel.entry.commit",
			static c => c with {
				Title = "Commit (Reviewed)",
				CanExecute = p => c.CanExecute( p ) && !Equals( p, "unreviewed" ),
			} );
		Assert.Equal( "Commit (Reviewed)", registry.GetDescriptor( "kernel.entry.commit" )?.Title );
		Assert.False( registry.CanExecute( "kernel.entry.commit", "unreviewed" ) );
		Assert.True( registry.CanExecute( "kernel.entry.commit", "ok" ) );

		// Priority-ordered interceptors run before/after in LIFO nesting and match wildcards.
		RecordingCommandInterceptor outer = new( "plugin.a.outer", priority: 10, trace );
		RecordingCommandInterceptor inner = new( "plugin.a.inner", priority: 20, trace );
		pluginA.AddInterceptor( "kernel.entry.*", outer );
		pluginA.AddInterceptor( "*", inner );

		await registry.ExecuteAsync( "kernel.entry.commit", "ok" );
		Assert.Equal(
			[
				"before:plugin.a.outer:kernel.entry.commit",
				"before:plugin.a.inner:kernel.entry.commit",
				"exec:kernel:ok",
				"after:plugin.a.inner:kernel.entry.commit:ok",
				"after:plugin.a.outer:kernel.entry.commit:ok",
			],
			trace );

		// Pre-cancel veto stops downstream interceptors and prevents execution.
		trace.Clear();
		RecordingCommandInterceptor veto = new( "plugin.b.veto", priority: 15, trace, allow: false );
		pluginB.AddInterceptor( "kernel.entry.commit", veto );
		await registry.ExecuteAsync( "kernel.entry.commit", "ok" );
		Assert.Equal(
			[
				"before:plugin.a.outer:kernel.entry.commit",
				"before:plugin.b.veto:kernel.entry.commit",
			],
			trace );
		pluginB.RemoveInterceptor( "plugin.b.veto" );

		// Replace with failing command reports exact exception to entered interceptors and propagates it.
		trace.Clear();
		InvalidOperationException expected = new( "commit-boom" );
		Assert.Throws<InvalidOperationException>( () => pluginB.Replace(
			"kernel.entry.missing",
			new CommandDescriptor( "kernel.entry.missing", "X", static _ => true, static ( _, _ ) => Task.CompletedTask ),
			strictTarget: true ) );
		pluginB.Replace(
			"kernel.entry.commit",
			new CommandDescriptor( "kernel.entry.commit", "Exploding", static _ => true, ( _, _ ) => Task.FromException( expected ) ),
			strictTarget: true );

		InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
			() => registry.ExecuteAsync( "kernel.entry.commit", "ok" ) );
		Assert.Same( expected, thrown );
		Assert.Same( expected, outer.ObservedError );
		Assert.Same( expected, inner.ObservedError );

		// Remove hides command; RevokeOwner restores underlying kernel command cleanly.
		pluginB.Remove( "kernel.entry.commit" );
		Assert.False( registry.IsRegistered( "kernel.entry.commit" ) );
		_ = registry.RevokeOwner( "plugin.b" );
		Assert.True( registry.IsRegistered( "kernel.entry.commit" ) );
		Assert.Equal( "Commit (Reviewed)", registry.GetDescriptor( "kernel.entry.commit" )?.Title );
	}

	public static TheoryData<string?, string?, string?, bool, string?> ShortcutPrecedenceCases()
	{
		return new TheoryData<string?, string?, string?, bool, string?>
		{
			// activePage, focusedContainer, activeDialog, isUiLocked, expectedShortcutId
			{ null, null, null, false, "kernel.sc.global" },
			{ NavPageId.FileManager.Value, null, null, false, "kernel.sc.page" },
			{ NavPageId.FileManager.Value, "fm.tree", null, false, "kernel.sc.container" },
			{ NavPageId.FileManager.Value, "fm.tree", "other.dialog", false, "kernel.sc.dialogAny" },
			{ NavPageId.FileManager.Value, "fm.tree", "confirm.dialog", false, "kernel.sc.dialogExact" },
			{ NavPageId.FileManager.Value, "fm.tree", "confirm.dialog", true, "kernel.sc.globalLocked" },
		};
	}

	[Theory]
	[MemberData( nameof( ShortcutPrecedenceCases ) )]
	public void ShortcutRegistry_EnforcesScopePrecedenceAndUiLockGating(
		string? activePage,
		string? focusedContainer,
		string? activeDialog,
		bool isUiLocked,
		string? expectedShortcutId )
	{
		ShortcutRegistry registry = new();
		KeyChord chord = new( "F", KeyModifiers.Control );

		registry.Add( new ShortcutDescriptor( "kernel.sc.global", chord, ShortcutScope.Global, "cmd.global" ) );
		registry.Add( new ShortcutDescriptor( "kernel.sc.globalLocked", chord, ShortcutScope.Global, "cmd.locked", AllowWhileUiLocked: true, Priority: -1 ) );
		registry.Add( new ShortcutDescriptor( "kernel.sc.page", chord, ShortcutScope.Page( NavPageId.FileManager ), "cmd.page" ) );
		registry.Add( new ShortcutDescriptor( "kernel.sc.container", chord, ShortcutScope.Container( "fm.tree" ), "cmd.container" ) );
		registry.Add( new ShortcutDescriptor( "kernel.sc.dialogAny", chord, ShortcutScope.Dialog(), "cmd.dialogAny" ) );
		registry.Add( new ShortcutDescriptor( "kernel.sc.dialogExact", chord, ShortcutScope.Dialog( "confirm.dialog" ), "cmd.dialogExact" ) );

		ShortcutContext ctx = new(
			activePage is null ? null : new NavPageId( activePage ),
			focusedContainer,
			activeDialog,
			isUiLocked );
		ShortcutDescriptor? resolved = registry.Resolve( chord, ctx );
		Assert.Equal( expectedShortcutId, resolved?.ShortcutId );
	}

	[Fact]
	public void ShortcutRegistry_ReportsSameScopeConflicts_AndSupportsRebindRemoveAndRestore()
	{
		ShortcutRegistry registry = new();
		IShortcutRegistry kernel = registry.CreateScopedRegistry( "kernel" );
		IShortcutRegistry plugin = registry.CreateScopedRegistry( "plugin.keys" );
		KeyChord ctrlF = new( "F", KeyModifiers.Control );
		KeyChord ctrlShiftF = new( "F", KeyModifiers.Control | KeyModifiers.Shift );

		kernel.Add( new ShortcutDescriptor( "kernel.sc.find", ctrlF, ShortcutScope.Global, "kernel.cmd.find" ) );
		plugin.Add( new ShortcutDescriptor( "plugin.sc.search", ctrlF, ShortcutScope.Global, "plugin.cmd.search" ) );
		plugin.Add( new ShortcutDescriptor( "plugin.sc.pageFind", ctrlF, ShortcutScope.Page( NavPageId.FileManager ), "plugin.cmd.pageFind" ) );

		// Same chord + same scope produces Warning diagnostic; different scope does not conflict.
		ShortcutDiagnostic conflict = Assert.Single( registry.GetDiagnostics() );
		Assert.Equal( "Warning", conflict.Severity );
		Assert.Equal( "plugin.sc.search", conflict.ShortcutId );

		// Rebinding clears conflict and shifts resolution to the new chord.
		plugin.Modify( "plugin.sc.search", _ => new ShortcutDescriptor( "plugin.sc.search", ctrlShiftF, ShortcutScope.Global, "plugin.cmd.search" ) );
		Assert.Empty( registry.GetDiagnostics() );
		ShortcutContext globalCtx = new( null, null, null, false );
		Assert.Equal( "plugin.sc.search", registry.Resolve( ctrlShiftF, globalCtx )?.ShortcutId );

		// Removing kernel shortcut hides it; revoking plugin restores it cleanly.
		plugin.Remove( "kernel.sc.find" );
		Assert.Null( registry.Resolve( ctrlF, globalCtx ) );

		_ = registry.RevokeOwner( "plugin.keys" );
		Assert.Equal( "kernel.sc.find", registry.Resolve( ctrlF, globalCtx )?.ShortcutId );
	}

	[Fact]
	public async Task UiEventBus_HonorsPriorityOrderPayloadModificationCancellationShortCircuitAndRevocation()
	{
		UiEventBus bus = new();
		IUiEventBus pluginA = bus.CreateScopedBus( "plugin.a" );
		IUiEventBus pluginB = bus.CreateScopedBus( "plugin.b" );
		List<string> trace = [];

		pluginA.Subscribe<NavigatingEventPayload>(
			"plugin.a.rewrite",
			env => {
				trace.Add( $"rewrite:{env.Payload.ToPage.Value}" );
				env.UpdatePayload( env.Payload with { ToPage = NavPageId.Settings } );
			},
			priority: 10 );

		pluginB.Subscribe<NavigatingEventPayload>(
			"plugin.b.veto",
			( env, _ ) => {
				trace.Add( $"veto:{env.Payload.ToPage.Value}" );
				env.Cancel( "unsaved-changes" );
				return ValueTask.CompletedTask;
			},
			priority: 20 );

		pluginA.Subscribe<NavigatingEventPayload>(
			"plugin.a.skipped",
			_ => trace.Add( "skipped" ),
			priority: 30,
			invokeWhenCancelled: false );

		pluginA.Subscribe<NavigatingEventPayload>(
			"plugin.a.audit",
			env => trace.Add( $"audit:{env.IsCancelled}:{env.CancelReason}:{env.Payload.ToPage.Value}" ),
			priority: 40,
			invokeWhenCancelled: true );

		UiEventEnvelope<NavigatingEventPayload> result = await bus.PublishAsync(
			new NavigatingEventPayload( NavPageId.FileManager, NavPageId.ProfileManager ) );

		Assert.True( result.IsCancelled );
		Assert.Equal( "unsaved-changes", result.CancelReason );
		Assert.Equal( NavPageId.Settings, result.Payload.ToPage );
		Assert.Equal(
			[
				$"rewrite:{NavPageId.ProfileManager.Value}",
				$"veto:{NavPageId.Settings.Value}",
				$"audit:True:unsaved-changes:{NavPageId.Settings.Value}",
			],
			trace );

		// Revoking plugin.b removes veto so downstream subscriber now runs.
		trace.Clear();
		Assert.Equal( 1, bus.RevokeOwner( "plugin.b" ) );
		UiEventEnvelope<NavigatingEventPayload> unblocked = await bus.PublishAsync(
			new NavigatingEventPayload( NavPageId.FileManager, NavPageId.ProfileManager ) );
		Assert.False( unblocked.IsCancelled );
		Assert.Contains( "skipped", trace );
	}

	[Fact]
	public void PluginModuleOrderResolver_SortsDependenciesAndRejectsMissingVersionsDuplicatesAndCycles()
	{
		Version v1 = new( 1, 0, 0 );
		Version v2 = new( 2, 0, 0 );

		StubFeatureModule kernel = new( new PluginManifest( "kernel", "Kernel", v2, v1, FallbackOrder: 0, IsBuiltIn: true ) );
		StubFeatureModule modB = new( new PluginManifest(
			"plugin.b", "B", v1, v1,
			Dependencies: [ new PluginDependency( "kernel", MinVersion: v1 ), new PluginDependency( "plugin.optional", Optional: true ) ],
			Before: [ "plugin.c" ],
			FallbackOrder: 200 ) );
		StubFeatureModule modA = new( new PluginManifest(
			"plugin.a", "A", v1, v1,
			Dependencies: [ new PluginDependency( "kernel" ) ],
			After: [ "plugin.b" ],
			FallbackOrder: 50 ) );
		StubFeatureModule modC = new( new PluginManifest( "plugin.c", "C", v1, v1, FallbackOrder: 100 ) );

		IReadOnlyList<IFeatureModule> sorted = PluginModuleOrderResolver.ResolveOrder( [ modC, modA, modB, kernel ] );
		string[] ids = sorted.Select( static m => m.Manifest.Id ).ToArray();
		Assert.Equal( "kernel", ids[ 0 ] );
		Assert.True( Array.IndexOf( ids, "plugin.b" ) < Array.IndexOf( ids, "plugin.a" ) );
		Assert.True( Array.IndexOf( ids, "plugin.b" ) < Array.IndexOf( ids, "plugin.c" ) );

		// Reverse dependents return active required dependents only.
		HashSet<string> active = new( StringComparer.OrdinalIgnoreCase ) { "kernel", "plugin.a", "plugin.b", "plugin.c" };
		IReadOnlyList<string> kernelDeps = PluginModuleOrderResolver.GetActiveReverseDependents( "kernel", sorted, active );
		Assert.Contains( "plugin.a", kernelDeps );
		Assert.Contains( "plugin.b", kernelDeps );
		Assert.DoesNotContain( "plugin.c", kernelDeps );

		// Missing required dependency fails fast.
		StubFeatureModule missingReq = new( new PluginManifest(
			"plugin.orphan", "Orphan", v1, v1,
			Dependencies: [ new PluginDependency( "plugin.nonexistent" ) ] ) );
		Assert.Throws<InvalidOperationException>( () => PluginModuleOrderResolver.ResolveOrder( [ kernel, missingReq ] ) );

		// Minimum version mismatch fails fast.
		StubFeatureModule tooNew = new( new PluginManifest(
			"plugin.v3", "NeedsV3", v1, v1,
			Dependencies: [ new PluginDependency( "kernel", MinVersion: new Version( 3, 0, 0 ) ) ] ) );
		Assert.Throws<InvalidOperationException>( () => PluginModuleOrderResolver.ResolveOrder( [ kernel, tooNew ] ) );

		// Duplicate ID fails fast.
		Assert.Throws<InvalidOperationException>( () => PluginModuleOrderResolver.ResolveOrder( [ kernel, kernel ] ) );

		// Direct cycle and self-dependency fail fast.
		StubFeatureModule cycA = new( new PluginManifest( "cyc.a", "CycA", v1, v1, Dependencies: [ new PluginDependency( "cyc.b" ) ] ) );
		StubFeatureModule cycB = new( new PluginManifest( "cyc.b", "CycB", v1, v1, Dependencies: [ new PluginDependency( "cyc.a" ) ] ) );
		Assert.Throws<InvalidOperationException>( () => PluginModuleOrderResolver.ResolveOrder( [ cycA, cycB ] ) );

		StubFeatureModule selfMod = new( new PluginManifest( "cyc.self", "Self", v1, v1, After: [ "cyc.self" ] ) );
		Assert.Throws<InvalidOperationException>( () => PluginModuleOrderResolver.ResolveOrder( [ selfMod ] ) );
	}

	[Fact]
	public async Task PluginRegistrationScope_RevokesInLifoOrder_AggregatesErrors_AndRejectsPostRevokeTracking()
	{
		List<string> trace = [];
		PluginRegistrationScope scope = new( "plugin.sample" );

		scope.Track( () => trace.Add( "action:1" ) );
		scope.TrackDisposable( new DisposableSpy( "2", trace ) );
		scope.TrackAsync( () => {
			trace.Add( "async:3:throw" );
			return ValueTask.FromException( new InvalidOperationException( "revoker-3-failed" ) );
		} );
		scope.TrackAsyncDisposable( new AsyncDisposableSpy( "4", trace ) );

		AggregateException agg = await Assert.ThrowsAsync<AggregateException>( () => scope.RevokeAllAsync().AsTask() );
		Assert.Single( agg.InnerExceptions );
		Assert.True( scope.IsRevoked );
		Assert.Equal(
			[
				"disposeAsync:4",
				"async:3:throw",
				"dispose:2",
				"action:1",
			],
			trace );

		// Idempotent second revoke and fail-fast ObjectDisposedException on subsequent Track.
		await scope.DisposeAsync();
		Assert.Throws<ObjectDisposedException>( () => scope.Track( static () => { } ) );
	}

	[Fact]
	public void SessionStateBag_SupportsRemoveWithResetCallback_AndThrowsInvalidCastOnTypeMismatch()
	{
		SessionStateBag bag = new();
		int staleCalls = 0;
		int resetCalls = 0;

		List<string> state = bag.GetOrCreate(
			"plugin.graph.state",
			static () => new List<string> { "seed" },
			onStale: _ => staleCalls++,
			onReset: list =>
			{
				resetCalls++;
				list.Clear();
			} );
		Assert.Single( state );
		Assert.True( bag.TryGet( "plugin.graph.state", out List<string>? fetched ) );
		Assert.Same( state, fetched );

		// Type mismatch in GetOrCreate and TryGet fails fast with InvalidCastException instead of silently overwriting.
		Assert.Throws<InvalidCastException>( () => bag.GetOrCreate( "plugin.graph.state", static () => new Dictionary<string, int>() ) );
		Assert.Throws<InvalidCastException>( () => bag.TryGet( "plugin.graph.state", out Dictionary<string, int>? _ ) );

		bag.NotifyStale();
		Assert.Equal( 1, staleCalls );

		Assert.True( bag.Remove( "plugin.graph.state" ) );
		Assert.Equal( 1, resetCalls );
		Assert.Empty( state );
		Assert.False( bag.Remove( "plugin.graph.state" ) );
		Assert.False( bag.TryGet( "plugin.graph.state", out List<string>? _ ) );
	}
}