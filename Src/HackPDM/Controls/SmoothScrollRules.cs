using System;

namespace HackPDM.Controls;

/// <summary>Result of advancing a single-axis smooth-scroll mini-tween by one display frame.</summary>
internal readonly record struct SmoothScrollStep( double NextOffset, bool Settled );

/// <summary>
/// Pure-C# physics and boundary rules for responsive, barely-noticeable mini-tween scroll interpolation.
/// Designed so the first frame moves immediately (no sluggish delay) and settles within ~110–130ms
/// while remaining frame-rate independent across 60Hz–240Hz displays.
/// </summary>
internal static class SmoothScrollRules
{
	/// <summary>Standard Win32/WinUI mouse wheel detent delta (120 units per notch).</summary>
	public const double WheelDeltaUnit = 120.0;

	/// <summary>Default lines scrolled per mouse wheel notch when OS setting is unavailable.</summary>
	public const int DefaultWheelScrollLines = 3;

	/// <summary>Default logical row/line height in DIPs when the host control does not expose one.</summary>
	public const double DefaultLineHeight = 34.0;

	/// <summary>Minimum/maximum effective line height used to scale wheel notch distance.</summary>
	public const double MinLineHeight = 22.0;
	public const double MaxLineHeight = 46.0;

	/// <summary>Page-scroll fraction when the OS wheel setting is "one screen at a time" (-1).</summary>
	public const double PageScrollFraction = 0.85;

	/// <summary>
	/// Base exponential decay time constant (ms). At 38ms:
	/// ~36% of travel occurs on frame 1 (60Hz), ~73% by 50ms, and full snap settlement in ~120ms.
	/// </summary>
	public const double BaseTimeConstantMs = 38.0;

	/// <summary>Minimum effective time constant (ms) when catching up over rapid multi-notch flicks.</summary>
	public const double FastFlickTimeConstantMs = 26.0;

	/// <summary>Remaining distance (px) at which adaptive catch-up reaches <see cref="FastFlickTimeConstantMs"/>.</summary>
	public const double FastFlickDistancePx = 420.0;

	/// <summary>Sub-pixel threshold (px) below which the tween snaps cleanly to the exact target and stops.</summary>
	public const double SnapEpsilon = 0.35;

	/// <summary>Upper bound on per-frame delta time (ms) so window pauses never cause teleportation.</summary>
	public const double MaxFrameDtMs = 50.0;

	/// <summary>
	/// Maximum divergence (px) allowed between the ScrollViewer's reported offset and the last offset
	/// applied by the tween before assuming a scrollbar drag, keyboard scroll, or ScrollIntoView took over.
	/// </summary>
	public const double ExternalOverrideThreshold = 2.5;

	/// <summary>Computes the signed pixel scroll delta for a mouse-wheel event (positive wheel delta scrolls toward 0).</summary>
	public static double ComputeWheelDeltaPx(
		int mouseWheelDelta,
		double lineHeight,
		int wheelScrollLines,
		double viewportExtent )
	{
		if( mouseWheelDelta == 0 )
			return 0.0;

		double notches = mouseWheelDelta / WheelDeltaUnit;
		double distancePerNotch;
		if( wheelScrollLines < 0 && viewportExtent > 0.0 )
		{
			distancePerNotch = Math.Max( MinLineHeight, viewportExtent * PageScrollFraction );
		}
		else
		{
			int lines = wheelScrollLines > 0 ? Math.Min( wheelScrollLines, 12 ) : DefaultWheelScrollLines;
			double clampedLine = double.IsFinite( lineHeight ) && lineHeight > 0.0
				? Math.Clamp( lineHeight, MinLineHeight, MaxLineHeight )
				: DefaultLineHeight;
			distancePerNotch = lines * clampedLine;
			if( viewportExtent > 0.0 )
				distancePerNotch = Math.Min( distancePerNotch, Math.Max( clampedLine, viewportExtent * PageScrollFraction ) );
		}

		// Positive MouseWheelDelta means wheel rolled up/away -> decrease offset.
		return -notches * distancePerNotch;
	}

	/// <summary>
	/// Returns false if the axis has no scroll range or is already resting at the requested boundary,
	/// allowing nested parent scroll containers to receive the wheel event.
	/// </summary>
	public static bool CanConsumeWheelDelta(
		double currentOffset,
		double currentTarget,
		double deltaPx,
		double scrollableExtent )
	{
		if( scrollableExtent <= 0.5 || Math.Abs( deltaPx ) < 1e-6 )
			return false;
		if( deltaPx < 0.0 && currentOffset <= 0.5 && currentTarget <= 0.5 )
			return false;
		if( deltaPx > 0.0 && currentOffset >= scrollableExtent - 0.5 && currentTarget >= scrollableExtent - 0.5 )
			return false;
		return true;
	}

	/// <summary>
	/// Accumulates a new wheel impulse into the tween target, rebasing immediately to
	/// <paramref name="currentOffset"/> when the user reverses scroll direction so there is zero sluggishness.
	/// </summary>
	public static double AccumulateTarget(
		double currentOffset,
		double currentTarget,
		bool isTweenActive,
		double deltaPx,
		double scrollableExtent )
	{
		double clampedExtent = Math.Max( 0.0, scrollableExtent );
		double baseOffset = currentOffset;
		if( isTweenActive )
		{
			double remaining = currentTarget - currentOffset;
			bool reversing = ( remaining > SnapEpsilon && deltaPx < 0.0 )
				|| ( remaining < -SnapEpsilon && deltaPx > 0.0 );
			baseOffset = reversing ? currentOffset : currentTarget;
		}
		return Math.Clamp( baseOffset + deltaPx, 0.0, clampedExtent );
	}

	/// <summary>Advances the current visual offset toward <paramref name="targetOffset"/> by <paramref name="dtMs"/>.</summary>
	public static SmoothScrollStep Advance( double currentOffset, double targetOffset, double dtMs )
	{
		double remaining = targetOffset - currentOffset;
		double absRemaining = Math.Abs( remaining );
		if( absRemaining <= SnapEpsilon )
			return new SmoothScrollStep( targetOffset, Settled: true );

		double clampedDt = Math.Clamp( dtMs, 0.5, MaxFrameDtMs );
		double speedRatio = Math.Clamp( absRemaining / FastFlickDistancePx, 0.0, 1.0 );
		double tauMs = BaseTimeConstantMs - ( BaseTimeConstantMs - FastFlickTimeConstantMs ) * speedRatio;
		double alpha = 1.0 - Math.Exp( -clampedDt / tauMs );
		double next = currentOffset + remaining * alpha;

		if( Math.Abs( targetOffset - next ) <= SnapEpsilon )
			return new SmoothScrollStep( targetOffset, Settled: true );

		return new SmoothScrollStep( next, Settled: false );
	}

	/// <summary>
	/// True when the actual scroll offset jumped outside the interval between the previous observed offset
	/// and the tween's last written value (tolerating 1-frame async <c>ScrollViewer.ChangeView</c> lag while
	/// immediately detecting scrollbar drags, keyboard scrolls, or <c>ScrollIntoView</c>).
	/// </summary>
	public static bool HasExternalOverride( double actualOffset, double previousObservedOffset, double lastAppliedOffset )
	{
		double low = Math.Min( previousObservedOffset, lastAppliedOffset ) - ExternalOverrideThreshold;
		double high = Math.Max( previousObservedOffset, lastAppliedOffset ) + ExternalOverrideThreshold;
		return actualOffset < low || actualOffset > high;
	}
}
