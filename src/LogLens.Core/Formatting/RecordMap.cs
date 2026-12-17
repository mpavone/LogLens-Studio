using System.Globalization;
using LogLens.Core.Viewing;

namespace LogLens.Core.Formatting;

/// <summary>
/// The records of a formatted copy: source line and first formatted line of each. Append-only with one writer;
/// readers take no lock and only see fully written entries.
/// </summary>
/// <remarks>
/// A few bytes per record, like the line index: a checkpoint (both values and the stream position) every
/// <see cref="BlockSize"/> records, and for the other records the two deltas from the previous record as zigzag
/// varints in 64 KiB segments. Segments and checkpoint chunks never move; only the arrays pointing at them grow, by
/// copy-then-publish, so a reader that read <see cref="Count"/> first sees every record below it.
/// </remarks>
public sealed class RecordMap : ILineLabels
{
    private const int BlockSize = 64;
    private const int SegmentShift = 16;
    private const int SegmentSize = 1 << SegmentShift;   // varint stream segment: 64 KiB
    private const int MaxRecordBytes = 20;               // two varints; a record's pair never straddles a segment
    private const int ChunkSize = 1024;                  // checkpoints per chunk

    private readonly record struct Checkpoint(long SourceLine, long First, long Position);

    // Pointer arrays: replaced by copy-then-publish (doubling); the segments and chunks they point at never move.
    private byte[][] _segments = [];
    private Checkpoint[][] _chunks = [];
    private long _count;          // published with Volatile after the record's storage
    private long _linesWritten;

    // Writer-only state.
    private long _writePos;       // position in the varint stream
    private int _segmentCount;
    private int _chunkCount;
    private long _lastSource;
    private long _lastFirst;

    public long Count => Volatile.Read(ref _count);

    /// <summary>Tells the map how many formatted lines exist (the extent of the last record).</summary>
    public void UpdateLinesWritten(long linesWritten) => Volatile.Write(ref _linesWritten, linesWritten);

    public void Add(long sourceLine, long firstFormattedLine)
    {
        long index = _count;
        if (index % BlockSize == 0)
        {
            AddCheckpoint(index / BlockSize, new Checkpoint(sourceLine, firstFormattedLine, _writePos));
        }
        else
        {
            long pos = Normalize(_writePos);
            int segment = (int)(pos >> SegmentShift);
            EnsureSegment(segment);
            byte[] seg = _segments[segment];
            int at = (int)(pos & (SegmentSize - 1));
            WriteZigzag(seg, ref at, sourceLine - _lastSource);
            WriteZigzag(seg, ref at, firstFormattedLine - _lastFirst);
            _writePos = (pos & ~(long)(SegmentSize - 1)) + at;
        }
        _lastSource = sourceLine;
        _lastFirst = firstFormattedLine;
        Volatile.Write(ref _count, index + 1);   // release: the storage above is visible
    }

    /// <summary>The 0-based source line of the record containing <paramref name="formattedLine"/>, or -1.</summary>
    public long SourceLineOf(long formattedLine)
    {
        long index = Find(formattedLine, bySource: false, out var record);
        return index < 0 ? -1 : record.SourceLine;
    }

    /// <summary>The index of the record containing <paramref name="formattedLine"/>, or -1 (before the first record).</summary>
    public long RecordIndexOf(long formattedLine) => Find(formattedLine, bySource: false, out _);

    /// <summary>The first formatted line and the line count of record <paramref name="recordIndex"/> (the blank
    /// separator after it included, except for the last record); (-1, 0) outside the records.</summary>
    public (long First, long Count) RangeOf(long recordIndex)
    {
        long count = Volatile.Read(ref _count);
        if (recordIndex < 0 || recordIndex >= count) return (-1, 0);
        long first = RecordAt(recordIndex).First;
        long end = recordIndex + 1 < count ? RecordAt(recordIndex + 1).First : Volatile.Read(ref _linesWritten);
        return (first, Math.Max(0, end - first));
    }

    /// <summary>The first formatted line of the record for <paramref name="sourceLine"/>, or -1.</summary>
    public long FirstLineOfSourceLine(long sourceLine)
    {
        long index = Find(sourceLine, bySource: true, out var record);
        return index >= 0 && record.SourceLine == sourceLine ? record.First : -1;
    }

    public string? Label(long documentLine)
    {
        long index = Find(documentLine, bySource: false, out var record);
        if (index < 0 || record.First != documentLine) return null;
        return (record.SourceLine + 1).ToString("N0", CultureInfo.InvariantCulture);
    }

