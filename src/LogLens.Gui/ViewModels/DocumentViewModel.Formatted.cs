using System.Collections.Immutable;
using System.Globalization;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Search;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The formatted view of a tab: a tab over a <see cref="FormattingSession"/>'s copy, shown in place of the source tab
/// (<see cref="FormattedFrom"/>, which stays alive meanwhile). Its status shows the formatting state; its top line can
/// wait for the formatter to reach it (<see cref="ShowAtTopWhenReady"/>). The main window switches between the two.
/// </summary>
public partial class DocumentViewModel
{
    public const string FormattedTitleSuffix = " · formatted";
    public const string StaleNotice = "Source changed — reformat (F5)";
    public const string NoFormatErrorsNotice = "No format errors";
    public const string WithCommentsLabel = "JSON (with comments)";

    private static readonly SearchQuery ErrorLineQuery = new("^⚠ ", SearchMode.Regex);

    private Func<long?>? _pendingTop;   // gives the formatted line to show at the top; null while not known yet
    private long? _pendingLine;         // what _pendingTop gave, waiting for the copy document to reach it
    private long? _pendingSourceOffset; // the source offset _pendingTop maps (the place it stands for)
    private long? _pendingSourceLine;   // or the source line whose record _pendingTop awaits (JSON Lines)
    private int _sessionUpdateQueued;
    private CancellationTokenSource? _errorSearch;

    /// <summary>What a formatted view keeps across switching (spec: search text, filter and bookmarks are per view).
    /// Bookmarks are formatted lines, restored only over the same copy; JSON Lines bookmarks are source lines
    /// (<paramref name="RecordBookmarks"/>), restored over any copy.</summary>
    internal sealed record FormattedViewState(string Pattern, bool Regex, bool MatchCase, bool WholeWord,
        SearchQuery? FindAllQuery, bool Filter, ImmutableSortedSet<long> Bookmarks, string CopyPath,
        ImmutableSortedSet<long> RecordBookmarks);

    /// <summary>Source tab: the state of its last formatted view, restored when it is shown again.</summary>
    internal FormattedViewState? SavedFormattedState { get; set; }

    /// <summary>Completes when the find-all (and filter) of a restored state ran (tests).</summary>
    internal Task ViewStateRestored { get; private set; } = Task.CompletedTask;

    /// <summary>Formatted tab: the source was reloaded or rotated since; the main window formats it again.</summary>
    internal bool SourceReplaced { get; set; }

    /// <summary>The source tab when this tab shows its formatted copy; null for an ordinary tab.</summary>
    public DocumentViewModel? FormattedFrom { get; }

    /// <summary>The session whose copy this tab shows (it owns <see cref="Document"/>); null for an ordinary tab.</summary>
    public FormattingSession? Session { get; }

    /// <summary>The position map of this tab's copy (a JSON Lines restart gives the session a new one).</summary>
    internal PositionMap? CopyPositions { get; private set; }

    /// <summary>The syntax colouring of this tab's text: the formatted format's colorizer, the YAML colorizer in the YAML
    /// view; null for an ordinary tab.</summary>
    public ISyntaxColorizer? Colorizer
    {
        get => _colorizer;
        private set => SetProperty(ref _colorizer, value);
    }

    private ISyntaxColorizer? _colorizer;

    /// <summary>JSON Lines: the records of this tab's copy; null otherwise.</summary>
    internal RecordMap? CopyRecords { get; private set; }

    /// <summary>Raised on the UI thread after the session changed (progress, end, stop, staleness, a new copy).</summary>
    internal event EventHandler? FormattedStateChanged;

    /// <summary>A formatted tab of <paramref name="source"/> over <paramref name="session"/>'s current copy;
    /// <paramref name="sourceOwnFollow"/> is the source tab's own Follow (see <see cref="SourceOwnFollow"/>).</summary>
    internal static DocumentViewModel CreateFormatted(DocumentViewModel source, FormattingSession session, bool sourceOwnFollow) =>
        new(session.Copy, looksBinary: false, time: null, formattedFrom: source, session: session)
        {
            SourceOwnFollow = sourceOwnFollow,
        };

