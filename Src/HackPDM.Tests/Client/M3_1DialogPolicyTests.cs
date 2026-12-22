using HackPDM.Common;

namespace HackPDM.Tests.Client;

public sealed class M3_1DialogPolicyTests
{
	[Fact]
	public void FailClosedNativeResult_ReturnsCancel_AndIsNotApprovedForConfirm()
	{
		DialogResult fallback = DialogPolicy.FailClosedNativeResult();
		Assert.Equal( DialogResult.Cancel, fallback );
		Assert.False( DialogPolicy.IsConfirmResultApproved( fallback ) );
	}

	[Theory]
	[InlineData( DialogResult.Yes, true )]
	[InlineData( DialogResult.OK, true )]
	[InlineData( DialogResult.No, false )]
	[InlineData( DialogResult.Cancel, false )]
	[InlineData( DialogResult.Abort, false )]
	[InlineData( DialogResult.None, false )]
	public void IsConfirmResultApproved_HandlesAllDialogResults( DialogResult result, bool expected )
		=> Assert.Equal( expected, DialogPolicy.IsConfirmResultApproved( result ) );

	[Theory]
	[InlineData( false, false, false )]
	[InlineData( true, false, true )]
	[InlineData( false, true, true )]
	[InlineData( true, true, true )]
	public void ResolveToggleAction_ClosesDetachedOrDockedOpenPanels( bool isDetachedOpen, bool isDockedOpen, bool expectedClose )
		=> Assert.Equal(
			expectedClose ? PanelToggleAction.Close : PanelToggleAction.Show,
			DialogPolicy.ResolveToggleAction( isDetachedOpen, isDockedOpen ) );

	[Fact]
	public void ComputeDialogSize_AddsRoomForIcon_AndClampsHeightBounds()
	{
		var noIcon = DialogPolicy.ComputeDialogSize( "Short message", hasIcon: false );
		var withIcon = DialogPolicy.ComputeDialogSize( "Short message", hasIcon: true );
		Assert.True( withIcon.Width > noIcon.Width );
		Assert.InRange( noIcon.Height, 260, 480 );

		string hugeMessage = string.Join( '\n', Enumerable.Repeat( "Line of text", 40 ) );
		var clamped = DialogPolicy.ComputeDialogSize( hugeMessage, hasIcon: true );
		Assert.Equal( 616, clamped.Width );
		Assert.Equal( 480, clamped.Height );
	}

	[Fact]
	public void PanelTransition_ShowDuringInFlightDetach_SupersedesAndPreventsDockRestore()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );

		long showGen = state.Next( PanelIntent.Docked );

		Assert.True( showGen > detachGen );
		Assert.False( state.Owns( detachGen ) );
		Assert.True( state.Owns( showGen ) );
		Assert.Equal( PanelIntent.Docked, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_CloseThenShowDuringInFlightDetach_NeverRestoresOldDetach()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );
		long closeGen = state.Next( PanelIntent.Closed );
		long showGen = state.Next( PanelIntent.Docked );

		Assert.True( showGen > closeGen && closeGen > detachGen );
		Assert.Equal( PanelIntent.Docked, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_SyncDetachDuringInFlightDetach_IsolatesNewGeneration()
	{
		PanelTransitionState state = default;
		long asyncDetachGen = state.Next( PanelIntent.Detached );
		long syncDetachGen = state.Next( PanelIntent.Detached );

		Assert.False( state.Owns( asyncDetachGen ) );
		Assert.True( state.Owns( syncDetachGen ) );
		Assert.Equal( PanelIntent.Detached, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( asyncDetachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_DockDuringInFlightDetach_PreventsDuplicateDockRestore()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );
		long dockGen = state.Next( PanelIntent.Docked );

		Assert.False( state.Owns( detachGen ) );
		Assert.True( state.Owns( dockGen ) );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_OnClosedForCurrentOrPendingDuringDetach_SupersedesAndBlocksReDock()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );

		bool handled = state.TryHandleWindowClosed( matchesCurrentOrPending: true, out long closedGen );

		Assert.True( handled );
		Assert.True( closedGen > detachGen );
		Assert.Equal( PanelIntent.Closed, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_StaleOnClosed_IsIgnoredWithoutChangingGenerationOrIntent()
	{
		PanelTransitionState state = default;
		long activeDetachGen = state.Next( PanelIntent.Detached );

		bool handled = state.TryHandleWindowClosed( matchesCurrentOrPending: false, out long observedGen );

		Assert.False( handled );
		Assert.Equal( activeDetachGen, observedGen );
		Assert.Equal( activeDetachGen, state.Generation );
		Assert.Equal( PanelIntent.Detached, state.Intent );
	}

	[Fact]
	public void PanelTransition_OwnedFailedDetach_RestoresDockedOrResetsClosed()
	{
		PanelTransitionState state = default;
		long gen = state.Next( PanelIntent.Detached );

		Assert.Equal(
			DetachCleanupAction.RestoreDocked,
			state.ResolveDetachCleanup( gen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
		Assert.True( state.TrySetIntent( gen, PanelIntent.Docked ) );
		Assert.Equal( PanelIntent.Docked, state.Intent );

		long gen2 = state.Next( PanelIntent.Detached );
		Assert.Equal(
			DetachCleanupAction.ResetClosed,
			state.ResolveDetachCleanup( gen2, completed: false, hasDetachedFromHome: true, wasDockedOpen: false, canOpen: true ) );
		Assert.Equal(
			DetachCleanupAction.ResetClosed,
			state.ResolveDetachCleanup( gen2, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: false ) );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( gen2, completed: true, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
		Assert.True( state.TrySetIntent( gen2, PanelIntent.Closed ) );
		Assert.False( state.TrySetIntent( gen, PanelIntent.Detached ) );
		Assert.Equal( PanelIntent.Closed, state.Intent );
	}

	[Theory]
	[InlineData( false, "NormalPreset", "MinimalPreset", "NormalPreset" )]
	[InlineData( true, "NormalPreset", "MinimalPreset", "MinimalPreset" )]
	public void ResolvePresetKey_TracksMinimalMode( bool minimal, string normal, string minimalKey, string expected )
		=> Assert.Equal( expected, DialogPolicy.ResolvePresetKey( minimal, normal, minimalKey ) );
}
