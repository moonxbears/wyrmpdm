using System;
using System.Collections.Generic;

using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Windowing;

namespace HackPDM.Presentation.Pipelines;

/// <summary>Built-in kernel window-lock policy contributor classifying MainWindow/HomeView and Status/MessageBox dialogs.</summary>
public sealed class DefaultKernelWindowLockPolicyContributor : IWindowLockPolicyContributor
{
	public string ContributorId => "kernel.lockPolicy.defaults";
	public int Priority => 1000;

	public WindowLockPolicy? ClassifyWindow( string? presetKey, string? windowTypeName, string? contentPageTypeName )
	{
		if( string.Equals( windowTypeName, "MainWindow", StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.MainWindow, StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "HomeView", StringComparison.Ordinal ) ) {
			return WindowLockPolicy.PartialMainShell;
		}

		if( string.Equals( presetKey, WindowPresetKeys.StatusDialogView, StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.StatusDialogViewMinimal, StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.MessageBox, StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "StatusDialogView", StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "MessageBox", StringComparison.Ordinal ) ) {
			return WindowLockPolicy.Exempt;
		}

		return null;
	}
}

/// <summary>Owner-scoped registry managing app, session, window, and window-lock lifecycle hooks.</summary>
public sealed class LifecycleHookRegistry : ILifecycleHookRegistry
{
	private readonly OrderedContributionLedger<IAppLifecycleHook> _appHooks;
	private readonly OrderedContributionLedger<ISessionLifecycleHook> _sessionHooks;
	private readonly OrderedContributionLedger<IWindowLifecycleHook> _windowHooks;
	private readonly OrderedContributionLedger<IWindowLockPolicyContributor> _lockPolicies;
	private readonly string _ownerModuleId;

	public LifecycleHookRegistry()
		: this(
			new OrderedContributionLedger<IAppLifecycleHook>( static h => h.HookId, static h => h.Priority ),
			new OrderedContributionLedger<ISessionLifecycleHook>( static h => h.HookId, static h => h.Priority ),
			new OrderedContributionLedger<IWindowLifecycleHook>( static h => h.HookId, static h => h.Priority ),
			new OrderedContributionLedger<IWindowLockPolicyContributor>( static c => c.ContributorId, static c => c.Priority ),
			"host" )
	{
	}

	private LifecycleHookRegistry(
		OrderedContributionLedger<IAppLifecycleHook> appHooks,
		OrderedContributionLedger<ISessionLifecycleHook> sessionHooks,
		OrderedContributionLedger<IWindowLifecycleHook> windowHooks,
		OrderedContributionLedger<IWindowLockPolicyContributor> lockPolicies,
		string ownerModuleId )
	{
		this._appHooks = appHooks;
		this._sessionHooks = sessionHooks;
		this._windowHooks = windowHooks;
		this._lockPolicies = lockPolicies;
		this._ownerModuleId = ownerModuleId;
	}

	public ILifecycleHookRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new LifecycleHookRegistry(
			this._appHooks, this._sessionHooks, this._windowHooks, this._lockPolicies, ownerModuleId.Trim() );
	}

	public void AddAppHook( IAppLifecycleHook hook )
	{
		this._appHooks.Add( this._ownerModuleId, hook );
	}

	public bool RemoveAppHook( string hookId )
	{
		return this._appHooks.Remove( this._ownerModuleId, hookId );
	}

	public IReadOnlyList<IAppLifecycleHook> GetAppHooks()
	{
		return this._appHooks.GetOrdered();
	}

	public void AddSessionHook( ISessionLifecycleHook hook )
	{
		this._sessionHooks.Add( this._ownerModuleId, hook );
	}

	public bool RemoveSessionHook( string hookId )
	{
		return this._sessionHooks.Remove( this._ownerModuleId, hookId );
	}

	public IReadOnlyList<ISessionLifecycleHook> GetSessionHooks()
	{
		return this._sessionHooks.GetOrdered();
	}

	public void AddWindowHook( IWindowLifecycleHook hook )
	{
		this._windowHooks.Add( this._ownerModuleId, hook );
	}

	public bool RemoveWindowHook( string hookId )
	{
		return this._windowHooks.Remove( this._ownerModuleId, hookId );
	}

	public IReadOnlyList<IWindowLifecycleHook> GetWindowHooks()
	{
		return this._windowHooks.GetOrdered();
	}

	public void AddWindowLockPolicyContributor( IWindowLockPolicyContributor contributor )
	{
		this._lockPolicies.Add( this._ownerModuleId, contributor );
	}

	public bool RemoveWindowLockPolicyContributor( string contributorId )
	{
		return this._lockPolicies.Remove( this._ownerModuleId, contributorId );
	}

	public IReadOnlyList<IWindowLockPolicyContributor> GetWindowLockPolicyContributors()
	{
		return this._lockPolicies.GetOrdered();
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._appHooks.SetModuleActive( ownerModuleId, isActive );
		this._sessionHooks.SetModuleActive( ownerModuleId, isActive );
		this._windowHooks.SetModuleActive( ownerModuleId, isActive );
		this._lockPolicies.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._appHooks.RevokeOwner( ownerModuleId )
			+ this._sessionHooks.RevokeOwner( ownerModuleId )
			+ this._windowHooks.RevokeOwner( ownerModuleId )
			+ this._lockPolicies.RevokeOwner( ownerModuleId );
	}
}

/// <summary>Owner-scoped registry of automation bridge commands keyed by canonical <c>category.action</c>.</summary>
public sealed class AutomationCommandRegistry : IAutomationCommandRegistry
{
	private readonly OrderedContributionLedger<AutomationCommandDescriptor> _ledger;
	private readonly string _ownerModuleId;

	public AutomationCommandRegistry()
		: this(
			new OrderedContributionLedger<AutomationCommandDescriptor>( static d => BuildKey( d.Category, d.Action ), static _ => 0 ),
			"host" )
	{
	}

	private AutomationCommandRegistry( OrderedContributionLedger<AutomationCommandDescriptor> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IAutomationCommandRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new AutomationCommandRegistry( this._ledger, ownerModuleId.Trim() );
	}

	public void Register( AutomationCommandDescriptor descriptor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		ArgumentNullException.ThrowIfNull( descriptor );
		ArgumentException.ThrowIfNullOrWhiteSpace( descriptor.Category );
		ArgumentException.ThrowIfNullOrWhiteSpace( descriptor.Action );
		ArgumentNullException.ThrowIfNull( descriptor.Handler );
		this._ledger.Add( this._ownerModuleId, descriptor, policy );
	}

	public bool Unregister( string category, string action )
	{
		return this._ledger.Remove( this._ownerModuleId, BuildKey( category, action ) );
	}

	public bool TryGet( string category, string action, out AutomationCommandDescriptor? descriptor )
	{
		if( string.IsNullOrWhiteSpace( category ) || string.IsNullOrWhiteSpace( action ) ) {
			descriptor = null;
			return false;
		}
		return this._ledger.TryGetById( BuildKey( category, action ), out descriptor );
	}

	public IReadOnlyList<AutomationCommandDescriptor> GetAll()
	{
		return this._ledger.GetOrdered();
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	private static string BuildKey( string category, string action )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( category );
		ArgumentException.ThrowIfNullOrWhiteSpace( action );
		return $"{category.Trim().ToLowerInvariant()}.{action.Trim().ToLowerInvariant()}";
	}
}