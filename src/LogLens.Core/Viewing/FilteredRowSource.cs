namespace LogLens.Core.Viewing;

/// <summary>
/// Rows of the filtered view: row n shows the n-th matching line of a find-all, in document order. The lines are kept
/// in chunks of <see cref="ChunkSize"/> <see cref="long"/>s (8 bytes per matching line, no large contiguous block),
/// and grow while the search runs: one writer thread calls <see cref="Append"/>, any thread reads.
/// </summary>
/// <remarks>
/// Thread safety: a line is stored before the row count that covers it is published (release/acquire), so a reader
/// never sees a row below <see cref="RowCount"/> without its line. Growth keeps <see cref="Version"/>; each instance
/// is a numbering of its own (a new find-all makes a new source), with a negative <see cref="Version"/> that never
/// equals a <see cref="DocumentRowSource"/>'s (the document generation, ≥ 0). <see cref="Changed"/> is raised only by
/// <see cref="NotifyChanged"/>, so the writer decides how often the view refreshes.
/// </remarks>
public sealed class FilteredRowSource : IRowSource
{
    internal const int ChunkShift = 14;
    internal const int ChunkSize = 1 << ChunkShift;
    private const int ChunkMask = ChunkSize - 1;

    private static long s_lastVersion;

    private long[][] _chunks = new long[4][];   // replaced by a larger copy when full; published before the count
    private long _count;                        // published rows
    private long _last = -1;                    // writer only: the last appended line

    public FilteredRowSource() => Version = NextVersion();

    /// <summary>A new negative version, never handed out before, shared by the row sources that number their rows on
    /// their own (a filter, a folding), so that a swap from one to another always changes the version.</summary>
    internal static long NextVersion() => -Interlocked.Increment(ref s_lastVersion);

    /// <param name="matchingLines">0-based document lines, strictly increasing.</param>
    public FilteredRowSource(IReadOnlyList<long> matchingLines) : this()
    {
        ArgumentNullException.ThrowIfNull(matchingLines);
        foreach (long line in matchingLines) Append(line);
    }

    public long RowCount => Volatile.Read(ref _count);

    public long Version { get; }

    /// <summary>Bytes held by the line storage (chunks and their table).</summary>
    internal long StorageBytes
    {
        get
        {
            long rows = RowCount;
            long chunks = (rows + ChunkSize - 1) >> ChunkShift;
            return chunks * ChunkSize * sizeof(long) + (long)Volatile.Read(ref _chunks).Length * IntPtr.Size;
        }
    }

    /// <summary>The line of <paramref name="row"/>; -1 outside [0, <see cref="RowCount"/>).</summary>
    public long DocumentLine(long row)
    {
        long count = Volatile.Read(ref _count);
        if ((ulong)row >= (ulong)count) return -1;
        return Volatile.Read(ref _chunks)[row >> ChunkShift][row & ChunkMask];
    }

    public long RowOfLine(long documentLine)
    {
        long count = Volatile.Read(ref _count);
        var chunks = Volatile.Read(ref _chunks);
        long lo = 0, hi = count;   // first row whose line is ≥ documentLine
        while (lo < hi)
        {
            long mid = lo + ((hi - lo) >> 1);
            if (chunks[mid >> ChunkShift][mid & ChunkMask] < documentLine) lo = mid + 1;
            else hi = mid;
        }
        return lo < count ? lo : -1;
    }

    public event EventHandler? Changed;

    /// <summary>Writer: adds the next matching line (greater than the previous one) and publishes its row.</summary>
    /// <exception cref="ArgumentException">The line is negative or not after the previous one.</exception>
    public void Append(long line)
    {
        if (line < 0 || line <= _last)
            throw new ArgumentException($"Line {line} is not after line {_last}.", nameof(line));
        long count = _count;
        int chunk = (int)(count >> ChunkShift);
        var chunks = _chunks;
        if ((count & ChunkMask) == 0)
        {
            if (chunk == chunks.Length)
            {
                Array.Resize(ref chunks, chunks.Length * 2);   // a copy: readers keep using the old table safely
            }
            chunks[chunk] = new long[ChunkSize];
            Volatile.Write(ref _chunks, chunks);
        }
        chunks[chunk][count & ChunkMask] = line;
        _last = line;
        Volatile.Write(ref _count, count + 1);
    }

    /// <summary>Raises <see cref="Changed"/> on the calling thread (the rows grew).</summary>
    public void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
