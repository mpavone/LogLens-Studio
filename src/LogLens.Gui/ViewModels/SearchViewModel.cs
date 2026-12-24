using System.Globalization;
using LogLens.Core.Folding;
using LogLens.Core.Viewing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Gui.Grid;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The search bar of one tab (UI thread): find next/previous from the selection with <see cref="SearchEngine"/>,
/// wrapping around once (<see cref="WrappedMessage"/>), and the highlighter of the last searched query. All the
/// work — regex compilation, index wait, reads, matching — runs on the thread pool; the result is applied on the UI
/// thread. A search is cancelled by a newer one, <see cref="Cancel"/>, closing the bar or closing the tab; a search
/// taking long shows <see cref="SearchingMessage"/> in the status bar.
/// </summary>
/// <remarks>
/// Positions: the selection is in rows of the current row source, the engine works in document lines; hits on lines
/// the rows do not show (a filtered view) are skipped. A forward search starts at the selection end, a backward one at
/// its start — so a selected match is skipped. A match beyond the displayed part of a long line (the display cap of
/// <see cref="VisibleLineCache.MaxDisplayBytes"/>) cannot be selected: the caret goes to the truncation marker,
/// <see cref="BeyondDisplayMessage"/> is shown, and the next search continues from that match (it is remembered as
/// long as the selection stays where the search put it). A match crossing the cap is selected up to the cap.
/// <para>CSV grid mode (<see cref="Grid"/> set): the search runs on the grid's cells (<see cref="CsvGridSearch"/>),
/// cell by cell from the caret cell, in every column or the one of the column chooser (<see cref="ColumnChoices"/>,
/// <see cref="SelectedColumnIndex"/>); the matching cell is selected, and <see cref="HighlightColumn"/> limits the
/// highlights to that column.</para>
/// </remarks>
public partial class SearchViewModel : ObservableObject
{
    public const string WrappedMessage = "Search wrapped";
    public const string NotFoundMessage = "Not found";
    public const string SearchingMessage = "Searching…";
    public const string BeyondDisplayMessage = "Match is beyond the displayed part of a long line";

    /// <summary>A search running longer than this shows <see cref="SearchingMessage"/>.</summary>
    internal static readonly TimeSpan SearchingDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>How often the percentage of a running search is updated in the status bar.</summary>
    internal static readonly TimeSpan SearchingRefresh = TimeSpan.FromMilliseconds(250);

    /// <summary>The status of a running search: <see cref="SearchingMessage"/>, then the part of the file searched so far
    /// (wrapping included), as "Searching… 42%".</summary>
    internal static string SearchingText(double fraction) => fraction < 0
        ? SearchingMessage
        : SearchingMessage + " " + ((int)(Math.Clamp(fraction, 0, 1) * 100)).ToString(CultureInfo.InvariantCulture) + "%";

    private static bool IsSearchingText(string? status) => status?.StartsWith(SearchingMessage, StringComparison.Ordinal) == true;

    /// <summary>Regex timeout of the highlighter: highlighting runs on the UI thread, line by line (each at most the
    /// display cap), so a pathological pattern must give up quickly there.</summary>
    internal static readonly TimeSpan HighlightRegexTimeout = TimeSpan.FromMilliseconds(50);

    private readonly ITextDocument _doc;
    private readonly Func<IRowSource> _rows;
    private readonly Func<(TextPosition Anchor, TextPosition Caret)> _selection;
    private readonly Action<TextPosition, TextPosition> _select;
    private readonly StatusBarViewModel _status;
    private readonly SearchEngine _engine;
    private CancellationTokenSource? _cts;
    private LastMatch? _last;
    private SearchQuery? _highlighterQuery;   // the query Highlighter was made for
    private CsvGridViewModel? _grid;          // grid mode: the grid searched
    private int _selectedColumnIndex;
    private (IReadOnlyList<string>? Names, int Count) _columnsOf = (null, -1);   // what ColumnChoices was made from
    // The cell the last grid search selected, and the column of its hit (beyond the grid's last column, M15, the
    // selected cell is the last column).
    private (CsvGridViewModel Grid, long Version, GridPosition Cell, int HitColumn)? _lastGridCell;

    /// <summary>The match the last search selected, and the selection it produced.</summary>
    private sealed record LastMatch(long Version, SearchHit Hit, TextPosition Anchor, TextPosition Caret);

    /// <summary>The outcome of a search, computed on the thread pool.</summary>
    private sealed record Outcome(SearchHit? Hit, long Row, bool Wrapped, int DisplayLength, bool Truncated, TextMatcher Highlighter);

