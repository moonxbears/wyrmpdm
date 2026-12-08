using HackPDM.Controls;

namespace HackPDM.Tests.Client;

public sealed class SmoothScrollRulesTests
{
	[Fact]
	public void ComputeWheelDeltaPx_ScalesWithNotchesLinesAndPageMode()
	{
		// Downward wheel (-120) increases offset by 3 lines * 36px = 108px
		Assert.Equal( 108.0, SmoothScrollRules.ComputeWheelDeltaPx( -120, lineHeight: 36.0, wheelScrollLines: 3, viewportExtent: 600.0 ), precision: 4 );

		// Upward wheel (+120) decreases offset
		Assert.Equal( -108.0, SmoothScrollRules.ComputeWheelDeltaPx( 120, lineHeight: 36.0, wheelScrollLines: 3, viewportExtent: 600.0 ), precision: 4 );

		// High-res fractional wheel (+30 = 0.25 notch) scales linearly
		Assert.Equal( -27.0, SmoothScrollRules.ComputeWheelDeltaPx( 30, lineHeight: 36.0, wheelScrollLines: 3, viewportExtent: 600.0 ), precision: 4 );

		// OS page-scroll setting (-1) uses 85% of viewport
		Assert.Equal( 510.0, SmoothScrollRules.ComputeWheelDeltaPx( -120, lineHeight: 36.0, wheelScrollLines: -1, viewportExtent: 600.0 ), precision: 4 );

		// Clamps line height to [MinLineHeight, MaxLineHeight] and caps notch step to viewport fraction
		double bigLines = SmoothScrollRules.ComputeWheelDeltaPx( -120, lineHeight: 120.0, wheelScrollLines: 5, viewportExtent: 200.0 );
		Assert.Equal( 170.0, bigLines, precision: 4 );
		Assert.Equal( 0.0, SmoothScrollRules.ComputeWheelDeltaPx( 0, lineHeight: 36.0, wheelScrollLines: 3, viewportExtent: 600.0 ) );
	}

	[Fact]
	public void CanConsumeWheelDelta_AllowsParentPassthroughAtBoundaries()
	{
		Assert.False( SmoothScrollRules.CanConsumeWheelDelta( 0, 0, -100, scrollableExtent: 500 ) );
		Assert.False( SmoothScrollRules.CanConsumeWheelDelta( 500, 500, 100, scrollableExtent: 500 ) );
		Assert.False( SmoothScrollRules.CanConsumeWheelDelta( 0, 0, 100, scrollableExtent: 0 ) );

		// Moving away from boundary or while a tween is still retreating from an edge should be consumed.
		Assert.True( SmoothScrollRules.CanConsumeWheelDelta( 0, 0, 100, scrollableExtent: 500 ) );
		Assert.True( SmoothScrollRules.CanConsumeWheelDelta( 500, 500, -100, scrollableExtent: 500 ) );
		Assert.True( SmoothScrollRules.CanConsumeWheelDelta( 0, 80, -40, scrollableExtent: 500 ) );
	}

	[Fact]
	public void AccumulateTarget_StacksSameDirectionAndRebasesOnReverse()
	{
		// Same direction while active accumulates onto target
		double stacked = SmoothScrollRules.AccumulateTarget( currentOffset: 20, currentTarget: 108, isTweenActive: true, deltaPx: 108, scrollableExtent: 1000 );
		Assert.Equal( 216.0, stacked, precision: 4 );

		// Reversing direction mid-tween rebases from currentOffset so there is zero sluggishness
		double reversed = SmoothScrollRules.AccumulateTarget( currentOffset: 60, currentTarget: 216, isTweenActive: true, deltaPx: -40, scrollableExtent: 1000 );
		Assert.Equal( 20.0, reversed, precision: 4 );

		// Clamps to [0, scrollableExtent]
		Assert.Equal( 1000.0, SmoothScrollRules.AccumulateTarget( 950, 980, isTweenActive: true, deltaPx: 108, scrollableExtent: 1000 ) );
		Assert.Equal( 0.0, SmoothScrollRules.AccumulateTarget( 30, 10, isTweenActive: true, deltaPx: -108, scrollableExtent: 1000 ) );
	}

	[Fact]
	public void Advance_IsResponsiveFrameRateIndependentAndSettlesCrisply()
	{
		// First 60Hz frame moves a substantial fraction immediately (no sluggish delay) without overshooting
		SmoothScrollStep first = SmoothScrollRules.Advance( 0.0, 108.0, dtMs: 16.67 );
		Assert.False( first.Settled );
		Assert.InRange( first.NextOffset, 30.0, 55.0 );

		// Compare 60Hz (3 frames = 50ms) vs 120Hz (6 frames = 50ms) — should converge closely
		double pos60 = 0.0;
		for( int i = 0; i < 3; i++ )
			pos60 = SmoothScrollRules.Advance( pos60, 108.0, 50.0 / 3.0 ).NextOffset;

		double pos120 = 0.0;
		for( int i = 0; i < 6; i++ )
			pos120 = SmoothScrollRules.Advance( pos120, 108.0, 50.0 / 6.0 ).NextOffset;

		Assert.InRange( Math.Abs( pos60 - pos120 ), 0.0, 2.5 );

		// Settles completely within ~250ms and never overshoots
		double cur = 0.0;
		bool settled = false;
		for( int frame = 0; frame < 20; frame++ )
		{
			SmoothScrollStep step = SmoothScrollRules.Advance( cur, 108.0, 16.67 );
			Assert.True( step.NextOffset >= cur && step.NextOffset <= 108.0 );
			cur = step.NextOffset;
			if( step.Settled )
			{
				settled = true;
				break;
			}
		}
		Assert.True( settled );
		Assert.Equal( 108.0, cur );

		// Adaptive catch-up moves proportionally faster for large multi-notch flicks
		double smallRatio = SmoothScrollRules.Advance( 0.0, 100.0, 16.67 ).NextOffset / 100.0;
		double largeRatio = SmoothScrollRules.Advance( 0.0, 600.0, 16.67 ).NextOffset / 600.0;
		Assert.True( largeRatio > smallRatio );
	}

	[Fact]
	public void HasExternalOverride_ToleratesAsyncLagAndDetectsJumps()
	{
		// Async ChangeView 1-frame lag: actualOffset still at previousObserved or partway to lastApplied
		Assert.False( SmoothScrollRules.HasExternalOverride( actualOffset: 0.0, previousObservedOffset: 0.0, lastAppliedOffset: 36.0 ) );
		Assert.False( SmoothScrollRules.HasExternalOverride( actualOffset: 18.0, previousObservedOffset: 0.0, lastAppliedOffset: 36.0 ) );
		Assert.False( SmoothScrollRules.HasExternalOverride( actualOffset: 36.0, previousObservedOffset: 0.0, lastAppliedOffset: 36.0 ) );

		// External jump (scrollbar drag / ScrollIntoView / opposite direction) is caught immediately
		Assert.True( SmoothScrollRules.HasExternalOverride( actualOffset: 300.0, previousObservedOffset: 10.0, lastAppliedOffset: 45.0 ) );
		Assert.True( SmoothScrollRules.HasExternalOverride( actualOffset: 0.0, previousObservedOffset: 20.0, lastAppliedOffset: 55.0 ) );
	}
}
