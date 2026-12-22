using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The YAML view of a tab: the same tab and the same document, with YAML colouring and the syntax errors of a
/// background check (<see cref="YamlValidation"/>) marked in the gutter. No copy is made. The check restarts at once
/// after a reload or rotation (the old marks go first) and, debounced to one restart per second, after an append. It
/// stops with the view, the tab or a format that is no longer YAML.
/// </summary>
public partial class DocumentViewModel
{
    public const string YamlCheckingFormat = "Checking YAML {0}%";
    public const string YamlErrorsFormat = "YAML errors ({0:N0})";
    public const string YamlIncompletePrefix = "YAML check incomplete: ";

    /// <summary>The shortest time between two restarts caused by appends.</summary>
    private static readonly TimeSpan YamlRestartInterval = TimeSpan.FromSeconds(1);

    /// <summary>The wait that gathers a burst of appends into one restart.</summary>
    private static readonly TimeSpan YamlQuietPeriod = TimeSpan.FromMilliseconds(250);

    private static readonly YamlColorizer YamlColors = new();

    private YamlValidation? _yaml;
    private ITimer? _yamlTimer;                // the debounced restart after appends, when one is waiting
    private DateTimeOffset _yamlStarted;
    private bool _yamlRestartWaiting;
    private int _yamlUpdateQueued;
    private int _yamlMarked = -1;              // the errors ErrorMarks was built from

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
        return Task.CompletedTask;
    }

    /// <summary>YAML view → text: colours, marks, status and the check go.</summary>
    internal void CloseYamlView()
    {
        if (!IsYamlView) return;
        StopYamlCheck();
        IsYamlView = false;
        Colorizer = null;
        ErrorMarks = null;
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
        _yamlRestartWaiting = false;
        var old = _yaml;
        _yaml = null;
        _yamlMarked = -1;
        old?.Dispose();
    }

    /// <summary>(Re)starts the check of the whole document, the previous one disposed; the marks and status are the new
    /// check's from now on.</summary>
    private void StartYamlCheck()
    {
        StopYamlCheck();
        ErrorMarks = new Dictionary<long, string>();
        _yamlMarked = 0;
        var check = YamlValidation.Start(Document);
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
        var errors = check.Errors;
        if (errors.Count != _yamlMarked)
        {
            var marks = new Dictionary<long, string>();
            foreach (var error in errors) marks.TryAdd(error.Line, error.Message);   // the first of a line
            _yamlMarked = errors.Count;
            ErrorMarks = marks;
        }
        Status.Formatting = YamlStatus(check);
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

    /// <summary>Append: the check starts again, at most once a second and after a quiet moment, so a burst of appends
    /// costs one restart.</summary>
    private void ScheduleYamlRestart()
    {
        if (!IsYamlView || _yamlRestartWaiting) return;
        var now = _time.GetUtcNow();
        var due = _yamlStarted + YamlRestartInterval;
        var delay = due - now > YamlQuietPeriod ? due - now : YamlQuietPeriod;
        _yamlRestartWaiting = true;
        _yamlTimer?.Dispose();
        _yamlTimer = _time.CreateTimer(_ => _dispatcher.Post(RestartYamlWhenDue), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void RestartYamlWhenDue()
    {
        if (IsDisposed || !IsYamlView || !_yamlRestartWaiting) return;
        StartYamlCheck();
    }

    /// <summary>F8 in the YAML view: the next error line after the caret's line, wrapping around; selects the char at the
    /// error's column (the line end when the line is shorter). Only the first <see cref="YamlValidation.MaxKeptErrors"/>
    /// errors can be reached.</summary>
    private async Task NextYamlErrorAsync(YamlValidation check)
    {
        var errors = check.Errors;
        if (errors.Count == 0)
        {
            Status.Navigation = NoFormatErrorsNotice;
            return;
        }
        long caretLine = Math.Max(0, Rows.DocumentLine(SelectionCaret.Row));
        var error = errors.FirstOrDefault(e => e.Line > caretLine, errors[0]);
        int column = (int)Math.Clamp(error.Column, 0, int.MaxValue - 1);
        if (!await GoToMatch(error.Line, column, 1)) return;
        Status.Navigation = string.Create(CultureInfo.InvariantCulture,
            $"YAML error at line {error.Line + 1:N0}, column {error.Column + 1:N0}: {error.Message}");
    }
}