    /// <param name="doc">The document searched.</param>
    /// <param name="rows">The rows shown now (read on the UI thread at the start and end of each search).</param>
    /// <param name="selection">The current selection (anchor, caret).</param>
    /// <param name="select">Selects a match (anchor, caret) and reveals it.</param>
    /// <param name="status">Status bar of the tab: <see cref="StatusBarViewModel.Search"/> shows the search state.</param>
    /// <param name="engine">Search engine (test seam).</param>
    internal SearchViewModel(ITextDocument doc, Func<IRowSource> rows, Func<(TextPosition Anchor, TextPosition Caret)> selection,
        Action<TextPosition, TextPosition> select, StatusBarViewModel status, SearchEngine? engine = null)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _rows = rows ?? throw new ArgumentNullException(nameof(rows));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _select = select ?? throw new ArgumentNullException(nameof(select));
        _status = status ?? throw new ArgumentNullException(nameof(status));
        _engine = engine ?? new SearchEngine();
    }

    [ObservableProperty]
    private string _pattern = "";

    [ObservableProperty]
    private bool _regex;

    [ObservableProperty]
    private bool _matchCase;

    [ObservableProperty]
    private bool _wholeWord;

    /// <summary>Why the query cannot be used (invalid regex, regex too slow); cleared when the query changes.</summary>
    [ObservableProperty]
    private string? _error;

    /// <summary>Outcome of the last search: <see cref="WrappedMessage"/>, <see cref="NotFoundMessage"/>,
    /// <see cref="BeyondDisplayMessage"/> or null; also shown in the status bar.</summary>
    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _isSearching;

    /// <summary>The search bar is shown.</summary>
    [ObservableProperty]
    private bool _isOpen;

    /// <summary>Matcher of the last searched query, for the view's highlights; null when none (or the bar closed).</summary>
    [ObservableProperty]
    private TextMatcher? _highlighter;

    /// <summary>Grid mode: the column chooser is shown and the search runs on <see cref="Grid"/>.</summary>
    [ObservableProperty]
    private bool _isGridMode;

    /// <summary>The column chooser's choices: <see cref="CsvGridSearch.AllColumns"/>, then the grid's columns by header
    /// name (letter without one).</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _columnChoices = [CsvGridSearch.AllColumns];

    /// <summary>The column of the matches <see cref="Highlighter"/> highlights (grid mode); null: every column.</summary>
    [ObservableProperty]
    private int? _highlightColumn;

    /// <summary>The column chooser's choice: 0 every column, n column n − 1. A negative value (a list control with
    /// nothing selected while its items are replaced) is ignored.</summary>
    public int SelectedColumnIndex
    {
        get => _selectedColumnIndex;
        set
        {
            if (value < 0) return;
            SetProperty(ref _selectedColumnIndex, value);
        }
    }

    /// <summary>The column searched (0-based) in grid mode; null for every column, and in the text view.</summary>
    internal int? Column => IsGridMode && SelectedColumnIndex > 0 ? SelectedColumnIndex - 1 : null;

    /// <summary>The grid the bar searches (grid mode); null in the text view. Setting it cancels a running search.</summary>
    internal CsvGridViewModel? Grid
    {
        get => _grid;
        set
        {
            if (ReferenceEquals(_grid, value)) return;
            Cancel();
            _grid = value;
            _lastGridCell = null;
            IsGridMode = value is not null;
            HighlightColumn = null;   // a column of the other view's (or grid's) last search
            RefreshColumns();
        }
    }

    /// <summary>Makes <see cref="ColumnChoices"/> again when the grid's columns changed (cheap otherwise: call it on
    /// any grid change). The choice is kept while its column exists.</summary>
    internal void RefreshColumns()
    {
        var names = _grid?.HeaderNames;
        int count = _grid?.ColumnCount ?? 0;
        if (ReferenceEquals(names, _columnsOf.Names) && count == _columnsOf.Count) return;
        _columnsOf = (names, count);
        int selected = SelectedColumnIndex;
        var choices = new string[count + 1];
        choices[0] = CsvGridSearch.AllColumns;
        for (int c = 0; c < count; c++) choices[c + 1] = _grid!.ColumnName(c);
        ColumnChoices = choices;
        // The list control may have dropped its selection with the old items: set it again.
        _selectedColumnIndex = selected <= count ? selected : 0;
        OnPropertyChanged(nameof(SelectedColumnIndex));
    }

    /// <summary>The grid's records were split anew (a delimiter or quote change): its columns are others now, so the
    /// chooser goes back to every column and the highlights cover every column.</summary>
    internal void ResetColumn()
    {
        SelectedColumnIndex = 0;
        HighlightColumn = null;
    }

    /// <summary>Folded rows (<see cref="FoldingRowSource"/>): hidden lines are searched too, and the line of a hit is
    /// revealed through this (its collapsed nodes expanded) before the match is selected; it returns the rows that show
    /// the line now, or null when the reveal was cancelled. Null: hidden lines are skipped, as in the filtered view.
    /// </summary>
    internal Func<long, CancellationToken, Task<IRowSource?>>? Reveal { get; set; }

    /// <summary>Raised when the bar should take the keyboard focus (Ctrl+F).</summary>
    public event EventHandler? FocusRequested;

    public Task FindNextAsync() => FindAsync(backward: false);

    public Task FindPreviousAsync() => FindAsync(backward: true);

    /// <summary>Cancels the running search, if any (it then changes nothing).</summary>
    public void Cancel()
    {
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        IsSearching = false;
        if (IsSearchingText(_status.Search)) _status.Search = null;
    }

    [RelayCommand]
    private void Open()
    {
        IsOpen = true;
        FocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Close()
    {
        Cancel();
        IsOpen = false;
        Highlighter = null;
        HighlightColumn = null;
        Message = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task FindNext() => FindNextAsync();

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task FindPrevious() => FindPreviousAsync();

    partial void OnPatternChanged(string value) => QueryChanged();
    partial void OnRegexChanged(bool value) => QueryChanged();
    partial void OnMatchCaseChanged(bool value) => QueryChanged();
    partial void OnWholeWordChanged(bool value) => QueryChanged();

    partial void OnMessageChanged(string? value) => _status.Search = value;

    private void QueryChanged() => Error = null;

    private async Task FindAsync(bool backward)
    {
        Cancel();
        if (string.IsNullOrEmpty(Pattern))
        {
            Open();   // F3 with nothing to find: ask for a pattern
            return;
        }
        var query = CurrentQuery()!;
        if (_grid is { } grid)
        {
            await RunAsync(null, ct => FindInGridAsync(grid, query, backward, ct));
            return;
        }
        var rows = _rows();
        long version = rows.Version;
        var (fromLine, fromChar) = StartPosition(rows, version, backward);
        var progress = new SearchProgress();
        await RunAsync(progress, async ct =>
        {
            var reuse = _highlighterQuery == query ? Highlighter : null;
            // Not Task.Run(…, ct): the token source is disposed below only after the work stopped using it.
            var outcome = await Task.Run(() => SearchAsync(query, reuse, rows, fromLine, fromChar, backward, progress, ct),
                CancellationToken.None);
            if (ct.IsCancellationRequested || _rows() != rows) return;   // superseded
            if (rows is FoldingRowSource && Reveal is { } reveal && outcome.Hit is { } hit)
            {
                // Folded: the hit may be hidden, and the numbering may have changed meanwhile (line numbers did not).
                var shown = await reveal(hit.Line, ct);
                if (shown is null || ct.IsCancellationRequested || _rows() != shown) return;
                long row = shown.RowOfLine(hit.Line);
                if (row < 0 || shown.DocumentLine(row) != hit.Line) return;   // still hidden: the depths changed
                Apply(outcome with { Row = row }, query, shown.Version);
                return;
            }
            if (rows.Version != version) return;   // superseded
            Apply(outcome, query, version);
        });
    }

    /// <summary>Runs one search: <paramref name="search"/> does the work on the thread pool and applies its outcome
    /// (UI thread) unless superseded; this keeps the state (<see cref="IsSearching"/>, <see cref="SearchingMessage"/>
    /// after <see cref="SearchingDelay"/>) and turns failures into <see cref="Error"/> or <see cref="Message"/>.</summary>
    private async Task RunAsync(SearchProgress? progress, Func<CancellationToken, Task> search)
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        IsSearching = true;
        Error = null;
        Message = null;
        DispatcherTimer? refresh = null;
        DispatcherTimer.RunOnce(() =>
        {
            if (_cts != cts) return;
            _status.Search = SearchingText(progress?.Fraction ?? -1);
            if (progress is null) return;
            refresh = new DispatcherTimer { Interval = SearchingRefresh };
            refresh.Tick += (_, _) =>
            {
                if (_cts == cts && IsSearchingText(_status.Search)) _status.Search = SearchingText(progress.Fraction);
                else refresh.Stop();
            };
            refresh.Start();
        }, SearchingDelay);
        try
        {
            await search(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Cancelled (tab closed or reloaded, newer search): whatever the abandoned work threw is of no interest.
        }
        catch (InvalidSearchPatternException ex)
        {
            Error = ex.Message;
            Highlighter = null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentOutOfRangeException)
        {
            // The file went away or changed under the search (a reload can shorten it).
            Message = "Search failed: " + ex.Message;
        }
        finally
        {
            refresh?.Stop();
            if (_cts == cts)
            {
                _cts = null;
                IsSearching = false;
                if (IsSearchingText(_status.Search)) _status.Search = Message;
            }
            cts.Dispose();
        }
    }

    /// <summary>Grid mode: the next matching cell after the caret cell (before it, <paramref name="backward"/>), searched
    /// on the thread pool, then selected — unless the grid's rows or index changed meanwhile.</summary>
    private async Task FindInGridAsync(CsvGridViewModel grid, SearchQuery query, bool backward, CancellationToken ct)
    {
        var scope = grid.Scope();
        long version = scope.Rows.Version;
        int? column = Column;
        var caret = grid.Caret;
        long count = scope.Rows.RowCount;
        long record = count == 0 ? -1 : scope.Rows.DocumentLine(Math.Clamp(caret.Row, 0, count - 1));
        // Forward: the caret cell is searched unless this search selected it (then it is left); backward: the cells before.
        bool selectedBySearch = _lastGridCell is { } last && last.Grid == grid && last.Version == version && last.Cell == caret;
        int caretColumn = selectedBySearch ? _lastGridCell!.Value.HitColumn : caret.Column;
        int fromColumn = backward || !selectedBySearch ? caretColumn : caretColumn + 1;
        var reuse = _highlighterQuery == query ? Highlighter : null;
        // Not Task.Run(…, ct): the token source is disposed only after the work stopped using it.
        var outcome = await Task.Run(() => CsvGridSearch.FindAsync(scope, query, reuse, column, record, fromColumn, backward, ct),
            CancellationToken.None);
        if (ct.IsCancellationRequested || _grid != grid || !ReferenceEquals(grid.Rows, scope.Rows)
            || scope.Rows.Version != version || !ReferenceEquals(grid.Index, scope.Index))
            return;   // superseded
        Highlighter = outcome.Highlighter;
        HighlightColumn = column;
        _highlighterQuery = query;
        if (outcome.Hit is not { } hit)
        {
            Message = NotFoundMessage;
            return;
        }
        // "All columns" matches every cell of a record; a hit past the grid's columns selects its last column.
        grid.Select(new GridPosition(outcome.Row, hit.Column), ScrollAlign.MinimalReveal);
        _lastGridCell = (grid, version, grid.Caret, hit.Column);
        Message = outcome.Wrapped ? WrappedMessage : null;
    }

    /// <summary>The query of the bar (pattern and options); null when the pattern is empty.</summary>
    internal SearchQuery? CurrentQuery() => string.IsNullOrEmpty(Pattern)
        ? null
        : new SearchQuery(Pattern, Regex ? SearchMode.Regex : SearchMode.Literal, MatchCase, WholeWord);

    /// <summary>Document position to search from: after (before, <paramref name="backward"/>) the remembered match when
    /// the selection is still the one it produced, else the selection's end (start).</summary>
    private (long Line, int Char) StartPosition(IRowSource rows, long version, bool backward)
    {
        var (anchor, caret) = _selection();
        if (_last is { } last && last.Version == version && last.Anchor == anchor && last.Caret == caret)
        {
            var hit = last.Hit;
            return backward
                ? (hit.Line, hit.MatchStart)
                : (hit.Line, hit.MatchStart + Math.Max(1, hit.MatchLength));
        }
        var (start, end) = anchor <= caret ? (anchor, caret) : (caret, anchor);
        var p = backward ? start : end;
        long count = rows.RowCount;
        if (count == 0 || p.Row >= count) return backward ? (long.MaxValue, 0) : (0, 0);
        long line = rows.DocumentLine(Math.Max(0, p.Row));
        return line < 0 ? (0, 0) : (line, Math.Max(0, p.CharIndex));
    }

    /// <summary>Thread pool: the next shown hit from the position, else wrapped around once; plus the displayed length
    /// of its line.</summary>
    private async Task<Outcome> SearchAsync(SearchQuery query, TextMatcher? highlighter, IRowSource rows, long fromLine,
        int fromChar, bool backward, SearchProgress progress, CancellationToken ct)
    {
        // A new query is validated here, before the engine (which compiles it again) runs.
        highlighter ??= TextMatcher.Create(query with { RegexTimeout = HighlightRegexTimeout });
        await _doc.WaitForIndexAsync(ct).ConfigureAwait(false);   // the offsets below need the whole index
        long size = _doc.ByteLength;
        long start = fromLine < _doc.LineCount ? _doc.GetLine(fromLine, 1).StartOffset : size;
        bool wrapped = false;
        var found = await NextShownAsync(query, rows, fromLine, fromChar, backward, progress.Pass(start, size, backward, false), ct)
            .ConfigureAwait(false);
        if (found is null)
        {
            wrapped = true;
            found = await NextShownAsync(query, rows, backward ? long.MaxValue : 0, 0, backward,
                progress.Pass(start, size, backward, true), ct).ConfigureAwait(false);
        }
        if (found is not { } f) return new Outcome(null, -1, wrapped, 0, false, highlighter);
        var shown = _doc.GetLine(f.Hit.Line, VisibleLineCache.MaxDisplayBytes);
        return new Outcome(f.Hit, f.Row, wrapped, shown.Text.Length, shown.IsTruncated, highlighter);
    }

    /// <summary>The next hit on a line the rows show, with its row; hits on hidden lines are skipped.</summary>
    private async Task<(SearchHit Hit, long Row)?> NextShownAsync(SearchQuery query, IRowSource rows, long line, int ch,
        bool backward, IProgress<long> reached, CancellationToken ct)
    {
        while (true)
        {
            var hit = await _engine.FindNextAsync(_doc, query, line, ch, backward, ct, reached).ConfigureAwait(false);
            if (hit is not { } h) return null;
            if (rows is FoldingRowSource && Reveal is not null) return (h, -1);   // revealed before it is selected
            long row = rows.RowOfLine(h.Line);
            if (row >= 0 && rows.DocumentLine(row) == h.Line) return (h, row);
            // The line is not shown: continue past it (forward: from the next line; backward: before its start).
            if (backward) (line, ch) = (h.Line, 0);
            else if (h.Line == long.MaxValue) return null;
            else (line, ch) = (h.Line + 1, 0);
        }
    }

    /// <summary>UI thread: selects the match (clamped to the displayed part of its line) and sets the message.</summary>
    private void Apply(Outcome outcome, SearchQuery query, long version)
    {
        Highlighter = outcome.Highlighter;
        _highlighterQuery = query;
        if (outcome.Hit is not { } hit)
        {
            Message = NotFoundMessage;
            return;
        }
        int start = hit.MatchStart, end = hit.MatchStart + hit.MatchLength;
        bool beyond = false;
        if (outcome.Truncated && end > outcome.DisplayLength)
        {
            // Only the displayed part can be selected; a match starting after it leaves the caret at the marker.
            beyond = start >= outcome.DisplayLength;
            start = Math.Min(start, outcome.DisplayLength);
            end = outcome.DisplayLength;
        }
        var anchor = new TextPosition(outcome.Row, start);
        var caret = new TextPosition(outcome.Row, end);
        _select(anchor, caret);
        _last = new LastMatch(version, hit, anchor, caret);
        Message = beyond ? BeyondDisplayMessage : outcome.Wrapped ? WrappedMessage : null;
    }

    /// <summary>How much of the file a find next / previous has searched: a fraction of the file's bytes, from the start
    /// position to the end (backward: to the start) and then, wrapped, from the other end back to the start position;
    /// -1 until the scan of a range reports. Written on the thread pool, read on the UI thread.</summary>
    internal sealed class SearchProgress
    {
        private double _fraction = -1;

        public double Fraction => Volatile.Read(ref _fraction);

        /// <summary>The receiver of the offsets reached by one pass: the first from <paramref name="start"/>, or the
        /// wrapped one.</summary>
        public IProgress<long> Pass(long start, long size, bool backward, bool wrapped) => new Reached(offset =>
        {
            if (size <= 0) return;
            long done = backward
                ? (wrapped ? start + (size - offset) : start - offset)
                : (wrapped ? size - start + offset : offset - start);
            Volatile.Write(ref _fraction, Math.Clamp((double)done / size, 0, 1));
        });

        private sealed class Reached(Action<long> report) : IProgress<long>
        {
            public void Report(long value) => report(value);
        }
    }
}
