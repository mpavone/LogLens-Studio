using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;

namespace LogLens.Gui.ViewModels;

/// <summary>One line of the Format Line panel: its text and colours.</summary>
public sealed record FormatLineRow(string Text, IReadOnlyList<ColorSpan> Colors);

/// <summary>
/// The Format Line panel of one tab (UI thread): the JSON or XML payload of the current line (<see cref="PayloadFormatter"/>),
/// formatted and coloured. While open it follows the caret: each change of the current line asks for a job on the
/// thread pool — read at most <see cref="MaxLineBytes"/> of the line, find and format the payload, colour it. The newest
/// request wins: at most one job runs and one waits (the latest; an older waiting one is dropped, the running one is
/// cancelled between its steps and its result dropped). The UI thread never reads the document.
/// <para>
/// After a switch between the plain and the formatted view the panel opens on a <i>target</i> (<see cref="OpenAt"/>):
/// the line matching the previous view's, which the formatted copy may not have yet. Until the target gives a line the
/// panel shows <see cref="FormattingMessage"/>; the tab asks again (<see cref="Retry"/>) as the copy grows. A move of
/// the caret by the user drops the target.
/// </para>
/// </summary>
public sealed partial class FormatLineViewModel : ObservableObject
{
    public const string NothingFoundMessage = "No JSON or XML found on this line";

    /// <summary>Shown while the line to format is not there yet (the formatted copy is still being written).</summary>
    public const string FormattingMessage = "Formatting…";

    /// <summary>The most bytes of the line read (as many chars as the payload search scans).</summary>
    public const int MaxLineBytes = PayloadFormatter.MaxScanChars;

    private readonly ITextDocument _doc;
    private readonly Func<long> _currentLine;
    private long _line = -1;           // the line of the last job asked for
    private Job? _running;             // the job on the pool
    private Job? _waiting;             // the latest job asked for while another ran
    private Job? _latest;              // the job whose result is shown
    private Func<bool, long?>? _target;

