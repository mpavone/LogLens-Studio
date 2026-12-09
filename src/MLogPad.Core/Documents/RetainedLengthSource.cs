using MLogPad.Core.IO;

namespace MLogPad.Core.Documents;

/// <summary>
/// Sits between the block cache and the file. While a length is retained (the document's file
/// was deleted), <see cref="Length"/> never reports less than it, so the cache keeps serving the
/// blocks it already holds even when the file itself now reports 0 (Detached, path gone). Blocks
/// not cached still read whatever the file provides (possibly nothing).
/// </summary>
internal sealed class RetainedLengthSource(IByteSource inner) : IByteSource
{
    private const long None = -1;
    private long _retained = None;

    public long Length
    {
        get
        {
            long retained = Volatile.Read(ref _retained);
            long length = inner.Length;
            return retained == None ? length : Math.Max(length, retained);
        }
    }

    public int Read(long offset, Span<byte> destination) => inner.Read(offset, destination);

    /// <summary>Keeps <see cref="Length"/> at least <paramref name="length"/> until <see cref="Release"/>.</summary>
    public void Retain(long length) => Volatile.Write(ref _retained, length);

    public void Release() => Volatile.Write(ref _retained, None);
}
