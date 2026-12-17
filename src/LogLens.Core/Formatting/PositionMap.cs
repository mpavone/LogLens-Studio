namespace LogLens.Core.Formatting;

/// <summary>
/// Maps formatted lines to source offsets and back through one checkpoint per <see cref="CheckpointEvery"/> lines.
/// One writer appends; any number of readers may query concurrently.
/// </summary>
public sealed class PositionMap
{
    public const int CheckpointEvery = 1024;

    private long[] _offsets = new long[64];
    private int _count;   // published with Volatile; entries below it are final

    /// <summary>Records the source offset of <paramref name="formattedLine"/> when it is a checkpoint line.</summary>
    public void Observe(long formattedLine, long sourceOffset)
    {
        if (formattedLine % CheckpointEvery != 0 || formattedLine / CheckpointEvery != _count) return;
        long[] array = _offsets;
        if (_count == array.Length)
        {
            array = new long[array.Length * 2];
            Array.Copy(_offsets, array, _count);
            Volatile.Write(ref _offsets, array);
        }
        array[_count] = sourceOffset;
        Volatile.Write(ref _count, _count + 1);
    }

    /// <summary>The source offset of the nearest checkpoint at or before <paramref name="formattedLine"/> (0 when none).</summary>
    public long SourceOffsetOf(long formattedLine)
    {
        int count = Volatile.Read(ref _count);
        if (count == 0 || formattedLine < 0) return 0;
        long[] array = Volatile.Read(ref _offsets);
        long index = Math.Min(formattedLine / CheckpointEvery, count - 1);
        return array[index];
    }

    /// <summary>The formatted line of the nearest checkpoint whose source offset is at or before <paramref name="sourceOffset"/> (0 when none).</summary>
    public long FormattedLineOf(long sourceOffset)
    {
        int count = Volatile.Read(ref _count);
        long[] array = Volatile.Read(ref _offsets);
        int lo = 0, hi = count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (array[mid] <= sourceOffset) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found < 0 ? 0 : (long)found * CheckpointEvery;
    }
}
