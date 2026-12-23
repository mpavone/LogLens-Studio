using System.Diagnostics;
using System.Globalization;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Search;

namespace LogLens.Cli.Tui;

/// <summary>
/// The column view of a CSV or TSV source in the terminal viewer (<c>P</c>): the records of a
/// <see cref="CsvRecordIndex"/> built in the background (<see cref="CsvRecordRowSource"/>: one row per record, the
/// header record pinned apart), the place (<see cref="TopRow"/>, <see cref="LeftColumn"/> in whole columns), the
/// column widths, search (<see cref="CsvCellSearch"/>), follow and the status. The same Core pieces as the Studio's
/// CSV grid; the filter is a grid feature and is not offered here.
/// <para><b>Widths.</b> <see cref="CsvColumns.EstimateWidths"/> over the header and the records of the first screen,
/// capped at <see cref="MaxColumnWidth"/>, computed once that screen is known and read whole (nothing is drawn
/// before), so a file always gets the same layout. A column beyond them is <see cref="CsvColumns.MinWidth"/> wide.</para>
/// <para><b>Reading.</b> <see cref="VisibleRows"/> never blocks: rows not read yet come without cells, and one read of
/// the missing records runs on the thread pool at a time; its end raises <see cref="Changed"/>. Only the records on
/// screen are kept. A record read before its end was known is read again when the index changes, and shown as it
/// was until the new read arrives (no blank row).</para>
/// <para><b>Threading.</b> Members are thread-safe (one lock); <see cref="Changed"/> comes on any thread.</para>
/// </summary>
internal sealed class CsvColumnModel : IDisposable
{
    /// <summary>Widest column, in characters; a longer cell is cut with <c>…</c>.</summary>
    public const int MaxColumnWidth = 40;

    /// <summary>Most columns shown (as the Studio's grid).</summary>
    public const int MaxColumns = 16_384;

    public const string FilterNotice = "Filter is not available in the column view";

    /// <summary>Chars of a cell read for display (far more than the widest column).</summary>
    private const int MaxCellChars = 256;

    /// <summary>One data row on screen: <paramref name="Row"/> (0-based data row), its <paramref name="Record"/>, and
    /// its display cells (null while not read yet).</summary>
    internal readonly record struct ColumnRow(long Row, long Record, IReadOnlyList<string>? Cells);

    private readonly object _gate = new();
    private readonly ITextDocument _doc;
    private readonly CsvRecordRowSource _rows;
    private readonly string _name;
    private long _top;
    private int _left, _height, _width;
    private bool _follow, _disposed;
    private string? _notice;
    private long _pendingOffset = -1;        // the source offset whose record goes on top once indexed
    private Dictionary<long, string[]> _cells = [];   // record → display cells (the rows on screen)
    private long _cellsVersion;              // the index version they were read in
    private HashSet<long> _open = [];        // cached records read before their end was known: they may grow
    private readonly HashSet<long> _stale = []; // cached records to read again (still shown until then)
    private bool _reading;                   // a read of missing cells runs
    private string[]? _header;               // display names of record 0 (with a header), once read
    private int[] _widths = [];
    private bool _widthsFixed;
    private long _drawVersion;               // changes whenever something drawn changes

    // Search (all under _gate).
    private SearchQuery? _query;
    private bool _lastBackward;
    private CsvCellHit? _match;
    private CancellationTokenSource? _findCts;