    public string? LastLabel
    {
        get
        {
            long count = Volatile.Read(ref _count);
            if (count == 0) return null;
            return (RecordAt(count - 1).SourceLine + 1).ToString("N0", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The last record whose source line (<paramref name="bySource"/>) or first formatted line is at or before
    /// <paramref name="value"/>: its index (-1 when none) and the record.</summary>
    private long Find(long value, bool bySource, out (long SourceLine, long First) record)
    {
        record = default;
        long count = Volatile.Read(ref _count);   // acquire: storage below it is visible
        if (count == 0) return -1;
        Checkpoint[][] chunks = Volatile.Read(ref _chunks);
        long blocks = (count + BlockSize - 1) / BlockSize;
        long lo = 0, hi = blocks - 1, block = -1;
        while (lo <= hi)
        {
            long mid = lo + (hi - lo) / 2;
            Checkpoint c = chunks[mid / ChunkSize][mid % ChunkSize];
            if ((bySource ? c.SourceLine : c.First) <= value) { block = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (block < 0) return -1;

        Checkpoint checkpoint = chunks[block / ChunkSize][block % ChunkSize];
        long first = block * BlockSize;
        int inBlock = (int)Math.Min(BlockSize, count - first);
        byte[][] segments = Volatile.Read(ref _segments);
        long source = checkpoint.SourceLine, line = checkpoint.First, pos = checkpoint.Position;
        int found = 0;
        record = (source, line);
        for (int i = 1; i < inBlock; i++)
        {
            ReadPair(segments, ref pos, ref source, ref line);
            if ((bySource ? source : line) > value) break;
            found = i;
            record = (source, line);
        }
        return first + found;
    }

    /// <summary>Record <paramref name="index"/>, below the published count.</summary>
    private (long SourceLine, long First) RecordAt(long index)
    {
        long block = index / BlockSize;
        Checkpoint checkpoint = Volatile.Read(ref _chunks)[block / ChunkSize][block % ChunkSize];
        long source = checkpoint.SourceLine, line = checkpoint.First, pos = checkpoint.Position;
        int within = (int)(index % BlockSize);
        if (within == 0) return (source, line);
        byte[][] segments = Volatile.Read(ref _segments);
        for (int i = 0; i < within; i++) ReadPair(segments, ref pos, ref source, ref line);
        return (source, line);
    }

    /// <summary>A record's pair never straddles a segment: with fewer than <see cref="MaxRecordBytes"/> bytes left,
    /// it starts in the next one.</summary>
    private static long Normalize(long pos)
    {
        long offset = pos & (SegmentSize - 1);
        return offset > SegmentSize - MaxRecordBytes ? pos - offset + SegmentSize : pos;
    }

    private static void ReadPair(byte[][] segments, ref long pos, ref long source, ref long line)
    {
        pos = Normalize(pos);
        byte[] seg = segments[pos >> SegmentShift];
        int start = (int)(pos & (SegmentSize - 1)), at = start;
        source += ReadZigzag(seg, ref at);
        line += ReadZigzag(seg, ref at);
        pos += at - start;
    }

    private static long ReadZigzag(byte[] data, ref int at)
    {
        ulong v = 0;
        int shift = 0;
        while (true)
        {
            byte b = data[at++];
            v |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        return (long)(v >> 1) ^ -(long)(v & 1);
    }

    private static void WriteZigzag(byte[] data, ref int at, long value)
    {
        ulong v = (ulong)((value << 1) ^ (value >> 63));
        while (v >= 0x80)
        {
            data[at++] = (byte)(v | 0x80);
            v >>= 7;
        }
        data[at++] = (byte)v;
    }

    private void EnsureSegment(int segment)
    {
        if (segment < _segmentCount) return;
        if (_segmentCount == _segments.Length)
        {
            var grown = new byte[Math.Max(4, _segments.Length * 2)][];
            Array.Copy(_segments, grown, _segmentCount);
            grown[_segmentCount] = new byte[SegmentSize];
            Volatile.Write(ref _segments, grown);
        }
        else _segments[_segmentCount] = new byte[SegmentSize];
        _segmentCount++;
    }

    private void AddCheckpoint(long block, Checkpoint checkpoint)
    {
        int chunk = (int)(block / ChunkSize);
        if (chunk == _chunkCount)
        {
            if (_chunkCount == _chunks.Length)
            {
                var grown = new Checkpoint[Math.Max(4, _chunks.Length * 2)][];
                Array.Copy(_chunks, grown, _chunkCount);
                grown[_chunkCount] = new Checkpoint[ChunkSize];
                Volatile.Write(ref _chunks, grown);
            }
            else _chunks[_chunkCount] = new Checkpoint[ChunkSize];
            _chunkCount++;
        }
        _chunks[chunk][block % ChunkSize] = checkpoint;
    }
}
