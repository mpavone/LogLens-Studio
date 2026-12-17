using System.Diagnostics;
using LogLens.Core.Documents;
using LogLens.Core.Formatting.Syntax;

namespace LogLens.Core.Viewing;

/// <summary>
/// Display lines of the rows around the viewport, fetched on the thread pool so the UI thread never does
/// I/O. <see cref="TryGet"/> never blocks: a miss schedules a fetch and <see cref="LinesArrived"/> is raised
/// (on a pool thread) once a batch is stored. Requests are coalesced: at most one batch runs, and only the
/// latest requested window waits behind it. Entries are keyed by row-source <see cref="IRowSource.Version"/>
/// and document generation, so rows of a previous filter or content are never served. A batch reads one
/// generation: the generation (and version) is captured before and re-checked after reading, and a batch
/// whose generation changed is dropped and re-requested. A running batch stops early when the cache is
/// disposed or invalidated or a newer window is requested (rows read so far are kept). Least recently used
/// entries are evicted while either the row capacity or the char budget (UTF-16 chars of the stored texts,
/// spec §11 memory) is exceeded; one line larger than the budget is still kept alone. The last document line (which can still grow) is dropped on every
/// <see cref="IRowSource.Changed"/> and refetched on the next miss.
/// <para>With a <see cref="Colorizer"/>, each batch also colours its lines on the pool (<see cref="DisplayLine.Colors"/>),
/// one <see cref="ISyntaxColorizer.ColorizeRange(ITextDocument, long, IReadOnlyList{string}, IReadOnlyList{bool}, SyntaxState?)"/>
/// call per run of consecutive document lines; a run that follows a stored line of the previous document line starts
/// from that line's end state, with no look-back (not when that line was still growing). A colorizer that throws leaves
/// the lines uncoloured. Changing the colorizer invalidates the cache.</para>
/// </summary>
public sealed class VisibleLineCache : IDisposable
{
    /// <summary>Bytes of a line read for display (<see cref="LineText.DefaultMaxBytes"/>).</summary>
    public const int MaxDisplayBytes = 65536;

    /// <summary>Default char budget: 8,388,608 UTF-16 chars = 16 MiB of line text.</summary>
    public const int DefaultMaxChars = 8_388_608;

    /// <summary>A waiting window is merged with a new miss only when they overlap or are at most this many rows apart.</summary>
    private const int MergeGap = 64;

    private readonly record struct Key(long Version, long Generation, long Row);

    private sealed record Entry(Key Key, DisplayLine Line, bool Open, SyntaxState? EndState = null);

    private readonly record struct Window(long First, int Count, long Version, long Generation)
    {
        public long End => First + Count;
        public bool Contains(long row, long version, long generation) =>
            version == Version && generation == Generation && row >= First && row < End;
    }

    private readonly ITextDocument _doc;
    private readonly IRowSource _rows;
    private readonly int _capacity;
    private readonly long _maxChars;
    private readonly Func<long> _generation;
    private readonly Lock _gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = new(); // most recently used first
    private readonly HashSet<Key> _open = [];
    private long _version, _gen;   // key space of the stored entries
    private long _chars;            // UTF-16 chars of the stored texts
    private long _changeStamp;      // incremented on every row-source change (drops growing lines)
    private long _epoch;            // incremented by Invalidate/Dispose: batches read before are dropped
    private long _requestStamp;     // incremented whenever a newer window starts waiting
    private Window? _pending, _inFlight;
    private ISyntaxColorizer? _colorizer;
    private bool _running;
    private volatile bool _disposed;
    private int _batches;

    public VisibleLineCache(ITextDocument doc, IRowSource rows, int capacity = 4096, int maxChars = DefaultMaxChars)
        : this(doc, rows, capacity, maxChars, null) { }

