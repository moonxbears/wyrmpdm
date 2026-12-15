using System;

namespace HackPDM.Presentation.FileManager;

/// <summary>Stateful 300 ms refreshing latch distinguishing touchpad gesture streams from discrete mouse wheel detents.</summary>
public sealed class TouchpadSessionLatch
{
	private readonly long _timeoutMs;
	private bool _isLatched;
	private long _lastEventTickMs = long.MinValue;

	public TouchpadSessionLatch( long timeoutMs = FolderTreeScrollRules.TouchpadLatchTimeoutMs )
	{
		if( timeoutMs <= 0 ) {
			throw new ArgumentOutOfRangeException( nameof( timeoutMs ) );
		}
		this._timeoutMs = timeoutMs;
	}

	public bool IsLatched( long nowTickMs )
	{
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}
		return this._isLatched && ( nowTickMs - this._lastEventTickMs ) < this._timeoutMs;
	}

	public bool RecordWheelEvent( int delta, long nowTickMs )
	{
		if( nowTickMs < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( nowTickMs ) );
		}

		if( this._isLatched && ( nowTickMs - this._lastEventTickMs ) >= this._timeoutMs ) {
			this._isLatched = false;
		}

		if( FolderTreeScrollRules.IsTouchpadWheelDelta( delta ) ) {
			this._isLatched = true;
			this._lastEventTickMs = nowTickMs;
			return true;
		}

		if( this._isLatched ) {
			this._lastEventTickMs = nowTickMs;
			return true;
		}

		return false;
	}

	public void Reset()
	{
		this._isLatched = false;
		this._lastEventTickMs = long.MinValue;
	}
}

/// <summary>Pure-C# virtualized viewport pool sizing, pixel snapping, touchpad latch, and row-height anchor clamping rules.</summary>
public static class FolderTreeScrollRules
{
	public const long TouchpadLatchTimeoutMs = 300;
	public const int StandardWheelDetent = 120;
	public const int PoolOverscanRows = 2;

	public static bool IsTouchpadWheelDelta( int delta )
	{
		if( delta == 0 ) {
			return false;
		}
		long absDelta = Math.Abs( (long)delta );
		return absDelta < StandardWheelDetent || ( absDelta % StandardWheelDetent ) != 0;
	}

	public static int ComputePoolSize( double viewportHeight, double rowHeight )
	{
		ValidateFiniteNonNegative( viewportHeight, nameof( viewportHeight ) );
		ValidateFinitePositive( rowHeight, nameof( rowHeight ) );

		if( viewportHeight == 0.0 ) {
			return 0;
		}

		double visibleRows = Math.Ceiling( viewportHeight / rowHeight );
		if( !double.IsFinite( visibleRows ) || visibleRows > int.MaxValue - PoolOverscanRows ) {
			throw new ArgumentOutOfRangeException( nameof( viewportHeight ) );
		}

		return ( int )visibleRows + PoolOverscanRows;
	}

	public static double SnapToPhysicalPixel( double coord, double rasterizationScale )
	{
		if( !double.IsFinite( coord ) ) {
			throw new ArgumentOutOfRangeException( nameof( coord ) );
		}
		ValidateFinitePositive( rasterizationScale, nameof( rasterizationScale ) );
		return Math.Round( coord * rasterizationScale, MidpointRounding.AwayFromZero ) / rasterizationScale;
	}

	public static double ComputeMaxScrollOffset( int totalRowCount, double rowHeight, double viewportHeight )
	{
		if( totalRowCount < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( totalRowCount ) );
		}
		ValidateFinitePositive( rowHeight, nameof( rowHeight ) );
		ValidateFiniteNonNegative( viewportHeight, nameof( viewportHeight ) );

