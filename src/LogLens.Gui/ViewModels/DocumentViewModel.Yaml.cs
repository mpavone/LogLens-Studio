using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Folding;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The YAML view of a tab: the same tab and the same document, with YAML colouring and the syntax errors of a
/// background check (<see cref="YamlValidation"/>) marked in the gutter. No copy is made. The check restarts at once
/// after a reload or rotation (the old marks go first). An append never cancels a running check (it reads the appended
/// bytes too): the check starts again when the running one has ended, at most once a second, keeping the previous
/// marks until the new check has ended. It stops with the view, the tab or a format that is no longer YAML.
/// </summary>
public partial class DocumentViewModel
{
    public const string YamlCheckingFormat = "Checking YAML {0}%";
    public const string YamlErrorsFormat = "YAML errors ({0:N0})";
    public const string YamlIncompletePrefix = "YAML check incomplete: ";

    /// <summary>The shortest time between two starts caused by appends.</summary>
    private static readonly TimeSpan YamlRestartInterval = TimeSpan.FromSeconds(1);

    /// <summary>The wait after the first append of a burst before the restart, so the appends that follow within it
    /// cost no other restart.</summary>
    private static readonly TimeSpan YamlBurstWait = TimeSpan.FromMilliseconds(250);

    private static readonly YamlColorizer YamlColors = new();

    private YamlValidation? _yaml;
    private ITimer? _yamlTimer;                // the debounced restart after appends, when one is waiting
    private DateTimeOffset _yamlStarted;
    private bool _yamlRestartWaiting;
    private int _yamlUpdateQueued;
    private int _yamlTimerGeneration;          // a posted timer callback of an earlier generation does nothing
    private bool _yamlDirty;                   // appended while the check was running: restart when it has ended
    private IReadOnlyList<YamlError> _yamlShown = [];   // the errors ErrorMarks was built from (F8 walks them)
    private YamlValidation? _yamlShownFrom;    // the check they came from
    private YamlValidation? _yamlEnded;        // the last check whose end was handled
    private bool _yamlKeepMarks;               // an append restart: the previous marks stay until the new check ends

    private bool _isYamlView;
    private IReadOnlyDictionary<long, string>? _errorMarks;

    /// <summary>The tab shows its text with YAML colours and validation marks.</summary>
    public bool IsYamlView
    {
        get => _isYamlView;
        private set => SetProperty(ref _isYamlView, value);
    }

    /// <summary>Document line (0-based) → message of each line with a syntax error; null outside the YAML view.</summary>
    internal IReadOnlyDictionary<long, string>? ErrorMarks
    {
        get => _errorMarks;
        private set => SetProperty(ref _errorMarks, value);
    }

    /// <summary>Starts of the check (test hook).</summary>
    internal int YamlValidationStarts { get; private set; }

    /// <summary>Checks that read the whole document and whose result was shown (test hook).</summary>
    internal int YamlChecksCompleted { get; private set; }

    /// <summary>Completes when the running check ended (tests); completed without one.</summary>
    internal Task YamlCheckCompletion => _yaml?.Completion ?? Task.CompletedTask;

    /// <summary>Text → YAML view, keeping the place (same document). Nothing unless the format is YAML (so the feature is
    /// on) and the tab is an ordinary one.</summary>
    internal Task ShowYamlViewAsync()
    {
        if (IsYamlView || IsDisposed || FormattedFrom is not null || IsGridView || Format?.Format != DocumentFormat.Yaml)
            return Task.CompletedTask;
        IsYamlView = true;
        Colorizer = YamlColors;
        Title = _baseTitle + FormattedTitleSuffix;
        IsFormatted = true;   // View › Formatted View is checked
        StartYamlCheck();
        StartFolding(YamlDepthIndex.Start(Document), FoldKind.Indented);
        return Task.CompletedTask;
    }

    /// <summary>YAML view → text: colours, marks, status and the check go.</summary>
    internal void CloseYamlView()
    {
        if (!IsYamlView) return;
        StopYamlCheck();
        StopFolding(showDocumentRows: true);
        IsYamlView = false;
        Colorizer = null;
        ErrorMarks = null;
        _yamlShown = [];
        _yamlShownFrom = null;
        _yamlKeepMarks = false;
        Status.Formatting = null;
        Title = _baseTitle;
        IsFormatted = false;
    }