    /// <param name="doc">The tab's document (read on the thread pool only).</param>
    /// <param name="currentLine">UI thread: the document line to format (the caret's, or the selection's first);
    /// -1 when there is none.</param>
    public FormatLineViewModel(ITextDocument doc, Func<long> currentLine)
    {
        _doc = doc;
        _currentLine = currentLine;
    }

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>The formatted payload; empty when nothing was found.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCopy))]
    private IReadOnlyList<string> _lines = [];

    /// <summary>The colours of <see cref="Lines"/>, one list per line.</summary>
    [ObservableProperty]
    private IReadOnlyList<IReadOnlyList<ColorSpan>> _colors = [];

    /// <summary><see cref="Lines"/> with their colours, for the panel.</summary>
    [ObservableProperty]
    private IReadOnlyList<FormatLineRow> _rows = [];

    /// <summary>The payload's format; null when nothing was found.</summary>
    [ObservableProperty]
    private DocumentFormat? _format;

    /// <summary><see cref="NothingFoundMessage"/>, <see cref="FormattingMessage"/> or an error when there are no lines;
    /// null otherwise.</summary>
    [ObservableProperty]
    private string? _message;

    /// <summary>The panel's header: what is shown, and from which line.</summary>
    [ObservableProperty]
    private string _summary = "";

    /// <summary>The options of the formatting (the indentation), as of <see cref="Open"/>.</summary>
    public FormatOptions Options { get; private set; } = new();

    /// <summary>Completes when the latest job asked for has ended and its result is shown (tests).</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>The line formatted (or being formatted); -1 while closed or waiting for a target.</summary>
    internal long Line => IsOpen && _target is null ? _line : -1;

    /// <summary>While waiting for a target: the source line it stands for; null otherwise.</summary>
    internal long? PendingSourceLine { get; private set; }

    /// <summary>The most chars Copy puts on the clipboard (the app's clipboard limit; a test seam).</summary>
    internal long MaxCopyChars { get; set; } = TextView.SelectionText.MaxClipboardChars;

    public bool CanCopy => Lines.Count > 0;

    /// <summary>All the lines, joined with LF (Copy).</summary>
    public string CopyText => string.Join("\n", Lines);

    /// <summary>False when <see cref="CopyText"/> is over the clipboard limit (the tab shows
    /// <see cref="DocumentViewModel.CopyTooLargeNotice"/> instead).</summary>
    public bool FitsClipboard => Lines.Sum(l => (long)l.Length) + Math.Max(0, Lines.Count - 1) <= MaxCopyChars;

    /// <summary>View › Format Line: opens the panel on the current line.</summary>
    public void Open(FormatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        IsOpen = true;
        DropTarget();
        Start(_currentLine());
    }

    /// <summary>Opens the panel on the line <paramref name="target"/> gives (null: not there yet; its argument: whether it
    /// may look the line up again, see <see cref="Retry"/>), standing for <paramref name="sourceLine"/>.</summary>
    internal void OpenAt(FormatOptions options, Func<bool, long?> target, long sourceLine)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(target);
        Options = options;
        IsOpen = true;
        Cancel();
        _target = target;
        PendingSourceLine = sourceLine;
        _line = -1;
        Show(null, null);
        Message = FormattingMessage;
        Retry(resolve: true);
    }

    /// <summary>The document or the formatting moved on: formats the target once it gives a line.
    /// <paramref name="resolve"/>: the target may look the line up (a session update), not only check it is written.</summary>
    public void Retry(bool resolve)
    {
        if (!IsOpen || _target is not { } target || target(resolve) is not { } line) return;
        DropTarget();
        Start(line);
    }

    /// <summary>The user (or a search) moved the selection: formats the new current line while open.</summary>
    public void CaretMoved()
    {
        if (!IsOpen) return;
        long line = _currentLine();
        if (_target is null && line == _line) return;
        DropTarget();
        Start(line);
    }

    /// <summary>The content of the lines changed (reload, rotation, other rows): formats the current line again while open
    /// (or asks the target again).</summary>
    public void Refresh()
    {
        if (!IsOpen) return;
        if (_target is not null) Retry(resolve: true);
        else Start(_currentLine());
    }

    /// <summary>Stops the running job and drops the waiting one (their results are not shown).</summary>
    public void Cancel()
    {
        _latest = null;
        _running?.Cts.Cancel();
        if (_waiting is { } waiting)
        {
            _waiting = null;
            waiting.Done.TrySetResult();
        }
    }

    [RelayCommand]
    private void Close()
    {
        Cancel();
        DropTarget();
        IsOpen = false;
        _line = -1;
        Show(null, null);
    }

    private void DropTarget()
    {
        _target = null;
        PendingSourceLine = null;
    }

    /// <summary>One request: a line to format.</summary>
    private sealed class Job(long line, FormatOptions options)
    {
        public long Line { get; } = line;
        public FormatOptions Options { get; } = options;
        public CancellationTokenSource Cts { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void Start(long line)
    {
        Cancel();
        _line = line;
        var job = _latest = new Job(line, Options);
        Pending = job.Done.Task;
        if (_running is null) _ = RunAsync(job);
        else _waiting = job;   // one job at a time: this one starts when the running one ends
    }

    /// <summary>UI thread: runs <paramref name="job"/> on the pool, shows its result when it is still the latest, then
    /// starts the waiting job. Never throws.</summary>
    private async Task RunAsync(Job job)
    {
        _running = job;
        Result? result;
        try
        {
            // Not Task.Run(…, ct): a cancelled job ends normally and its result is dropped below.
            result = await Task.Run(() => Compute(_doc, job.Line, job.Options, job.Cts.Token), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            result = null;
        }
        catch (Exception ex)
        {
            result = NothingFound with { Error = ex.Message };   // e.g. the file changed or went away
        }
        _running = null;
        if (result is not null && ReferenceEquals(job, _latest) && !job.Cts.IsCancellationRequested) Show(result, job.Line);
        job.Cts.Dispose();
        job.Done.TrySetResult();
        if (_waiting is { } next)
        {
            _waiting = null;
            _ = RunAsync(next);
        }
    }

    private static readonly Result NothingFound = new(null, [], []);

    /// <summary>A job's result: the payload (null: none) with its colours and rows, or a read error.</summary>
    private sealed record Result(FormattedPayload? Payload, IReadOnlyList<IReadOnlyList<ColorSpan>> Colors,
        IReadOnlyList<FormatLineRow> Rows, string? Error = null);

    /// <summary>Thread pool: reads <paramref name="line"/>, finds its payload and colours it.</summary>
    private static Result Compute(ITextDocument doc, long line, FormatOptions options, CancellationToken ct)
    {
        if (line < 0 || !doc.TryGetLine(line, out var text, MaxLineBytes) || ct.IsCancellationRequested) return NothingFound;
        var payload = PayloadFormatter.TryFormat(text.Text, options);
        if (payload is null || ct.IsCancellationRequested) return NothingFound;
        var lines = payload.Lines;
        // JSON or XML: a payload always has a colorizer.
        var colors = DocumentViewModel.ColorizerFor(payload.Format)!.ColorizeRange(lines, 0, lines.Count);
        return new(payload, colors, [.. lines.Select((t, i) => new FormatLineRow(t, colors[i]))]);
    }

    /// <summary>UI thread: shows a job's result (null: nothing, the panel is closed).</summary>
    private void Show(Result? result, long? line)
    {
        var payload = result?.Payload;
        Lines = payload?.Lines ?? [];
        Colors = result?.Colors ?? [];
        Rows = result?.Rows ?? [];
        Format = payload?.Format;
        Message = result is null ? null : payload is null ? result.Error ?? NothingFoundMessage : null;
        string at = line is >= 0 ? "Line " + (line.Value + 1).ToString("N0", CultureInfo.InvariantCulture) : "";
        Summary = payload is null ? at : $"{at}: {FormatName(payload.Format)}";
    }

    private static string FormatName(DocumentFormat format) => format == DocumentFormat.Xml ? "XML" : "JSON";
}
