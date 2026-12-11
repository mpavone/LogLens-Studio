namespace LogLens.Core.Text;

/// <summary>
/// Compact index of line-start byte offsets (about 1.25 bytes/line for typical logs).
/// Single writer (<see cref="Append"/>, <see cref="Commit"/>, <see cref="Clear"/>), many readers.
/// Readers only touch lines below the published <see cref="LineCount"/>. Storage segments are
/// never moved; the segment-pointer arrays grow by copy-then-publish, so reads need no lock.
/// </summary>
public sealed class LineIndex
{
    private const int BlockSize = 64;
    private const int SegmentSize = 1 << 20;     // varint stream segment: 1 MiB
    private const int CheckpointChunk = 1 << 16; // checkpoints per chunk
    private const int MaxVarintLength = 10;

    // Reader-visible published state.
    private long _lineCount;
    private long _scannedBytes;
    private long _lfCount;
    private long _crLfCount;

    // Storage (pointer arrays replaced by copy-then-publish; element arrays never move).
    private byte[][] _segments = [];
    private long[][] _firstStarts = [];
    private long[][] _varintPositions = [];

    // Writer-only state.
    private long _appended;
    private long _lastStart = -1;
    private long _writePos; // global position in the varint stream
    private long _checkpointCount;
    private long _maxBytes;  // longest completed line so far (start to next start)
    private long _maxLine;

    // Published together (one reference) so readers never see a mismatched line/length pair.
    private sealed record Longest(long Line, long Bytes);
    private Longest _longest = new(0, 0);

    public long LineCount => Volatile.Read(ref _lineCount);
    public long ScannedBytes => Volatile.Read(ref _scannedBytes);
    public long LfCount => Volatile.Read(ref _lfCount);
    public long CrLfCount => Volatile.Read(ref _crLfCount);

    /// <summary>
    /// The longest line of the committed content as (0-based line number, length in bytes). The length is
    /// measured from the line start to the next line start, so it includes the line terminator (and, for the
    /// last line, runs to <see cref="ScannedBytes"/>). The first of equally long lines wins. (0, 0) when empty.
    /// Tracked while indexing, never by re-reading the file.
    /// </summary>
    public (long Line, long Bytes) LongestLine
    {
        get
        {
            var l = Volatile.Read(ref _longest);
            return (l.Line, l.Bytes);
        }
    }

    public LineEnding DominantLineEnding
    {
        get
        {
            long lf = LfCount, crlf = CrLfCount;
            return crlf > lf - crlf ? LineEnding.CrLf : LineEnding.Lf;
        }
    }

    /// <summary>
    /// Bytes of storage in use: varint bytes actually written plus 16 bytes per checkpoint.
    /// Counts used bytes rather than whole 1 MiB segments so the figure reflects the steady-state
    /// per-line cost (at most one partly filled segment of slack is ignored).
    /// </summary>
    public long ApproximateMemoryBytes =>
        Volatile.Read(ref _writePos) + Volatile.Read(ref _checkpointCount) * 2 * sizeof(long);

    public long GetLineStart(long line)
    {
        long count = LineCount;
        if ((ulong)line >= (ulong)count)
            throw new ArgumentOutOfRangeException(nameof(line));
        return StartInBlock(line / BlockSize, (int)(line % BlockSize));
    }

