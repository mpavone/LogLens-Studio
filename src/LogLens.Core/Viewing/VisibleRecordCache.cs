using System.Diagnostics;
using LogLens.Core.Csv;
using LogLens.Core.Documents;

namespace LogLens.Core.Viewing;

/// <summary>
/// Decoded CSV records of the rows around the viewport, read on the thread pool so the UI thread never does I/O
/// (the grid counterpart of <see cref="VisibleLineCache"/>). <see cref="TryGet"/> never blocks: a miss schedules
/// a fetch and <see cref="RecordsArrived"/> is raised (on a pool thread) once a batch is stored. At most one batch
/// runs and only the latest requested window waits behind it. Entries are keyed by row-source version, index
/// version and row, so records of a previous numbering or content are never served; the versions are captured
/// before reading and re-checked after, and a batch that straddled a change is dropped and re-requested. Least
/// recently used entries are evicted while the row capacity or the char budget (chars of all cell texts plus
/// <see cref="CellOverheadChars"/> per cell) is exceeded; one record larger than the budget is still kept alone. The last record of a growing file is
/// remembered with the record end it was read at: when the index changes and that end moved, the entry is dropped
/// and, when it lies in the last requested window, fetched again (then <see cref="RecordsArrived"/> is raised).
/// The rows on screen are pinned (<see cref="Pin"/>): they are fetched first, read even past the char budget, and
/// never evicted, so a screen of very wide rows stays cached instead of being fetched again and again (the overshoot
/// is bounded by what is on screen).
/// </summary>
public sealed class VisibleRecordCache : IDisposable
{
    /// <summary>Default char budget: 8,388,608 UTF-16 chars.</summary>
    public const int DefaultMaxChars = 8_388_608;

    /// <summary>Chars charged per cell on top of its text: a cell costs about 64 bytes of heap however short its
    /// text (the cell object, its list slot, the string header), so wide rows of empty cells stay bounded.</summary>
    public const int CellOverheadChars = 32;

    private const int MergeGap = 64;

    private readonly record struct Key(long RowsVersion, long IndexVersion, long Row);

    private sealed record Entry(Key Key, CsvRecord Record, int Chars, bool Open, long RecordEnd);

    private readonly record struct Window(long First, int Count, long RowsVersion, long IndexVersion)
    {
        public long End => First + Count;
        public bool Contains(long row, long rowsVersion, long indexVersion) =>
            rowsVersion == RowsVersion && indexVersion == IndexVersion && row >= First && row < End;
    }

    private readonly ITextDocument _doc;
    private readonly CsvRecordIndex _index;
    private readonly IRowSource _rows;
    private readonly int _capacity;
    private readonly long _maxChars;
    private readonly int _maxCells;   // fields decoded per record (a display shows no more)
    private readonly Lock _gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = new();
    private readonly HashSet<Key> _open = [];
    private long _rowsVersion, _indexVersion;
    private long _chars;
    private long _changeStamp, _epoch, _requestStamp;
    private Window? _pending, _inFlight, _lastWindow, _pinned;
    private bool _running;
    private volatile bool _disposed;

    public VisibleRecordCache(ITextDocument doc, CsvRecordIndex index, IRowSource rows, int capacity = 4096,
        int maxCells = int.MaxValue)
        : this(doc, index, rows, capacity, DefaultMaxChars, maxCells) { }