    /// <summary>JSON Lines formatted tab: <see cref="Follow"/> sets the source's Follow too.</summary>
    private bool FollowsSource => Session?.Records is not null;

    /// <summary>Formatted tab: the source tab's own Follow, which its document goes back to when this tab stops following
    /// or the source tab is shown again.</summary>
    internal bool SourceOwnFollow { get; private init; }

    /// <summary>The source tab's own Follow, as a new formatted tab in place of <paramref name="shown"/> keeps it.</summary>
    internal static bool SourceOwnFollowOf(DocumentViewModel shown) =>
        shown.FormattedFrom is not null ? shown.SourceOwnFollow : shown.Follow;

    private static readonly JsonColorizer JsonColors = new();
    private static readonly XmlColorizer XmlColors = new();

    /// <summary>The colorizer of a formatted <paramref name="format"/> (colorizers are stateless: shared).</summary>
    internal static ISyntaxColorizer? ColorizerFor(DocumentFormat? format) => format switch
    {
        DocumentFormat.Json or DocumentFormat.JsonLines => JsonColors,
        DocumentFormat.Xml => XmlColors,
        _ => null,
    };

    private void AttachSession(FormattingSession session)
    {
        CopyPositions = session.Positions;
        CopyRecords = session.Records;
        FindAll.Records = CopyRecords;
        Format = FormattedFrom!.Format;
        Colorizer = ColorizerFor(Format?.Format);
        IsFormatted = true;
        session.Changed += OnSessionChanged;
        FormattedFrom.ContentReplaced += OnSourceReplaced;
        StartCopyFolding(session);
        UpdateFormattedState();
    }

    private void DetachSession()
    {
        _errorSearch?.Cancel();
        ClearPendingTop();
        if (Session is { } session) session.Changed -= OnSessionChanged;
        if (FormattedFrom is { } source) source.ContentReplaced -= OnSourceReplaced;
    }