    public long FindLine(long byteOffset)
    {
        long count = LineCount;
        if (count == 0) return -1;
        long blocks = (count + BlockSize - 1) / BlockSize;

        // Last block whose first start <= byteOffset.
        long lo = 0, hi = blocks - 1, block = -1;
        while (lo <= hi)
        {
            long mid = lo + (hi - lo) / 2;
            if (FirstStart(mid) <= byteOffset) { block = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (block < 0) return -1;

        long first = block * BlockSize;
        int linesInBlock = (int)Math.Min(BlockSize, count - first);
        long start = FirstStart(block);
        long pos = Volatile.Read(ref _varintPositions)[block / CheckpointChunk][block % CheckpointChunk];
        byte[][] segs = Volatile.Read(ref _segments);
        int found = 0;
        for (int i = 1; i < linesInBlock; i++)
        {
            long delta = ReadVarint(segs, ref pos);
            long next = start + delta;
            if (next > byteOffset) break;
            start = next;
            found = i;
        }
        return first + found;
    }

    public void Append(long lineStart)
    {
        if (lineStart < 0 || lineStart <= _lastStart)
            throw new ArgumentException("Line starts must be non-negative and strictly increasing.", nameof(lineStart));

        if (_appended % BlockSize == 0)
        {
            AddCheckpoint(lineStart, _writePos);
        }
        else
        {
            WriteVarint((ulong)(lineStart - _lastStart));
        }
        // Longest-line tracking: one compare per line; the previous line is now complete.
        long length = lineStart - _lastStart;
        if (_appended > 0 && length > _maxBytes) { _maxBytes = length; _maxLine = _appended - 1; }
        _lastStart = lineStart;
        _appended++;
    }

    /// <summary>Publishes all appended lines and the scan progress to readers.</summary>
    /// <remarks>
    /// Ordering: all storage writes happen before both releases; <see cref="LineCount"/> is
    /// published before <see cref="ScannedBytes"/>. A reader that reads ScannedBytes first and
    /// LineCount second therefore always sees every line start below that ScannedBytes (it may
    /// see more lines, never fewer).
    /// </remarks>
    public void Commit(long scannedBytes, long lfCount, long crLfCount)
    {
        // The last line has no next start yet: it runs to the scanned end.
        long tail = scannedBytes - _lastStart;
        var longest = _appended > 0 && tail > _maxBytes ? new Longest(_appended - 1, tail) : new Longest(_maxLine, _maxBytes);
        Volatile.Write(ref _longest, longest);
        Volatile.Write(ref _lfCount, lfCount);
        Volatile.Write(ref _crLfCount, crLfCount);
        Volatile.Write(ref _lineCount, _appended);     // release: storage writes above are visible
        Volatile.Write(ref _scannedBytes, scannedBytes); // release: LineCount above is visible
    }

    /// <summary>Resets to empty. Writer-only; callers must not read concurrently.</summary>
    public void Clear()
    {
        Volatile.Write(ref _lineCount, 0);
        Volatile.Write(ref _scannedBytes, 0);
        Volatile.Write(ref _lfCount, 0);
        Volatile.Write(ref _crLfCount, 0);
        Volatile.Write(ref _segments, []);
        Volatile.Write(ref _firstStarts, []);
        Volatile.Write(ref _varintPositions, []);
        Volatile.Write(ref _longest, new Longest(0, 0));
        _maxBytes = 0;
        _maxLine = 0;
        _appended = 0;
        _lastStart = -1;
        Volatile.Write(ref _writePos, 0);
        Volatile.Write(ref _checkpointCount, 0);
    }

    private long FirstStart(long block) =>
        Volatile.Read(ref _firstStarts)[block / CheckpointChunk][block % CheckpointChunk];

    private long StartInBlock(long block, int index)
    {
        long start = FirstStart(block);
        if (index == 0) return start;
        long pos = Volatile.Read(ref _varintPositions)[block / CheckpointChunk][block % CheckpointChunk];
        byte[][] segs = Volatile.Read(ref _segments);
        for (int i = 0; i < index; i++)
            start += ReadVarint(segs, ref pos);
        return start;
    }

    // A varint never straddles a segment: if fewer than MaxVarintLength bytes remain, skip to the next segment.
    private static long Normalize(long pos)
    {
        long offset = pos & (SegmentSize - 1);
        return offset > SegmentSize - MaxVarintLength ? pos - offset + SegmentSize : pos;
    }

    private static long ReadVarint(byte[][] segs, ref long pos)
    {
        pos = Normalize(pos);
        byte[] seg = segs[pos >> 20];
        int o = (int)(pos & (SegmentSize - 1));
        ulong value = 0;
        int shift = 0;
        while (true)
        {
            byte b = seg[o++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        pos += o - (int)(pos & (SegmentSize - 1));
        return (long)value;
    }

    private void WriteVarint(ulong value)
    {
        long pos = Normalize(_writePos);
        int segIndex = (int)(pos >> 20);
        if (segIndex >= _segments.Length)
        {
            // Copy-then-publish a longer pointer array; existing segments are shared, not moved.
            var grown = new byte[_segments.Length + 1][];
            Array.Copy(_segments, grown, _segments.Length);
            grown[^1] = new byte[SegmentSize];
            Volatile.Write(ref _segments, grown);
        }
        byte[] seg = _segments[segIndex];
        int o = (int)(pos & (SegmentSize - 1));
        while (value >= 0x80)
        {
            seg[o++] = (byte)(value | 0x80);
            value >>= 7;
        }
        seg[o++] = (byte)value;
        Volatile.Write(ref _writePos, (pos & ~(long)(SegmentSize - 1)) + o);
    }

    private void AddCheckpoint(long firstStart, long varintPos)
    {
        long idx = _checkpointCount;
        int chunk = (int)(idx / CheckpointChunk);
        if (chunk >= _firstStarts.Length)
        {
            var starts = new long[_firstStarts.Length + 1][];
            var poss = new long[_firstStarts.Length + 1][];
            Array.Copy(_firstStarts, starts, _firstStarts.Length);
            Array.Copy(_varintPositions, poss, _varintPositions.Length);
            starts[^1] = new long[CheckpointChunk];
            poss[^1] = new long[CheckpointChunk];
            Volatile.Write(ref _varintPositions, poss);
            Volatile.Write(ref _firstStarts, starts);
        }
        int slot = (int)(idx % CheckpointChunk);
        _firstStarts[chunk][slot] = firstStart;
        _varintPositions[chunk][slot] = varintPos;
        Volatile.Write(ref _checkpointCount, idx + 1);
    }
}
