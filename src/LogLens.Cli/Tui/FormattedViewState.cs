using System.Diagnostics;
using System.Globalization;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Search;

namespace LogLens.Cli.Tui;

/// <summary>
/// The formatted view of one source in the terminal viewer: owns the <see cref="FormattingSession"/> (JSON, JSON Lines,
/// XML: <see cref="Shown"/> is a model over the session's copy) or the <see cref="YamlValidation"/> (YAML: in place,
/// <see cref="Shown"/> is the source model), and disposes it. It keeps <see cref="Shown"/>'s
/// <see cref="ViewerModel.FormattingStatus"/> and <see cref="ViewerModel.ErrorLines"/> up to date. The logic is the
/// Studio's (DocumentViewModel.Formatted.cs, DocumentViewModel.Yaml.cs); only its texts differ where the brief says so.
/// <para><b>Format errors (JSON, XML).</b> Every error is a "⚠ " line of the copy; the first
/// <see cref="FormattedCopyWriter.KeptErrors"/> such lines are found by a background search of the lines written since
/// the last search, started when the session counts more errors than were found.</para>
/// <para><b>YAML appends (Studio rule R5).</b> An append never cancels a running check (it reads the appended bytes
/// too): the check starts again when the running one has ended, at most once a second, keeping the previous marks
/// until the new check has ended. A reload or rotation restarts it at once.</para>
/// <para><b>Threading.</b> Created, updated and disposed on the UI thread. Session, validation and document events come
/// on any thread and are handed to the UI thread with the <c>post</c> delegate (coalesced).
/// <see cref="Updated"/> is raised on the UI thread.</para>
/// </summary>
internal sealed class FormattedViewState
{
    public const string FormattingFormat = "Formatting {0}%";
    public const string FormatErrorsFormat = "Format errors ({0:N0})";
    public const string IncompletePrefix = "Formatted view incomplete: ";
    public const string YamlCheckingFormat = "Checking YAML {0}%";
    public const string YamlErrorsFormat = "YAML errors ({0:N0})";
    public const string YamlIncompletePrefix = "YAML check incomplete: ";

    /// <summary>The shortest time between two YAML checks started by appends.</summary>
    internal static readonly TimeSpan YamlRestartInterval = TimeSpan.FromSeconds(1);

    /// <summary>The wait after the first append of a burst before the restart.</summary>
    internal static readonly TimeSpan YamlBurstWait = TimeSpan.FromMilliseconds(250);

    private static readonly SearchQuery ErrorLineQuery = new("^⚠ ", SearchMode.Regex);
    private static readonly JsonColorizer JsonColors = new();
    private static readonly XmlColorizer XmlColors = new();
    private static readonly YamlColorizer YamlColors = new();

    private readonly Action<Action> _post;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;
    private int _updateQueued;

    // JSON / XML error lines
    private HashSet<long> _errorLines = [];
    private long _scanFrom;
    private bool _scanning;
    private bool _rescan;          // asked for while a scan ran: searched again when it ends
    private int _scanGeneration;   // a scan of an older generation (of a replaced copy) is ignored

    // YAML
    private YamlValidation? _yaml;
    private ITimer? _yamlTimer;
    private DateTimeOffset _yamlStarted;
    private bool _yamlRestartWaiting, _yamlDirty, _yamlKeepMarks;
    private int _yamlTimerGeneration;
    private IReadOnlyList<YamlError> _yamlShown = [];
    private YamlValidation? _yamlShownFrom, _yamlEnded;

    private FormattedViewState(DocumentFormat format, ViewerModel source, ViewerModel shown, FormattingSession? session,
        Action<Action> post, TimeProvider time)
    {
        Format = format;
        Source = source;
        Shown = shown;
        Session = session;
        _post = post;
        _time = time;
    }

    /// <summary>A formatted view over <paramref name="session"/>'s copy, shown by <paramref name="shown"/> (its colorizer
    /// is set here). Call <see cref="Start"/> once it is shown.</summary>
    public static FormattedViewState ForSession(DocumentFormat format, FormattingSession session, ViewerModel source,
        ViewerModel shown, Action<Action> post)
    {
        ArgumentNullException.ThrowIfNull(session);
        shown.Colorizer = ColorizerFor(format);
        return new FormattedViewState(format, source, shown, session, post, TimeProvider.System);
    }

