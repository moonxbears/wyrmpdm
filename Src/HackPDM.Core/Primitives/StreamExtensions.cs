namespace HackPDM.Core.Primitives;

internal static class StreamExtensions
{
	public static byte[] ToByteArrayZeroCopy( this MemoryStream stream )
		=> stream.TryGetBuffer( out ArraySegment<byte> seg )
			&& seg.Offset == 0 && seg.Array is { } arr && seg.Count == arr.Length
			? arr
			: stream.ToArray();
}
