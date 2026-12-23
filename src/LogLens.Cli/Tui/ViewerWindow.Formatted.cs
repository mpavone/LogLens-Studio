using System.Diagnostics;
using System.Globalization;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Folding;
using LogLens.Core.Formatting;
using LogLens.Core.Search;
using LogLens.Core.Settings;
using Terminal.Gui.App;
using Terminal.Gui.Input;

namespace LogLens.Cli.Tui;

/// <summary>
/// The formatted view of the viewer (<c>P</c>, <c>-P</c>, <c>E</c>, <c>r</c>), as in the Studio
/// (MainWindowViewModel.Formatted.cs): JSON, JSON Lines and XML show a new <see cref="ViewerModel"/> over a
/// <see cref="FormattingSession"/>'s copy in place of the source's; YAML stays on the source's model with colours and
/// a background check. The top line is kept both ways: JSON and XML through the source byte offset of the top line's
/// first token and the copy's exact <see cref="PositionMap"/>, JSON Lines through the <see cref="RecordMap"/>; when the
/// formatter has not reached the line yet, the view goes there as soon as the copy has it (unless the user moved
/// meanwhile). Search and filter are kept per view. Switching back keeps a complete JSON or XML copy for reuse
/// within this viewer.
/// <para><b>Threading.</b> Everything here runs on the UI thread; detection and the first token's offset are read on
/// the thread pool, then the rest is handed back with <see cref="IApplication.Invoke(Action)"/>. A second <c>P</c>
/// before the first one was applied cancels it.</para>
/// </summary>
internal sealed partial class ViewerWindow
{
    private readonly FormattedViewSettings _settings;
    private readonly CancellationTokenSource _formattedCts = new();   // error searches; cancelled at dispose
    private readonly List<Task> _disposals = [];                      // formatted views being disposed
    private FormattedViewState? _formatted;
    private int _toggleGeneration;           // a pending toggle of an older generation does nothing
    private bool _toggling;                  // a toggle (or a reformat) is reading the source on the thread pool
    private ViewerModel.SearchState? _formattedSearch;   // the search and filter of the last formatted view
    private Func<long?>? _pendingTop;        // gives the formatted line to put on top; null result: not known yet
    private long? _pendingLine;              // what it gave, waiting for the copy to have that line
    private long _pendingSourceLine;         // the source line it stands for
    private long? _pendingSourceOffset;      // and the source offset (JSON, XML)
    private FormattedViewState? _lastErrorView;   // the view whose error line E visited last …
    private long _lastErrorLine = -1;             // … and that line
    private CsvColumnModel? _columns;             // the CSV / TSV column view shown
    private (SearchQuery? Query, bool Backward) _columnsSearch;   // the search of the last column view

    /// <summary>The formatted view is shown (JSON, JSON Lines, XML over a copy; YAML in place; CSV / TSV as columns).</summary>
    internal bool IsFormatted => _formatted is not null || _columns is not null;

    /// <summary>The model shown now: the source's, or the formatted view's.</summary>
    internal ViewerModel Current => _model;

    /// <summary>The formatted view's state (test seam; Tasks 5–7 build on it).</summary>
    internal FormattedViewState? Formatted => _formatted;

    /// <summary>The view whose error line <c>E</c> visited last (test seam).</summary>
    internal FormattedViewState? LastErrorView => _lastErrorView;

    /// <summary>Test seam: awaited by <c>E</c> after its search for the next error line, before it goes there.</summary>
    internal Func<Task>? AfterErrorFind { get; set; }

    /// <summary>The CSV / TSV column view shown; null otherwise (test seam).</summary>
    internal CsvColumnModel? Columns => _columns;

