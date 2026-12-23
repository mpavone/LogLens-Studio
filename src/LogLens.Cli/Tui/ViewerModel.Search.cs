using System.Diagnostics;
using System.Globalization;
using System.Text;
using LogLens.Core.Folding;
using LogLens.Core.Formatting;
using LogLens.Core.Search;
using LogLens.Core.Viewing;

namespace LogLens.Cli.Tui;

/// <summary>Options of a search prompt. <paramref name="MatchCase"/> null is smart case: exact case only when the text
/// has an upper-case letter.</summary>
internal sealed record SearchOptions(bool Regex = false, bool? MatchCase = null, bool WholeWord = false)
{
    public SearchQuery ToQuery(string text) =>
        new(text, Regex ? SearchMode.Regex : SearchMode.Literal, MatchCase ?? text.Any(char.IsUpper), WholeWord);
}

/// <summary>
/// Search, filtered view and find all of the viewer model.
/// <para><b>Current search.</b> <c>/</c>, <c>?</c> and <c>&amp;</c> set it; <c>n</c>/<c>N</c> and <c>L</c> use it. A
/// search runs on the thread pool (<see cref="SearchEngine.FindNextAsync"/>) from just after the current match when it
/// is on screen, else from the top line; it wraps once (with a notice) and, in the filtered view, skips lines the filter
/// hides. Its result is applied only if the rows and the document generation are still those it searched.</para>
/// <para><b>Filter.</b> A live <see cref="MatchingLineSearch"/> whose <see cref="MatchingLineSearch.Results"/> replace
/// the document rows (line cache swapped with them); lines appended in follow are added by the search itself. A reload
/// or rotation re-runs it on the new content at once (from the document event, before any read of the new content can
/// use the old numbering; <see cref="MatchingLineSearch.Reset"/> leads to the same re-run).</para>
/// <para><b>Find all.</b> The filter's results while filtered (one result set, as in the GUI); otherwise a non-live run
/// of the current search, dropped when the content is replaced.</para>
/// <para><b>Cancellation.</b> <see cref="CancelSearch"/> stops a running find-next and find-all, and a filter whose first
/// run has not finished (the filter is left). Searches are disposed outside the lock: cancelling can run continuations
/// inline.</para>
/// </summary>
internal sealed partial class ViewerModel
{
    public const string NotFoundNotice = "Pattern not found";
    public const string WrappedBottomNotice = "search hit BOTTOM, continuing at TOP";
    public const string WrappedTopNotice = "search hit TOP, continuing at BOTTOM";
    public const string NoSearchNotice = "No previous search";
    public const string SearchCancelledNotice = "Search cancelled";

    /// <summary>A filter or find-all search taken out of service under the lock, with the line cache that went with
    /// it; disposed after the lock is released.</summary>
    private readonly record struct Retired(MatchingLineSearch? Search, VisibleLineCache? Cache, RecordRowSource? Rows = null)
    {
        public void Dispose()
        {
            Rows?.Dispose();
            Search?.Dispose();
            Cache?.Dispose();
        }
    }

