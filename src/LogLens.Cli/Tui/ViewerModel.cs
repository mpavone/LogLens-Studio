using System.Diagnostics;
using System.Globalization;
using LogLens.Core.Documents;
using LogLens.Core.Folding;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.IO;
using LogLens.Core.Viewing;

namespace LogLens.Cli.Tui;

/// <summary>
/// UI-free state of the terminal viewer: position, scrolling, go to line, end mode, follow and the status text.
/// Terminal.Gui views only draw <see cref="VisibleRows"/> / <see cref="StatusText"/> and map keys to the commands.
/// <para><b>Rows.</b> In row mode the rows come from the visible <see cref="IRowSource"/> (the whole document, or the
/// filter's matching lines: see ViewerModel.Search.cs) through a <see cref="VisibleLineCache"/>, so
/// <see cref="VisibleRows"/> never does I/O: a row not loaded yet comes back with empty text and arrives with a later
/// <see cref="Changed"/>.</para>
/// <para><b>End mode.</b> <see cref="GoToEnd"/> (and turning <see cref="Follow"/> on) while the index is incomplete
/// shows the last page at once, found from byte offsets (<see cref="ByteLineReader"/>,
/// <see cref="ITextDocument.ReadLineAt"/>) on the thread pool; scrolling there walks neighbouring lines from bytes.
/// Once the index covers the whole page (top and bottom rows) the model switches to row mode with the same top line,
/// handing the page's texts over so nothing blinks while the line cache loads. End mode shows unfiltered bytes, so it
/// is used only with the document rows; with a filter the end is the last filtered row.</para>
/// <para><b>Follow.</b> Sets <see cref="LogDocument.Follow"/>; while the view is at the end it stays at the end as
/// the file grows (row mode: the top is computed from the row count on every read; end mode: the page is reloaded
/// on <see cref="DocumentChangeKind.Appended"/>). Scrolling up detaches; scrolling back to the end sticks again.</para>
/// <para><b>Threading.</b> Commands and reads may be called from any thread (normally the UI thread); all state is
/// guarded by one lock and no I/O runs under it or on the caller's thread except the binary check at construction.
/// <see cref="Changed"/> is raised on any thread (document, line cache and end-page workers, or the caller of a
/// command), never under the lock; handlers marshal to their own thread and coalesce.</para>
/// <para>The model does not own the document: dispose the document after the model.</para>
/// </summary>
internal sealed partial class ViewerModel : IDisposable
{
    public const string BinaryNotice = "Binary file";
    public const string ReloadedNotice = "File was truncated or replaced — reloaded";
    public const string RotatedNotice = "File rotated — now showing the new file";

    /// <summary>Start of the notice when the end of the file could not be read (followed by the error).</summary>
    public const string ReadFailedNotice = "Read failed: ";

    /// <summary><c>P</c> (and <c>-P</c>, <c>J</c>) with <c>formattedView.enabled</c> false.</summary>
    public const string FormattedOffNotice = "Formatted view is off (settings: formattedView.enabled)";

    /// <summary><c>P</c> (and <c>-P</c>) on a file whose format is plain text.</summary>
    public const string NoFormatNotice = "No format detected";

    /// <summary><c>E</c> on a JSON, JSON Lines or XML format error: its (formatted) line, 1-based.</summary>
    public const string FormatErrorAtFormat = "Format error at line {0:N0}";

    /// <summary><c>E</c> without format errors.</summary>
    public const string NoFormatErrorsNotice = "No format errors";

    /// <summary>The formatting status of a JSON / XML formatted view whose source changed since (<c>r</c> rebuilds).</summary>
    public const string SourceChangedNotice = "Source changed — reformat";

    /// <summary>A page of end mode: rows read from bytes at <paramref name="Offsets"/> (line starts) of one document
    /// generation; <paramref name="EndOffset"/> is where the page ends; <paramref name="AtEnd"/> when it shows the
    /// last line of the file.</summary>
    private sealed record EndPage(long Generation, long[] Offsets, ViewerRow[] Rows, long EndOffset, bool AtEnd);

    /// <summary>End-page work waiting for the worker: from the end of the file or from the current page, then
    /// moved by <paramref name="Delta"/> lines.</summary>
    private sealed record EndRequest(bool ToEnd, long Delta);

