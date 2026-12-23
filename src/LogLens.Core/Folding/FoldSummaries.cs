using System.Globalization;
using LogLens.Core.Documents;

namespace LogLens.Core.Folding;

/// <summary>
/// The text shown after the opening line of a collapsed node: JSON <c> … 1,204 items ],</c>, XML <c> … &lt;/order&gt;</c>,
/// YAML <c> … (12 lines)</c>. The end of a node and its children are found by a background scan of the depths, so
/// <see cref="SuffixOf"/> answers at once with the progress (<c> … 42%</c>, or <c> …</c> before any) and
/// <see cref="Arrived"/> says when the text changed.
/// </summary>
/// <remarks>Results are cached (1,024 at most, least recently used out). One worker at a time runs on the thread
/// pool and takes the newest request first. A node whose end is not in the depths yet waits for
/// <see cref="IDepthSource.Changed"/>. All members are thread-safe.</remarks>
public sealed class FoldSummaries : IDisposable
{
    private const int MaxEntries = 1024;
    private const int BlockLines = 64 * 1024;
    private const long NotifyIntervalMs = 50;
    private const string Working = " …";

    private sealed class Entry(long line, int depth)
    {
        public readonly long Line = line;
        public readonly int Depth = depth;
        public long Pos = line + 1;          // next line to scan (worker only)
        public long Children;                // lines of depth + 1 that are not closing lines (worker only)
        public int Prev = depth;             // depth of Pos - 1 (worker only)
        public long LastRaise;               // worker only
        public int Percent = -1;             // under the gate
        public string? Suffix;               // under the gate; final when set
        public bool Queued, Waiting, Evicted;
        public LinkedListNode<Entry>? Node;
    }

    private readonly ITextDocument _doc;
    private readonly IDepthSource _depths;
    private readonly FoldKind _kind;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Entry> _map = [];
    private readonly LinkedList<Entry> _lru = new();   // most recently used first
    private readonly List<Entry> _pending = [];        // newest last
    private readonly List<Entry> _waiting = [];
    private bool _running;
    private bool _disposed;