    private sealed class ProgressSink(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private readonly SearchEngine _engine = new();

    // All guarded by _gate.
    private SearchQuery? _query;                        // the current search
    private bool _lastBackward;                         // direction of the last / or ?
    private (long Line, int Start, int Length)? _match; // the current match
    private CancellationTokenSource? _findCts;          // the running find-next
    private MatchingLineSearch? _findAll;               // the running unfiltered find all
    private FilteredRowSource? _findAllResults;         // its results (kept after it finished)
    private MatchingLineSearch? _filter;                // the filter; its Results are _rows (whole records with Records)
    private RecordRowSource? _filterRecords;            // Records: the filter's rows
    private RecordCollapse? _collapse;                  // Records: the find-all entries, one per record
    private string? _filterText;
    private SearchQuery? _filterQuery;
    private bool _filterRunning, _filterCapped;         // first run not finished / stopped at the cap
    private double _filterProgress;
    private long _lineBeforeFilter;                     // document line on top when the filter was set

    /// <summary>Cap of the filter and find all (test seam).</summary>
    internal long MaxMatchingLines { get; init; } = MatchingLineSearch.MaxMatchingLines;

    /// <summary>The current match (document line, char start and length in the full line); null when none.</summary>
    public (long Line, int Start, int Length)? CurrentMatch { get { lock (_gate) return _match; } }

    public bool IsFiltered { get { lock (_gate) return _filter is not null; } }

    /// <summary>The current search (what <see cref="MatchesIn"/> underlines); null when none.</summary>
    internal SearchQuery? CurrentQuery { get { lock (_gate) return _query; } }

    /// <summary>A find-next, a find all or a filter's first run is in progress.</summary>
    public bool IsSearching { get { lock (_gate) return _findCts is not null || _findAll is not null || _filterRunning; } }

    /// <summary>Rows of the find-all list: the filter's while filtered, else the last find all's (growing while it
    /// runs); null when there is none.</summary>
    public FilteredRowSource? FindAllResults
    {
        get
        {
            lock (_gate) return PerRecord(_filter?.Results ?? _findAllResults);
        }
    }

    /// <summary>Under _gate: with <see cref="Records"/>, the entries of find-all <paramref name="results"/> collapsed to
    /// one per record (kept while the results are the same); else <paramref name="results"/>.</summary>
    private FilteredRowSource? PerRecord(FilteredRowSource? results)
    {
        if (results is null || Records is not { } records) return results;
        if (_collapse?.Lines != results)
        {
            _collapse?.Dispose();
            _collapse = new RecordCollapse(results, records);
        }
        return _collapse.Output;
    }

    /// <summary><c>/</c> (forward) or <c>?</c> (backward): <paramref name="text"/> becomes the current search and the
    /// next match is selected and scrolled to. Empty text repeats the current search in that direction. Completes when
    /// the search ends (also when cancelled; problems become the <see cref="Notice"/>).</summary>
    public async Task SearchAsync(string text, bool backward, SearchOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            if (text.Length > 0)
            {
                var query = options.ToQuery(text);
                if (query != _query) _match = null;   // a new search starts from the screen
                _query = query;
            }
            _lastBackward = backward;
        }
        await FindAsync(backward, ct).ConfigureAwait(false);
    }

    /// <summary><c>n</c> (<paramref name="reverse"/> false: the direction of the last search) or <c>N</c> (the
    /// opposite one).</summary>
    public async Task NextAsync(bool reverse, CancellationToken ct)
    {
        bool backward;
        lock (_gate) backward = _lastBackward != reverse;
        await FindAsync(backward, ct).ConfigureAwait(false);
    }

    /// <summary><c>&amp;</c>: shows only the lines matching <paramref name="text"/>, which also becomes the current
    /// search; null or empty leaves the filter. Following at the end stays at the end, else the view starts at the top.
    /// The pattern is validated on the caller's thread; the search runs on the thread pool and the returned task
    /// completes when its first run ends (lines appended later keep being added).</summary>
    public async Task SetFilterAsync(string? text, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string? invalid = null;
        SearchQuery? query = null;
        if (!string.IsNullOrEmpty(text))
        {
            query = options.ToQuery(text);
            try
            {
                TextMatcher.Create(query);
            }
            catch (InvalidSearchPatternException ex)
            {
                invalid = ex.Message;
            }
        }

        MatchingLineSearch? search = null;
        Retired retired = default;
        lock (_gate)
        {
            if (_disposed) return;
            BeginCommand();
            if (invalid is not null) _notice = invalid;
            else if (query is null) retired = RemoveFilter();
            else
            {
                _query = query;
                _lastBackward = false;
                _match = null;
                (search, retired) = InstallFilter(text!, query);
            }
        }
        retired.Dispose();
        RaiseChanged();
        if (search is not null) await Task.Run(() => RunFilterAsync(search)).ConfigureAwait(false);
    }