    internal VisibleRecordCache(ITextDocument doc, CsvRecordIndex index, IRowSource rows, int capacity, int maxChars,
        int maxCells = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCells, 1);
        _doc = doc;
        _index = index;
        _rows = rows;
        _capacity = capacity;
        _maxChars = maxChars;
        _maxCells = maxCells;
        _rowsVersion = rows.Version;
        _indexVersion = index.Version;
        _rows.Changed += OnRowsChanged;
    }

    /// <summary>Raised on a pool thread after a batch of records was stored or a growing record was dropped.</summary>
    public event EventHandler? RecordsArrived;

    /// <summary>Stored rows and their chars (diagnostics, tests).</summary>
    internal (int Rows, long Chars) Usage
    {
        get { lock (_gate) return (_map.Count, _chars); }
    }

    /// <summary>Returns the cached record of <paramref name="row"/>; on a miss schedules its fetch and returns false.</summary>
    public bool TryGet(long row, out CsvRecord record)
    {
        long rv = _rows.Version, iv = _index.Version;
        lock (_gate)
        {
            if (!_disposed)
            {
                SyncKeySpace(rv, iv);
                if (_map.TryGetValue(new Key(rv, iv, row), out var node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    record = node.Value.Record;
                    return true;
                }
            }
        }
        record = null!;
        Request(row, 1, merge: true);
        return false;
    }

    /// <summary>Like <see cref="TryGet"/>, but a miss schedules nothing and a hit does not touch the LRU order (for
    /// a consumer that samples what has arrived, such as the grid's column-width estimate).</summary>
    public bool TryPeek(long row, out CsvRecord record)
    {
        long rv = _rows.Version, iv = _index.Version;
        lock (_gate)
        {
            if (!_disposed && rv == _rowsVersion && iv == _indexVersion
                && _map.TryGetValue(new Key(rv, iv, row), out var node))
            {
                record = node.Value.Record;
                return true;
            }
        }
        record = null!;
        return false;
    }

    /// <summary>Fetches rows [<paramref name="firstRow"/>, +<paramref name="count"/>) in the background; replaces any
    /// window still waiting. At most <c>capacity</c> rows are fetched.</summary>
    public void Prefetch(long firstRow, int count) => Request(firstRow, count, merge: false, remember: true);

    /// <summary>Pins rows [<paramref name="firstRow"/>, +<paramref name="count"/>) of the current numbering (the rows
    /// on screen; replaces the previous pin): they are fetched before other rows, read past the char budget and never
    /// evicted. Schedules nothing.</summary>
    public void Pin(long firstRow, int count)
    {
        long rv = _rows.Version, iv = _index.Version;
        long start = Math.Max(0, firstRow);
        int n = (int)Math.Clamp(firstRow + (long)count - start, 0, _capacity);
        lock (_gate)
        {
            if (_disposed) return;
            _pinned = n > 0 ? new Window(start, n, rv, iv) : null;
        }
    }

    /// <summary>Drops every entry; later misses refetch.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _epoch++;
            Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _epoch++;
            _pending = null;
            Clear();
        }
        _rows.Changed -= OnRowsChanged;
    }

    private void Request(long first, int count, bool merge, bool remember = false)
    {
        long rowCount = _rows.RowCount;
        long rv = _rows.Version, iv = _index.Version;
        long start = Math.Max(0, first);
        long end = Math.Min(rowCount, first + (long)Math.Min(count, _capacity));
        if (end <= start) return;
        var w = new Window(start, (int)(end - start), rv, iv);

        lock (_gate)
        {
            if (_disposed) return;
            SyncKeySpace(rv, iv);
            if (remember) _lastWindow = w;
            if (AllCached(w)) return;
            if (_inFlight is { } f && f.Contains(w.First, rv, iv) && f.Contains(w.End - 1, rv, iv)) return;
            if (merge && _pending is { } p && p.RowsVersion == rv && p.IndexVersion == iv
                && w.First <= p.End + MergeGap && p.First <= w.End + MergeGap)
            {
                long ms = Math.Min(p.First, w.First), me = Math.Max(p.End, w.End);
                _pending = me - ms <= _capacity ? new Window(ms, (int)(me - ms), rv, iv) : w;
            }
            else
            {
                _pending = w;
            }
            Interlocked.Increment(ref _requestStamp);
            if (_running) return;
            _running = true;
        }
        _ = Task.Run(FetchLoop);
    }

    private void FetchLoop()
    {
        while (true)
        {
            Window w;
            long rv = _rows.Version, iv = _index.Version, stamp, epoch, request;
            var missing = new List<long>();
            lock (_gate)
            {
                if (_disposed || _pending is not { } p)
                {
                    _running = false;
                    return;
                }
                _pending = null;
                w = new Window(p.First, p.Count, rv, iv);
                _inFlight = w;
                stamp = _changeStamp;
                epoch = _epoch;
                request = Interlocked.Read(ref _requestStamp);
                SyncKeySpace(rv, iv);
                for (long r = w.First; r < w.End; r++)
                    if (!_map.ContainsKey(new Key(rv, iv, r))) missing.Add(r);
                // The pinned rows first: a batch that stops at the budget has them.
                if (_pinned is { } pin)
                {
                    var pinned = missing.FindAll(r => IsPinned(pin, rv, iv, r));
                    if (pinned.Count > 0 && pinned.Count < missing.Count)
                    {
                        missing.RemoveAll(r => IsPinned(pin, rv, iv, r));
                        missing.InsertRange(0, pinned);
                    }
                }
            }

            var fetched = new List<Entry>(missing.Count);
            try
            {
                Read(missing, rv, iv, fetched, epoch, request, PinnedWindow());
            }
            catch (Exception ex)
            {
                // A retraction between planning and reading, or a disposed document: the batch is dropped and, when
                // the versions moved, re-requested below.
                if (!_disposed && _index.Version == iv) Trace.WriteLine($"VisibleRecordCache: fetch failed: {ex}");
                fetched.Clear();
            }

            bool stored = false;
            lock (_gate)
            {
                _inFlight = null;
                if (_disposed || _epoch != epoch) continue;
                if (_rows.Version != rv || _index.Version != iv)
                {
                    _pending ??= w;
                    continue;
                }
                bool changedMeanwhile = _changeStamp != stamp;
                SyncKeySpace(rv, iv);
                foreach (var e in fetched)
                {
                    if (e.Open && changedMeanwhile) continue; // may already be outdated: fetched again later
                    Store(e);
                    stored = true;
                }
                if (changedMeanwhile && fetched.Any(e => e.Open)) _pending ??= w;
            }
            if (stored && !_disposed) Raise();
        }
    }

    private void Read(List<long> rows, long rv, long iv, List<Entry> into, long epoch, long request, Window? pin)
    {
        long chars = 0;
        foreach (long row in rows)
        {
            // Past the budget only pinned rows are read (they come first).
            if (into.Count > 0 && (_disposed || Interlocked.Read(ref _epoch) != epoch
                || Interlocked.Read(ref _requestStamp) != request
                || (chars >= _maxChars && !(pin is { } p && IsPinned(p, rv, iv, row)))))
                break;
            long record = _rows.DocumentLine(row);
            if (record < 0 || record >= _index.RecordCount) break;
            long end = _index.RecordEnd(record);
            bool open = record == _index.RecordCount - 1;
            CsvRecord rec;
            try
            {
                rec = CsvRecordReader.Read(_doc, _index, record, maxCells: _maxCells);
            }
            catch (ArgumentOutOfRangeException) when (_index.Version != iv)
            {
                break;
            }
            int n = ChargeOf(rec);
            into.Add(new Entry(new Key(rv, iv, row), rec, n, open, end));
            chars += n;
        }
    }

    private Window? PinnedWindow()
    {
        lock (_gate) return _pinned;
    }

    private static bool IsPinned(Window pin, long rv, long iv, long row) => pin.Contains(row, rv, iv);

    private bool IsPinned(Key key) => _pinned is { } pin && pin.Contains(key.Row, key.RowsVersion, key.IndexVersion);

    /// <summary>What <paramref name="rec"/> costs in the char budget: its cells' text plus
    /// <see cref="CellOverheadChars"/> per cell.</summary>
    public static int ChargeOf(CsvRecord rec)
    {
        long n = 0;
        foreach (var c in rec.Cells) n += c.Text.Length + CellOverheadChars;
        return (int)Math.Min(n, int.MaxValue);
    }

    private void Raise()
    {
        try
        {
            RecordsArrived?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"VisibleRecordCache: RecordsArrived handler failed: {ex}");
        }
    }

    private void OnRowsChanged(object? sender, EventArgs e)
    {
        long rv = _rows.Version, iv = _index.Version;
        Window? refetch = null;
        bool dropped = false;
        lock (_gate)
        {
            if (_disposed) return;
            _changeStamp++;
            SyncKeySpace(rv, iv);
            foreach (var key in _open.ToArray())
            {
                if (!_map.TryGetValue(key, out var node)) { _open.Remove(key); continue; }
                long record = _rows.DocumentLine(key.Row);
                if (record >= 0 && record < _index.RecordCount && _index.RecordEnd(record) == node.Value.RecordEnd) continue;
                RemoveNode(node);
                dropped = true;
            }
            if (dropped && _lastWindow is { } lw && lw.RowsVersion == rv && lw.IndexVersion == iv) refetch = lw;
        }
        if (refetch is { } w)
            Request(w.First, w.Count, merge: false);
        if (dropped && !_disposed) Raise();
    }

    private void SyncKeySpace(long rv, long iv)
    {
        if (rv == _rowsVersion && iv == _indexVersion) return;
        Clear();
        _rowsVersion = rv;
        _indexVersion = iv;
    }

    private bool AllCached(Window w)
    {
        for (long r = w.First; r < w.End; r++)
            if (!_map.ContainsKey(new Key(w.RowsVersion, w.IndexVersion, r))) return false;
        return true;
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.Key);
        _open.Remove(node.Value.Key);
        _chars -= node.Value.Chars;
    }

    private void Store(Entry e)
    {
        if (_map.TryGetValue(e.Key, out var old)) RemoveNode(old);
        _map[e.Key] = _lru.AddFirst(e);
        _chars += e.Chars;
        if (e.Open) _open.Add(e.Key);
        // Least recently used first, skipping the pinned rows (the screen stays cached whatever it costs).
        var node = _lru.Last;
        while (node is not null && _map.Count > 1 && (_map.Count > _capacity || _chars > _maxChars))
        {
            var previous = node.Previous;
            if (!IsPinned(node.Value.Key)) RemoveNode(node);
            node = previous;
        }
    }

    private void Clear()
    {
        _map.Clear();
        _lru.Clear();
        _open.Clear();
        _chars = 0;
    }
}