    private readonly LogDocument _doc;
    private readonly DocumentRowSource _docRows;
    private readonly Lock _gate = new();

    private IRowSource _rows;
    private VisibleLineCache _cache;
    private int _height, _width, _left;
    private long _top;          // row mode: top row (clamped on read)
    private bool _atEnd;        // row mode: the last command left the view on the last page
    private bool _follow, _lineNumbers, _disposed, _waitingGoTo;
    private string? _notice;
    private string? _formattingStatus;
    private ISyntaxColorizer? _colorizer;
    private IReadOnlySet<long>? _errorLines;
    private long _navStamp;    // incremented by every command: a waiting go-to that was superseded does not move
    private TaskCompletionSource _docSignal = NewSignal();

    private bool _endMode, _endRunning;
    private long _endEpoch;     // incremented when end mode is entered or left: older end pages are dropped
    private EndPage? _endPage;
    private EndRequest? _endPending;
    private (long Version, Dictionary<long, ViewerRow> Rows)? _carry; // end page handed over to row mode

    /// <param name="height">Rows of the log area (the status line excluded).</param>
    /// <param name="width">Columns of the log area.</param>
    public ViewerModel(LogDocument doc, int height, int width)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        if (BinaryCheck.LooksBinary(doc)) _notice = BinaryNotice;   // before subscribing: a read failure leaks nothing
        _height = Math.Max(0, height);
        _width = Math.Max(0, width);
        _docRows = new DocumentRowSource(doc);
        _rows = _docRows;
        _cache = NewCache(_rows);
        _rows.Changed += OnBackgroundChange;
        _doc.Changed += OnDocumentChanged;
        lock (_gate) Prefetch();
    }

    /// <summary>Test seam: runs on the end-page worker before each read (a test makes the read fail).</summary>
    internal Action? BeforeEndPageRead { get; init; }

    /// <summary>JSON Lines formatted view: the records of the copy (gutter labels, <c>record N / M</c>, go to source
    /// line, record filter, find all per record); null in every other view.</summary>
    internal RecordMap? Records { get; init; }

    /// <summary>The gutter text of document line <paramref name="line"/>: its number, or with <see cref="Records"/> the
    /// source line number on a record's first line and <c>│</c> on a continuation.</summary>
    internal string GutterLabel(long line) =>
        Records is { } records ? records.Label(line) ?? "│" : (line + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Digits of the widest gutter text among <paramref name="rows"/> (the last record's label with records).</summary>
    internal int GutterDigits(IReadOnlyList<ViewerRow> rows)
    {
        if (Records is { } records) return records.LastLabel?.Length ?? 1;
        long max = rows.Count == 0 ? 0 : rows.Max(r => r.Line + 1);
        return max.ToString(CultureInfo.InvariantCulture).Length;
    }

    /// <summary>The label of a find-all entry: the line number, or with <see cref="Records"/> its record's source line.</summary>
    internal string ListLabel(long line) =>
        (Records is { } records ? Math.Max(0, records.SourceLineOf(line)) + 1 : line + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>The viewed document (the find-all list reads its previews from it).</summary>
    internal LogDocument Document => _doc;

    /// <summary>Raised on any thread when rows, position or status may have changed.</summary>
    public event EventHandler? Changed;

    public int Height { get { lock (_gate) return _height; } }

    public int Width { get { lock (_gate) return _width; } }

    /// <summary>0-based document line of the top row; -1 in end mode (or when there are no rows).</summary>
    public long TopLine
    {
        get { lock (_gate) return _endMode ? -1 : _rows.DocumentLine(EffectiveTop()); }
    }

    public bool IsEndMode { get { lock (_gate) return _endMode; } }

    /// <summary>First text column shown (horizontal scroll); never negative.</summary>
    public int LeftColumn { get { lock (_gate) return _left; } }

    public bool ShowLineNumbers
    {
        get { lock (_gate) return _lineNumbers; }
        set
        {
            lock (_gate) _lineNumbers = value;
            RaiseChanged();
        }
    }

    /// <summary>A message shown in the status line until the next command (e.g. <see cref="BinaryNotice"/>).</summary>
    public string? Notice
    {
        get { lock (_gate) return _notice; }
        set
        {
            lock (_gate) _notice = value;
            RaiseChanged();
        }
    }

    /// <summary>The name in the status line; by default the document's file name (a formatted view shows its
    /// source's).</summary>
    internal string? DisplayName { get; init; }

    /// <summary>The syntax colouring of the rows (the formatted view's); null: uncoloured. The window gives it to the
    /// <see cref="LogView"/> when it shows this model.</summary>
    internal ISyntaxColorizer? Colorizer
    {
        get { lock (_gate) return _colorizer; }
        set
        {
            lock (_gate) _colorizer = value;
            RaiseChanged();
        }
    }

    /// <summary>Document lines (0-based) with a format error: a red <c>!</c> in the line-number column, or the row
    /// reversed when line numbers are off. Null outside the formatted view. Replaced whole, never changed in place.</summary>
    internal IReadOnlySet<long>? ErrorLines
    {
        get { lock (_gate) return _errorLines; }
        set
        {
            lock (_gate) _errorLines = value;
            RaiseChanged();
        }
    }

    /// <summary>The formatting state in the status line (<c>Formatting 42%</c>, <c>Format errors (3)</c>,
    /// <see cref="SourceChangedNotice"/>, <c>Checking YAML 42%</c>…); null: none. Stays until replaced.</summary>
    internal string? FormattingStatus
    {
        get { lock (_gate) return _formattingStatus; }
        set
        {
            lock (_gate)
            {
                if (_formattingStatus == value) return;
                _formattingStatus = value;
            }
            RaiseChanged();
        }
    }

    /// <summary>The source of a JSON Lines formatted view, whose <see cref="LogDocument.Follow"/> mirrors
    /// <see cref="Follow"/>: a rotation of the source is followed (with the new file formatted into a new copy)
    /// instead of counting as deletion.</summary>
    public LogDocument? FollowsWith { get; init; }

    /// <summary>Tail mode: on sets <see cref="LogDocument.Follow"/> and goes to the end; the view then sticks to the
    /// end while it is there. Off freezes the view where it is.</summary>
    public bool Follow
    {
        get { lock (_gate) return _follow; }
        set
        {
            lock (_gate)
            {
                if (_follow == value || _disposed) return;
                if (!value && !_endMode) _top = EffectiveTop();
                _follow = value;
                _doc.Follow = value;
                if (FollowsWith is { } source) source.Follow = value;
                if (value)
                {
                    BeginCommand();
                    GoToEndCore();
                }
            }
            RaiseChanged();
        }
    }

    public void Resize(int height, int width)
    {
        lock (_gate)
        {
            _height = Math.Max(0, height);
            _width = Math.Max(0, width);
            if (_endMode) RequestEndPage(toEnd: _endPage?.AtEnd ?? true, 0);
            else Prefetch();
        }
        RaiseChanged();
    }

    /// <summary>The rows on screen (at most the height); never blocks.</summary>
    public IReadOnlyList<ViewerRow> VisibleRows()
    {
        lock (_gate)
        {
            if (_height == 0 || _disposed) return [];
            if (_endMode)
                return _endPage is { } page ? page.Rows.Take(_height).ToArray() : [];

            long top = EffectiveTop(), count = _rows.RowCount;
            int n = (int)Math.Clamp(count - top, 0, _height);
            var carry = _carry is { } c && c.Version == _rows.Version ? c.Rows : null;
            var rows = new ViewerRow[n];
            for (int i = 0; i < n; i++)
            {
                long row = top + i;
                if (_cache.TryGet(row, out var line))
                {
                    rows[i] = new ViewerRow(line.DocumentLine, line.Text, line.Truncated);
                    continue;
                }
                long docLine = _rows.DocumentLine(row);
                rows[i] = carry is not null && carry.TryGetValue(docLine, out var kept) ? kept : new ViewerRow(docLine, "", false);
            }
            return rows;
        }
    }

    public void ScrollLines(int delta)
    {
        lock (_gate)
        {
            BeginCommand();
            if (_endMode) RequestEndPage(toEnd: false, delta);
            else SetTop(EffectiveTop() + delta);
        }
        RaiseChanged();
    }

    /// <summary>Scrolls by <paramref name="pages"/> screens (1, -1, 0.5, -0.5); at least one line.</summary>
    public void ScrollPages(double pages)
    {
        double lines = Math.Round(pages * PageRows, MidpointRounding.AwayFromZero);
        if (lines == 0 && pages != 0) lines = Math.Sign(pages);
        ScrollLines((int)Math.Clamp(lines, int.MinValue, int.MaxValue));
    }

    /// <summary>Horizontal scroll by <paramref name="delta"/> columns (the view passes half-width steps).</summary>
    public void ScrollColumns(int delta)
    {
        lock (_gate) _left = (int)Math.Clamp((long)_left + delta, 0, int.MaxValue);
        RaiseChanged();
    }

    public void GoToStart()
    {
        lock (_gate)
        {
            BeginCommand();
            LeaveEndMode();
            SetTop(0);
        }
        RaiseChanged();
    }

    /// <summary>Index complete: last page in row mode. Otherwise end mode: the last page read from bytes at once.</summary>
    public void GoToEnd()
    {
        lock (_gate)
        {
            BeginCommand();
            GoToEndCore();
        }
        RaiseChanged();
    }

    /// <summary>Puts 1-based line <paramref name="oneBased"/> on top (clamped to the file: beyond the end shows the
    /// last page). A line beyond the index is gone to once indexed; meanwhile the status says "Waiting for
    /// indexing… NN%". Cancelling <paramref name="ct"/> stops the wait (the task is cancelled, the view stays);
    /// another command supersedes it (the task completes without moving).</summary>
    public async Task GoToLineAsync(long oneBased, CancellationToken ct)
    {
        long line = Math.Max(0, oneBased - 1);
        if (Records is { } records)
        {
            await GoToRecordAsync(records, line, ct).ConfigureAwait(false);
            return;
        }
        await GoToDocumentLineAsync(line, ct).ConfigureAwait(false);
    }

    /// <summary>Like <see cref="GoToLineAsync"/> for 0-based document line <paramref name="line"/> itself (with
    /// <see cref="Records"/>, a line of the copy, not a source line).</summary>
    public async Task GoToDocumentLineAsync(long line, CancellationToken ct)
    {
        long stamp;
        bool done = false;
        lock (_gate)
        {
            BeginCommand();
            stamp = _navStamp;
            if (!IndexReaches(line)) _waitingGoTo = true;
            else if (!NeedsReveal(Target(line)))
            {
                GoToLineCore(line);
                done = true;
            }
        }
        RaiseChanged();
        if (done) return;

        try
        {
            while (true)
            {
                Task signal;
                lock (_gate)
                {
                    if (stamp != _navStamp || _disposed) return;
                    if (IndexReaches(line)) break;
                    signal = _docSignal.Task;
                }
                await signal.WaitAsync(ct).ConfigureAwait(false);
            }
            // Folded: the collapsed nodes that hide the line are expanded first.
            if (!await RevealLineAsync(Target(line), () => stamp == _navStamp, ct).ConfigureAwait(false)) return;
            lock (_gate)
            {
                if (stamp != _navStamp || _disposed) return;
                GoToLineCore(line);
            }
            RaiseChanged();
        }
        finally
        {
            bool cleared = false;
            lock (_gate)
            {
                if (stamp == _navStamp && _waitingGoTo)
                {
                    _waitingGoTo = false;
                    cleared = true;
                }
            }
            if (cleared) RaiseChanged();
        }
    }

    /// <summary>Notice-like status while a go-to waits for the formatter to reach its source line.</summary>
    public const string WaitingForFormattingNotice = "Waiting for formatting… (Ctrl+C to cancel)";

    /// <summary>JSON Lines: formatting has ended (or its first pass: only appended lines can still come), so a source
    /// line not among the records will not become one. Set with <see cref="Records"/>.</summary>
    internal Func<bool>? FormattingEnded { get; init; }

    private bool _waitingFormat;

    /// <summary>JSON Lines: the first formatted line of source line <paramref name="line"/>. Found: true. Known not to
    /// be a record (blank, between records): false with <paramref name="notARecord"/>. Not formatted yet: false.
    /// After formatting ended, a line past the last record goes to the last record.</summary>
    private bool TryRecordLine(RecordMap records, long line, out long first, out bool notARecord)
    {
        notARecord = false;
        first = records.FirstLineOfSourceLine(line);
        if (first >= 0) return true;
        long count = records.Count;
        long last = count > 0 ? records.RangeOf(count - 1).First : -1;
        if (count > 0 && line < records.SourceLineOf(last))
        {
            notARecord = true;   // records come in source order
            return false;
        }
        if (FormattingEnded?.Invoke() ?? true)
        {
            if (count > 0 && records.SourceLineOf(last) is >= 0 && line > records.SourceLineOf(last))
            {
                first = last;
                return true;
            }
            notARecord = true;
        }
        return false;
    }

    /// <summary>JSON Lines go-to: waits (status "Waiting for formatting…") until the formatter reaches the source line,
    /// then goes to its first formatted line. Another command or <paramref name="ct"/> ends the wait.</summary>
    private async Task GoToRecordAsync(RecordMap records, long sourceLine, CancellationToken ct)
    {
        long stamp;
        lock (_gate)
        {
            BeginCommand();
            stamp = _navStamp;
        }
        bool waiting = false;
        try
        {
            while (true)
            {
                if (TryRecordLine(records, sourceLine, out long first, out bool notARecord))
                {
                    lock (_gate)
                    {
                        if (stamp != _navStamp || _disposed) return;
                        _waitingFormat = false;
                    }
                    await GoToDocumentLineAsync(first, ct).ConfigureAwait(false);
                    return;
                }
                Task signal;
                lock (_gate)
                {
                    if (stamp != _navStamp || _disposed) return;
                    if (notARecord)
                    {
                        _waitingFormat = false;
                        _notice = string.Create(CultureInfo.InvariantCulture, $"Line {sourceLine + 1:N0} is not a record");
                        break;
                    }
                    if (!waiting)
                    {
                        waiting = _waitingFormat = true;
                    }
                    signal = _docSignal.Task;
                }
                if (waiting) RaiseChanged();
                try
                {
                    await signal.WaitAsync(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Poll: the formatter's progress does not signal the document until the copy is read.
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (stamp == _navStamp) _waitingFormat = false;
            }
            RaiseChanged();
        }
    }

    /// <summary>File name, position (<c>line N / M (P%)</c>, or <c>line ? / ?  (P%)</c> by bytes in end mode),
    /// filter, search, indexing progress or go-to wait, FOLLOW, read mode, deleted state and the notice — all of
    /// them, whatever the width (see <see cref="StatusTextFor"/>).</summary>
    public string StatusText
    {
        get
        {
            var (name, segments) = StatusParts();
            return StatusLayout.Join(name, segments);
        }
    }

    /// <summary>The status line for a screen <paramref name="width"/> columns wide: what does not fit goes by
    /// priority — the notice and the modes (FOLLOW, filter, indexing…) stay, then the position, and the file name is
    /// shortened first (<see cref="StatusLayout"/>).</summary>
    public string StatusTextFor(int width)
    {
        var (name, segments) = StatusParts();
        return StatusLayout.Fit(name, segments, width);
    }

    /// <summary><see cref="StatusTextFor"/> and its steady part (<see cref="StatusLayout.Steady"/>): the window
    /// redraws a change in progress parts only (indexing %, line count) at a limited rate.</summary>
    internal (string Text, string Steady) StatusLineFor(int width)
    {
        var (name, segments) = StatusParts();
        return (StatusLayout.Fit(name, segments, width), StatusLayout.Steady(segments));
    }

    // Status priorities: lower is kept first when the line is narrow.
    private const int NoticePriority = 0, FollowPriority = 1, FilterPriority = 2, FormattingPriority = 3,
        SearchingPriority = 4, IndexingPriority = 5, ReadModePriority = 6, DeletedPriority = 7, PositionPriority = 8;

    private (string Name, List<StatusSegment> Segments) StatusParts()
    {
        var c = CultureInfo.InvariantCulture;
        var segments = new List<StatusSegment>(8);
        lock (_gate)
        {
            if (_endMode)
            {
                long end = _endPage?.EndOffset ?? _doc.ByteLength;
                segments.Add(new(string.Create(c, $"line ? / ?  ({Percent(end, _doc.ByteLength, 100)}%)"), PositionPriority, true));
            }
            else
            {
                long count = _rows.RowCount, top = EffectiveTop();
                long shown = Math.Clamp(count - top, 0, Math.Max(1, _height));
                long line = count == 0 ? 0 : _rows.DocumentLine(top) + 1;
                int percent = Percent(top + shown, count, 100);
                if (Records is { } records)
                {
                    long source = count == 0 ? -1 : records.SourceLineOf(line - 1);
                    segments.Add(new(string.Create(c, $"record {(source < 0 ? 0 : source + 1):N0} / {records.Count:N0}  ({percent}%)"),
                        PositionPriority, true));
                }
                else
                    segments.Add(new(string.Create(c, $"line {line:N0} / {_doc.LineCount:N0}  ({percent}%)"), PositionPriority, true));
            }
            AddSearchStatus(segments);
            int indexed = Percent(_doc.IndexedBytes, _doc.ByteLength, 99);
            if (_waitingGoTo) segments.Add(new(string.Create(c, $"Waiting for indexing… {indexed}%"), IndexingPriority, true));
            else if (!_doc.IsIndexComplete) segments.Add(new(string.Create(c, $"indexing {indexed}%"), IndexingPriority, true));
            if (_waitingFormat) segments.Add(new(WaitingForFormattingNotice, IndexingPriority, true));
            if (_follow) segments.Add(new("FOLLOW", FollowPriority));
            if (_doc.LockMode == LockMode.Detached) segments.Add(new("[Detached]", ReadModePriority));
            if (_doc.IsDeleted) segments.Add(new("file deleted", DeletedPriority));
            // Its numbers (percent, error count) change by themselves: a progress part.
            if (_formattingStatus is not null) segments.Add(new(_formattingStatus, FormattingPriority, true));
            if (_notice is not null) segments.Add(new(_notice, NoticePriority));
        }
        return (DisplayName ?? Path.GetFileName(_doc.Path), segments);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _endEpoch++;
            _endPending = null;
            _docSignal.TrySetResult();
        }
        DisposeSearches();
        Action? folding;
        lock (_gate) folding = DropFolding(keepDepths: false);
        folding?.Invoke();
        _doc.Changed -= OnDocumentChanged;
        _rows.Changed -= OnBackgroundChange;
        _cache.LinesArrived -= OnBackgroundChange;
        _cache.Dispose();
        _docRows.Dispose();
    }

    private int PageRows => Math.Max(1, Volatile.Read(ref _height));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static int Percent(long part, long whole, int whenEmpty) =>
        whole <= 0 ? whenEmpty : (int)Math.Clamp(part * 100.0 / whole, 0, 100);

    private VisibleLineCache NewCache(IRowSource rows)
    {
        var cache = new VisibleLineCache(_doc, rows);
        cache.LinesArrived += OnBackgroundChange;
        return cache;
    }

    // ---- row mode (all under _gate) ----

    private long MaxTop() => Math.Max(0, _rows.RowCount - PageRows);

    /// <summary>The top row as shown: the last page while following at the end, else the stored top clamped.</summary>
    private long EffectiveTop() => _follow && _atEnd ? MaxTop() : Math.Clamp(_top, 0, MaxTop());

    private void SetTop(long top)
    {
        long max = MaxTop();
        _top = Math.Clamp(top, 0, max);
        _atEnd = _top >= max;
        Prefetch();
    }

    /// <summary>Loads the screen plus up to a page above and below (limited by the cache's char budget, as the GUI).</summary>
    private void Prefetch()
    {
        if (_endMode || _disposed) return;
        int page = PageRows;
        int budgetRows = VisibleLineCache.DefaultMaxChars / VisibleLineCache.MaxDisplayBytes;
        int margin = Math.Clamp((budgetRows - page) / 2, 0, page);
        _cache.Prefetch(EffectiveTop() - margin, page + 2 * margin);
    }

    /// <summary>Every command: supersedes a waiting go-to and clears the one-shot notice.</summary>
    private void BeginCommand()
    {
        _navStamp++;
        _waitingGoTo = false;
        _waitingFormat = false;
        _notice = null;
    }

    private bool IndexReaches(long line) => line < _doc.LineCount || _doc.IsIndexComplete;

    /// <summary>The line a go-to <paramref name="line"/> shows: clamped to the document.</summary>
    private long Target(long line) => Math.Max(0, Math.Min(line, _doc.LineCount - 1));

    private void GoToLineCore(long line)
    {
        LeaveEndMode();
        long lines = _doc.LineCount;
        long row = lines == 0 ? 0 : _rows.RowOfLine(Math.Min(line, lines - 1));
        SetTop(row < 0 ? long.MaxValue : row);
    }

    private void GoToEndCore()
    {
        if (_doc.IsIndexComplete || _rows != _docRows)
        {
            LeaveEndMode();
            SetTop(long.MaxValue);
            return;
        }
        _endMode = true;
        _endEpoch++;
        _endPage = null;
        _carry = null;
        RequestEndPage(toEnd: true, 0);
    }

    private void LeaveEndMode()
    {
        if (!_endMode) return;
        _endMode = false;
        _endEpoch++;
        _endPage = null;
        _endPending = null;
    }

    // ---- end mode ----

    /// <summary>Queues end-page work (under _gate): a request from the end replaces what waits, a scroll adds to it.</summary>
    private void RequestEndPage(bool toEnd, long delta)
    {
        if (!_endMode || _disposed) return;
        _endPending = !toEnd && _endPending is { } waiting
            ? waiting with { Delta = waiting.Delta + delta }
            : new EndRequest(toEnd, delta);
        if (_endRunning) return;
        _endRunning = true;
        _ = Task.Run(EndPageLoop);
    }

    /// <summary>Pool thread: loads the requested end pages one after another, reading bytes outside the lock.</summary>
    private void EndPageLoop()
    {
        while (true)
        {
            EndRequest request;
            EndPage? current;
            int rows;
            long epoch;
            lock (_gate)
            {
                if (!_endMode || _disposed || _endPending is null)
                {
                    _endRunning = false;
                    return;
                }
                request = _endPending;
                _endPending = null;
                current = _endPage;
                rows = PageRows;
                epoch = _endEpoch;
            }

            EndPage? page = null;
            Exception? failure = null;
            long gen = 0;
            try
            {
                gen = _doc.Generation;
                BeforeEndPageRead?.Invoke();
                page = LoadEndPage(request, current?.Generation == gen ? current : null, rows, gen);
            }
            catch (Exception ex)
            {
                failure = ex;
                if (!_disposed) Trace.WriteLine($"ViewerModel: end page read failed: {ex}");
            }

            lock (_gate)
            {
                if (epoch != _endEpoch || !_endMode || _disposed) continue;
                if (page is null)
                {
                    if (failure is null) continue;
                    _notice = ReadFailedNotice + failure.Message;   // not a blank screen without a word
                }
                else if (_doc.Generation != gen)
                {
                    _endPending ??= new EndRequest(true, 0);   // the content was replaced: read the new end
                    continue;
                }
                else
                {
                    _endPage = page;
                    TrySwitchToRows();
                }
            }
            RaiseChanged();
        }
    }

    private EndPage LoadEndPage(EndRequest request, EndPage? current, int rows, long gen)
    {
        if (request.ToEnd || current is null || current.Offsets.Length == 0)
        {
            var last = LastPage(rows, gen);
            return request.Delta == 0 || last.Offsets.Length == 0
                ? last
                : PageOrLast(Move(last.Offsets[0], request.Delta), rows, gen, last);
        }
        return PageOrLast(Move(current.Offsets[0], request.Delta), rows, gen, null);
    }

    /// <summary>The page at <paramref name="top"/>; one that runs out before it is full (scrolled past the last page)
    /// is replaced by the last page (<paramref name="last"/>, or read).</summary>
    private EndPage PageOrLast(long top, int rows, long gen, EndPage? last)
    {
        var page = ReadPage(top, rows, gen);
        bool beyondLastPage = page.AtEnd && page.Rows.Length < rows && top > _doc.Encoding.PreambleLength;
        return beyondLastPage ? last ?? LastPage(rows, gen) : page;
    }

    private EndPage LastPage(int rows, long gen)
    {
        if (_doc.ByteLength <= _doc.Encoding.PreambleLength) return new EndPage(gen, [], [], _doc.ByteLength, true);
        long top = ByteLineReader.LastLineStart(_doc);
        for (int i = 1; i < rows; i++)
        {
            long previous = ByteLineReader.PreviousLineStart(_doc, top);
            if (previous < 0) break;
            top = previous;
        }
        return ReadPage(top, rows, gen);
    }

    private long Move(long start, long delta)
    {
        for (; delta < 0; delta++)
        {
            long previous = ByteLineReader.PreviousLineStart(_doc, start);
            if (previous < 0) break;
            start = previous;
        }
        for (; delta > 0; delta--)
        {
            long next = ByteLineReader.NextLineStart(_doc, start);
            if (next < 0) break;
            start = next;
        }
        return start;
    }

    /// <summary>Reads up to <paramref name="rows"/> lines from <paramref name="top"/> (stops at the end of the file or
    /// at a line whose end is not known yet).</summary>
    private EndPage ReadPage(long top, int rows, long gen)
    {
        var offsets = new List<long>(rows);
        var texts = new List<ViewerRow>(rows);
        long length = _doc.ByteLength, end = top;
        bool atEnd = false;
        for (long start = top; start >= 0 && offsets.Count < rows;)
        {
            var t = _doc.ReadLineAt(start, VisibleLineCache.MaxDisplayBytes);
            offsets.Add(start);
            texts.Add(new ViewerRow(t.Line, DisplayText.ForDisplay(t.Text), t.IsTruncated));
            atEnd = t.NextLineStart >= length;
            end = atEnd ? length : t.NextLineStart >= 0 ? t.NextLineStart : t.StartOffset;
            start = atEnd ? -1 : t.NextLineStart;
        }
        return new EndPage(gen, [.. offsets], [.. texts], end, atEnd);
    }

    /// <summary>Under _gate: once the index covers the whole end page, row mode with the same top line.</summary>
    private void TrySwitchToRows()
    {
        if (!_endMode || _endPage is not { } page || page.Generation != _doc.Generation) return;
        if (page.Offsets.Length == 0)
        {
            if (!_doc.IsIndexComplete) return;
            LeaveEndMode();
            SetTop(long.MaxValue);
            return;
        }
        long topLine = _doc.LineAtOffset(page.Offsets[0]);
        if (topLine < 0 || _doc.LineAtOffset(page.Offsets[^1]) < 0) return;
        long row = _rows.RowOfLine(topLine);
        if (row < 0) return;

        var kept = new Dictionary<long, ViewerRow>(page.Rows.Length);
        for (int i = 0; i < page.Rows.Length; i++)
            kept[topLine + i] = page.Rows[i] with { Line = topLine + i };
        LeaveEndMode();
        _carry = (_rows.Version, kept);
        _top = row;
        _atEnd = page.AtEnd || row >= MaxTop();
        Prefetch();
    }

    // ---- background events ----

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        Action? afterLock = null, afterFolding = null;
        IDepthSource? depths;
        lock (_gate)
        {
            if (_disposed) return;
            switch (e.Kind)
            {
                case DocumentChangeKind.Reloaded or DocumentChangeKind.Rotated:
                    _notice = e.Kind == DocumentChangeKind.Reloaded ? ReloadedNotice : RotatedNotice;
                    afterFolding = FoldingOnContentReplaced();
                    _carry = null;
                    afterLock = SearchesOnContentReplaced();
                    if (_endMode) GoToEndCore();
                    break;
                case DocumentChangeKind.Appended when _endMode && _follow && (_endPage?.AtEnd ?? true):
                    RequestEndPage(toEnd: true, 0);
                    break;
            }
            TrySwitchToRows();
            var signal = _docSignal;
            _docSignal = NewSignal();
            signal.TrySetResult();
            depths = _depths;
        }
        afterFolding?.Invoke();
        afterLock?.Invoke();
        (depths as CopyDepthSource)?.Refresh();   // the copy grew: its depths may have too
        RaiseChanged();
    }

    private void OnBackgroundChange(object? sender, EventArgs e)
    {
        if (sender is FoldingRowSource)
        {
            if (_gate.IsHeldByCurrentThread) return;   // a fold change under the lock: its command raises Changed
            OnFoldRowsChanged();
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"ViewerModel: Changed handler failed: {ex}");
        }
    }
}