    /// <summary><c>L</c>: the rows of the find-all list. While filtered, the filter's results at once; otherwise a run
    /// of the current search, whose rows are <see cref="FindAllResults"/> from the start (they grow while it runs)
    /// and which the task returns when the run ends (cancelled: the rows found so far).</summary>
    public async Task<IRowSource> FindAllAsync(CancellationToken ct)
    {
        MatchingLineSearch? search = null, previous = null;
        lock (_gate)
        {
            if (_filter is { } filter) return PerRecord(filter.Results)!;
            if (_disposed) return new FilteredRowSource();
            BeginCommand();
            if (_query is null) _notice = NoSearchNotice;
            else
            {
                previous = _findAll;
                search = new MatchingLineSearch(_doc, _query, live: false, _engine, MaxMatchingLines);
                _findAll = search;
                _findAllResults = search.Results;
            }
        }
        previous?.Dispose();
        RaiseChanged();
        if (search is null) return new FilteredRowSource();

        string? notice = null;
        bool failed = false;
        try
        {
            if (await Task.Run(() => search.RunAsync(null, ct), CancellationToken.None).ConfigureAwait(false))
                notice = string.Create(CultureInfo.InvariantCulture, $"Stopped at {MaxMatchingLines:N0} matching lines");
        }
        catch (OperationCanceledException)
        {
            notice = SearchCancelledNotice;
        }
        catch (Exception ex)
        {
            notice = FailureNotice(ex);
            failed = true;
        }
        finally
        {
            search.Dispose();
        }
        lock (_gate)
        {
            if (_findAll == search)
            {
                _findAll = null;
                if (notice is not null) _notice = notice;
                if (failed) _findAllResults = null;
            }
        }
        FilteredRowSource results;
        lock (_gate)
        {
            results = PerRecord(search.Results)!;
            _collapse?.Refresh();
        }
        RaiseChanged();
        return results;
    }

    /// <summary>What a view keeps of its searching across a switch to another view (spec: the search text and the
    /// filter text are per view).</summary>
    internal sealed record SearchState(SearchQuery? Query, bool Backward, string? FilterText, SearchQuery? FilterQuery);

    /// <summary>The current search and filter of this model.</summary>
    internal SearchState CaptureSearchState()
    {
        lock (_gate) return new SearchState(_query, _lastBackward, _filter is null ? null : _filterText, _filter is null ? null : _filterQuery);
    }

    /// <summary>Makes <paramref name="state"/>'s search the current one and sets its filter again (run on the thread
    /// pool; the task completes when its first run ends).</summary>
    internal async Task RestoreSearchStateAsync(SearchState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        MatchingLineSearch? search = null;
        Retired retired = default;
        lock (_gate)
        {
            if (_disposed) return;
            _query = state.Query;
            _lastBackward = state.Backward;
            _match = null;
            if (state.FilterText is { } text && state.FilterQuery is { } query)
                (search, retired) = InstallFilter(text, query);
        }
        retired.Dispose();
        RaiseChanged();
        if (search is not null) await Task.Run(() => RunFilterAsync(search)).ConfigureAwait(false);
    }

    /// <summary>Ctrl+C: stops a running find-next and find all, and leaves a filter whose first run is still going.
    /// The model stays usable; does nothing when no search runs.</summary>
    public void CancelSearch()
    {
        CancellationTokenSource? find;
        MatchingLineSearch? findAll;
        Retired filter = default;
        lock (_gate)
        {
            find = _findCts;
            _findCts = null;
            findAll = _findAll;
            _findAll = null;
            if (_filterRunning) filter = RemoveFilter();
            if (find is null && findAll is null && filter.Search is null) return;
            _notice = SearchCancelledNotice;
        }
        CancelQuietly(find);
        findAll?.Dispose();
        filter.Dispose();
        RaiseChanged();
    }

    /// <summary>Chars matched around the shown slice in <see cref="MatchesIn"/>, so that a match crossing an edge of
    /// the screen (or needing context, such as a word boundary) is still found.</summary>
    public const int HighlightMargin = 256;