    /// <summary>Summaries of the nodes of <paramref name="depths"/>, with the text of <paramref name="doc"/>.</summary>
    /// <param name="doc">The document of the formatted view; not owned.</param>
    /// <param name="depths">The depths of its lines; not owned.</param>
    /// <param name="kind">How a node ends: <see cref="FoldKind.Closing"/> for JSON and XML, <see cref="FoldKind.Indented"/>
    /// for YAML.</param>
    public FoldSummaries(ITextDocument doc, IDepthSource depths, FoldKind kind)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _depths = depths ?? throw new ArgumentNullException(nameof(depths));
        _kind = kind;
        _depths.Changed += OnDepthsChanged;
    }

    /// <summary>Raised on any thread when the suffix of a requested line changed (progress or final text).</summary>
    public event EventHandler? Arrived;

    /// <summary>Entries cached now.</summary>
    internal int Count { get { lock (_gate) return _map.Count; } }

    /// <summary>The suffix of the collapsed node opening on <paramref name="openingLine"/> (the part after the line's
    /// own text): the final text, or <c> … NN%</c> / <c> …</c> while the end is searched. Never blocks. Null when the
    /// line opens no node (or the depth of the next line is not known yet).</summary>
    /// <param name="openingLine">The opening line.</param>
    public string? SuffixOf(long openingLine)
    {
        if (openingLine < 0) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            if (_map.TryGetValue(openingLine, out var known)) return Touch(known);
        }
        Span<byte> two = stackalloc byte[2];
        if (_depths.Read(openingLine, two) < 2 || two[1] <= two[0]) return null;
        int depth = two[0];
        bool start;
        string text;
        lock (_gate)
        {
            if (_disposed) return null;
            if (_map.TryGetValue(openingLine, out var known)) return Touch(known);
            var e = new Entry(openingLine, depth);
            _map[openingLine] = e;
            e.Node = _lru.AddFirst(e);
            while (_map.Count > MaxEntries) Evict(_lru.Last!.Value);
            e.Queued = true;
            _pending.Add(e);
            start = !_running;
            _running = true;
            text = Working;
        }
        if (start) _ = Task.Run(Run);
        return text;
    }

    /// <summary>Stops the worker and drops the cache. The document and the depths are not disposed.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var e in _map.Values) e.Evicted = true;
            _map.Clear();
            _lru.Clear();
            _pending.Clear();
            _waiting.Clear();
        }
        _depths.Changed -= OnDepthsChanged;
    }

    /// <summary>Under the gate: marks the entry most recently used, asks again for the newest-first scan of one still
    /// working, and returns its text.</summary>
    private string Touch(Entry e)
    {
        if (e.Node is { } node && node != _lru.First) { _lru.Remove(node); _lru.AddFirst(node); }
        if (e.Suffix is { } done) return done;
        if (e.Queued) { _pending.Remove(e); _pending.Add(e); }
        return ProgressText(e);
    }

    private static string ProgressText(Entry e) =>
        e.Percent < 0 ? Working : Working + " " + e.Percent.ToString(CultureInfo.InvariantCulture) + "%";

    /// <summary>Under the gate.</summary>
    private void Evict(Entry e)
    {
        _map.Remove(e.Line);
        if (e.Node is { } node) _lru.Remove(node);
        e.Node = null;
        e.Evicted = true;
        if (e.Queued) { _pending.Remove(e); e.Queued = false; }
        if (e.Waiting) { _waiting.Remove(e); e.Waiting = false; }
    }

    private void OnDepthsChanged(object? sender, EventArgs e)
    {
        bool start = false;
        lock (_gate)
        {
            if (_disposed || _waiting.Count == 0) return;
            foreach (var w in _waiting) { w.Waiting = false; w.Queued = true; _pending.Add(w); }
            _waiting.Clear();
            start = !_running;
            _running = true;
        }
        if (start) _ = Task.Run(Run);
    }

    private void Run()
    {
        var buffer = new byte[BlockLines];
        while (true)
        {
            Entry e;
            lock (_gate)
            {
                if (_disposed || _pending.Count == 0) { _running = false; return; }
                e = _pending[^1];
                _pending.RemoveAt(_pending.Count - 1);
                e.Queued = false;
            }
            try { Process(e, buffer); }
            catch (Exception)
            {
                // A failing depth source or document: drop the entry (a later request retries) and go on with the others.
                lock (_gate) { if (!e.Evicted) Evict(e); }
            }
        }
    }

    /// <summary>Worker: scans from where the entry stopped until the node ends, the depths run out (the entry waits),
    /// or a newer request comes (the entry goes back to the queue).</summary>
    private void Process(Entry e, byte[] buffer)
    {
        while (true)
        {
            bool complete = _depths.IsComplete;   // before the count: when complete, the count read is final
            long count = _depths.Count;
            if (e.Pos >= count)
            {
                if (complete) { Finish(e, count, closed: false); return; }
                lock (_gate)
                {
                    if (e.Evicted) return;
                    if (_depths.Count <= e.Pos && !_depths.IsComplete)
                    {
                        e.Waiting = true;
                        _waiting.Add(e);
                        return;
                    }
                }
                continue;
            }
            int n = _depths.Read(e.Pos, buffer.AsSpan(0, (int)Math.Min(count - e.Pos, buffer.Length)));
            if (n == 0)
            {
                // The source is disposed (its Count stays) or its file was cut short: stop, or wait for a change,
                // instead of reading again at once.
                lock (_gate)
                {
                    if (e.Evicted || _disposed) return;
                    e.Waiting = true;
                    _waiting.Add(e);
                }
                return;
            }
            int childDepth = e.Depth + 1;
            for (int i = 0; i < n; i++)
            {
                int d = buffer[i];
                if (d <= e.Depth) { Finish(e, e.Pos + i, closed: true); return; }
                if (d == childDepth && e.Prev <= childDepth) e.Children++;
                e.Prev = d;
            }
            e.Pos += n;
            lock (_gate)
            {
                if (e.Evicted) return;
                e.Percent = (int)Math.Min(99, (e.Pos - e.Line) * 100 / Math.Max(1, count - e.Line));
                if (_pending.Count > 0) { e.Queued = true; _pending.Insert(0, e); return; }
            }
            long now = Environment.TickCount64;
            if (now - e.LastRaise >= NotifyIntervalMs) { e.LastRaise = now; RaiseArrived(); }
        }
    }

    private void RaiseArrived()
    {
        try { Arrived?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* a subscriber's failure must not stop the worker */ }
    }

    /// <summary>Worker: builds the final text of a node that ends at <paramref name="endLine"/> (its closing line when
    /// <paramref name="closed"/>, else the end of the depths) and publishes it.</summary>
    private void Finish(Entry e, long endLine, bool closed)
    {
        string suffix = _kind == FoldKind.Indented ? IndentedSuffix(endLine - e.Line - 1) : ClosingSuffix(e, endLine, closed);
        lock (_gate)
        {
            if (e.Evicted) return;
            e.Suffix = suffix;
        }
        RaiseArrived();
    }

    private static string IndentedSuffix(long hidden) =>
        Working + " (" + hidden.ToString("N0", CultureInfo.InvariantCulture) + (hidden == 1 ? " line)" : " lines)");

    private string ClosingSuffix(Entry e, long endLine, bool closed)
    {
        string opening = TextOf(e.Line);
        string closing = closed ? TextOf(endLine).Trim() : "";
        char last = opening.TrimEnd() is { Length: > 0 } t ? t[^1] : ' ';
        string tail = closing.Length == 0 ? "" : " " + closing;
        string n = e.Children.ToString("N0", CultureInfo.InvariantCulture);
        return last switch
        {
            '[' => Working + " " + n + (e.Children == 1 ? " item" : " items") + tail,
            '{' => Working + " " + n + (e.Children == 1 ? " key" : " keys") + tail,
            _ => Working + tail,
        };
    }

    private string TextOf(long line)
    {
        try { return _doc.TryGetLine(line, out var t) ? t.Text : ""; }
        catch (ObjectDisposedException) { return ""; }
    }
}