    /// <summary>The YAML view of <paramref name="source"/>, in place. Call <see cref="Start"/>.</summary>
    public static FormattedViewState ForYaml(ViewerModel source, Action<Action> post, TimeProvider? time = null)
    {
        source.Colorizer = YamlColors;
        return new FormattedViewState(DocumentFormat.Yaml, source, source, null, post, time ?? TimeProvider.System);
    }

    /// <summary>The colorizer of a formatted <paramref name="format"/> (stateless: shared).</summary>
    public static ISyntaxColorizer? ColorizerFor(DocumentFormat format) => format switch
    {
        DocumentFormat.Json or DocumentFormat.JsonLines => JsonColors,
        DocumentFormat.Xml => XmlColors,
        DocumentFormat.Yaml => YamlColors,
        _ => null,
    };

    public DocumentFormat Format { get; }

    /// <summary>The source's model (the plain view).</summary>
    public ViewerModel Source { get; }

    /// <summary>The model of the formatted view: over the copy, or the source model itself for YAML. JSON Lines: a
    /// new model over the session's new copy after a restart (see <see cref="CopyReplaced"/>).</summary>
    public ViewerModel Shown { get; private set; }

    /// <summary>JSON, JSON Lines, XML: the session; null for YAML.</summary>
    public FormattingSession? Session { get; }

    /// <summary>JSON Lines: the records of the copy (Task 5 builds the record features on it); null otherwise.</summary>
    public RecordMap? Records => Session?.Records;

    /// <summary>YAML: the errors the marks show (the first <see cref="YamlValidation.MaxKeptErrors"/>), in line order.</summary>
    public IReadOnlyList<YamlError> YamlErrors => _yamlShown;

    /// <summary>Test seam: awaited by an error line scan after its search, before its result is posted.</summary>
    internal Func<Task>? AfterErrorSearch { get; set; }

    /// <summary>The running YAML check (tests).</summary>
    internal YamlValidation? YamlCheck => _yaml;

    /// <summary>Raised on the UI thread after the state was updated from the session or the check.</summary>
    public event Action? Updated;

    /// <summary>JSON Lines: raised on the UI thread when the session replaced its copy (the source was reloaded,
    /// rotated or deleted) and <see cref="Shown"/> still shows the old one. The handler builds a model over the new
    /// copy and passes it to <see cref="ReplaceShown"/>; the old model is the handler's to dispose.</summary>
    public event Action<FormattedViewState>? CopyReplaced;

    /// <summary>UI thread: <paramref name="model"/> (over the session's new copy) is shown from now on; the error marks
    /// are searched again from its first line.</summary>
    public void ReplaceShown(ViewerModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        model.Colorizer = ColorizerFor(Format);
        Shown = model;
        ResetErrorScan();
    }

    /// <summary>The error marks belong to a copy that is gone: a running scan's result is ignored.</summary>
    private void ResetErrorScan()
    {
        _scanGeneration++;
        _scanning = false;
        _rescan = false;
        _scanFrom = 0;
        _errorLines = [];
    }

    /// <summary>Formatting ended: complete, stopped or failed.</summary>
    public static bool Ended(FormattingSession session) =>
        session.IsComplete || session.StopReason is not null || session.Completion.IsCompleted;