    /// <summary>The matches of the current search that touch chars <c>[start, end)</c> of <paramref name="text"/> (a
    /// shown row's display text), for the view to underline; char offsets are in <paramref name="text"/>. Only the
    /// slice plus <see cref="HighlightMargin"/> on each side is matched, so the cost per row is bounded by the screen
    /// width, not the line length. Empty when there is no search; a pattern that fails or times out once is not
    /// tried again for underlining (a slow regex must not stall every redraw).</summary>
    public IReadOnlyList<SearchHit> MatchesIn(string text, int start, int end)
    {
        ArgumentNullException.ThrowIfNull(text);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        SearchQuery query;
        TextMatcher? matcher;
        lock (_gate)
        {
            if (_query is null || end <= start) return [];
            query = _query;
            if (_highlight?.Query != query)
            {
                try
                {
                    _highlight = (query, TextMatcher.Create(query));
                }
                catch (InvalidSearchPatternException)
                {
                    _highlight = (query, null);
                }
            }
            matcher = _highlight.Value.Matcher;
        }
        if (matcher is null) return [];
        int from = Math.Max(0, start - HighlightMargin), to = Math.Min(text.Length, end + HighlightMargin);
        var hits = new List<SearchHit>();
        try
        {
            matcher.Matches(text.AsSpan(from, to - from), hits, 0);
        }
        catch (InvalidSearchPatternException)
        {
            lock (_gate)
                if (_highlight?.Query == query) _highlight = (query, null);   // timed out: no more underlining
            return [];
        }
        var shown = new List<SearchHit>(hits.Count);
        foreach (var h in hits)
        {
            int s0 = from + h.MatchStart;
            if (s0 < end && s0 + Math.Max(1, h.MatchLength) > start) shown.Add(h with { MatchStart = s0 });
        }
        return shown;
    }

    private (SearchQuery Query, TextMatcher? Matcher)? _highlight;   // guarded by _gate; used by MatchesIn

    // ---- find next ----