		double contentHeight = totalRowCount * rowHeight;
		if( !double.IsFinite( contentHeight ) ) {
			throw new ArgumentOutOfRangeException( nameof( totalRowCount ) );
		}
		return Math.Max( 0.0, contentHeight - viewportHeight );
	}

	public static double ClampScrollOffset( double offset, int totalRowCount, double rowHeight, double viewportHeight )
	{
		ValidateFiniteNonNegative( offset, nameof( offset ) );
		double maxOffset = ComputeMaxScrollOffset( totalRowCount, rowHeight, viewportHeight );
		return Math.Clamp( offset, 0.0, maxOffset );
	}

	public static double ComputeFractionalRowAnchor( double scrollOffset, double rowHeight, int totalRowCount )
	{
		ValidateFiniteNonNegative( scrollOffset, nameof( scrollOffset ) );
		ValidateFinitePositive( rowHeight, nameof( rowHeight ) );
		if( totalRowCount < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( totalRowCount ) );
		}
		if( totalRowCount == 0 ) {
			return 0.0;
		}
		return Math.Clamp( scrollOffset / rowHeight, 0.0, totalRowCount );
	}

	public static double RemapScrollOffsetForRowHeightChange(
		double currentOffset,
		double oldRowHeight,
		double newRowHeight,
		double viewportHeight,
		int totalRowCount )
	{
		ValidateFiniteNonNegative( currentOffset, nameof( currentOffset ) );
		ValidateFinitePositive( oldRowHeight, nameof( oldRowHeight ) );
		ValidateFinitePositive( newRowHeight, nameof( newRowHeight ) );
		ValidateFiniteNonNegative( viewportHeight, nameof( viewportHeight ) );
		if( totalRowCount < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( totalRowCount ) );
		}
		if( totalRowCount == 0 ) {
			return 0.0;
		}

		double fractionalRow = ComputeFractionalRowAnchor( currentOffset, oldRowHeight, totalRowCount );
		double targetOffset = fractionalRow * newRowHeight;
		if( !double.IsFinite( targetOffset ) ) {
			throw new ArgumentOutOfRangeException( nameof( newRowHeight ) );
		}

		double maxOffset = ComputeMaxScrollOffset( totalRowCount, newRowHeight, viewportHeight );
		return Math.Clamp( targetOffset, 0.0, maxOffset );
	}

	public static (int FirstRow, int RowCount) ComputeVisibleWindow(
		double scrollOffset,
		double viewportHeight,
		double rowHeight,
		int totalRowCount,
		int overscanRows = 1 )
	{
		ValidateFiniteNonNegative( scrollOffset, nameof( scrollOffset ) );
		ValidateFiniteNonNegative( viewportHeight, nameof( viewportHeight ) );
		ValidateFinitePositive( rowHeight, nameof( rowHeight ) );
		if( totalRowCount < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( totalRowCount ) );
		}
		if( overscanRows < 0 ) {
			throw new ArgumentOutOfRangeException( nameof( overscanRows ) );
		}
		if( totalRowCount == 0 || viewportHeight == 0.0 ) {
			return (0, 0);
		}

		double maxOffset = ComputeMaxScrollOffset( totalRowCount, rowHeight, viewportHeight );
		double clampedOffset = Math.Clamp( scrollOffset, 0.0, maxOffset );
		int firstVisible = Math.Max( 0, (int)Math.Floor( clampedOffset / rowHeight ) - overscanRows );
		int lastVisibleExclusive = Math.Min(
			totalRowCount,
			(int)Math.Ceiling( ( clampedOffset + viewportHeight ) / rowHeight ) + overscanRows );
		int count = Math.Max( 0, lastVisibleExclusive - firstVisible );
		return (firstVisible, count);
	}

	private static void ValidateFiniteNonNegative( double value, string paramName )
	{
		if( !double.IsFinite( value ) || value < 0.0 ) {
			throw new ArgumentOutOfRangeException( paramName );
		}
	}

	private static void ValidateFinitePositive( double value, string paramName )
	{
		if( !double.IsFinite( value ) || value <= 0.0 ) {
			throw new ArgumentOutOfRangeException( paramName );
		}
	}
}