    /// <summary>The format changed: another one than YAML (View As, a reload, the feature off) leaves the view.</summary>
    private void LeaveYamlViewUnlessYaml(FormatDetection? format)
    {
        if (IsYamlView && format?.Format != DocumentFormat.Yaml) CloseYamlView();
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

    /// <summary>(Re)starts the check of the whole document, the previous one disposed; the status is the new check's
    /// from now on, and so are the marks, unless <paramref name="keepMarks"/> (an append: the document grows) keeps the
    /// previous ones until the new check has ended. A followed or growing document is checked up to its last complete
    /// line.</summary>
    private void StartYamlCheck(bool keepMarks = false)
    {
        StopYamlCheck();
        _yamlKeepMarks = keepMarks;
        if (!keepMarks)
        {
            _yamlShown = [];
            _yamlShownFrom = null;
            ErrorMarks = new Dictionary<long, string>();
        }
        var check = YamlValidation.Start(Document, completeLinesOnly: Follow || keepMarks);
        _yaml = check;
        _yamlStarted = _time.GetUtcNow();
        YamlValidationStarts++;
        check.Changed += (_, _) => QueueYamlUpdate(check);
        _ = check.Completion.ContinueWith(_ => PostYamlUpdate(check), TaskScheduler.Default);
        UpdateYamlState(check);
    }

    /// <summary>Any thread: one update at a time is queued to the UI thread.</summary>
    private void QueueYamlUpdate(YamlValidation check)
    {
        if (IsDisposed || Interlocked.Exchange(ref _yamlUpdateQueued, 1) != 0) return;
        PostYamlUpdate(check, reset: true);
    }

    private void PostYamlUpdate(YamlValidation check, bool reset = false)
    {
        if (IsDisposed) return;
        _dispatcher.Post(() =>
        {
            if (reset) Volatile.Write(ref _yamlUpdateQueued, 0);
            UpdateYamlState(check);
        });
    }

    private void UpdateYamlState(YamlValidation check)
    {
        if (!IsYamlView || IsDisposed || !ReferenceEquals(check, _yaml)) return;
        bool ended = check.Completion.IsCompleted;
        // After an append restart the previous marks stay (the new check has not reached them yet) until it ends.
        if (!_yamlKeepMarks || ended)
        {
            _yamlKeepMarks = false;
            var errors = check.Errors;
            // Another check may find as many errors on other lines: rebuild unless these are the shown ones.
            if (!ReferenceEquals(check, _yamlShownFrom) || errors.Count != _yamlShown.Count)
            {
                var marks = new Dictionary<long, string>();
                foreach (var error in errors) marks.TryAdd(error.Line, error.Message);   // the first of a line
                _yamlShown = errors;
                _yamlShownFrom = check;
                ErrorMarks = marks;
            }
        }
        Status.Formatting = YamlStatus(check);
        if (ended && !ReferenceEquals(_yamlEnded, check))
        {
            _yamlEnded = check;
            if (check.IsComplete) YamlChecksCompleted++;
            if (_yamlDirty)
            {
                _yamlDirty = false;
                ScheduleYamlRestart();   // appended while it ran
            }
        }
    }

    /// <summary>The status bar text of a check; null when it completed without errors.</summary>
    internal static string? YamlStatus(YamlValidation check)
    {
        if (check.StopReason is { } reason) return YamlIncompletePrefix + reason;
        if (!check.IsComplete && !check.Completion.IsCompleted)
            return string.Format(CultureInfo.InvariantCulture, YamlCheckingFormat,
                (int)Math.Floor(Math.Clamp(check.Progress, 0, 1) * 100));
        long count = check.ErrorCount;
        return count == 0 ? null : string.Format(CultureInfo.InvariantCulture, YamlErrorsFormat, count);
    }

    /// <summary>Reload or rotation: the old errors are of a content that is gone; the check starts again at once.</summary>
    private void RestartYamlAfterReplace()
    {
        if (IsYamlView) StartYamlCheck();
    }

    /// <summary>Append: a running check is left to end (it reads the appended bytes too) and restarted then; otherwise
    /// the check starts again <see cref="YamlBurstWait"/> after this first append of a burst, or a
    /// <see cref="YamlRestartInterval"/> after the last start if that is later, so a burst costs one restart.</summary>
    private void ScheduleYamlRestart()
    {
        if (!IsYamlView || _yamlRestartWaiting) return;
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
        _yamlTimer = _time.CreateTimer(_ => _dispatcher.Post(() => RestartYamlWhenDue(generation)), null, delay,
            Timeout.InfiniteTimeSpan);
    }

    private void RestartYamlWhenDue(int generation)
    {
        if (IsDisposed || !IsYamlView || !_yamlRestartWaiting || generation != _yamlTimerGeneration) return;
        StartYamlCheck(keepMarks: true);
    }

    /// <summary>The selection of an error at <paramref name="column"/> on a line of <paramref name="lineLength"/> chars:
    /// the char there, or the line end (nothing selected) when the column is past it.</summary>
    internal static (int Start, int Length) YamlSelection(long column, int lineLength)
    {
        long start = Math.Clamp(column, 0, lineLength);
        return ((int)start, start < lineLength ? 1 : 0);
    }

    /// <summary>F8 in the YAML view: the next error line after the caret's line, wrapping around; selects the char at the
    /// error's column (the line end when the line is shorter). Only the first <see cref="YamlValidation.MaxKeptErrors"/>
    /// errors can be reached.</summary>
    private async Task NextYamlErrorAsync(YamlValidation check)
    {
        var errors = _yamlShown;
        if (errors.Count == 0)
        {
            Status.Navigation = NoFormatErrorsNotice;
            return;
        }
        long caretLine = Math.Max(0, Rows.DocumentLine(SelectionCaret.Row));
        var error = errors.FirstOrDefault(e => e.Line > caretLine, errors[0]);
        int length = Document.TryGetLine(error.Line, out var text) ? text.Text.Length : int.MaxValue;
        var (start, count) = YamlSelection(error.Column, length);
        if (!await GoToMatch(error.Line, start, count)) return;
        Status.Navigation = string.Create(CultureInfo.InvariantCulture,
            $"YAML error at line {error.Line + 1:N0}, column {error.Column + 1:N0}: {error.Message}");
    }
}