    private async Task FindAsync(bool backward, CancellationToken ct)
    {
        CancellationTokenSource? cts = null, previous = null;
        SearchQuery? query;
        IRowSource rows;
        bool folded;
        long version, generation, fromLine = 0, topOffset = -1;
        int fromChar = 0;
        lock (_gate)
        {
            if (_disposed) return;
            BeginCommand();
            query = _query;
            rows = _rows;
            folded = rows is FoldingRowSource;
            version = rows.Version;
            generation = _doc.Generation;
            if (query is null) _notice = NoSearchNotice;
            else
            {
                cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                previous = _findCts;
                _findCts = cts;
                (fromLine, fromChar, topOffset) = StartPosition(backward);
            }
        }
        CancelQuietly(previous);
        RaiseChanged();
        if (query is null || cts is null) return;

        (SearchHit? Hit, bool Wrapped) found = default;
        bool cancelled = false;
        string? error = null;
        try
        {
            // Not Task.Run(…, token): the token source is disposed below only after the work stopped using it.
            found = await Task.Run(() => FindWrappedAsync(query, rows, fromLine, fromChar, topOffset, backward, cts.Token),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            error = FailureNotice(ex);
        }
        if (folded && found.Hit is { } hit && !cancelled && error is null)
        {
            // Into collapsed nodes: the match's line is revealed first; the rows shown then are the ones to apply to.
            try
            {
                if (await RevealLineAsync(hit.Line, () => _findCts == cts, cts.Token).ConfigureAwait(false))
                    lock (_gate)
                    {
                        if (_rows is FoldingRowSource || _rows == _docRows)
                        {
                            rows = _rows;
                            version = rows.Version;
                        }
                    }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
        }
        lock (_gate)
        {
            if (_findCts == cts)
            {
                _findCts = null;
                if (cancelled) _notice = SearchCancelledNotice;
                else if (error is not null && _doc.Generation == generation) _notice = error;
                else if (!_disposed && _rows == rows && rows.Version == version && _doc.Generation == generation)
                    ApplyMatch(found.Hit, found.Wrapped, backward);
                // else: the rows changed under the search (filter set or left, file replaced): its result is stale.
            }
        }
        cts.Dispose();
        RaiseChanged();
    }

    /// <summary>Under _gate: where a search starts. After (before, backward) the current match when it is on screen,
    /// else the top line; in end mode the top line is only known by offset (<c>topOffset</c> ≥ 0), resolved once the
    /// search has waited for the index.</summary>
    private (long Line, int Char, long TopOffset) StartPosition(bool backward)
    {
        if (_endMode)
            return (0, 0, _endPage is { Offsets.Length: > 0 } page ? page.Offsets[0] : _doc.ByteLength);
        long top = EffectiveTop();
        if (_match is { } m && RowOfMatch(m.Line) is var row && row >= top && row < top + PageRows)
            return backward ? (m.Line, m.Start, -1) : (m.Line, m.Start + Math.Max(1, m.Length), -1);
        long line = _rows.DocumentLine(top);
        return line < 0 ? (backward ? long.MaxValue : 0, 0, -1) : (line, 0, -1);
    }

    /// <summary>The row showing exactly <paramref name="line"/>; -1 when the rows do not show it.</summary>
    private long RowOfMatch(long line)
    {
        long row = _rows.RowOfLine(line);
        return row >= 0 && _rows.DocumentLine(row) == line ? row : -1;
    }

    /// <summary>Thread pool: the next shown hit from the position, else from the other end (wrapped).</summary>
    private async Task<(SearchHit? Hit, bool Wrapped)> FindWrappedAsync(SearchQuery query, IRowSource rows, long line,
        int ch, long topOffset, bool backward, CancellationToken ct)
    {
        if (topOffset >= 0)
        {
            await _doc.WaitForIndexAsync(ct).ConfigureAwait(false);
            line = _doc.LineAtOffset(topOffset);
            if (line < 0) line = _doc.LineCount;
        }
        var hit = await NextShownAsync(query, rows, line, ch, backward, ct).ConfigureAwait(false);
        if (hit is not null) return (hit, false);
        bool wholeDocument = backward ? line >= _doc.LineCount : line == 0 && ch == 0;
        if (wholeDocument) return (null, false);
        hit = await NextShownAsync(query, rows, backward ? long.MaxValue : 0, 0, backward, ct).ConfigureAwait(false);
        return (hit, hit is not null);
    }

    /// <summary>The next hit on a line the rows show. The document rows search the file with the engine; the filtered
    /// rows are walked one by one (only the lines they hold are read and matched, with one matcher), so lines the filter
    /// hides are never scanned and rows a running filter has not reached yet are not searched.</summary>
    private Task<SearchHit?> NextShownAsync(SearchQuery query, IRowSource rows, long line, int ch, bool backward,
        CancellationToken ct)
    {
        if (rows is DocumentRowSource or FoldingRowSource)   // folded: matches in collapsed nodes count (revealed)
        {
            Interlocked.Increment(ref _engineSearches);
            return _engine.FindNextAsync(_doc, query, line, ch, backward, ct);
        }
        return Task.FromResult(NextFilteredHit(TextMatcher.Create(query), rows, line, ch, backward, ct));
    }

    /// <summary>Engine searches started by find-next (test seam: the filtered view must not use the engine).</summary>
    internal int EngineSearches => Volatile.Read(ref _engineSearches);

    private int _engineSearches;

    /// <summary>Thread pool: forward, the first hit at or after (<paramref name="line"/>, <paramref name="ch"/>) on a
    /// filtered row; backward, the last hit starting before it.</summary>
    private SearchHit? NextFilteredHit(TextMatcher matcher, IRowSource rows, long line, int ch, bool backward,
        CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        long count = rows.RowCount;
        long row = rows.RowOfLine(line);   // the first row at or after the line; -1 when none
        if (backward)
        {
            for (long r = (row < 0 ? count : row); r >= 0; r--)
            {
                ct.ThrowIfCancellationRequested();
                if (r >= count) continue;
                long l = rows.DocumentLine(r);
                if (l < 0 || l > line) continue;
                hits.Clear();
                matcher.Matches(_doc.GetLine(l, int.MaxValue).Text, hits, l);
                for (int i = hits.Count - 1; i >= 0; i--)
                    if (l < line || hits[i].MatchStart < ch) return hits[i];
            }
            return null;
        }
        if (row < 0) return null;
        for (long r = row; r < count; r++)
        {
            ct.ThrowIfCancellationRequested();
            long l = rows.DocumentLine(r);
            if (l < 0) return null;
            hits.Clear();
            matcher.Matches(_doc.GetLine(l, int.MaxValue).Text, hits, l);
            foreach (var hit in hits)
                if (l > line || hit.MatchStart >= ch) return hit;
        }
        return null;
    }

    /// <summary>Under _gate: selects the hit (or says none) and scrolls it to the top when it is not on screen.</summary>
    private void ApplyMatch(SearchHit? hit, bool wrapped, bool backward)
    {
        if (hit is not { } h)
        {
            _match = null;
            _notice = NotFoundNotice;
            return;
        }
        _match = (h.Line, h.MatchStart, h.MatchLength);
        if (wrapped) _notice = backward ? WrappedTopNotice : WrappedBottomNotice;
        long row = RowOfMatch(h.Line);
        if (row < 0) return;
        bool wasEndMode = _endMode;
        LeaveEndMode();
        long top = EffectiveTop();
        if (wasEndMode || row < top || row >= top + PageRows) SetTop(row);
    }

    // ---- filter ----

    /// <summary>Under _gate: replaces the rows by a new live filter search (not started); returns what it replaced.</summary>
    private (MatchingLineSearch Search, Retired Retired) InstallFilter(string text, SearchQuery query)
    {
        bool stick = _follow && (_endMode || _atEnd);
        if (_filter is null) _lineBeforeFilter = _endMode ? -1 : _rows.DocumentLine(EffectiveTop());
        LeaveEndMode();
        var old = _filter;
        if (old is not null) old.Reset -= OnFilterReset;
        var search = new MatchingLineSearch(_doc, query, live: true, _engine, MaxMatchingLines);
        search.Reset += OnFilterReset;
        _filter = search;
        _filterText = text;
        _filterQuery = query;
        _filterRunning = true;
        _filterCapped = false;
        _filterProgress = 0;
        var oldRecords = _filterRecords;
        _filterRecords = Records is { } records ? new RecordRowSource(search.Results, records) : null;
        var cache = SwapRows(_filterRecords ?? (IRowSource)search.Results);
        _top = stick ? long.MaxValue : 0;
        _atEnd = stick;
        Prefetch();
        return (search, new Retired(old, cache, oldRecords));
    }

    /// <summary>Under _gate: back to the document rows, at the line that was on top (the one before the filter when it
    /// has no rows), or at the end when following there.</summary>
    private Retired RemoveFilter()
    {
        if (_filter is not { } search) return default;
        search.Reset -= OnFilterReset;
        bool stick = _follow && _atEnd;
        long line = _rows.DocumentLine(EffectiveTop());
        if (line < 0) line = _lineBeforeFilter;
        _filter = null;
        _filterText = null;
        _filterQuery = null;
        _filterRunning = _filterCapped = false;
        var records = _filterRecords;
        _filterRecords = null;
        if (_folding is { } folding)
        {
            // The folding comes back, with the top line (or the collapsed row holding it) on top.
            var cache = SwapRows(folding);
            PlaceTop(line, stick);
            return new Retired(search, cache, records);
        }
        var docCache = SwapRows(_docRows);
        if (stick) GoToEndCore();
        else
        {
            long row = line < 0 ? 0 : _docRows.RowOfLine(line);
            SetTop(row < 0 ? long.MaxValue : row);
        }
        return new Retired(search, docCache, records);
    }

    /// <summary>Under _gate: the visible rows become <paramref name="rows"/> with a new line cache; returns the old
    /// cache, to dispose outside the lock. The document row source is never disposed here (it is swapped back).</summary>
    private VisibleLineCache SwapRows(IRowSource rows)
    {
        _rows.Changed -= OnBackgroundChange;
        var old = _cache;
        old.LinesArrived -= OnBackgroundChange;
        _rows = rows;
        _carry = null;
        _cache = NewCache(rows);
        rows.Changed += OnBackgroundChange;
        return old;
    }

    /// <summary>Thread pool: the filter's first run; afterwards the search goes on by itself with appended lines.</summary>
    private async Task RunFilterAsync(MatchingLineSearch search)
    {
        var progress = new ProgressSink(p =>
        {
            lock (_gate)
            {
                if (_filter != search) return;
                _filterProgress = p;
            }
            RaiseChanged();
        });
        bool capped = false;
        string? failure = null;
        try
        {
            capped = await search.RunAsync(progress, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Disposed: replaced, left, cancelled, re-run after a reset, or the model disposed.
        }
        catch (Exception ex)
        {
            failure = FailureNotice(ex);
        }
        Retired retired = default;
        lock (_gate)
        {
            if (_filter != search) return;
            _filterRunning = false;
            _filterCapped = capped;
            if (failure is not null)
            {
                _notice = failure;
                retired = RemoveFilter();
            }
        }
        retired.Dispose();
        RaiseChanged();
    }

    /// <summary>The filter's search was reset (reload or rotation): re-run it, unless the document event already did.</summary>
    private void OnFilterReset(object? sender, EventArgs e)
    {
        MatchingLineSearch search;
        Retired retired;
        lock (_gate)
        {
            if (_disposed || sender != _filter) return;
            (search, retired) = InstallFilter(_filterText!, _filterQuery!);
        }
        retired.Dispose();
        _ = Task.Run(() => RunFilterAsync(search));
        RaiseChanged();
    }

    /// <summary>Under _gate, on a reload or rotation: matches and find-all rows of the old content are dropped, the
    /// filter is replaced by a new run. Returns the work to do once the lock is released.</summary>
    private Action? SearchesOnContentReplaced()
    {
        _match = null;
        var findAll = _findAll;
        _findAll = null;
        _findAllResults = null;
        if (_filter is null) return findAll is null ? null : findAll.Dispose;
        var (search, retired) = InstallFilter(_filterText!, _filterQuery!);
        return () =>
        {
            findAll?.Dispose();
            retired.Dispose();
            _ = Task.Run(() => RunFilterAsync(search));
        };
    }

    /// <summary>Under _gate: the status part of the filter and of a running search.</summary>
    private void AddSearchStatus(List<StatusSegment> segments)
    {
        var c = CultureInfo.InvariantCulture;
        if (_filter is { } filter)
        {
            long n = _rows.RowCount;
            var sb = new StringBuilder();
            sb.Append(c, $"filter: {_filterText} ({n:N0} {(n == 1 ? "line" : "lines")}");
            if (_filterRunning) sb.Append(c, $", {Math.Clamp((int)(_filterProgress * 100), 0, 100)}%");
            else if (_filterCapped) sb.Append(", capped");
            sb.Append(')');
            segments.Add(new(sb.ToString(), FilterPriority, true));
        }
        if (_findCts is not null || _findAll is not null) segments.Add(new("searching…", SearchingPriority));
    }

    /// <summary>Stops every search (model disposal).</summary>
    private void DisposeSearches()
    {
        CancellationTokenSource? find;
        MatchingLineSearch? findAll, filter;
        RecordCollapse? collapse;
        RecordRowSource? filterRecords;
        lock (_gate)
        {
            find = _findCts;
            _findCts = null;
            findAll = _findAll;
            _findAll = null;
            filter = _filter;
            _filter = null;
            _filterRunning = false;
            collapse = _collapse;
            _collapse = null;
            filterRecords = _filterRecords;
            _filterRecords = null;
        }
        collapse?.Dispose();
        filterRecords?.Dispose();
        if (filter is not null) filter.Reset -= OnFilterReset;
        CancelQuietly(find);
        findAll?.Dispose();
        filter?.Dispose();
    }

    private static string FailureNotice(Exception ex)
    {
        if (ex is InvalidSearchPatternException) return ex.Message;   // invalid pattern, regex too slow
        Trace.WriteLine($"ViewerModel: search failed: {ex}");
        return "Search failed: " + ex.Message;
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The search ended and disposed it meanwhile.
        }
    }
}