    private void OnSourceReplaced(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        SourceReplaced = true;
        FormattedStateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal FormattedViewState CaptureViewState() => new(Search.Pattern, Search.Regex, Search.MatchCase, Search.WholeWord,
        FindAll.Query, FilterEnabled, _bookmarks, Document.Path, _recordBookmarks);

    /// <summary>Applies a formatted view's state: the search bar's query, the find-all (then the filter) run again, and
    /// the bookmarks when this tab shows the same copy.</summary>
    internal void RestoreViewState(FormattedViewState state)
    {
        Search.Pattern = state.Pattern;
        Search.Regex = state.Regex;
        Search.MatchCase = state.MatchCase;
        Search.WholeWord = state.WholeWord;
        if (CopyRecords is not null) SetRecordBookmarks(state.RecordBookmarks);
        else if (state.CopyPath == Document.Path) SetBookmarks(state.Bookmarks);
        if (state.FindAllQuery is { } query) ViewStateRestored = RestoreFindAllAsync(query, state.Filter);
    }

    private async Task RestoreFindAllAsync(SearchQuery query, bool filter)
    {
        await FindAll.RunAsync(query);
        if (filter && !IsDisposed) FilterEnabled = true;
    }

    /// <summary>Any thread: one update at a time is queued to the UI thread (the session raises at most every 100 ms
    /// for progress).</summary>
    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || Interlocked.Exchange(ref _sessionUpdateQueued, 1) != 0) return;
        _dispatcher.Post(() =>
        {
            Volatile.Write(ref _sessionUpdateQueued, 0);
            if (!IsDisposed) UpdateFormattedState();
        });
    }

    private void UpdateFormattedState()
    {
        if (Session is not { } session) return;
        RefreshCopyDepths();   // the formatter may have ended: the depths are complete then
        Status.FormatLabel = session.HasComments ? WithCommentsLabel : StatusBarViewModel.LabelFor(Format);
        Status.Formatting = FormattingStatus(session);
        if (_recordBookmarks.Count != _bookmarks.Count) ShowRecordBookmarks();   // records formatted since
        UpdateRecordStatus();
        ContinueGoToLine();   // a go-to waiting for its record
        ContinuePendingTop(resolve: true);
        FormatLine.Retry(resolve: true);   // a Format Line panel waiting for its line
        FormattedStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The status bar text of a session; null when it completed without errors.</summary>
    internal static string? FormattingStatus(FormattingSession session)
    {
        if (session.StopReason is { } reason) return "Formatted view incomplete: " + reason;
        if (session.Completion.IsFaulted)
            return "Formatted view incomplete: " + (session.Completion.Exception?.InnerException?.Message ?? "error");
        if (session.IsStale) return StaleNotice;
        if (!session.IsComplete)
            return string.Create(CultureInfo.InvariantCulture, $"Formatting {(int)Math.Floor(Math.Clamp(session.Progress, 0, 1) * 100)}%");
        long errors = session.ErrorCount;
        return errors == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"Formatted with errors ({errors:N0})");
    }

    /// <summary>Formatting ended: complete, stopped or failed.</summary>
    internal static bool FormattingEnded(FormattingSession session) =>
        session.IsComplete || session.StopReason is not null || session.Completion.IsCompleted;

    /// <summary>Shows the line <paramref name="resolve"/> gives at the top, as soon as it gives one and the copy document
    /// has that line (it is asked again on every change of the session or the copy). Scrolling by the user cancels it.</summary>
    internal void ShowAtTopWhenReady(Func<long?> resolve)
    {
        _pendingTop = resolve;
        _pendingLine = null;
        ContinuePendingTop(resolve: true);
    }

    /// <param name="resolve">Ask the maps (they read the .offsets file): on session updates only (at most 10 per
    /// second); a change of the copy document only checks whether it reached the line already known.</param>
    private void ContinuePendingTop(bool resolve = false)
    {
        if (_pendingTop is not { } resolver) return;
        if (_pendingLine is null && resolve) _pendingLine = resolver();
        if (_pendingLine is not { } line) return;
        // The maps give lines already written: the copy document shows them once it has read that far.
        if (line > 0 && line >= Document.LineCount) return;
        ClearPendingTop();
        ShowLineAtTop(line);
    }

    private void ClearPendingTop()
    {
        _pendingTop = null;
        _pendingLine = null;
        _pendingSourceOffset = null;
        _pendingSourceLine = null;
    }

    /// <summary>The formatted line holding source byte <paramref name="sourceOffset"/>, once the formatter has passed it
    /// (or ended). Exact: through the copy's offsets file.</summary>
    internal Func<long?> LineAtSourceOffset(long sourceOffset)
    {
        _pendingSourceOffset = sourceOffset;
        _pendingSourceLine = null;
        return MapSourceOffset(sourceOffset);
    }

    /// <summary><see cref="LineAtSourceOffset"/> without awaiting it for the top line.</summary>
    private Func<long?> MapSourceOffset(long sourceOffset)
    {
        var session = Session!;
        var positions = CopyPositions!;
        return () =>
        {
            if (sourceOffset <= 0) return 0;
            // A line written after the offset proves the mapping final (the next line may share the offset: a
            // transcoded source gives every line of a window the window's start). Checked first: the lines up to
            // the offset are all written then, when the map is asked.
            if (!positions.HasPassed(sourceOffset) && !FormattingEnded(session)) return null;
            return positions.ExactFormattedLineOf(sourceOffset);
        };
    }

    /// <summary>JSON Lines: the first line of the record of source line <paramref name="sourceLine"/> (0 once the first
    /// pass ended without it).</summary>
    internal Func<long?> RecordOfSourceLine(long sourceLine)
    {
        _pendingSourceLine = sourceLine;
        _pendingSourceOffset = null;
        return MapRecordOfSourceLine(sourceLine);
    }

    /// <summary><see cref="RecordOfSourceLine"/> without awaiting it for the top line.</summary>
    private Func<long?> MapRecordOfSourceLine(long sourceLine)
    {
        var session = Session!;
        var records = CopyRecords;
        return () =>
        {
            if (sourceLine < 0 || records is null) return 0;
            long line = records.FirstLineOfSourceLine(sourceLine);
            return line >= 0 ? line : FormattingEnded(session) ? 0 : null;
        };
    }

    /// <summary>Puts document line <paramref name="line"/> at the top (the nearest shown row in the filtered view).</summary>
    internal void ShowLineAtTop(long line)
    {
        _restoreRow = null;
        var rows = Rows;
        long row = rows.RowOfLine(Math.Max(0, line));
        if (row < 0) row = Math.Max(0, rows.RowCount - 1);
        TopRow = row;
        UpdateRecordStatus();
        ScrollToRowRequested?.Invoke(this, row);
    }

    /// <summary>The document line at the top of the view (0 when empty).</summary>
    internal long TopLine
    {
        get
        {
            var rows = Rows;
            long count = rows.RowCount;
            if (count == 0) return 0;
            return Math.Max(0, rows.DocumentLine(Math.Clamp(TopRow, 0, count - 1)));
        }
    }

    /// <summary>Formatted tab: the source offset of the top line's token (exact); while a top line is still awaited, the
    /// place it stands for.</summary>
    internal long TopSourceOffset()
    {
        if (_pendingTop is not null && _pendingSourceOffset is { } offset) return offset;
        if (_pendingTop is not null && _pendingSourceLine is { } line)
            return FormattedFrom!.Document.TryGetLine(Math.Max(0, line), out var text, maxBytes: 1) ? Math.Max(0, text.StartOffset) : 0;
        return CopyPositions?.ExactSourceOffsetOf(TopLine) ?? 0;
    }

    /// <summary>Formatted tab: the source line of the top line (JSON Lines through the records, exact); while a top line
    /// is still awaited, the line it stands for.</summary>
    internal long TopSourceLine()
    {
        if (_pendingTop is not null && _pendingSourceLine is { } pendingLine) return Math.Max(0, pendingLine);
        if (_pendingTop is not null && _pendingSourceOffset is { } pendingOffset)
            return Math.Max(0, FormattedFrom!.Document.LineAtOffset(pendingOffset));
        return SourceLineOf(TopLine);
    }

    /// <summary>Formatted tab: the source line of formatted <paramref name="line"/> (JSON Lines through the records,
    /// exact; else through the offsets file).</summary>
    internal long SourceLineOf(long line)
    {
        if (CopyRecords?.SourceLineOf(line) is >= 0 and var record) return record;
        long sourceLine = FormattedFrom!.Document.LineAtOffset(CopyPositions?.ExactSourceOffsetOf(line) ?? 0);
        return sourceLine < 0 ? 0 : sourceLine;
    }

    /// <summary>Go › Next Format Error (F8): the next line starting with "⚠ " after the caret's line, wrapping around;
    /// searched off the UI thread.</summary>
    internal async Task NextFormatErrorAsync()
    {
        if (_yaml is { } check)
        {
            await NextYamlErrorAsync(check);
            return;
        }
        if (Session is not { } session) return;
        _errorSearch?.Cancel();
        if (session.ErrorCount == 0)
        {
            Status.Navigation = NoFormatErrorsNotice;
            return;
        }
        using var cts = new CancellationTokenSource();
        _errorSearch = cts;
        long caretLine = Math.Max(0, Rows.DocumentLine(SelectionCaret.Row));
        var engine = new SearchEngine();
        SearchHit? hit;
        try
        {
            hit = await engine.FindNextAsync(Document, ErrorLineQuery, caretLine + 1, 0, ct: cts.Token)
                  ?? await engine.FindNextAsync(Document, ErrorLineQuery, 0, 0, ct: cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_errorSearch, cts)) _errorSearch = null;   // disposed on return: no Cancel after that
        }
        if (IsDisposed || cts.IsCancellationRequested) return;
        if (hit is not { } found)
        {
            Status.Navigation = NoFormatErrorsNotice;
            return;
        }
        await GoToMatch(found.Line, 0, 0);   // a formatted line (GoToLine takes source lines in JSON Lines)
    }
}
