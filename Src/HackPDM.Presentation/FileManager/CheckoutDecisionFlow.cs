using HackPDM.Core.Application;
using HackPDM.Core.Contracts;
using HackPDM.Core.Primitives;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Dialogs;

namespace HackPDM.Presentation.FileManager;

public sealed record CheckoutExecutionChoice(
	bool IncludeDependencies,
	bool RevertLocalChanges,
	string? ExpectedPlanDigest,
	bool ForceOtherMachine = false );

/// <summary>Pure-C# two-phase Plan -&gt; Prompt -&gt; Execute decision coordinator for checkout and undo-checkout.</summary>
public sealed class CheckoutDecisionFlow( IPdmWorkflowService workflow, IDialogService dialogs )
{
	public async Task<CheckoutExecutionChoice?> ResolveCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken ct = default )
	{
		PdmResult<CheckoutPlanDto> planRes = await workflow.PlanCheckoutAsync(
			new PlanCheckoutRequest( entryIds, IncludeDependencies: true ), ct ).ConfigureAwait( false );
		if( !planRes.IsSuccess || planRes.Value is not { } plan )
		{
			if( planRes.Error is { } err )
				await dialogs.ShowErrorAsync( err ).ConfigureAwait( false );
			return null;
		}
		if( await AskOptionalAsync( ActionRules.BuildDependencyPrompt( plan ), MessageBoxIcon.Question ).ConfigureAwait( false ) is not bool includeDeps )
			return null;

		CheckoutPlanDto effectivePlan = plan;
		if( !includeDeps && plan.DependencyEntryIds.Count > 0 )
		{
			PdmResult<CheckoutPlanDto> narrowed = await workflow.PlanCheckoutAsync(
				new PlanCheckoutRequest( entryIds, IncludeDependencies: false ), ct ).ConfigureAwait( false );
			if( !narrowed.IsSuccess || narrowed.Value is not { } narrowedPlan )
			{
				if( narrowed.Error is { } err )
					await dialogs.ShowErrorAsync( err ).ConfigureAwait( false );
				return null;
			}
			effectivePlan = narrowedPlan;
		}

		return new CheckoutExecutionChoice( includeDeps, RevertLocalChanges: false, effectivePlan.PlanDigest );
	}

	public Task<CheckoutExecutionChoice?> ResolveUnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken ct = default )
		=> ResolveUnCheckoutAsync( entryIds, forceOtherMachine: false, ct );

	public async Task<CheckoutExecutionChoice?> ResolveUnCheckoutAsync(
		IReadOnlyList<int> entryIds,
		bool forceOtherMachine,
		CancellationToken ct = default )
	{
		PdmResult<UnCheckoutPlanDto> planRes = await workflow.PlanUnCheckoutAsync(
			new PlanUnCheckoutRequest( entryIds, IncludeDependencies: true, ForceOtherMachine: forceOtherMachine ), ct ).ConfigureAwait( false );
		if( !planRes.IsSuccess || planRes.Value is not { } plan )
		{
			if( planRes.Error is { } err )
				await dialogs.ShowErrorAsync( err ).ConfigureAwait( false );
			return null;
		}
		if( await AskOptionalAsync( ActionRules.BuildDependencyPrompt( plan ), MessageBoxIcon.Question ).ConfigureAwait( false ) is not bool includeDeps )
			return null;

		UnCheckoutPlanDto effectivePlan = plan;
		if( !includeDeps && plan.DependencyEntryIds.Count > 0 )
		{
			PdmResult<UnCheckoutPlanDto> narrowed = await workflow.PlanUnCheckoutAsync(
				new PlanUnCheckoutRequest( entryIds, IncludeDependencies: false, ForceOtherMachine: forceOtherMachine ), ct ).ConfigureAwait( false );
			if( !narrowed.IsSuccess || narrowed.Value is not { } narrowedPlan )
			{
				if( narrowed.Error is { } err )
					await dialogs.ShowErrorAsync( err ).ConfigureAwait( false );
				return null;
			}
			effectivePlan = narrowedPlan;
		}
		if( await AskOptionalAsync( ActionRules.BuildUncheckoutRevertPrompt( effectivePlan ), MessageBoxIcon.Warning ).ConfigureAwait( false ) is not bool revert )
			return null;

		return new CheckoutExecutionChoice( includeDeps, revert, effectivePlan.PlanDigest, forceOtherMachine );
	}

	private async Task<bool?> AskOptionalAsync( PromptSpec? prompt, MessageBoxIcon icon )
		=> prompt is null
			? false
			: DialogRules.ToTriState(
				await dialogs.ShowMessageAsync( prompt.Message, prompt.Caption, MessageBoxButtons.YesNoCancel, icon )
					.ConfigureAwait( false ) );
}