    /// <summary><c>P</c>: the formatted view of the source, or back to the source. With the feature off or a plain
    /// text file, a notice says why nothing happens.</summary>
    internal Task ToggleFormattedAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (_formatted is not null) return ShowSourceAsync(keepForReuse: true);
        if (_columns is not null) return ShowTextFromColumns();
        if (_toggling)
        {
            CancelToggle();   // the second P of two in a row: stay on the source
            return Task.CompletedTask;
        }
        if (!_settings.Enabled)
        {
            _model.Notice = ViewerModel.FormattedOffNotice;
            return Task.CompletedTask;
        }
        long line = _source.TopLine;
        if (line < 0) line = Math.Max(0, _source.Document.LineCount - 1);   // end mode: the last line
        return ShowFormattedAsync(line, sourceOffset: null, search: _formattedSearch);
    }

    /// <summary>Detects the format and reads the first token's offset of <paramref name="sourceLine"/> on the thread
    /// pool (unless <paramref name="sourceOffset"/> is given), then shows the formatted view on the UI thread.</summary>
    private async Task ShowFormattedAsync(long sourceLine, long? sourceOffset, ViewerModel.SearchState? search)
    {
        int generation = ++_toggleGeneration;
        _toggling = true;
        var doc = _source.Document;
        FormatDetection format;
        long offset;
        CsvDialect? dialect;
        try
        {
            (format, offset, dialect) = await Task.Run(() =>
            {
                var detected = FormatDetector.Detect(doc, doc.Path);   // reads at most 64 KiB
                bool csv = detected.Format is DocumentFormat.Csv or DocumentFormat.Tsv;
                long at = sourceOffset ?? (detected.Format is DocumentFormat.Json or DocumentFormat.Xml || csv
                    ? FirstTokenOffset(doc, sourceLine) : 0);
                // The delimiter detected, with the header choice for it (64 KiB again).
                var found = csv ? FormatDetector.DetectCsvDialect(doc, DelimiterOf(detected)) : null;
                return (detected, at, found);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            (format, offset, dialect) = (new FormatDetection(DocumentFormat.Text), 0, null);
        }
        await OnUiAsync(() =>
        {
            if (generation != _toggleGeneration || _disposed) return;
            _toggling = false;
            Apply(format, sourceLine, offset, search, dialect);
        }).ConfigureAwait(false);
    }

    private void CancelToggle()
    {
        _toggleGeneration++;
        _toggling = false;
    }

    /// <summary>UI thread: shows the formatted view of <paramref name="format"/> (replacing a formatted view shown, on
    /// a reformat), or the notice why there is none.</summary>
    private void Apply(FormatDetection format, long sourceLine, long sourceOffset, ViewerModel.SearchState? search,
        CsvDialect? dialect = null)
    {
        switch (format.Format)
        {
            case DocumentFormat.Json or DocumentFormat.JsonLines or DocumentFormat.Xml:
                ShowSession(format, sourceLine, sourceOffset, search);
                break;
            case DocumentFormat.Yaml when _formatted is null:
                ShowYaml();
                break;
            case DocumentFormat.Csv or DocumentFormat.Tsv when _formatted is null:
                ShowColumns(dialect ?? new CsvDialect(DelimiterOf(format), '"', format.HasHeader), sourceOffset);
                break;
            default:
                if (_formatted is not null) Observe(ShowSourceAsync(keepForReuse: false));   // reformat: no longer formattable
                _model.Notice = ViewerModel.NoFormatNotice;
                break;
        }
    }

    private void ShowSession(FormatDetection format, long sourceLine, long sourceOffset, ViewerModel.SearchState? search)
    {
        FormattingSession session;
        try
        {
            session = FormattingSession.Start(_source.Document, format, new FormatOptions(_settings.Indent),
                new FormattingLimits(MaxTempBytes: (long)(_settings.MaxTempGiB * (1L << 30))));
        }
        catch (InsufficientSpaceException ex)
        {
            _model.Notice = ex.Message;
            return;
        }
        catch (Exception ex)
        {
            _model.Notice = "Cannot format: " + ex.Message;   // a key never ends in an unhandled exception
            return;
        }
        var previous = _formatted;
        if (previous is not null) Retire(previous, keepForReuse: false);   // a reformat

        var model = CopyModel(session);
        var state = FormattedViewState.ForSession(format.Format, session, _source, model, Post);
        _formatted = state;
        state.Updated += OnFormattedUpdated;
        state.CopyReplaced += OnFormattedCopyReplaced;
        Show(model);
        if (search is not null) Observe(model.RestoreSearchStateAsync(search));

        _pendingSourceLine = sourceLine;
        if (format.Format == DocumentFormat.JsonLines)
        {
            AwaitRecordOnTop(session, sourceLine, clamp: false);
        }
        else
        {
            var positions = session.Positions;
            _pendingSourceOffset = sourceOffset;
            _pendingTop = () =>
            {
                if (sourceOffset <= 0) return 0;
                // A line written after the offset proves the mapping final.
                if (!positions.HasPassed(sourceOffset) && !FormattedViewState.Ended(session)) return null;
                return positions.ExactFormattedLineOf(sourceOffset);
            };
        }
        _pendingLine = null;
        state.Start();
        ContinuePendingTop(resolve: true);
    }

    /// <summary>A model over <paramref name="session"/>'s copy (as it is now) at the log area's size, folding over the
    /// copy's ".depth" companion (nothing collapsed: a new copy starts unfolded).</summary>
    private ViewerModel CopyModel(FormattingSession session)
    {
        var model = new ViewerModel(session.Copy, Math.Max(0, LogView.Viewport.Height), Math.Max(0, LogView.Viewport.Width))
        {
            DisplayName = Path.GetFileName(_source.Document.Path),
            Records = session.Records,
            FormattingEnded = () => session.StopReason is not null || session.Completion.IsCompleted || session.IsComplete,
            FollowsWith = session.Records is null ? null : _source.Document,   // JSON Lines: rotation is followed
        };
        StartCopyFolding(model, session);
        return model;
    }

    /// <summary>Folding of <paramref name="model"/> over its copy's ".depth" companion; none when the file cannot be
    /// opened.</summary>
    private static void StartCopyFolding(ViewerModel model, FormattingSession session)
    {
        bool follows = session.Records is not null;   // a JSON Lines session goes on following its source
        var copy = model.Document;
        try
        {
            model.StartFolding(new CopyDepthSource(copy.Path + ".depth", copy,
                () => session.StopReason is not null || session.Completion.IsCompleted || (!follows && session.IsComplete)),
                FoldKind.Closing);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // No depths: this view does not fold.
        }
    }

    /// <summary>JSON Lines: the record of <paramref name="sourceLine"/> goes on top once the copy has it (line 0 if it
    /// will not come; with <paramref name="clamp"/>, the last record when the line is past the records).</summary>
    private void AwaitRecordOnTop(FormattingSession session, long sourceLine, bool clamp)
    {
        var records = session.Records;
        _pendingSourceLine = sourceLine;
        _pendingSourceOffset = null;
        _pendingLine = null;
        _pendingTop = () =>
        {
            if (records is null || sourceLine < 0) return 0;
            long line = records.FirstLineOfSourceLine(sourceLine);
            if (line >= 0) return line;
            if (!FormattedViewState.Ended(session)) return null;
            if (clamp && records.Count > 0)
            {
                long last = records.RangeOf(records.Count - 1).First;
                if (sourceLine > records.SourceLineOf(last)) return last;
            }
            return 0;
        };
    }

    /// <summary>UI thread, JSON Lines: the session restarted on a new copy (the source was reloaded, rotated or
    /// deleted). As the Studio: a new model over it, at the record of the same source line (or following, at its end),
    /// with the same search and filter; the old model is disposed, the session stays.</summary>
    private void OnFormattedCopyReplaced(FormattedViewState state)
    {
        if (!ReferenceEquals(_formatted, state) || state.Session is not { } session) return;
        var old = state.Shown;
        long sourceLine = TopSourceLine(state);
        bool follow = old.Follow;
        var search = old.CaptureSearchState();
        ClearPendingTop();
        var model = CopyModel(session);
        state.ReplaceShown(model);
        bool shown = ReferenceEquals(_model, old);
        if (shown) Show(model);
        Observe(model.RestoreSearchStateAsync(search));
        if (ReferenceEquals(_lastErrorView, state)) _lastErrorLine = -1;
        if (follow) model.Follow = true;   // the end of the new copy
        else
        {
            AwaitRecordOnTop(session, sourceLine, clamp: true);
            ContinuePendingTop(resolve: true);
        }
        RetireModel(old);
    }

    /// <summary>Disposes a model over a copy the session has closed, on the thread pool.</summary>
    private void RetireModel(ViewerModel model)
    {
        var task = Task.Run(model.Dispose);
        lock (_disposals)
        {
            _disposals.RemoveAll(t => t.IsCompleted);
            _disposals.Add(task);
        }
    }

    private void ShowYaml()
    {
        var state = FormattedViewState.ForYaml(_source, Post);
        _formatted = state;
        state.Updated += OnFormattedUpdated;
        LogView.Colorizer = _model.Colorizer;
        _source.StartFolding(YamlDepthIndex.Start(_source.Document), FoldKind.Indented);
        state.Start();
    }

    /// <summary>Back to the source's model at the place shown; the formatted view is disposed off the UI thread (a
    /// complete, unchanged JSON or XML copy kept for reuse when <paramref name="keepForReuse"/>).</summary>
    private Task ShowSourceAsync(bool keepForReuse)
    {
        CancelToggle();   // a reformat in progress
        if (_formatted is not { } state) return Task.CompletedTask;
        if (state.Session is null)
        {
            state.Updated -= OnFormattedUpdated;
            state.Detach();   // YAML: the source model loses its colours and marks
            _source.StopFolding();   // and its folding
            _formatted = null;
            _model.Notice = null;   // e.g. the last E's error text
            LogView.Colorizer = _model.Colorizer;
            return Task.CompletedTask;
        }
        long line = TopSourceLine(state);
        _formattedSearch = state.Shown.CaptureSearchState();
        ClearPendingTop();
        var task = Retire(state, keepForReuse);
        _formatted = null;
        Show(_source);
        GoToLine(line + 1);
        return task;
    }

    /// <summary>Stops listening to <paramref name="state"/> and disposes its model and session on the thread pool.</summary>
    private Task Retire(FormattedViewState state, bool keepForReuse)
    {
        state.Updated -= OnFormattedUpdated;
        state.CopyReplaced -= OnFormattedCopyReplaced;
        state.Detach();
        var model = state.Shown;
        if (model.FollowsWith is { } source) source.Follow = _source.Follow;   // the source view's own choice again
        var task = Task.Run(async () =>
        {
            model.Dispose();   // before its document, which the session owns
            await state.DisposeSessionAsync(keepForReuse).ConfigureAwait(false);
        });
        lock (_disposals)
        {
            _disposals.RemoveAll(t => t.IsCompleted);
            _disposals.Add(task);
        }
        return task;
    }

    /// <summary>Shows <paramref name="model"/> in the views (line numbers carried over) and follows its changes.</summary>
    private void Show(ViewerModel model)
    {
        if (ReferenceEquals(model, _model)) return;
        _model.Changed -= OnModelChanged;
        model.ShowLineNumbers = _model.ShowLineNumbers;
        _model = model;
        LogView.Model = model;
        _status.Model = model;
        _list.Model = model;
        LogView.Colorizer = model.Colorizer;
        _revealed = null;
        _statusText = null;
        model.Changed += OnModelChanged;
        LogView.SetNeedsDraw();
        _status.SetNeedsDraw();
    }

    /// <summary>The source line at the top of the formatted view (JSON Lines through the records, else through the
    /// copy's offsets); while a top line is still awaited, the line it stands for.</summary>
    private long TopSourceLine(FormattedViewState state)
    {
        if (_pendingTop is not null) return Math.Max(0, _pendingSourceLine);
        var shown = state.Shown;
        long top = shown.TopLine;
        if (top < 0) top = Math.Max(0, shown.Document.LineCount - 1);
        // The shown model's records: after a restart the session's are of a new copy already.
        if (shown.Records?.SourceLineOf(top) is >= 0 and var record) return record;
        long offset = state.Session!.Positions.ExactSourceOffsetOf(top);
        return Math.Max(0, _source.Document.LineAtOffset(offset));
    }

    /// <summary>The source offset at the top of the formatted view; while a top line is awaited, the one it maps.</summary>
    private long TopSourceOffset(FormattedViewState state)
    {
        if (_pendingTop is not null && _pendingSourceOffset is { } pending) return pending;
        long top = Math.Max(0, state.Shown.TopLine);
        return state.Session!.Positions.ExactSourceOffsetOf(top);
    }

    /// <summary><c>r</c>: formats a JSON or XML source again (it changed, or writing stopped), keeping the place.</summary>
    private void Reformat()
    {
        if (_formatted is not { Session: { } session } state || state.Format == DocumentFormat.JsonLines || _toggling) return;
        if (!(session.IsStale || session.StopReason is not null || session.Completion.IsFaulted)) return;
        long offset = TopSourceOffset(state);
        long line = Math.Max(0, _source.Document.LineAtOffset(offset));
        ClearPendingTop();
        Observe(ShowFormattedAsync(line, offset, state.Shown.CaptureSearchState()));
    }

    /// <summary><c>E</c>: the next format error line, wrapping around (JSON, JSON Lines and XML: the next "⚠ " line
    /// of the copy; YAML: the next error of the check). "Next" is after the error <c>E</c> visited last while that line
    /// is still on screen (the last page keeps its top, so several errors can share one), else after the top line. The
    /// notice names the line.</summary>
    private async Task NextFormatErrorAsync()
    {
        if (_formatted is not { } state) return;
        var model = state.Shown;
        long top = Math.Max(0, model.TopLine);
        long after = top;   // the next error is on a line after this one
        if (ReferenceEquals(_lastErrorView, state) && _lastErrorLine >= top && _lastErrorLine < top + Math.Max(1, model.Height))
            after = _lastErrorLine;
        var c = CultureInfo.InvariantCulture;
        if (state.Session is not { } session)
        {
            var errors = state.YamlErrors;
            if (errors.Count == 0)
            {
                model.Notice = ViewerModel.NoFormatErrorsNotice;
                return;
            }
            var error = errors.FirstOrDefault(e => e.Line > after, errors[0]);
            Visited(state, error.Line);
            await model.GoToDocumentLineAsync(error.Line, CancellationToken.None).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (ReferenceEquals(_formatted, state))
                    model.Notice = string.Create(c,
                        $"YAML error at line {error.Line + 1:N0}, column {error.Column + 1:N0}: {error.Message}");
            }).ConfigureAwait(false);
            return;
        }
        if (session.ErrorCount == 0)
        {
            model.Notice = ViewerModel.NoFormatErrorsNotice;
            return;
        }
        SearchHit? hit;
        try
        {
            var engine = new SearchEngine();
            var query = new SearchQuery("^⚠ ", SearchMode.Regex);
            var ct = _formattedCts.Token;
            hit = await engine.FindNextAsync(model.Document, query, after + 1, 0, ct: ct).ConfigureAwait(false)
                  ?? await engine.FindNextAsync(model.Document, query, 0, 0, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            return;   // closed or switched meanwhile
        }
        if (AfterErrorFind is { } wait) await wait().ConfigureAwait(false);
        // Back on the UI thread; nothing when the view was switched or rebuilt meanwhile.
        bool StillShown() => ReferenceEquals(_formatted, state) && ReferenceEquals(state.Shown, model);
        Task? go = null;
        await OnUiAsync(() =>
        {
            if (!StillShown()) return;
            if (hit is not { } found)
            {
                model.Notice = ViewerModel.NoFormatErrorsNotice;
                return;
            }
            Visited(state, found.Line);
            go = model.GoToDocumentLineAsync(found.Line, CancellationToken.None);
        }).ConfigureAwait(false);
        if (go is null || hit is not { } at) return;
        await go.ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            if (StillShown()) model.Notice = string.Format(c, ViewerModel.FormatErrorAtFormat, at.Line + 1);
        }).ConfigureAwait(false);
    }

    private void Visited(FormattedViewState state, long line)
    {
        _lastErrorView = state;
        Volatile.Write(ref _lastErrorLine, line);
    }

    // ---- the CSV / TSV column view ----

    /// <summary>Shows the records of the source as columns, the record of <paramref name="sourceOffset"/> (the top
    /// line's) on top once indexed, with the search of the last column view.</summary>
    private void ShowColumns(CsvDialect dialect, long sourceOffset)
    {
        CsvColumnModel columns;
        try
        {
            columns = new CsvColumnModel(_source.Document, dialect, Math.Max(0, LogView.Viewport.Height),
                Math.Max(0, LogView.Viewport.Width), Path.GetFileName(_source.Document.Path), sourceOffset);
        }
        catch (ArgumentException ex)
        {
            _model.Notice = "Cannot show columns: " + ex.Message;
            return;
        }
        columns.RestoreSearch(_columnsSearch.Query, _columnsSearch.Backward);
        _columns = columns;
        _source.Notice = null;
        columns.Changed += OnModelChanged;
        _columnsView.Model = columns;
        _columnsView.Visible = true;
        LogView.Visible = false;
        _statusText = null;
        _status.TextFor = columns.StatusTextFor;
        _status.SetNeedsDraw();
    }

    /// <summary>Back to the text with the top row's record's first source line on top; the column view's index is
    /// disposed on the thread pool.</summary>
    private Task ShowTextFromColumns()
    {
        if (_columns is not { } columns) return Task.CompletedTask;
        long line = -1;   // -1: the text keeps its own place
        try
        {
            long record = columns.TopRecord();
            if (record >= 0) line = _source.Document.LineAtOffset(columns.Index.RecordStart(record));
        }
        catch (ArgumentOutOfRangeException)
        {
            // Rebuilt meanwhile (a reload): the record is gone.
        }
        _columnsSearch = columns.SearchState;
        columns.Changed -= OnModelChanged;
        _columns = null;
        _columnsView.Visible = false;
        _columnsView.Model = null;
        LogView.Visible = true;
        _statusText = null;
        _status.TextFor = null;
        _status.SetNeedsDraw();
        LogView.SetNeedsDraw();
        if (line >= 0) GoToLine(line + 1);
        return RetireColumns(columns);
    }

    private Task RetireColumns(CsvColumnModel columns)
    {
        var task = Task.Run(columns.Dispose);   // waits for the index run to stop
        lock (_disposals)
        {
            _disposals.RemoveAll(t => t.IsCompleted);
            _disposals.Add(task);
        }
        return task;
    }

    /// <summary>The keys of the column view; false for keys without a command there.</summary>
    private bool ColumnCommand(CsvColumnModel columns, Key key, int ch, long count)
    {
        if (key == Key.CursorDown || key == Key.Enter) columns.ScrollRows(1);
        else if (key == Key.CursorUp) columns.ScrollRows(-1);
        else if (key == Key.PageDown || key == Key.Space) columns.ScrollPages(1);
        else if (key == Key.PageUp) columns.ScrollPages(-1);
        else if (key == Key.Home) columns.GoToStart();
        else if (key == Key.End) columns.GoToEnd();
        else if (key == Key.CursorLeft) columns.ScrollColumns(-1);
        else if (key == Key.CursorRight) columns.ScrollColumns(1);
        else if (key == Key.F1) _help.Open();
        else if (key == Key.Esc) RequestStop();
        else if (key.IsCtrl || key.IsAlt) return false;
        else
        {
            switch (ch)
            {
                case 'j': columns.ScrollRows(1); break;
                case 'k': columns.ScrollRows(-1); break;
                case 'f': columns.ScrollPages(1); break;
                case 'b': columns.ScrollPages(-1); break;
                case 'd': columns.ScrollPages(0.5); break;
                case 'u': columns.ScrollPages(-0.5); break;
                case 'g' when count >= 0: columns.GoToRow(count); break;
                case 'g': columns.GoToStart(); break;
                case 'G': columns.GoToEnd(); break;
                case ':': OpenPrompt(PromptKind.GoToLine); break;
                case '/': OpenPrompt(PromptKind.SearchForward); break;
                case '?': OpenPrompt(PromptKind.SearchBackward); break;
                case '&': columns.Notice = CsvColumnModel.FilterNotice; break;
                case 'n': Observe(columns.NextMatchAsync(reverse: false, CancellationToken.None)); break;
                case 'N': Observe(columns.NextMatchAsync(reverse: true, CancellationToken.None)); break;
                case 'F': columns.Follow = true; break;
                case 'P': Observe(ToggleFormattedAsync()); break;
                case 'h': _help.Open(); break;
                case 'q': RequestStop(); break;
                default: return false;
            }
        }
        return true;
    }

    /// <summary>A prompt submitted in the column view: <c>:N</c> goes to row N, <c>/</c> and <c>?</c> search the cells.</summary>
    private void SubmitColumns(CsvColumnModel columns, PromptKind kind, string text, SearchOptions options)
    {
        switch (kind)
        {
            case PromptKind.GoToLine:
                if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long row)) columns.GoToRow(row);
                break;
            case PromptKind.SearchForward or PromptKind.SearchBackward:
                Observe(columns.SearchAsync(text, kind == PromptKind.SearchBackward, options, CancellationToken.None));
                break;
        }
    }

    /// <summary>The delimiter of a CSV / TSV detection (a tab for TSV, a comma when none was found).</summary>
    private static char DelimiterOf(FormatDetection format) =>
        format.Delimiter != '\0' ? format.Delimiter : format.Format == DocumentFormat.Tsv ? '\t' : ',';

    // ---- the awaited top line ----

    private void OnFormattedUpdated()
    {
        _formatted?.Shown.RefreshFoldDepths();   // the formatter may have written more depths, or ended
        ContinuePendingTop(resolve: true);
    }

    /// <summary>UI thread, on every change of the shown model: the formatted view looks for new error lines and for the
    /// awaited top line.</summary>
    private void OnShownModelChanged()
    {
        _formatted?.OnShownChanged();
        ContinuePendingTop(resolve: false);
    }

    /// <param name="resolve">Ask the maps (they read the offsets file): on session updates only; a change of the copy
    /// only checks whether it has the line already known.</param>
    private void ContinuePendingTop(bool resolve)
    {
        if (_pendingTop is not { } resolver || _formatted is not { } state) return;
        if (_pendingLine is null && resolve) _pendingLine = resolver();
        if (_pendingLine is not { } line) return;
        if (line > 0 && line >= state.Shown.Document.LineCount) return;   // not read by the copy's document yet
        ClearPendingTop();
        GoToDocumentLine(line);
    }

    private void ClearPendingTop()
    {
        _pendingTop = null;
        _pendingLine = null;
        _pendingSourceOffset = null;
    }

    // ---- helpers ----

    /// <summary>Thread pool: the byte offset of the first non-blank char of <paramref name="line"/> (its start when
    /// blank or unknown; the line is read up to 64 KiB). As the Studio's.</summary>
    internal static long FirstTokenOffset(ITextDocument doc, long line)
    {
        if (!doc.TryGetLine(Math.Max(0, line), out var text)) return 0;
        int blanks = 0;
        while (blanks < text.Text.Length && char.IsWhiteSpace(text.Text[blanks])) blanks++;
        if (blanks == text.Text.Length) blanks = 0;
        return Math.Max(0, text.StartOffset) + (long)blanks * doc.Encoding.CodeUnitSize;
    }

    /// <summary>Any thread: runs <paramref name="action"/> on the UI loop (nothing once the application has ended).</summary>
    private void Post(Action action)
    {
        try
        {
            _app.Invoke(() =>
            {
                if (!_disposed) action();
            });
        }
        catch (Exception ex) when (ex is NotInitializedException or ObjectDisposedException or InvalidOperationException)
        {
            // The application has ended.
        }
    }

    /// <summary><see cref="Post"/> with a task that completes once <paramref name="action"/> ran (or failed).</summary>
    private Task OnUiAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                action();
                done.TrySetResult();
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>Window disposal: the formatted view goes, with its copy and any copy kept for reuse of this source.</summary>
    private void DisposeFormatted()
    {
        CancelToggle();
        _formattedCts.Cancel();
        if (_formatted is { } state)
        {
            _formatted = null;
            Retire(state, keepForReuse: false);
        }
        if (_columns is { } columns)
        {
            _columns = null;
            columns.Changed -= OnModelChanged;
            RetireColumns(columns);
        }
        Task[] pending;
        lock (_disposals) pending = [.. _disposals];
        try
        {
            if (!Task.WaitAll(pending, TimeSpan.FromSeconds(10)))
                Trace.WriteLine("ViewerWindow: the formatted view did not stop in time");
        }
        catch (AggregateException ex)
        {
            Trace.WriteLine($"ViewerWindow: disposing the formatted view failed: {ex}");
        }
        FormattingSession.DiscardKeptCopy(_source.Document.Path);
    }
}
