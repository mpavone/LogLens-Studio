using LogLens.Core.Folding;
using LogLens.Core.Viewing;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Search;
using LogLens.Gui.Grid;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The find-all panel of one tab (UI thread): every line matching a query, in document order, up to
/// <see cref="MaxMatchingLines"/>. The search runs on the thread pool (<see cref="SearchEngine.FindAllAsync"/>) and
/// appends to <see cref="Results"/>, the rows of the filtered view; the panel's counters and <see cref="Items"/> follow
/// at most every <see cref="UpdateInterval"/>. A new run cancels the running one and replaces the results; so do
/// <see cref="Cancel"/>, closing the panel and closing the tab (results found so far are kept).
/// </summary>
/// <remarks>
/// The results are a snapshot of the document when the search started: lines appended later (follow) are not added —
/// run Find all again. A reload or rotation drops them (<see cref="Clear"/>).
/// <para>CSV grid mode (<see cref="Grid"/> set): the run collects the matching <b>records</b> of the grid
/// (<see cref="CsvGridSearch.CollectAsync"/>, in one column or all), up to <see cref="MaxMatchingRecords"/>;
/// <see cref="Results"/> holds record indices (the grid's filter), each item is "Record {n}" (the data row number) with
/// the record's cells as preview, and activating one selects the record's first matching cell.</para>
/// </remarks>
public partial class FindAllViewModel : ObservableObject
{
    public const long MaxMatchingLines = MatchingLineSearch.MaxMatchingLines;
    public const string CappedNote = "Showing the first 1,000,000 matching lines";
    public const int MaxPreviewChars = 200;

    /// <summary>Chars of a long line kept before the first hit in its preview.</summary>

    /// <summary>Least time between two updates of the panel and of the filtered view while the search runs.</summary>
    internal static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(100);

    private readonly ITextDocument _doc;
    private readonly Func<IRowSource> _rows;
    private readonly Action<TextPosition, TextPosition> _select;
    private readonly SearchEngine _engine;
    private Run? _run;                  // the run of Results; null before the first run and after Clear
    private DispatcherTimer? _timer;    // pulls the counts while _run is running

    /// <summary>A grid find-all: the grid and what was searched (captured when the run started).</summary>
    private sealed record GridRun(CsvGridViewModel Grid, GridScope Scope, int? Column, long MaxRecords);

    /// <summary>One find-all: its query, results and state; a text run has <see cref="Search"/>, a grid run
    /// <see cref="Grid"/>.</summary>
    private sealed class Run(SearchQuery query, MatchingLineSearch? search, RecordMap? records, GridRun? grid = null)
    {
        public SearchQuery Query { get; } = query;
        public MatchingLineSearch? Search { get; } = search;
        public GridRun? Grid { get; } = grid;
        public FilteredRowSource Results { get; } = search?.Results ?? new FilteredRowSource();
        /// <summary>JSON Lines: the records of the searched copy; the panel lists one item per record.</summary>
        public RecordMap? Records { get; } = records;
        /// <summary>JSON Lines: the first matching line of each record (the panel's items); null otherwise.</summary>
        public FilteredRowSource? FirstPerRecord { get; } = records is null ? null : new FilteredRowSource();
        public long Collapsed;            // UI thread: matching lines taken into FirstPerRecord
        public long LastRecord = -1;      // UI thread: the record of the last line taken
        public CancellationTokenSource Cts { get; } = new();
        /// <summary>UI thread: the search has not ended nor been cancelled.</summary>
        public bool Running { get; set; } = true;
        /// <summary>The query's matcher (previews, selecting a hit), set by the search as it starts.</summary>
        public volatile TextMatcher? Matcher;
        public double Progress;   // last progress report (Volatile)
    }

