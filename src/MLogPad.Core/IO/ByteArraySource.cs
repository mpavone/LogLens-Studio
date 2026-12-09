namespace MLogPad.Core.IO;

/// <summary>In-memory <see cref="IByteSource"/>, mainly for tests.</summary>
public sealed class ByteArraySource(byte[] data) : IByteSource
{
    public long Length => data.Length;

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= data.Length) return 0;
        var n = (int)Math.Min(destination.Length, data.Length - offset);
        data.AsSpan((int)offset, n).CopyTo(destination);
        return n;
    }
}
