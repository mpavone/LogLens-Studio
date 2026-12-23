using System.Diagnostics;
using System.Globalization;
using LogLens.Core.Formatting;
using LogLens.Core.Settings;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace LogLens.Cli.Tui;

/// <summary>
/// The terminal viewer screen: <see cref="LogView"/> rows above one <see cref="StatusLine"/>, the
/// <see cref="PromptLine"/> over the status line while a prompt is open, and the key map (modeled on less; spec
/// "Keys"). Keys only call <see cref="ViewerModel"/> commands.
/// <para><b>Threading.</b> <see cref="ViewerModel.Changed"/> comes on any thread: it is marshalled to the UI loop with
/// <see cref="IApplication.Invoke(Action)"/> (coalesced: one queued redraw at a time), where a new current match is
/// scrolled into view horizontally and the views whose content changed are marked for redraw. Views are touched on the
/// UI thread only.</para>
/// <para><b>Redraw.</b> Over SSH every redraw costs bandwidth, and indexing a big file raises a change every few tens of
/// milliseconds that alters only numbers of the status line. So the log rows are redrawn only when what they show
/// changed (<see cref="LogView.IsStale"/>), and a status change in progress numbers alone (indexing %, line count,
/// filter count) is drawn at most every <see cref="StatusProgressInterval"/>; any other status change, or one that
/// comes with new rows, is drawn at once.</para>
/// </summary>
internal sealed partial class ViewerWindow : Runnable
{
    private ViewerModel _model;                     // the model shown (Current): the source's or the formatted view's
    private readonly ViewerModel _source;           // the source's model (not owned)
    private readonly IApplication _app;
    private readonly StatusLine _status;
    private readonly PromptLine _prompt;
    private readonly FindAllList _list;
    private readonly HelpView _help;
    private readonly CsvColumnView _columnsView;
    private readonly FormatLinePane _formatLine;
    private int _formatLineGeneration;              // a pending J of an older generation does nothing
    private long _count = -1;                       // N typed before a command (N g); -1 when none
    private bool _levelPending;                     // z was typed: a digit next sets the fold level
    private CancellationTokenSource? _goToCts;      // the go-to waiting for the index (Ctrl+C cancels it)
    private (long Line, int Start, int Length)? _revealed;   // the match last scrolled into view
    private int _redrawQueued;
    private bool _disposed;
    private string? _statusText, _statusSteady;   // the status last marked for redraw
    private long _statusAt;                       // when (Stopwatch timestamp)
    private bool _statusTimer;                    // a deferred status redraw is scheduled