    /// <summary>Test seam: <paramref name="generation"/> replaces the document generation (default:
    /// <see cref="LogDocument.Generation"/> for a <see cref="LogDocument"/>, else constant 0).</summary>
    internal VisibleLineCache(ITextDocument doc, IRowSource rows, int capacity, int maxChars, Func<long>? generation)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        _doc = doc;
        _rows = rows;
        _capacity = capacity;
        _maxChars = maxChars;
        _generation = generation ?? (doc is LogDocument ld ? () => ld.Generation : static () => 0);
        _version = rows.Version;
        _gen = _generation();
        _rows.Changed += OnRowsChanged;
    }

    /// <summary>Colours the fetched lines (null: uncoloured, <see cref="DisplayLine.Colors"/> null). Assigning another
    /// colorizer drops every entry: later misses fetch the lines again, coloured by it.</summary>
    public ISyntaxColorizer? Colorizer
    {
        get { lock (_gate) return _colorizer; }
        set
        {
            lock (_gate)
            {
                if (ReferenceEquals(_colorizer, value)) return;
                _colorizer = value;
                _epoch++;
                Clear();
            }
        }
    }

    /// <summary>Raised on a pool thread after a batch of lines was stored.</summary>
    public event EventHandler? LinesArrived;

    /// <summary>Batches read so far (diagnostics, tests).</summary>
    internal int BatchesFetched => Volatile.Read(ref _batches);

    /// <summary>Stored rows and their UTF-16 chars (diagnostics, tests).</summary>
    internal (int Rows, long Chars) Usage
    {
        get { lock (_gate) return (_map.Count, _chars); }
    }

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
            if (merge && _pending is { } p && p.Version == version && p.Generation == gen
                && w.First <= p.End + MergeGap && p.First <= w.End + MergeGap)
            {
                long ms = Math.Min(p.First, w.First), me = Math.Max(p.End, w.End);
                _pending = me - ms <= _capacity ? new Window(ms, (int)(me - ms), version, gen) : w;
            }
            else
            {
                _pending = w; // the newest window replaces a far-away waiting one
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
            ISyntaxColorizer? colorizer;
            long version = _rows.Version, gen = _generation(), stamp, epoch, request;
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
                epoch = _epoch;
                request = Interlocked.Read(ref _requestStamp);
                colorizer = _colorizer;
                SyncKeySpace(version, gen);
                for (long r = w.First; r < w.End; r++)
                    if (!_map.ContainsKey(new Key(version, gen, r))) missing.Add(r);
            }

            var fetched = new List<Entry>(missing.Count);
            try
            {
                Read(missing, version, gen, fetched, epoch, request);
                if (colorizer is not null) Colorize(colorizer, fetched);
            }
            catch (Exception ex)
            {
                // After Dispose the owner may have disposed the document under a read in progress: expected, not traced.
                if (!_disposed) Trace.WriteLine($"VisibleLineCache: fetch failed: {ex}");
                fetched.Clear();
            }
            Interlocked.Increment(ref _batches);

            bool stored = false;
            lock (_gate)
            {
                _inFlight = null;
                if (_disposed) continue; // the next iteration stops
                if (_epoch != epoch) continue; // invalidated while reading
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
            if (stored && !_disposed) RaiseLinesArrived();
        }
    }

    private void Read(List<long> rows, long version, long gen, List<Entry> into, long epoch, long request)
    {
        long chars = 0;
        foreach (long row in rows)
        {
            // Stop early: disposed, invalidated, a newer window waits, or the batch alone fills the char budget.
            if (into.Count > 0 && (_disposed || Interlocked.Read(ref _epoch) != epoch
                || Interlocked.Read(ref _requestStamp) != request || chars >= _maxChars))
                break;
            long docLine = _rows.DocumentLine(row);
            if (docLine < 0 || !_doc.TryGetLine(docLine, out var t, MaxDisplayBytes)) break;
            long full = t.ContentEndOffset >= 0
                ? t.ContentEndOffset - t.StartOffset
                : Math.Max(0, _doc.ByteLength - t.StartOffset);
            bool open = t.NextLineStart < 0 || docLine >= _doc.LineCount - 1;
            var line = new DisplayLine(row, docLine, DisplayText.ForDisplay(t.Text), t.IsTruncated, full);
            into.Add(new Entry(new Key(version, gen, row), line, open));
            chars += line.Text.Length;
        }
    }

    /// <summary>Colours <paramref name="fetched"/> (rows in ascending order) in runs of consecutive document lines.</summary>
    private void Colorize(ISyntaxColorizer colorizer, List<Entry> fetched)
    {
        for (int start = 0, end; start < fetched.Count; start = end)
        {
            end = start + 1;
            while (end < fetched.Count && fetched[end].Line.DocumentLine == fetched[end - 1].Line.DocumentLine + 1) end++;
            ColorizeRun(colorizer, fetched, start, end);
        }
    }

    private void ColorizeRun(ISyntaxColorizer colorizer, List<Entry> fetched, int start, int end)
    {
        var first = fetched[start];
        SyntaxState? startState = null;
        lock (_gate)
        {
            // The stored row before the run shows the previous document line, complete: carry its end state (a line
            // read while it was still growing may have grown since).
            if (_map.TryGetValue(first.Key with { Row = first.Key.Row - 1 }, out var before)
                && before.Value.Line.DocumentLine == first.Line.DocumentLine - 1 && !before.Value.Open)
                startState = before.Value.EndState;
        }
        int count = end - start;
        var texts = new string[count];
        var cut = new bool[count];
        for (int k = 0; k < count; k++)
        {
            texts[k] = fetched[start + k].Line.Text;
            cut[k] = fetched[start + k].Line.Truncated;
        }
        SyntaxRange? range;
        try
        {
            range = colorizer.ColorizeRange(_doc, first.Line.DocumentLine, texts, cut, startState);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            range = null;   // the look-back could not read the document: shown uncoloured
        }
        catch (Exception e)
        {
            // A colorizer bug: the lines are still stored, uncoloured, rather than dropped and fetched again forever.
            Trace.WriteLine($"VisibleLineCache: colouring failed: {e}");
            range = null;
        }
        for (int k = 0; k < count; k++)
        {
            var e = fetched[start + k];
            fetched[start + k] = e with
            {
                Line = e.Line with { Colors = range?.Spans[k] ?? [] },
                EndState = range?.EndStates[k],
            };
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
                if (_map.Remove(key, out var node))
                {
                    _lru.Remove(node);
                    _chars -= node.Value.Line.Text.Length;
                }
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
            _chars -= old.Value.Line.Text.Length;
        }
        _map[e.Key] = _lru.AddFirst(e);
        _chars += e.Line.Text.Length;
        if (e.Open) _open.Add(e.Key);
        // Evict LRU while a limit is exceeded; the most recent entry stays even when it alone exceeds the budget.
        while (_map.Count > 1 && (_map.Count > _capacity || _chars > _maxChars))
        {
            var last = _lru.Last!;
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
            _open.Remove(last.Value.Key);
            _chars -= last.Value.Line.Text.Length;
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
