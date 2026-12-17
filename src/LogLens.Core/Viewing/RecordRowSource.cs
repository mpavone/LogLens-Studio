using LogLens.Core.Formatting;

namespace LogLens.Core.Viewing;

/// <summary>
/// Rows of the filtered view of a JSON Lines formatted copy: every formatted line of each record holding at least one
/// matching line, records in order, the blank separator after a kept record included (the last record has none).
/// Grows with <c>matchingLines</c> (a find-all still running, or live in follow) and with the copy's last record while
/// it is written; <see cref="Version"/> is the matching lines' version.
/// </summary>
/// <remarks>
/// Thread safety: the kept records are added under a lock when the matching lines change (any thread) and published
/// after their entry is written (release/acquire), so readers take no lock. A record's row range is final once a later
/// record exists (a later match proves it), so rows only grow within the version.
/// </remarks>
public sealed class RecordRowSource : IRowSource, IDisposable
{
    private readonly IRowSource _matches;
    private readonly RecordMap _records;
    private readonly Lock _gate = new();
    private (long Record, long RowStart)[] _kept = new (long, long)[16];   // replaced by a larger copy when full
    private int _count;          // published entries of _kept
    private long _consumed;      // matching rows taken in (under _gate)
    private int _disposed;

    /// <param name="matchingLines">The matching formatted lines, in order (the find-all results).</param>
    /// <param name="records">The records of the formatted copy.</param>
    public RecordRowSource(IRowSource matchingLines, RecordMap records)
    {
        _matches = matchingLines ?? throw new ArgumentNullException(nameof(matchingLines));
        _records = records ?? throw new ArgumentNullException(nameof(records));
        _matches.Changed += OnMatchesChanged;
        TakeMatches();
    }

    public long RowCount
    {
        get
        {
            int count = Volatile.Read(ref _count);
            if (count == 0) return 0;
            var last = Volatile.Read(ref _kept)[count - 1];
            return last.RowStart + _records.RangeOf(last.Record).Count;
        }
    }

    public long Version => _matches.Version;

    public event EventHandler? Changed;

    public long DocumentLine(long row)
    {
        if (row < 0) return -1;
        int count = Volatile.Read(ref _count);
        var kept = Volatile.Read(ref _kept);
        int lo = 0, hi = count - 1, found = -1;   // the last kept record starting at or before the row
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (kept[mid].RowStart <= row) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (found < 0) return -1;
        var (first, lines) = _records.RangeOf(kept[found].Record);
        long offset = row - kept[found].RowStart;
        return offset < lines ? first + offset : -1;
    }

    public long RowOfLine(long documentLine)
    {
        int count = Volatile.Read(ref _count);
        if (count == 0) return -1;
        var kept = Volatile.Read(ref _kept);
        long record = _records.RecordIndexOf(documentLine);
        if (record < 0) return 0;   // before the first record
        int lo = 0, hi = count;     // the first kept record at or after the line's record
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (kept[mid].Record < record) lo = mid + 1;
            else hi = mid;
        }
        if (lo == count) return -1;
        if (kept[lo].Record == record)
        {
            var (first, lines) = _records.RangeOf(record);
            long offset = documentLine - first;
            if (offset < lines) return kept[lo].RowStart + offset;
            return lo + 1 < count ? kept[lo + 1].RowStart : -1;
        }
        return kept[lo].RowStart;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _matches.Changed -= OnMatchesChanged;
    }

    private void OnMatchesChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        TakeMatches();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Adds the records of the matching lines not taken in yet.</summary>
    private void TakeMatches()
    {
        lock (_gate)
        {
            long available = _matches.RowCount;
            for (; _consumed < available; _consumed++)
            {
                long line = _matches.DocumentLine(_consumed);
                if (line < 0) break;
                long record = _records.RecordIndexOf(line);
                if (record < 0) continue;
                int count = _count;
                if (count > 0 && record <= _kept[count - 1].Record) continue;   // its record is kept already
                // A later record exists: the previous kept record's range is final.
                long start = count == 0 ? 0 : _kept[count - 1].RowStart + _records.RangeOf(_kept[count - 1].Record).Count;
                var kept = _kept;
                if (count == kept.Length)
                {
                    kept = new (long, long)[kept.Length * 2];
                    Array.Copy(_kept, kept, count);
                    Volatile.Write(ref _kept, kept);
                }
                kept[count] = (record, start);
                Volatile.Write(ref _count, count + 1);
            }
        }
    }
}