    /// <summary>UI thread: starts listening (and the YAML check).</summary>
    public void Start()
    {
        if (Session is { } session)
        {
            session.Changed += OnSessionChanged;
            _ = session.Completion.ContinueWith(_ => QueueUpdate(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Update();
        }
        else
        {
            Source.Document.Changed += OnSourceChanged;
            StartYamlCheck();
        }
    }

    /// <summary>UI thread: the shown model changed (the copy grew): looks for error lines written since.</summary>
    public void OnShownChanged()
    {
        if (!_disposed && Session is not null) ScanErrorLinesIfNeeded();
    }

    /// <summary>UI thread: stops listening; YAML leaves the source model uncoloured and unmarked. The session is
    /// disposed by <see cref="DisposeSessionAsync"/> (off the UI thread: it waits for the formatter to stop).</summary>
    public void Detach()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (Session is { } session) session.Changed -= OnSessionChanged;
        else
        {
            Source.Document.Changed -= OnSourceChanged;
            StopYamlCheck();
            Source.Colorizer = null;
            Source.ErrorLines = null;
            Source.FormattingStatus = null;
        }
    }

    /// <summary>Disposes the session (a complete, unchanged JSON or XML copy is kept for reuse when
    /// <paramref name="keepForReuse"/>). Never throws.</summary>
    public async Task DisposeSessionAsync(bool keepForReuse)
    {
        if (Session is { } session) await session.DisposeAsync(keepForReuse).ConfigureAwait(false);
    }

    // ---- JSON, JSON Lines, XML ----

    /// <summary>The status line text of a session; null when it completed without errors.</summary>
    internal static string? FormattingStatus(FormattingSession session)
    {
        var c = CultureInfo.InvariantCulture;
        if (session.StopReason is { } reason) return IncompletePrefix + reason;
        if (session.Completion.IsFaulted)
            return IncompletePrefix + (session.Completion.Exception?.InnerException?.Message ?? "error");
        if (session.IsStale) return ViewerModel.SourceChangedNotice;
        if (!session.IsComplete)
            return string.Format(c, FormattingFormat, (int)Math.Floor(Math.Clamp(session.Progress, 0, 1) * 100));
        long errors = session.ErrorCount;
        return errors == 0 ? null : string.Format(c, FormatErrorsFormat, errors);
    }

    private void OnSessionChanged(object? sender, EventArgs e) => QueueUpdate();

    /// <summary>Any thread: one update at a time is queued to the UI thread.</summary>
    private void QueueUpdate()
    {
        if (_disposed || Interlocked.Exchange(ref _updateQueued, 1) != 0) return;
        _post(() =>
        {
            Volatile.Write(ref _updateQueued, 0);
            Update();
        });
    }

    private void Update()
    {
        if (_disposed || Session is not { } session) return;
        if (CopyIsReplaced(session))
        {
            CopyReplaced?.Invoke(this);
            if (_disposed) return;
        }
        Shown.FormattingStatus = FormattingStatus(session);
        ScanErrorLinesIfNeeded();
        Updated?.Invoke();
    }

    /// <summary>The session has a new copy that <see cref="Shown"/> does not show yet.</summary>
    private bool CopyIsReplaced(FormattingSession session)
    {
        try
        {
            return !ReferenceEquals(session.Copy, Shown.Document);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>UI thread: searches the lines written since the last search for "⚠ " lines while the session counts
    /// more errors than were found (up to the kept number). Asked while a scan runs, it runs again when that one ends:
    /// the lines and errors that came meanwhile may bring no later event (a complete session, a copy that stopped).</summary>
    private void ScanErrorLinesIfNeeded()
    {
        if (Session is not { } session) return;
        if (_scanning)
        {
            _rescan = true;
            return;
        }
        long wanted = Math.Min(session.ErrorCount, FormattedCopyWriter.KeptErrors);
        if (_errorLines.Count >= wanted) return;
        LogDocument copy;
        try
        {
            copy = session.Copy;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!ReferenceEquals(copy, Shown.Document)) return;   // replaced: Update rebuilds the view first
        long lines = copy.LineCount, from = _scanFrom;
        if (from >= lines) return;
        _scanning = true;
        int generation = _scanGeneration;
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            var found = new List<long>();
            try
            {
                var engine = new SearchEngine();
                await foreach (var hit in engine.FindAllAsync(copy, ErrorLineQuery, from, null, ct).ConfigureAwait(false))
                {
                    found.Add(hit.Line);
                    if (found.Count >= FormattedCopyWriter.KeptErrors) break;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                // Closed or unreadable meanwhile: the marks stay as they are.
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"FormattedViewState: error line search failed: {ex}");
            }
            if (AfterErrorSearch is { } wait) await wait().ConfigureAwait(false);
            _post(() =>
            {
                if (generation != _scanGeneration) return;   // of a replaced copy
                _scanning = false;
                bool again = _rescan;
                _rescan = false;
                if (_disposed) return;
                // The last line may have been partly written: searched again next time.
                _scanFrom = Math.Max(_scanFrom, lines - 1);
                int before = _errorLines.Count;
                var merged = new HashSet<long>(_errorLines);
                foreach (long line in found)
                    if (merged.Count < FormattedCopyWriter.KeptErrors) merged.Add(line);
                if (merged.Count != before)
                {
                    _errorLines = merged;
                    Shown.ErrorLines = merged;
                }
                if (again) ScanErrorLinesIfNeeded();
            });
        }, CancellationToken.None);
    }

    // ---- YAML (Studio: DocumentViewModel.Yaml.cs) ----

    private void OnSourceChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (_disposed) return;
        switch (e.Kind)
        {
            case DocumentChangeKind.Appended:
                _post(ScheduleYamlRestart);
                break;
            case DocumentChangeKind.Reloaded or DocumentChangeKind.Rotated:
                _post(() =>
                {
                    if (!_disposed) StartYamlCheck();   // the old errors are of a content that is gone
                });
                break;
        }
    }