    /// <param name="doc">The source document.</param>
    /// <param name="dialect">Its delimiter, quote and header choice.</param>
    /// <param name="height">Rows of the view, the header row included.</param>
    /// <param name="width">Columns of the view.</param>
    /// <param name="name">The name in the status line.</param>
    /// <param name="startOffset">A source byte offset: its record goes on top once the index has it.</param>
    /// <exception cref="ArgumentException">The dialect cannot be used with the document's encoding.</exception>
    public CsvColumnModel(ITextDocument doc, CsvDialect dialect, int height, int width, string name, long startOffset = 0)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        ArgumentNullException.ThrowIfNull(dialect);
        _name = name ?? "";
        HasHeader = dialect.HasHeader;
        Index = CsvRecordIndex.Start(doc, dialect);
        _rows = new CsvRecordRowSource(Index, dialect.HasHeader);
        _height = Math.Max(0, height - 1);
        _width = Math.Max(0, width);
        if (startOffset > 0) _pendingOffset = startOffset;
        Index.Changed += OnIndexChanged;
        Index.Rebuilt += OnIndexRebuilt;
        lock (_gate) ResolvePendingOffset();
    }

    public CsvRecordIndex Index { get; }

    /// <summary>Record 0 is the header (pinned); else the columns are named A, B, C…</summary>
    public bool HasHeader { get; }

    /// <summary>The top data row (0-based) as shown: the last page while following.</summary>
    public long TopRow { get { lock (_gate) return EffectiveTop(); } }

    /// <summary>The first column shown (0-based).</summary>
    public int LeftColumn { get { lock (_gate) return _left; } }

    /// <summary>Columns of the records: the header's or the most fields of a record, whichever is more (capped).</summary>
    public int ColumnCount
    {
        get
        {
            lock (_gate) return ColumnCountCore();
        }
    }

    /// <summary>The column widths are known (see <see cref="TryFixWidths"/>); until then the view draws nothing.</summary>
    public bool WidthsReady { get { lock (_gate) return _widthsFixed; } }

    /// <summary>Changes whenever what the view draws changes (rows read, place, widths, match).</summary>
    public long DrawVersion { get { lock (_gate) return _drawVersion; } }

    /// <summary>The current match; null when none.</summary>
    public CsvCellHit? CurrentMatch { get { lock (_gate) return _match; } }

    /// <summary>The current search and its direction (kept per view by the window).</summary>
    public (SearchQuery? Query, bool Backward) SearchState { get { lock (_gate) return (_query, _lastBackward); } }

    /// <summary>A message in the status line until the next command.</summary>
    public string? Notice
    {
        get { lock (_gate) return _notice; }
        set
        {
            lock (_gate) _notice = value;
            RaiseChanged();
        }
    }

    /// <summary>Tail mode: the last page stays shown while records are appended (and the document follows a
    /// rotation); off freezes the view where it is.</summary>
    public bool Follow
    {
        get { lock (_gate) return _follow; }
        set
        {
            lock (_gate)
            {
                if (_follow == value || _disposed) return;
                if (value) BeginCommand();
                else _top = EffectiveTop();
                SetFollowCore(value);
                _drawVersion++;
            }
            RaiseChanged();
        }
    }

    /// <summary>Under the gate: the view's follow and its document's.</summary>
    private void SetFollowCore(bool value)
    {
        _follow = value;
        if (_doc is LogDocument log) log.Follow = value;
    }

    /// <summary>Raised (any thread) when something shown may have changed.</summary>
    public event EventHandler? Changed;

    /// <summary>The view's size: <paramref name="height"/> rows, the header row included.</summary>
    public void Resize(int height, int width)
    {
        lock (_gate)
        {
            if (_height == Math.Max(0, height - 1) && _width == Math.Max(0, width)) return;
            _height = Math.Max(0, height - 1);
            _width = Math.Max(0, width);
            _drawVersion++;
        }
        RaiseChanged();
    }

    /// <summary>The width of <paramref name="column"/> in characters.</summary>
    public int WidthOf(int column)
    {
        lock (_gate) return WidthOfCore(column);
    }

    /// <summary>The header text of <paramref name="column"/>: the header record's cell (empty until read), or its
    /// letter without a header.</summary>
    public string ColumnName(int column)
    {
        lock (_gate)
        {
            if (!HasHeader) return CsvColumns.Name(column);
            return _header is { } names && column < names.Length ? names[column] : "";
        }
    }

    /// <summary>The data rows on screen; rows not read yet have no cells (their read starts here). Never blocks.</summary>
    public IReadOnlyList<ColumnRow> VisibleRows()
    {
        var result = new List<ColumnRow>();
        List<long>? missing = null;
        bool header;
        long version;
        lock (_gate)
        {
            if (_disposed) return result;
            long count = RowCountCore(), top = EffectiveTop();
            for (long row = top; row < count && row < top + _height; row++)
            {
                long record = _rows.DocumentLine(row);
                if (record < 0) break;
                _cells.TryGetValue(record, out var cells);
                if (cells is null || _stale.Contains(record)) (missing ??= []).Add(record);
                result.Add(new ColumnRow(row, record, cells));
            }
            header = HasHeader && _header is null && HeaderIndexed();
            if ((missing is null && !header) || _reading) return result;   // a running read ends with a redraw
            _reading = true;
            version = Index.Version;
        }
        _ = Task.Run(() => Read(missing ?? [], header, version));
        return result;
    }

    // ---- navigation ----

    public void ScrollRows(long delta) => Move(top => top + delta);

    public void ScrollPages(double pages) => Move(top => top + (long)Math.Round(pages * Math.Max(1, _height)));

    public void GoToStart() => Move(_ => 0);

    public void GoToEnd() => Move(_ => long.MaxValue);

    /// <summary><c>:N</c>: 1-based data row <paramref name="oneBased"/> on top (or as near as the last page allows; a
    /// row not indexed yet is reached as the index grows).</summary>
    public void GoToRow(long oneBased) => Move(_ => Math.Max(0, oneBased - 1), clamp: false);

    /// <summary><c>Left</c> / <c>Right</c>: by whole columns, within the columns.</summary>
    public void ScrollColumns(int delta)
    {
        lock (_gate)
        {
            BeginCommand();
            _left = Math.Clamp(_left + delta, 0, Math.Max(0, ColumnCountCore() - 1));
            _drawVersion++;
        }
        RaiseChanged();
    }

    private void Move(Func<long, long> to, bool clamp = true)
    {
        lock (_gate)
        {
            BeginCommand();
            long top = to(EffectiveTop());
            _top = clamp ? Math.Clamp(top, 0, MaxTop()) : top;
            _drawVersion++;
        }
        RaiseChanged();
    }

    /// <summary>Under _gate: a command clears the notice and the awaited start place.</summary>
    private void BeginCommand()
    {
        _notice = null;
        _pendingOffset = -1;
    }

    /// <summary>The top record, for the way back to the text; -1 without rows or while the start place is still
    /// awaited (the caller keeps its own line).</summary>
    public long TopRecord()
    {
        lock (_gate)
        {
            long count = RowCountCore();
            if (_pendingOffset >= 0) return -1;
            return count == 0 ? -1 : _rows.DocumentLine(EffectiveTop());
        }
    }

    // ---- search ----

    /// <summary><c>/</c> or <c>?</c>: <paramref name="text"/> becomes the current search (empty: the current one) and
    /// the next matching cell goes on top, its column shown.</summary>
    public async Task SearchAsync(string text, bool backward, SearchOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            if (text.Length > 0)
            {
                var query = options.ToQuery(text);
                if (query != _query) _match = null;
                _query = query;
            }
            _lastBackward = backward;
        }
        await FindAsync(backward, ct).ConfigureAwait(false);
    }

    /// <summary><c>n</c> (the direction of the last search) or <c>N</c> (<paramref name="reverse"/>: the other one).</summary>
    public async Task NextMatchAsync(bool reverse, CancellationToken ct)
    {
        bool backward;
        lock (_gate) backward = _lastBackward != reverse;
        await FindAsync(backward, ct).ConfigureAwait(false);
    }

    /// <summary>Takes the search of an earlier column view of the same source (no match selected).</summary>
    public void RestoreSearch(SearchQuery? query, bool backward)
    {
        lock (_gate)
        {
            _query = query;
            _lastBackward = backward;
        }
    }

    /// <summary>Ctrl+C: stops a running search.</summary>
    public void CancelSearch()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _findCts;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task FindAsync(bool backward, CancellationToken ct)
    {
        SearchQuery query;
        long fromRecord;
        int fromColumn, fromChar;
        CancellationTokenSource cts;
        CancellationTokenSource? old;
        lock (_gate)
        {
            BeginCommand();
            if (_query is not { } q)
            {
                _notice = ViewerModel.NoSearchNotice;
                _drawVersion++;
                RaiseChanged();
                return;
            }
            query = q;
            old = _findCts;
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _findCts = cts;
            long count = RowCountCore(), top = EffectiveTop();
            if (_match is { } m && OnScreen(m.Record))
                (fromRecord, fromColumn, fromChar) = (m.Record, m.Column, backward ? m.Start : m.Start + 1);
            else if (count == 0)
                (fromRecord, fromColumn, fromChar) = (backward ? long.MaxValue : 0, 0, 0);
            else
                (fromRecord, fromColumn, fromChar) = (_rows.DocumentLine(top), 0, 0);
        }
        old?.Cancel();
        RaiseChanged();

        CsvCellHit? hit = null;
        bool wrapped = false;
        string? problem = null;
        try
        {
            var search = new CsvCellSearch(_doc, Index, query, null, HasHeader);
            hit = await search.FindNextAsync(fromRecord, fromColumn, fromChar, backward, cts.Token).ConfigureAwait(false);
            if (hit is null)
            {
                wrapped = true;
                hit = await search.FindNextAsync(backward ? long.MaxValue : 0, 0, 0, backward, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            problem = ViewerModel.SearchCancelledNotice;
        }
        catch (InvalidSearchPatternException e)
        {
            problem = e.Message;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or ArgumentOutOfRangeException)
        {
            problem = "Search failed: " + e.Message;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_findCts, cts)) return;   // superseded by a newer search
            _findCts = null;
            if (_disposed) return;
            if (problem is not null) _notice = problem;
            else if (hit is not { } h || _rows.RowOfLine(h.Record) is var row && row < 0)
                _notice = ViewerModel.NotFoundNotice;
            else
            {
                _match = h;
                if (_follow) SetFollowCore(false);   // the document stops following too
                _top = Math.Clamp(row, 0, MaxTop());
                RevealColumn(h.Column);
                _notice = wrapped ? (backward ? ViewerModel.WrappedTopNotice : ViewerModel.WrappedBottomNotice) : null;
            }
            _drawVersion++;
        }
        cts.Dispose();
        RaiseChanged();
    }

    /// <summary>Under _gate: <paramref name="record"/> is on screen.</summary>
    private bool OnScreen(long record)
    {
        long row = _rows.RowOfLine(record), top = EffectiveTop();
        return row >= top && row < top + Math.Max(1, _height);
    }

    /// <summary>Under _gate: scrolls by whole columns so that <paramref name="column"/> shows whole (as far left as
    /// the screen allows when it does not show yet; the first column shown when it is wider than the screen).</summary>
    private void RevealColumn(int column)
    {
        column = Math.Min(column, MaxColumns - 1);
        if (column >= _left && SpanWidth(_left, column) <= _width) return;
        if (column < _left)
        {
            _left = column;
            return;
        }
        int left = column, used = WidthOfCore(column);
        while (left > 0 && used + 1 + WidthOfCore(left - 1) <= _width) used += 1 + WidthOfCore(--left);
        _left = left;
    }

    /// <summary>Under _gate: columns taken by columns <paramref name="from"/> to <paramref name="to"/> and the
    /// separators between them.</summary>
    private int SpanWidth(int from, int to)
    {
        int width = 0;
        for (int c = from; c <= to; c++) width += WidthOfCore(c) + (c > from ? 1 : 0);
        return width;
    }

    // ---- status ----

    /// <summary><c>row N / M</c> (N the top data row), <c>Indexing 42%</c> while the index is built, FOLLOW and the
    /// notice.</summary>
    public string StatusText
    {
        get
        {
            var (name, segments) = StatusParts();
            return StatusLayout.Join(name, segments);
        }
    }

    /// <summary>The status line for <paramref name="width"/> columns and its steady part (see
    /// <see cref="ViewerModel.StatusLineFor"/>).</summary>
    public (string Text, string Steady) StatusLineFor(int width)
    {
        var (name, segments) = StatusParts();
        return (StatusLayout.Fit(name, segments, width), StatusLayout.Steady(segments));
    }

    public string StatusTextFor(int width) => StatusLineFor(width).Text;

    private (string Name, List<StatusSegment> Segments) StatusParts()
    {
        var c = CultureInfo.InvariantCulture;
        var segments = new List<StatusSegment>(4);
        lock (_gate)
        {
            long count = RowCountCore();
            long row = count == 0 ? 0 : EffectiveTop() + 1;
            segments.Add(new(string.Create(c, $"row {row:N0} / {count:N0}"), 8, true));
            if (!Index.IsComplete)
            {
                long length = _doc.ByteLength;
                int percent = length <= 0 ? 0 : (int)Math.Clamp(Index.IndexedBytes * 100.0 / length, 0, 99);
                segments.Add(new(string.Create(c, $"Indexing {percent}%"), 5, true));
            }
            if (_findCts is not null) segments.Add(new("Searching…", 4));
            if (_follow) segments.Add(new("FOLLOW", 1));
            if (_notice is not null) segments.Add(new(_notice, 0));
        }
        return (_name, segments);
    }

    // ---- reading ----

    /// <summary>Thread pool: reads <paramref name="records"/> (and the header) for display; fixes the widths once the
    /// first screen was read whole.</summary>
    private void Read(List<long> records, bool header, long version)
    {
        bool changed = false;
        try
        {
            var read = new Dictionary<long, string[]>(records.Count);
            var open = new List<long>();
            string[]? names = header ? Cells(0) : null;
            foreach (long record in records)
            {
                // Closed before it is read: its bytes are final (within this index version).
                if (record >= Index.ClosedRecordCount) open.Add(record);
                read[record] = Cells(record);
            }
            lock (_gate)
            {
                if (_disposed) return;
                if (version == Index.Version)
                {
                    if (_cellsVersion != version)
                    {
                        _cells = [];
                        _open = [];
                        _stale.Clear();
                    }
                    _cellsVersion = version;
                    foreach (var (record, cells) in read)
                    {
                        _cells[record] = cells;
                        _stale.Remove(record);
                    }
                    _open.UnionWith(open);
                    if (names is not null) _header = names;
                    Prune();
                    TryFixWidths();
                }
                _drawVersion++;
                changed = true;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or ArgumentOutOfRangeException or UnauthorizedAccessException)
        {
            // Rebuilt, closed or unreadable meanwhile: the next change of the index or of the place reads again.
            Trace.WriteLine($"CsvColumnModel: read failed: {e.Message}");
        }
        catch (Exception e)
        {
            Trace.WriteLine($"CsvColumnModel: read failed: {e}");
        }
        finally
        {
            lock (_gate) _reading = false;   // whatever happened: the next redraw may read again
        }
        if (changed) RaiseChanged();   // the redraw asks for what is still missing
    }

    private string[] Cells(long record) =>
        CsvRecordReader.Read(_doc, Index, record, MaxCellChars, maxCells: MaxColumns).Cells
            .Select(c => CsvColumns.Display(c.Text)).ToArray();

    /// <summary>Under _gate: keeps the cells of the rows on screen only.</summary>
    private void Prune()
    {
        long top = EffectiveTop();
        long first = _rows.DocumentLine(top), last = _rows.DocumentLine(Math.Min(RowCountCore() - 1, top + _height - 1));
        if (first < 0 || last < 0 || _cells.Count <= Math.Max(1, _height)) return;
        foreach (long record in _cells.Keys.ToList())
            if (record < first || record > last)
            {
                _cells.Remove(record);
                _open.Remove(record);
                _stale.Remove(record);
            }
    }

    /// <summary>Under _gate: fixes the widths from the header and the first screen once that screen is known and read
    /// whole: the start place is resolved, the header is read, and the screen is full (or the index complete, for a
    /// shorter file). The same file therefore always gets the same layout, whatever the timing of the reads; until
    /// then nothing is drawn (<see cref="WidthsReady"/>). True when they were fixed now.</summary>
    private bool TryFixWidths()
    {
        if (_widthsFixed || _height <= 0 || _pendingOffset >= 0) return false;
        if (HasHeader && _header is null && Index.RecordCount > 0) return false;
        long count = RowCountCore(), top = EffectiveTop();
        long shown = Math.Clamp(count - top, 0, _height);
        if (shown < _height && !Index.IsComplete) return false;   // the first screen is not there yet
        var sample = new List<CsvRecord>();
        if (HasHeader && _header is { } names) sample.Add(ToRecord(names));
        for (long row = top; row < top + shown; row++)
        {
            if (!_cells.TryGetValue(_rows.DocumentLine(row), out var cells)) return false;   // not read yet
            sample.Add(ToRecord(cells));
        }
        var widths = CsvColumns.EstimateWidths(sample);
        for (int i = 0; i < widths.Length; i++) widths[i] = Math.Min(widths[i], MaxColumnWidth);
        _widths = widths;
        _widthsFixed = true;
        return true;
    }

    private static CsvRecord ToRecord(string[] cells) =>
        new(0, cells.Select(c => new CsvCell(c, false, false)).ToArray(), false, false);

    private bool HeaderIndexed()
    {
        long count = Index.RecordCount;
        return count >= 2 || (count == 1 && Index.IsComplete);
    }

    // ---- index events ----

    private void OnIndexChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var before = Shown();
            // A record read before its end was known may have grown: read it again, showing it as it was until then.
            _stale.UnionWith(_open);
            _open.Clear();
            bool placed = ResolvePendingOffset();
            bool fixedNow = TryFixWidths();   // e.g. a short file whose index completed after its rows were read
            if (placed || fixedNow || Shown() != before) _drawVersion++;   // else only the status changed
        }
        RaiseChanged();
    }

    private void OnIndexRebuilt(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _cells = [];
            _open = [];
            _stale.Clear();
            _header = null;
            _match = null;
            _drawVersion++;
        }
        RaiseChanged();
    }

    /// <summary>Under _gate: once the index has the start offset, its record goes on top (true then).</summary>
    private bool ResolvePendingOffset()
    {
        if (_pendingOffset < 0) return false;
        if (Index.IndexedBytes <= _pendingOffset && !Index.IsComplete) return false;
        long record = Index.RecordAtOffset(_pendingOffset);
        if (record < 0) record = Index.RecordCount - 1;
        _top = Math.Max(0, _rows.RowOfLine(record));
        _pendingOffset = -1;
        return true;
    }

    /// <summary>Under _gate: what an index change can alter on screen: the top, the rows shown, the columns.</summary>
    private (long Top, long Rows, int Columns) Shown()
    {
        long top = EffectiveTop();
        return (top, Math.Clamp(RowCountCore() - top, 0, _height), ColumnCountCore());
    }

    // ---- helpers (under _gate) ----

    private int ColumnCountCore() =>
        Math.Min(MaxColumns, Math.Max(Math.Max(_widths.Length, _header?.Length ?? 0), Index.MaxFieldCount));

    private int WidthOfCore(int column) => column < _widths.Length ? _widths[column] : CsvColumns.MinWidth;

    /// <summary>Under _gate: data rows shown. While following, a last record whose end is not known yet (no line
    /// break after it outside quotes) is held back until it is complete; otherwise every indexed record shows (as in
    /// the Studio's grid: a static file's last line without a line break is a record).</summary>
    private long RowCountCore()
    {
        long count = _rows.RowCount;
        return _follow ? Math.Min(count, Math.Max(0, Index.ClosedRecordCount - (HasHeader ? 1 : 0))) : count;
    }

    private long MaxTop() => Math.Max(0, RowCountCore() - Math.Max(1, _height));

    private long EffectiveTop() => _follow ? MaxTop() : Math.Clamp(_top, 0, MaxTop());

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Stops the index (may wait for its run to stop: call off the UI thread).</summary>
    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _findCts;
            _findCts = null;
            if (_follow && _doc is LogDocument log) log.Follow = false;
        }
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        Index.Changed -= OnIndexChanged;
        Index.Rebuilt -= OnIndexRebuilt;
        _rows.Dispose();
        Index.Dispose();
    }
}
