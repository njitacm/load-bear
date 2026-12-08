using System.Buffers;

namespace User0332.LoadBear;

internal sealed class PooledJsonStream(ArraySegment<byte> content) : MemoryStream(
		content.Array ?? throw new ArgumentException("JSON buffer is missing", nameof(content)),
		content.Offset,
		content.Count,
		writable: false,
		publiclyVisible: false)
{
	private byte[]? _rentedBuffer = content.Array;

	protected override void Dispose(bool disposing)
	{
		base.Dispose(disposing);
		if (disposing)
		{
			// GenHTTP disposes the response stream after writing, so this is the buffer's return point.
			var buffer = Interlocked.Exchange(ref _rentedBuffer, null);
			if (buffer is not null)
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}
	}
}