    private void StopYamlCheck()
    {
        _yamlTimer?.Dispose();
        _yamlTimer = null;
        _yamlTimerGeneration++;
        _yamlRestartWaiting = false;
        _yamlDirty = false;
        var old = _yaml;
        _yaml = null;
        old?.Dispose();
    }

    /// <summary>(Re)starts the check; the marks are the new check's from now on unless <paramref name="keepMarks"/> (an
    /// append) keeps the previous ones until it has ended. A followed or growing document is checked up to its last
    /// complete line.</summary>
    private void StartYamlCheck(bool keepMarks = false)
    {
        StopYamlCheck();
        _yamlKeepMarks = keepMarks;
        if (!keepMarks)
        {
            _yamlShown = [];
            _yamlShownFrom = null;
            Source.ErrorLines = new HashSet<long>();
        }
        var check = YamlValidation.Start(Source.Document, completeLinesOnly: Source.Follow || keepMarks);
        _yaml = check;
        _yamlStarted = _time.GetUtcNow();
        check.Changed += (_, _) => QueueYamlUpdate(check);
        _ = check.Completion.ContinueWith(_ => _post(() => UpdateYamlState(check)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        UpdateYamlState(check);
    }

    private void QueueYamlUpdate(YamlValidation check)
    {
        if (_disposed || Interlocked.Exchange(ref _updateQueued, 1) != 0) return;
        _post(() =>
        {
            Volatile.Write(ref _updateQueued, 0);
            UpdateYamlState(check);
        });
    }

    private void UpdateYamlState(YamlValidation check)
    {
        if (_disposed || !ReferenceEquals(check, _yaml)) return;
        bool ended = check.Completion.IsCompleted;
        if (!_yamlKeepMarks || ended)
        {
            _yamlKeepMarks = false;
            var errors = check.Errors;
            if (!ReferenceEquals(check, _yamlShownFrom) || errors.Count != _yamlShown.Count)
            {
                _yamlShown = errors;
                _yamlShownFrom = check;
                Source.ErrorLines = errors.Select(e => e.Line).ToHashSet();
            }
        }
        Source.FormattingStatus = YamlStatus(check);
        if (ended && !ReferenceEquals(_yamlEnded, check))
        {
            _yamlEnded = check;
            if (_yamlDirty)
            {
                _yamlDirty = false;
                ScheduleYamlRestart();   // appended while it ran
            }
        }
        Updated?.Invoke();
    }

    /// <summary>The status line text of a check; null when it completed without errors.</summary>
    internal static string? YamlStatus(YamlValidation check)
    {
        var c = CultureInfo.InvariantCulture;
        if (check.StopReason is { } reason) return YamlIncompletePrefix + reason;
        if (!check.IsComplete && !check.Completion.IsCompleted)
            return string.Format(c, YamlCheckingFormat, (int)Math.Floor(Math.Clamp(check.Progress, 0, 1) * 100));
        long count = check.ErrorCount;
        return count == 0 ? null : string.Format(c, YamlErrorsFormat, count);
    }

    /// <summary>UI thread, on an append: a running check is left to end and restarted then; otherwise the check starts
    /// again <see cref="YamlBurstWait"/> after this first append of a burst, or <see cref="YamlRestartInterval"/> after the
    /// last start if that is later.</summary>
    private void ScheduleYamlRestart()
    {
        if (_disposed || _yamlRestartWaiting) return;
        if (_yaml is { Completion.IsCompleted: false } || (_yaml is { } check && !ReferenceEquals(_yamlEnded, check)))
        {
            _yamlDirty = true;   // its end is handled on the UI thread, which restarts it
            return;
        }
        var due = _yamlStarted + YamlRestartInterval - _time.GetUtcNow();
        var delay = due > YamlBurstWait ? due : YamlBurstWait;
        _yamlRestartWaiting = true;
        _yamlTimer?.Dispose();
        int generation = ++_yamlTimerGeneration;
        _yamlTimer = _time.CreateTimer(_ => _post(() => RestartYamlWhenDue(generation)), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void RestartYamlWhenDue(int generation)
    {
        if (_disposed || !_yamlRestartWaiting || generation != _yamlTimerGeneration) return;
        StartYamlCheck(keepMarks: true);
    }
}
