using LogLens.Core.IO;

namespace LogLens.Core.Documents;

/// <summary>
/// Sits between the block cache and the file: a Detached read refused because another process
/// holds the file exclusively (<see cref="FileBusyException"/>) reads as 0 bytes instead of
/// throwing, so line reads degrade to short/empty text while the lock lasts. The block cache
/// never keeps such a short block, so the content reappears once the lock is released.
/// </summary>
internal sealed class BusyTolerantSource(IByteSource inner) : IByteSource
{
    public long Length => inner.Length;

    public int Read(long offset, Span<byte> destination)
    {
        try
        {
            return inner.Read(offset, destination);
        }
        catch (FileBusyException)
        {
            return 0;
        }
    }
}
