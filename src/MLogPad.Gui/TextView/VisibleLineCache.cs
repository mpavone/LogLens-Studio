using System.Diagnostics;
using MLogPad.Core.Documents;

namespace MLogPad.Gui.TextView;

/// <summary>
/// Display lines of the rows around the viewport, fetched on the thread pool so the UI thread never does
/// I/O. <see cref="TryGet"/> never blocks: a miss schedules a fetch and <see cref="LinesArrived"/> is raised
/// (on a pool thread) once a batch is stored. Requests are coalesced: at most one batch runs, and only the
/// latest requested window waits behind it. Entries are keyed by row-source <see cref="IRowSource.Version"/>
/// and document generation, so rows of a previous filter or content are never served. A batch reads one
/// generation: the generation (and version) is captured before and re-checked after reading, and a batch
/// whose generation changed is dropped and re-requested. Least recently used entries are evicted beyond
/// the capacity. The last document line (which can still grow) is dropped on every
/// <see cref="IRowSource.Changed"/> and refetched on the next miss.
/// </summary>
public sealed class VisibleLineCache : IDisposable
{
    /// <summary>Bytes of a line read for display (<see cref="LineText.DefaultMaxBytes"/>).</summary>
    public const int MaxDisplayBytes = 65536;

    private readonly record struct Key(long Version, long Generation, long Row);

    private sealed record Entry(Key Key, DisplayLine Line, bool Open);

    private readonly record struct Window(long First, int Count, long Version, long Generation)
    {
        public long End => First + Count;
        public bool Contains(long row, long version, long generation) =>
            version == Version && generation == Generation && row >= First && row < End;
    }

    private readonly ITextDocument _doc;
    private readonly IRowSource _rows;
    private readonly int _capacity;
    private readonly Func<long> _generation;
    private readonly Lock _gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = new(); // most recently used first
    private readonly HashSet<Key> _open = [];
    private long _version, _gen;   // key space of the stored entries
    private long _changeStamp;      // incremented on every row-source change
    private Window? _pending, _inFlight;
    private bool _running, _disposed;
    private int _batches;

    public VisibleLineCache(ITextDocument doc, IRowSource rows, int capacity = 4096)
        : this(doc, rows, capacity, null) { }