    /// <param name="formattedView">The <c>formattedView</c> settings (the command reads them from the config
    /// directory; tests pass their own); null: the defaults.</param>
    public ViewerWindow(ViewerModel model, IApplication app, FormattedViewSettings? formattedView = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _source = model;
        _app = app ?? throw new ArgumentNullException(nameof(app));
        _settings = formattedView ?? new FormattedViewSettings();
        Width = Dim.Fill();
        Height = Dim.Fill();
        LogView = new LogView(model) { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(1) };
        _status = new StatusLine(model) { X = 0, Y = Pos.AnchorEnd(1), Width = Dim.Fill(), Height = 1 };
        _prompt = new PromptLine { X = 0, Y = Pos.AnchorEnd(1), Width = Dim.Fill(), Height = 1 };
        _list = new FindAllList(model, app) { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill() };
        _columnsView = new CsvColumnView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(1) };
        _formatLine = new FormatLinePane { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill() };
        _help = new HelpView(_settings.Enabled) { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill() };
        Add(LogView, _columnsView, _status, _prompt, _list, _formatLine, _help);
        _model.Changed += OnModelChanged;
    }

    /// <summary>Least time between two status redraws for progress numbers alone (4 per second).</summary>
    public static readonly TimeSpan StatusProgressInterval = TimeSpan.FromMilliseconds(250);

    public LogView LogView { get; }

    /// <summary>The status line (test seam).</summary>
    internal StatusLine Status => _status;

    /// <summary>The format line pane (test seam).</summary>
    internal FormatLinePane FormatLine => _formatLine;

    protected override bool OnKeyDown(Key key)
    {
        if (_help.IsOpen)
        {
            _help.Close();   // any key
            return true;
        }
        if (_formatLine.IsOpen)
        {
            _formatLine.HandleKey(key);   // every key: the view under it does not move
            if (!_formatLine.IsOpen)
            {
                LogView.SetNeedsDraw();
                _status.SetNeedsDraw();
            }
            return true;
        }
        if (_list.IsOpen) return ListKey(key);
        if (_prompt.IsOpen)
        {
            var kind = _prompt.Kind;
            if (_prompt.HandleKey(key) == PromptResult.Submitted) Submit(kind, _prompt.Input, _prompt.Options);
            _status.Visible = !_prompt.IsOpen;
            return true;
        }
        if (_columns is { Follow: true } following)
        {
            following.Follow = false;   // as below
            return true;
        }
        if (_model.Follow)
        {
            _model.Follow = false;   // less: any key (Ctrl+C too) stops following, and does nothing else
            return true;
        }

        var rune = key.AsRune;
        if (_levelPending)
        {
            _levelPending = false;   // any other key cancels it, and is then handled as usual
            if (!key.IsCtrl && !key.IsAlt && rune.Value is >= '0' and <= '9')
            {
                _count = -1;
                ClearPendingTop();   // the user moved
                _model.CollapseToLevel(rune.Value - '0');
                return true;
            }
        }

        long count = _count;
        _count = -1;
        if (key == Key.C.WithCtrl)
        {
            CancelWork();
            return true;
        }
        if (!key.IsCtrl && !key.IsAlt && rune.Value is >= '0' and <= '9')
        {
            _count = Math.Max(0, count) * 10 + (rune.Value - '0');
            if (_count > 1_000_000_000_000_000) _count = -1;   // nonsense: drop it
            return true;
        }
        return Command(key, rune.Value, count);
    }

    private bool ListKey(Key key)
    {
        if (key == Key.C.WithCtrl)
        {
            _model.CancelSearch();
            return true;
        }
        switch (_list.HandleKey(key))
        {
            case ListResult.Close:
                _list.Close();
                break;
            case ListResult.Go:
                long line = _list.SelectedLine;
                _list.Close();
                if (line >= 0) GoToDocumentLine(line);
                break;
        }
        return true;
    }

    /// <summary><c>L</c>: starts (or, when filtered, takes) the find all of the current search and shows its growing
    /// rows; without a search the model's notice shows instead.</summary>
    private void OpenList()
    {
        Observe(_model.FindAllAsync(CancellationToken.None));   // sets FindAllResults before its first await
        if (_model.FindAllResults is not null) _list.Open();
    }

    /// <summary><c>J</c>: the format line pane on the current match line when it is on screen, else on the top line
    /// (of the view shown: the source's, or the formatted copy's). The whole line (up to the payload search's
    /// <see cref="PayloadFormatter.MaxScanChars"/>) is read and formatted on the thread pool; without a payload a
    /// notice says so. With the feature off, the same notice as <c>P</c>.</summary>
    private void OpenFormatLine()
    {
        _formatLineGeneration++;   // a J still pending is dropped, whatever this one does
        if (!_settings.Enabled)
        {
            _model.Notice = ViewerModel.FormattedOffNotice;
            return;
        }
        var model = _model;
        long line = FormatLineTarget(model);
        if (line < 0)
        {
            model.Notice = FormatLinePane.NothingFoundNotice;
            return;
        }
        Observe(OpenFormatLineAsync(model, line, new FormatOptions(_settings.Indent), _formatLineGeneration));
    }

    private static long FormatLineTarget(ViewerModel model)
    {
        var rows = model.VisibleRows();
        if (model.CurrentMatch is { Line: >= 0 } match && rows.Any(r => r.Line == match.Line)) return match.Line;
        foreach (var row in rows)
            if (row.Line >= 0) return row.Line;
        return -1;
    }

    private async Task OpenFormatLineAsync(ViewerModel model, long line, FormatOptions options, int generation)
    {
        var doc = model.Document;
        FormattedPayload? payload;
        try
        {
            payload = await Task.Run(() => doc.TryGetLine(line, out var text, PayloadFormatter.MaxScanChars)
                ? PayloadFormatter.TryFormat(text.Text, options) : null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            payload = null;   // the file changed or went away
        }
        await OnUiAsync(() =>
        {
            // Dropped when a newer J came, or the view changed or something else opened meanwhile.
            if (generation != _formatLineGeneration || !ReferenceEquals(model, _model) || _columns is not null
                || _help.IsOpen || _list.IsOpen || _prompt.IsOpen) return;
            if (payload is null)
            {
                model.Notice = FormatLinePane.NothingFoundNotice;
                return;
            }
            _formatLine.Depth = LogView.Depth;
            _formatLine.Open(model.ListLabel(line), payload);   // JSON Lines: the record's source line, as the gutter
        }).ConfigureAwait(false);
    }

    /// <summary>Runs the command of a key outside prompts; false for keys without one.</summary>
    private bool Command(Key key, int ch, long count)
    {
        if (ch is not ('P' or 'r' or '#' or 'h' or 'J') || key.IsCtrl || key.IsAlt) ClearPendingTop();   // the user moved
        if (_columns is { } columns) return ColumnCommand(columns, key, ch, count);
        if (key == Key.CursorDown || key == Key.Enter) _model.ScrollLines(1);
        else if (key == Key.CursorUp) _model.ScrollLines(-1);
        else if (key == Key.PageDown || key == Key.Space) _model.ScrollPages(1);
        else if (key == Key.PageUp) _model.ScrollPages(-1);
        else if (key == Key.Home) _model.GoToStart();
        else if (key == Key.End) _model.GoToEnd();
        else if (key == Key.CursorLeft) _model.ScrollColumns(-HalfWidth());
        else if (key == Key.CursorRight) _model.ScrollColumns(HalfWidth());
        else if (key == Key.F1) _help.Open();
        else if (key == Key.Esc) RequestStop();
        else if (key.IsCtrl || key.IsAlt) return false;
        else
        {
            switch (ch)
            {
                case 'j': _model.ScrollLines(1); break;
                case 'k': _model.ScrollLines(-1); break;
                case 'f': _model.ScrollPages(1); break;
                case 'b': _model.ScrollPages(-1); break;
                case 'd': _model.ScrollPages(0.5); break;
                case 'u': _model.ScrollPages(-0.5); break;
                case 'g' when count >= 0: GoToLine(count); break;
                case 'g': _model.GoToStart(); break;
                case 'G': _model.GoToEnd(); break;
                case ':': OpenPrompt(PromptKind.GoToLine); break;
                case '/': OpenPrompt(PromptKind.SearchForward); break;
                case '?': OpenPrompt(PromptKind.SearchBackward); break;
                case '&': OpenPrompt(PromptKind.Filter); break;
                case 'n': Search(() => _model.NextAsync(reverse: false, CancellationToken.None)); break;
                case 'N': Search(() => _model.NextAsync(reverse: true, CancellationToken.None)); break;
                case 'F' when IsFormatted && _formatted!.Format is not (DocumentFormat.Yaml or DocumentFormat.JsonLines): break;   // no follow over a JSON / XML copy
                case 'F': _model.Follow = true; break;
                case 'P': Observe(ToggleFormattedAsync()); break;
                case 'E': Observe(NextFormatErrorAsync()); break;
                case 'J': OpenFormatLine(); break;
                case 'r': Reformat(); break;
                case '#': _model.ShowLineNumbers = !_model.ShowLineNumbers; break;
                case 'L': OpenList(); break;
                case '-' when _model.Depths is not null: Observe(_model.CollapseTopAsync()); break;
                case '+' when _model.Depths is not null: _model.ExpandTop(); break;
                case 'z' when _model.Depths is not null: _levelPending = true; break;
                case 'h': _help.Open(); break;
                case 'q': RequestStop(); break;
                default: return false;
            }
        }
        return true;
    }

    private int HalfWidth() => Math.Max(1, LogView.TextWidth / 2);

    private void OpenPrompt(PromptKind kind)
    {
        _prompt.Open(kind);
        _status.Visible = false;
    }

    private void Submit(PromptKind kind, string text, SearchOptions options)
    {
        if (_columns is { } columns)
        {
            SubmitColumns(columns, kind, text, options);
            return;
        }
        switch (kind)
        {
            case PromptKind.GoToLine:
                if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long line)) GoToLine(line);
                break;
            case PromptKind.SearchForward or PromptKind.SearchBackward:
                Search(() => _model.SearchAsync(text, kind == PromptKind.SearchBackward, options, CancellationToken.None));
                break;
            case PromptKind.Filter:
                Observe(_model.SetFilterAsync(text, options));
                break;
        }
    }

    private void GoToLine(long oneBased)
    {
        _goToCts?.Cancel();
        _goToCts?.Dispose();
        _goToCts = new CancellationTokenSource();
        Observe(_model.GoToLineAsync(oneBased, _goToCts.Token));
    }

    private void GoToDocumentLine(long line)
    {
        _goToCts?.Cancel();
        _goToCts?.Dispose();
        _goToCts = new CancellationTokenSource();
        Observe(_model.GoToDocumentLineAsync(line, _goToCts.Token));
    }

    /// <summary>A find-next started: its match is scrolled into view once found, even if it is the same as before.</summary>
    private void Search(Func<Task> search)
    {
        _revealed = null;
        Observe(search());
    }

    /// <summary>Ctrl+C outside a prompt: stops a running search and a go-to waiting for the index; else nothing.</summary>
    private void CancelWork()
    {
        _goToCts?.Cancel();
        _model.CancelSearch();
        _columns?.CancelSearch();
    }

    /// <summary>Model commands report problems in the notice; a cancelled wait is expected.</summary>
    private static void Observe(Task task) => task.ContinueWith(
        t => Trace.WriteLine($"ViewerWindow: command failed: {t.Exception}"),
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    // ---- model changes → UI loop ----

    private void OnModelChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _redrawQueued, 1) == 1) return;
        try
        {
            _app.Invoke(Refresh);
        }
        catch (Exception ex) when (ex is NotInitializedException or ObjectDisposedException or InvalidOperationException)
        {
            Volatile.Write(ref _redrawQueued, 0);   // the application has ended: nothing to draw on
        }
    }

    /// <summary>UI thread.</summary>
    private void Refresh()
    {
        Volatile.Write(ref _redrawQueued, 0);
        if (_disposed) return;
        OnShownModelChanged();
        RevealMatch();
        bool rows = _columns is null ? LogView.IsStale() : _columnsView.IsStale();
        if (rows && _columns is null) LogView.SetNeedsDraw();
        else if (rows) _columnsView.SetNeedsDraw();
        RefreshStatus(force: rows);
        _list.Refresh();
    }

    /// <summary>UI thread: marks the status line for redraw when its text changed — at once, unless only progress
    /// numbers changed within <see cref="StatusProgressInterval"/> of the last time; then once that has passed.</summary>
    private void RefreshStatus(bool force)
    {
        var (text, steady) = _columns is { } columns
            ? columns.StatusLineFor(_status.Viewport.Width)
            : _model.StatusLineFor(_status.Viewport.Width);
        if (text == _statusText) return;
        long now = Stopwatch.GetTimestamp();
        var since = Stopwatch.GetElapsedTime(_statusAt, now);
        if (force || steady != _statusSteady || since >= StatusProgressInterval)
        {
            _statusText = text;
            _statusSteady = steady;
            _statusAt = now;
            _status.SetNeedsDraw();
            return;
        }
        if (_statusTimer) return;
        _statusTimer = true;
        _app.AddTimeout(StatusProgressInterval - since, () =>
        {
            _statusTimer = false;
            if (!_disposed) RefreshStatus(force: false);
            return false;
        });
    }

    /// <summary>Scrolls horizontally so that a new current match shows, once its row's text has arrived.</summary>
    private void RevealMatch()
    {
        if (_model.CurrentMatch is not { } m || m == _revealed || m.Line < 0) return;
        ViewerRow? shown = null;
        foreach (var r in _model.VisibleRows())
            if (r.Line == m.Line)
            {
                shown = r;
                break;
            }
        if (shown is not { } row || (row.Text.Length == 0 && m.Length > 0)) return;   // not on screen, or loading
        _revealed = m;
        if (m.Start > row.Text.Length) return;   // beyond the display cap: nothing to show
        int width = LogView.TextWidth, left = _model.LeftColumn;
        int start = CellText.ColumnOf(row.Text, m.Start), end = CellText.ColumnOf(row.Text, m.Start + m.Length);
        if (start >= left && end <= left + width) return;
        int target = end - start >= width ? start : Math.Max(0, start - (width - (end - start)) / 2);
        _model.ScrollColumns(target - left);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _model.Changed -= OnModelChanged;
            _goToCts?.Cancel();
            _goToCts?.Dispose();
            DisposeFormatted();
        }
        base.Dispose(disposing);
    }
}