    /// <param name="doc">The document searched.</param>
    /// <param name="rows">The rows shown now (activating a result maps its line through them).</param>
    /// <param name="select">Selects (anchor, caret) and scrolls the caret row to the middle of the view.</param>
    /// <param name="engine">Search engine (test seam).</param>
    internal FindAllViewModel(ITextDocument doc, Func<IRowSource> rows, Action<TextPosition, TextPosition> select,
        SearchEngine? engine = null)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _rows = rows ?? throw new ArgumentNullException(nameof(rows));
        _select = select ?? throw new ArgumentNullException(nameof(select));
        _engine = engine ?? new SearchEngine();
    }

    /// <summary>The panel is shown.</summary>
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private bool _isSearching;

    /// <summary>Matching lines found so far (grid mode: matching records).</summary>
    [ObservableProperty]
    private long _matchingLines;

    /// <summary>The search stopped at <see cref="MaxMatchingLines"/> (<see cref="CappedNote"/>), or in grid mode at
    /// <see cref="MaxMatchingRecords"/> (" (capped)" in the summary).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCappedNote))]
    private bool _capped;

    /// <summary><see cref="CappedNote"/> is shown: a text run was capped (a grid run says it in its summary).</summary>
    public bool ShowCappedNote => Capped && _run?.Grid is null;

    /// <summary>Grid mode: the grid searched by the next run (null: the text). Set by the tab with its mode.</summary>
    internal CsvGridViewModel? Grid { get; set; }

    /// <summary>Most records a grid run collects (tests lower it).</summary>
    internal long MaxMatchingRecords { get; set; } = MaxMatchingLines;

    /// <summary>Grid mode: the column the results were searched in (null: every column, and text runs).</summary>
    internal int? Column => _run?.Grid?.Column;

    /// <summary>Why the search failed (invalid pattern, regex too slow, file unreadable); null otherwise.</summary>
    [ObservableProperty]
    private string? _error;

    /// <summary>State line of the panel: progress and count.</summary>
    [ObservableProperty]
    private string _summary = "";

    /// <summary>The results, one item per matching line (per matching record with <see cref="Records"/>); replaced by each
    /// run.</summary>
    [ObservableProperty]
    private FindAllItemList _items = FindAllItemList.Empty;

    /// <summary>The matching lines as rows (the filtered view); null before the first run and after <see cref="Clear"/>.</summary>
    [ObservableProperty]
    private FilteredRowSource? _results;

    /// <summary>JSON Lines formatted view: the records of the document; the panel lists one item per record, labelled
    /// with its source line number (the filtered view's rows stay the matching lines). Null: one item per line.</summary>
    internal RecordMap? Records { get; set; }

    /// <summary>The query of <see cref="Results"/>.</summary>
    public SearchQuery? Query => _run?.Query;

    /// <summary>Searches the whole document for <paramref name="query"/>, replacing the results; completes when the
    /// search ends (finished, capped, failed or cancelled). Never throws for a failed search: see <see cref="Error"/>.</summary>
    public Task RunAsync(SearchQuery query) => RunAsync(query, null);

    /// <summary>As <see cref="RunAsync(SearchQuery)"/>; in grid mode only <paramref name="column"/> (0-based) is
    /// searched when given (ignored in the text).</summary>
    public async Task RunAsync(SearchQuery query, int? column)
    {
        ArgumentNullException.ThrowIfNull(query);
        Cancel();
        var run = Grid is { } grid
            ? new Run(query, null, null, new GridRun(grid, grid.Scope(), column, MaxMatchingRecords))
            : new Run(query, new MatchingLineSearch(_doc, query, live: false, _engine), Records);
        var results = run.Results;
        _run = run;
        var ct = run.Cts.Token;
        IsOpen = true;
        IsSearching = true;
        Error = null;
        Capped = false;
        MatchingLines = 0;
        Items = run.Grid is { } g
            ? new FindAllItemList(results, LoadPreview, record => CsvGridSearch.Label(record, g.Scope.HasHeader))
            : run.Records is { } records
                ? new FindAllItemList(run.FirstPerRecord, LoadPreview, line => RecordLabel(records, line))
                : new FindAllItemList(results, LoadPreview);
        Results = results;
        Summary = SearchingSummary(run, 0);
        var timer = new DispatcherTimer(UpdateInterval, DispatcherPriority.Background, (_, _) =>
        {
            if (_run == run && run.Running) Pull(run);
        });
        _timer = timer;
        timer.Start();
        bool capped = false;
        try
        {
            // Not Task.Run(…, ct): the token source is disposed below only after the work stopped using it.
            capped = await Task.Run(() => SearchAsync(run, ct), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Cancelled (tab closed or reloaded, newer run): whatever the abandoned work threw is of no interest.
        }
        catch (InvalidSearchPatternException ex)
        {
            Error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentOutOfRangeException)
        {
            Error = "Find all failed: " + ex.Message;
        }
        finally
        {
            timer.Stop();
            if (run.Running)
            {
                run.Running = false;
                if (_timer == timer) _timer = null;
                IsSearching = false;
                Pull(run);
                Capped = capped;
                Summary = DoneSummary(run, cancelled: false);
            }
            else if (_run == run)
            {
                // Cancelled, results kept: take the lines the search added before it noticed the cancel.
                Pull(run);
                Summary = DoneSummary(run, cancelled: true);
            }
            run.Cts.Dispose();
            run.Search?.Dispose();
        }
    }

    /// <summary>Stops the running search, if any; the results found so far stay.</summary>
    public void Cancel()
    {
        if (_run is not { Running: true } run) return;
        run.Running = false;
        _timer?.Stop();
        _timer = null;
        run.Cts.Cancel();
        IsSearching = false;
        Pull(run);
        Summary = DoneSummary(run, cancelled: true);
    }

    /// <summary>Drops the results (the document was reloaded or rotated: their line numbers mean nothing now).</summary>
    public void Clear() => Clear(IsOpen ? "File reloaded — run Find all again" : "");

    /// <summary>Drops the results, showing <paramref name="summary"/> (the tab switched between text and grid: lines and
    /// records are not the same results).</summary>
    internal void Clear(string summary)
    {
        Cancel();
        _run = null;
        Results = null;
        Items = FindAllItemList.Empty;
        MatchingLines = 0;
        Capped = false;
        Error = null;
        Summary = summary;
    }

    /// <summary>Folded rows (<see cref="FoldingRowSource"/>): reveals a line (its collapsed nodes expanded) and returns
    /// the rows that show it now, or null when the reveal was cancelled; see <see cref="ActivateAsync"/>.</summary>
    internal Func<long, CancellationToken, Task<IRowSource?>>? Reveal { get; set; }

    /// <summary>Selects the first hit of <paramref name="item"/>'s line in the main view and centers it (the line is
    /// read on the thread pool). Does nothing when the rows shown no longer contain the line.</summary>
    public async Task ActivateAsync(FindAllItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_run is not { Matcher: { } matcher } run) return;
        if (run.Grid is { } grid)
        {
            await ActivateInGridAsync(run, grid, item.DocumentLine, matcher);
            return;
        }
        long line = item.DocumentLine;
        (int Start, int End) hit;
        try
        {
            hit = await Task.Run(() => HitRange(_doc, line, matcher));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentOutOfRangeException)
        {
            hit = (0, 0);   // the file changed or went away: still go to the line
        }
        if (_run != run) return;   // results replaced meanwhile
        var rows = _rows();
        if (rows is FoldingRowSource && Reveal is { } reveal)
        {
            // A line inside collapsed nodes: they are expanded first.
            if (await reveal(line, CancellationToken.None) is not { } shown || _run != run) return;
            rows = shown;
        }
        long row = rows.RowOfLine(line);
        if (row < 0 || rows.DocumentLine(row) != line) return;
        _select(new TextPosition(row, hit.Start), new TextPosition(row, hit.End));
    }

    /// <summary>Grid mode: selects the first matching cell of <paramref name="record"/> (its first cell when none is
    /// found now), centered; nothing when the grid no longer shows the record or was rebuilt.</summary>
    private async Task ActivateInGridAsync(Run run, GridRun grid, long record, TextMatcher matcher)
    {
        LogLens.Core.Csv.CsvCellHit? hit;
        try
        {
            hit = await Task.Run(() => CsvGridSearch.FirstHit(grid.Scope, record, matcher, grid.Column));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentOutOfRangeException)
        {
            hit = null;   // the file changed or went away: still go to the record
        }
        if (_run != run || !ReferenceEquals(grid.Grid.Index, grid.Scope.Index) || grid.Grid.IsDisposed) return;
        var rows = grid.Grid.Rows;
        long row = rows.RowOfLine(record);
        if (row < 0 || rows.DocumentLine(row) != record) return;
        grid.Grid.Select(new GridPosition(row, hit?.Column ?? 0), ScrollAlign.Center);
    }

    [RelayCommand]
    private void Stop() => Cancel();

    [RelayCommand]
    private void Close()
    {
        Cancel();
        IsOpen = false;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Activate(FindAllItem? item) => item is null ? Task.CompletedTask : ActivateAsync(item);

    /// <summary>The preview of a line: whole when short, else <see cref="MaxPreviewChars"/> at most around the hit
    /// (cut ends marked with "…"); control chars made visible and tabs shown as spaces.</summary>
    internal static string MakePreview(string text, int hitStart, int hitLength) =>
        DisplayText.ForDisplay(LinePreview.Window(text, hitStart, hitLength, MaxPreviewChars)).Replace('\t', ' ');

    /// <summary>Thread pool: runs the search, appending each matching line once; true when capped.</summary>
    private async Task<bool> SearchAsync(Run run, CancellationToken ct)
    {
        // Validates the query too (the engine compiles it again).
        run.Matcher = TextMatcher.Create(run.Query with { RegexTimeout = SearchViewModel.HighlightRegexTimeout });
        if (run.Grid is { } grid)
        {
            return await CsvGridSearch.CollectAsync(grid.Scope, run.Query, grid.Column, run.Results, new ProgressSink(run),
                grid.MaxRecords, ct).ConfigureAwait(false);
        }
        return await run.Search!.RunAsync(new ProgressSink(run), ct).ConfigureAwait(false);
    }

    /// <summary>UI thread: takes the counts found so far into the panel.</summary>
    private void Pull(Run run)
    {
        if (_run != run) return;
        MatchingLines = run.Results.RowCount;
        if (run.FirstPerRecord is { } firstPerRecord)
        {
            CollapseToRecords(run, firstPerRecord);
            Items.Grow(firstPerRecord.RowCount);
        }
        else Items.Grow(MatchingLines);
        if (run.Running) Summary = SearchingSummary(run, Volatile.Read(ref run.Progress));
    }

    /// <summary>UI thread: keeps the first matching line of each record among the lines found since the last pull.</summary>
    private static void CollapseToRecords(Run run, FilteredRowSource firstPerRecord)
    {
        var lines = run.Results;
        long found = lines.RowCount;
        for (; run.Collapsed < found; run.Collapsed++)
        {
            long line = lines.DocumentLine(run.Collapsed);
            long record = run.Records!.RecordIndexOf(line);
            if (record >= 0 && record == run.LastRecord) continue;
            run.LastRecord = record;
            firstPerRecord.Append(line);
        }
    }

    /// <summary>The source line number of <paramref name="line"/>'s record, as the gutter shows it.</summary>
    private static string? RecordLabel(RecordMap records, long line)
    {
        long sourceLine = records.SourceLineOf(line);
        return sourceLine < 0 ? null : (sourceLine + 1).ToString("N0", CultureInfo.InvariantCulture);
    }

    /// <summary>UI thread: reads the line of <paramref name="item"/> on the thread pool and sets its preview.</summary>
    private void LoadPreview(FindAllItem item)
    {
        if (_run is not { } run) return;
        long line = item.DocumentLine;
        _ = Task.Run(() =>
        {
            string preview;
            try
            {
                preview = run.Grid is { } grid
                    ? CsvGridSearch.Preview(grid.Scope, line, run.Matcher)
                    : Preview(_doc, line, run.Matcher);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException
                                           or InvalidOperationException or ArgumentException)
            {
                preview = "";
            }
            Dispatcher.UIThread.Post(() => item.Preview = preview);
        });
    }

    private static string Preview(ITextDocument doc, long line, TextMatcher? matcher)
    {
        string text = doc.GetLine(line, VisibleLineCache.MaxDisplayBytes).Text;
        var (start, end) = FirstHit(text, line, matcher);
        return MakePreview(text, start, end - start);
    }

    /// <summary>The first hit in the displayed part of the line (the display cap); when there is none there, the
    /// truncation marker position of a cut line (the hit is beyond the cap), else the line start.</summary>
    private static (int Start, int End) HitRange(ITextDocument doc, long line, TextMatcher matcher)
    {
        var shown = doc.GetLine(line, VisibleLineCache.MaxDisplayBytes);
        var (start, end) = FirstHit(shown.Text, line, matcher);
        if (start < 0) return shown.IsTruncated ? (shown.Text.Length, shown.Text.Length) : (0, 0);
        return (start, end);
    }

    private static (int Start, int End) FirstHit(string text, long line, TextMatcher? matcher)
    {
        if (matcher is null) return (-1, -1);
        var hits = new List<SearchHit>();
        try
        {
            matcher.Matches(text, hits, line);
        }
        catch (InvalidSearchPatternException)
        {
            // Regex too slow on this line: no hit to show.
        }
        return hits.Count > 0 ? (hits[0].MatchStart, hits[0].MatchStart + hits[0].MatchLength) : (-1, -1);
    }

    private string SearchingSummary(Run run, double progress) =>
        string.Create(CultureInfo.InvariantCulture, $"Searching… {progress * 100:0}% — {Count(run)}");

    private string DoneSummary(Run run, bool cancelled)
    {
        if (cancelled) return "Cancelled — " + Count(run);
        if (MatchingLines == 0) return run.Grid is null ? "No matching lines" : "No matching records";
        return run.Grid is not null && Capped ? Count(run) + " (capped)" : Count(run);
    }

    /// <summary>The count of the summary: matching lines (and records, JSON Lines), or the grid's matching records.</summary>
    private string Count(Run run) => run.Grid is null
        ? Count(MatchingLines, RecordCount(run))
        : string.Create(CultureInfo.InvariantCulture, $"{MatchingLines:N0} matching record{(MatchingLines == 1 ? "" : "s")}");

    /// <summary>JSON Lines: the records with a match so far (the items); null otherwise.</summary>
    private static long? RecordCount(Run run) => run.FirstPerRecord?.RowCount;

    /// <summary>"12 matching lines", or with <paramref name="records"/> "12 matching lines in 5 records".</summary>
    private static string Count(long lines, long? records) => records is { } r
        ? Count(lines) + string.Create(CultureInfo.InvariantCulture, $" in {r:N0} record{(r == 1 ? "" : "s")}")
        : Count(lines);

    private static string Count(long lines) =>
        string.Create(CultureInfo.InvariantCulture, $"{lines:N0} matching line{(lines == 1 ? "" : "s")}");

    /// <summary>Keeps the last progress fraction (any thread); the panel reads it on its update ticks.</summary>
    private sealed class ProgressSink(Run run) : IProgress<double>
    {
        public void Report(double value) => Volatile.Write(ref run.Progress, value);
    }
}