    /// <summary>Test seam: <paramref name="generation"/> replaces the document generation (default:
    /// <see cref="LogDocument.Generation"/> for a <see cref="LogDocument"/>, else constant 0).</summary>
    internal VisibleLineCache(ITextDocument doc, IRowSource rows, int capacity, Func<long>? generation)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _doc = doc;
        _rows = rows;
        _capacity = capacity;
        _generation = generation ?? (doc is LogDocument ld ? () => ld.Generation : static () => 0);
        _version = rows.Version;
        _gen = _generation();
        _rows.Changed += OnRowsChanged;
    }

    /// <summary>Raised on a pool thread after a batch of lines was stored.</summary>
    public event EventHandler? LinesArrived;

    /// <summary>Batches read so far (diagnostics, tests).</summary>
    internal int BatchesFetched => Volatile.Read(ref _batches);

    /// <summary>Returns the cached line of <paramref name="row"/>; on a miss schedules its fetch and returns false.</summary>
    public bool TryGet(long row, out DisplayLine line)
    {
        long version = _rows.Version, gen = _generation();
        lock (_gate)
        {
            if (!_disposed)
            {
                SyncKeySpace(version, gen);
                if (_map.TryGetValue(new Key(version, gen, row), out var node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    line = node.Value.Line;
                    return true;
                }
            }
        }
        line = default;
        Request(row, 1, merge: true);
        return false;
    }

    /// <summary>Fetches rows [<paramref name="firstRow"/>, +<paramref name="count"/>) in the background;
    /// replaces any window still waiting. At most <c>capacity</c> rows are fetched.</summary>
    public void Prefetch(long firstRow, int count) => Request(firstRow, count, merge: false);

    /// <summary>Drops every entry (e.g. after the view was reset); later misses refetch.</summary>
    public void Invalidate()
    {
        lock (_gate) Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pending = null;
            Clear();
        }
        _rows.Changed -= OnRowsChanged;
    }

    private void Request(long first, int count, bool merge)
    {
        long rowCount = _rows.RowCount;
        long version = _rows.Version, gen = _generation();
        long start = Math.Max(0, first);
        long end = Math.Min(rowCount, first + (long)Math.Min(count, _capacity));
        if (end <= start) return;
        var w = new Window(start, (int)(end - start), version, gen);

        lock (_gate)
        {
            if (_disposed) return;
            SyncKeySpace(version, gen);
            if (AllCached(w)) return;
            if (_inFlight is { } f && f.Contains(w.First, version, gen) && f.Contains(w.End - 1, version, gen)) return;
            if (merge && _pending is { } p && p.Version == version && p.Generation == gen)
            {
                long ms = Math.Min(p.First, w.First), me = Math.Max(p.End, w.End);
                _pending = me - ms <= _capacity ? new Window(ms, (int)(me - ms), version, gen) : w;
            }
            else
            {
                _pending = w;
            }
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
            long version = _rows.Version, gen = _generation(), stamp;
            var missing = new List<long>();
            lock (_gate)
            {
                if (_disposed || _pending is not { } p)
                {
                    _running = false;
                    return;
                }
                _pending = null;
                // The window's rows are read under the current version/generation, captured now.
                w = new Window(p.First, p.Count, version, gen);
                _inFlight = w;
                stamp = _changeStamp;
                SyncKeySpace(version, gen);
                for (long r = w.First; r < w.End; r++)
                    if (!_map.ContainsKey(new Key(version, gen, r))) missing.Add(r);
            }

            var fetched = new List<Entry>(missing.Count);
            try
            {
                Read(missing, version, gen, fetched);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"VisibleLineCache: fetch failed: {ex}");
                fetched.Clear();
            }
            Interlocked.Increment(ref _batches);

            bool stored = false;
            lock (_gate)
            {
                _inFlight = null;
                if (_disposed) continue; // the next iteration stops
                if (_generation() != gen || _rows.Version != version)
                {
                    // Possibly mixed content of two generations: drop it and re-request the window.
                    _pending ??= w;
                    continue;
                }
                bool changedMeanwhile = _changeStamp != stamp;
                SyncKeySpace(version, gen);
                foreach (var e in fetched)
                {
                    // A growing last line read before a change may already be outdated: fetch it again later.
                    if (e.Open && changedMeanwhile) continue;
                    Store(e);
                    stored = true;
                }
            }
            if (stored) RaiseLinesArrived();
        }
    }

    private void Read(List<long> rows, long version, long gen, List<Entry> into)
    {
        foreach (long row in rows)
        {
            long docLine = _rows.DocumentLine(row);
            if (docLine < 0 || !_doc.TryGetLine(docLine, out var t, MaxDisplayBytes)) break;
            long full = t.ContentEndOffset >= 0
                ? t.ContentEndOffset - t.StartOffset
                : Math.Max(0, _doc.ByteLength - t.StartOffset);
            bool open = t.NextLineStart < 0 || docLine >= _doc.LineCount - 1;
            var line = new DisplayLine(row, docLine, DisplayText.ForDisplay(t.Text), t.IsTruncated, full);
            into.Add(new Entry(new Key(version, gen, row), line, open));
        }
    }

    private void RaiseLinesArrived()
    {
        try
        {
            LinesArrived?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"VisibleLineCache: LinesArrived handler failed: {ex}");
        }
    }

    private void OnRowsChanged(object? sender, EventArgs e)
    {
        long version = _rows.Version, gen = _generation();
        lock (_gate)
        {
            _changeStamp++;
            SyncKeySpace(version, gen);
            foreach (var key in _open)
                if (_map.Remove(key, out var node)) _lru.Remove(node);
            _open.Clear();
        }
    }

    /// <summary>Clears the entries when the row-source version or document generation moved on (under the lock).</summary>
    private void SyncKeySpace(long version, long gen)
    {
        if (version == _version && gen == _gen) return;
        Clear();
        _version = version;
        _gen = gen;
    }

    private bool AllCached(Window w)
    {
        for (long r = w.First; r < w.End; r++)
            if (!_map.ContainsKey(new Key(w.Version, w.Generation, r))) return false;
        return true;
    }

    private void Store(Entry e)
    {
        if (_map.Remove(e.Key, out var old))
        {
            _lru.Remove(old);
            _open.Remove(e.Key);
        }
        _map[e.Key] = _lru.AddFirst(e);
        if (e.Open) _open.Add(e.Key);
        while (_map.Count > _capacity)
        {
            var last = _lru.Last!;
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
            _open.Remove(last.Value.Key);
        }
    }

    private void Clear()
    {
        _map.Clear();
        _lru.Clear();
        _open.Clear();
    }
}
