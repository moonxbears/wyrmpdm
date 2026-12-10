using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Presentation.Windowing;

namespace HackPDM.Presentation.Contracts;

/// <summary>Application shutdown lifecycle hook supporting cancellable shutdown checks and orderly cleanup.</summary>
public interface IAppLifecycleHook
{
	string HookId { get; }
	int Priority { get; }

	/// <summary>Return false to veto application shutdown (e.g., active critical work).</summary>
	ValueTask<bool> OnBeforeShutdownAsync( CancellationToken ct = default )
	{
		return ValueTask.FromResult( true );
	}

	ValueTask OnShuttingDownAsync( CancellationToken ct = default )
	{
		return ValueTask.CompletedTask;
	}
}

/// <summary>Session lifecycle hook observing or gating sign-in, sign-out, profile switch, lookup refresh, and vault path changes.</summary>
public interface ISessionLifecycleHook
{
	string HookId { get; }
	int Priority { get; }

	ValueTask<bool> OnBeforeSignInAsync( string serverUrl, string database, string username, CancellationToken ct = default )
	{
		return ValueTask.FromResult( true );
	}

	ValueTask OnSignedInAsync( PdmSessionSnapshot session, CancellationToken ct = default )
	{
		return ValueTask.CompletedTask;
	}

	ValueTask OnLookupsRefreshedAsync( CancellationToken ct = default )
	{
		return ValueTask.CompletedTask;
	}

	ValueTask OnVaultPathChangedAsync( string? previousPath, string newPath, CancellationToken ct = default )
	{
		return ValueTask.CompletedTask;
	}

	ValueTask OnProfileSwitchedAsync( string profileId, CancellationToken ct = default )
	{
		return ValueTask.CompletedTask;
	}

	ValueTask<bool> OnBeforeSignOutAsync( PdmSessionSnapshot session, CancellationToken ct = default )
	{
		return ValueTask.FromResult( true );
	}

	ValueTask OnSignedOutAsync( CancellationToken ct = default )
	{
		return ValueTask.CompletedTask;
	}
}

/// <summary>Window lifecycle hook notified as tracked shell and detached windows are created, activated, closing, and closed.</summary>
public interface IWindowLifecycleHook
{
	string HookId { get; }
	int Priority { get; }

	void OnWindowCreated( string presetKey, object window )
	{
	}

	void OnWindowActivated( string presetKey, object window )
	{
	}

	/// <summary>Return false to veto window closing.</summary>
	ValueTask<bool> OnWindowClosingAsync( string presetKey, object window, CancellationToken ct = default )
	{
		return ValueTask.FromResult( true );
	}

	void OnWindowClosed( string presetKey, object window )
	{
	}
}

/// <summary>Priority-ordered contributor determining how a window participates in operation-lock UI gating.</summary>
public interface IWindowLockPolicyContributor
{
	string ContributorId { get; }
	int Priority { get; }
	WindowLockPolicy? ClassifyWindow( string? presetKey, string? windowTypeName, string? contentPageTypeName );
}

/// <summary>Owner-scoped registry aggregating application, session, window, and window-lock lifecycle hooks.</summary>
public interface ILifecycleHookRegistry
{
	void AddAppHook( IAppLifecycleHook hook );
	bool RemoveAppHook( string hookId );
	IReadOnlyList<IAppLifecycleHook> GetAppHooks();

	void AddSessionHook( ISessionLifecycleHook hook );
	bool RemoveSessionHook( string hookId );
	IReadOnlyList<ISessionLifecycleHook> GetSessionHooks();

	void AddWindowHook( IWindowLifecycleHook hook );
	bool RemoveWindowHook( string hookId );
	IReadOnlyList<IWindowLifecycleHook> GetWindowHooks();

	void AddWindowLockPolicyContributor( IWindowLockPolicyContributor contributor );
	bool RemoveWindowLockPolicyContributor( string contributorId );
	IReadOnlyList<IWindowLockPolicyContributor> GetWindowLockPolicyContributors();
}

/// <summary>Declarative automation bridge command contributed by a feature module (retires separate automation plugin loaders).</summary>
public sealed record AutomationCommandDescriptor(
	string Category,
	string Action,
	string Description,
	Func<JsonElement?, CancellationToken, Task<object?>> Handler );

/// <summary>Owner-scoped registry of automation commands exposed when the opt-in automation bridge is active.</summary>
public interface IAutomationCommandRegistry
{
	event Action? Changed;
	void Register( AutomationCommandDescriptor descriptor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	bool Unregister( string category, string action );
	bool TryGet( string category, string action, out AutomationCommandDescriptor? descriptor );
	IReadOnlyList<AutomationCommandDescriptor> GetAll();
}