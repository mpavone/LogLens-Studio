using LogLens.Core.Viewing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using LogLens.Core.Documents;
using LogLens.Core.Search;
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
/// </remarks>
public partial class SearchViewModel : ObservableObject
{
    public const string WrappedMessage = "Search wrapped";
    public const string NotFoundMessage = "Not found";
    public const string SearchingMessage = "Searching…";
    public const string BeyondDisplayMessage = "Match is beyond the displayed part of a long line";

    /// <summary>A search running longer than this shows <see cref="SearchingMessage"/>.</summary>
    internal static readonly TimeSpan SearchingDelay = TimeSpan.FromMilliseconds(200);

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
        if (_status.Search == SearchingMessage) _status.Search = null;
    }

    /// <summary>False in the CSV grid mode (Task 9 routes the search to the grid): the bar cannot be opened and
    /// nothing is searched.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(FindNextCommand), nameof(FindPreviousCommand))]
    private bool _isEnabled = true;

    [RelayCommand(CanExecute = nameof(IsEnabled))]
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
        Message = null;
    }

    [RelayCommand(CanExecute = nameof(IsEnabled), AllowConcurrentExecutions = true)]
    private Task FindNext() => FindNextAsync();

    [RelayCommand(CanExecute = nameof(IsEnabled), AllowConcurrentExecutions = true)]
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
        var rows = _rows();
        long version = rows.Version;
        var (fromLine, fromChar) = StartPosition(rows, version, backward);

        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        IsSearching = true;
        Error = null;
        Message = null;
        DispatcherTimer.RunOnce(() =>
        {
            if (_cts == cts) _status.Search = SearchingMessage;
        }, SearchingDelay);
        try
        {
            var reuse = _highlighterQuery == query ? Highlighter : null;
            // Not Task.Run(…, ct): the token source is disposed below only after the work stopped using it.
            var outcome = await Task.Run(() => SearchAsync(query, reuse, rows, fromLine, fromChar, backward, ct), CancellationToken.None);
            if (ct.IsCancellationRequested || _rows() != rows || rows.Version != version) return;   // superseded
            Apply(outcome, query, version);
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
            if (_cts == cts)
            {
                _cts = null;
                IsSearching = false;
                if (_status.Search == SearchingMessage) _status.Search = Message;
            }
            cts.Dispose();
        }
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
        int fromChar, bool backward, CancellationToken ct)
    {
        // A new query is validated here, before the engine (which compiles it again) runs.
        highlighter ??= TextMatcher.Create(query with { RegexTimeout = HighlightRegexTimeout });
        bool wrapped = false;
        var found = await NextShownAsync(query, rows, fromLine, fromChar, backward, ct).ConfigureAwait(false);
        if (found is null)
        {
            wrapped = true;
            found = await NextShownAsync(query, rows, backward ? long.MaxValue : 0, 0, backward, ct).ConfigureAwait(false);
        }
        if (found is not { } f) return new Outcome(null, -1, wrapped, 0, false, highlighter);
        var shown = _doc.GetLine(f.Hit.Line, VisibleLineCache.MaxDisplayBytes);
        return new Outcome(f.Hit, f.Row, wrapped, shown.Text.Length, shown.IsTruncated, highlighter);
    }

    /// <summary>The next hit on a line the rows show, with its row; hits on hidden lines are skipped.</summary>
    private async Task<(SearchHit Hit, long Row)?> NextShownAsync(SearchQuery query, IRowSource rows, long line, int ch,
        bool backward, CancellationToken ct)
    {
        while (true)
        {
            var hit = await _engine.FindNextAsync(_doc, query, line, ch, backward, ct).ConfigureAwait(false);
            if (hit is not { } h) return null;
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
}
