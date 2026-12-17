namespace LogLens.Core.Formatting;

/// <summary>
/// Maps formatted lines to source offsets and back. A checkpoint per <see cref="CheckpointEvery"/> lines answers
/// cheaply; the exact methods read one block of the ".offsets" side file (a zigzag LEB128 varint per line: the
/// source offset minus the previous line's). One writer appends; any number of readers may query concurrently.
/// </summary>
public sealed class PositionMap
{
    public const int CheckpointEvery = 1024;
    private const int MaxVarintBytes = 10;

    private readonly string? _offsetsPath;
    private Checkpoint[] _checkpoints = new Checkpoint[64];
    private int _count;          // published with Volatile; entries below it are final
    private long _flushedLines;  // lines whose offsets are in the file; published with Volatile

    private readonly record struct Checkpoint(long SourceOffset, long FilePosition);

    public PositionMap() : this(null) { }

    /// <param name="offsetsPath">The ".offsets" file the writer fills; null keeps checkpoint precision only.</param>
    public PositionMap(string? offsetsPath) => _offsetsPath = offsetsPath;

    /// <summary>Records the source offset of <paramref name="formattedLine"/> when it is a checkpoint line.</summary>
    public void Observe(long formattedLine, long sourceOffset) => Observe(formattedLine, sourceOffset, -1);

    /// <summary>As <see cref="Observe(long, long)"/>, with the byte position in the offsets file where the line's varint starts.</summary>
    public void Observe(long formattedLine, long sourceOffset, long offsetsFilePosition)
    {
        if (formattedLine % CheckpointEvery != 0 || formattedLine / CheckpointEvery != _count) return;
        Checkpoint[] array = _checkpoints;
        if (_count == array.Length)
        {
            array = new Checkpoint[array.Length * 2];
            Array.Copy(_checkpoints, array, _count);
            Volatile.Write(ref _checkpoints, array);
        }
        array[_count] = new Checkpoint(sourceOffset, offsetsFilePosition);
        Volatile.Write(ref _count, _count + 1);
    }

    /// <summary>The writer calls this after the offsets of the first <paramref name="lines"/> lines reached the file.</summary>
    internal void MarkFlushed(long lines) => Volatile.Write(ref _flushedLines, lines);

    /// <summary>The source offset of the nearest checkpoint at or before <paramref name="formattedLine"/> (0 when none).</summary>
    public long SourceOffsetOf(long formattedLine)
    {
        int count = Volatile.Read(ref _count);
        if (count == 0 || formattedLine < 0) return 0;
        Checkpoint[] array = Volatile.Read(ref _checkpoints);
        long index = Math.Min(formattedLine / CheckpointEvery, count - 1);
        return array[index].SourceOffset;
    }

    /// <summary>The formatted line of the nearest checkpoint whose source offset is at or before <paramref name="sourceOffset"/> (0 when none).</summary>
    public long FormattedLineOf(long sourceOffset)
    {
        int found = FindCheckpoint(sourceOffset, out _, out _);
        return found < 0 ? 0 : (long)found * CheckpointEvery;
    }

    /// <summary>The exact source offset of <paramref name="formattedLine"/>; the checkpoint's when the offsets file is
    /// unavailable or the line is not written yet.</summary>
    public long ExactSourceOffsetOf(long formattedLine)
    {
        int count = Volatile.Read(ref _count);
        if (count == 0 || formattedLine < 0) return 0;
        Checkpoint[] array = Volatile.Read(ref _checkpoints);
        int index = (int)Math.Min(formattedLine / CheckpointEvery, count - 1);
        Checkpoint checkpoint = array[index];
        long first = (long)index * CheckpointEvery;
        long flushed = Volatile.Read(ref _flushedLines);
        if (formattedLine >= flushed || checkpoint.FilePosition < 0) return checkpoint.SourceOffset;

        long wanted = formattedLine - first;
        byte[]? block = ReadBlock(checkpoint.FilePosition, (int)(wanted + 1));
        if (block is null) return checkpoint.SourceOffset;
        long value = checkpoint.SourceOffset;
        int at = 0;
        if (!TryReadVarint(block, ref at, out _)) return checkpoint.SourceOffset;   // the checkpoint's own delta
        for (long i = 0; i < wanted; i++)
        {
            if (!TryReadVarint(block, ref at, out long delta)) return checkpoint.SourceOffset;
            value += delta;
        }
        return value;
    }

    /// <summary>The last formatted line whose source offset is at or before <paramref name="sourceOffset"/> (0 when none).</summary>
    public long ExactFormattedLineOf(long sourceOffset)
    {
        int found = FindCheckpoint(sourceOffset, out Checkpoint checkpoint, out int count);
        if (found < 0) return 0;
        long first = (long)found * CheckpointEvery;
        long flushed = Volatile.Read(ref _flushedLines);
        if (first >= flushed || checkpoint.FilePosition < 0) return first;

        int lines = (int)Math.Min(CheckpointEvery, flushed - first);
        byte[]? block = ReadBlock(checkpoint.FilePosition, lines);
        if (block is null) return first;
        long value = checkpoint.SourceOffset, best = first;
        int at = 0;
        if (!TryReadVarint(block, ref at, out _)) return first;
        for (int i = 1; i < lines; i++)
        {
            if (!TryReadVarint(block, ref at, out long delta)) break;
            value += delta;
            if (value <= sourceOffset) best = first + i;
        }
        return best;
    }

    private int FindCheckpoint(long sourceOffset, out Checkpoint checkpoint, out int count)
    {
        count = Volatile.Read(ref _count);
        Checkpoint[] array = Volatile.Read(ref _checkpoints);
        int lo = 0, hi = count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (array[mid].SourceOffset <= sourceOffset) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        checkpoint = found < 0 ? default : array[found];
        return found;
    }

    /// <summary>Reads the bytes of up to <paramref name="lines"/> varints starting at <paramref name="position"/>; null on failure.</summary>
    private byte[]? ReadBlock(long position, int lines)
    {
        if (_offsetsPath is null) return null;
        try
        {
            using var file = new FileStream(_offsetsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            file.Seek(position, SeekOrigin.Begin);
            byte[] buffer = new byte[(long)lines * MaxVarintBytes];
            int total = 0, read;
            while (total < buffer.Length && (read = file.Read(buffer, total, buffer.Length - total)) > 0) total += read;
            return total == buffer.Length ? buffer : buffer[..total];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryReadVarint(byte[] data, ref int at, out long value)
    {
        ulong v = 0;
        int shift = 0;
        while (at < data.Length && shift < 64)
        {
            byte b = data[at++];
            v |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                value = (long)(v >> 1) ^ -(long)(v & 1);
                return true;
            }
            shift += 7;
        }
        value = 0;
        return false;
    }
}
