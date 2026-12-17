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
/// formatted and coloured. While open it follows the caret: each change of the current line starts a job on the thread
/// pool — read at most <see cref="MaxLineBytes"/> of the line, find and format the payload, colour it — and the newest
/// job wins (an older one is cancelled and its result dropped). The UI thread never reads the document.
/// </summary>
public sealed partial class FormatLineViewModel : ObservableObject
{
    public const string NothingFoundMessage = "No JSON or XML found on this line";

    /// <summary>The most bytes of the line read (as many chars as the payload search scans).</summary>
    public const int MaxLineBytes = PayloadFormatter.MaxScanChars;

    private readonly ITextDocument _doc;
    private readonly Func<long> _currentLine;
    private long _line = -1;                 // the line of the last job started
    private CancellationTokenSource? _cts;   // the running job's
    private int _generation;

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

    /// <summary><see cref="NothingFoundMessage"/> (or a read error) when there are no lines; null otherwise.</summary>
    [ObservableProperty]
    private string? _message;

    /// <summary>The panel's header: what is shown, and from which line.</summary>
    [ObservableProperty]
    private string _summary = "";

    /// <summary>The options of the formatting (the indentation), as of <see cref="Open"/>.</summary>
    public FormatOptions Options { get; private set; } = new();

    /// <summary>Completes when the latest job has ended and its result is shown (tests).</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;

    public bool CanCopy => Lines.Count > 0;

    /// <summary>All the lines, joined with LF (Copy).</summary>
    public string CopyText => string.Join("\n", Lines);

    /// <summary>View › Format Line: opens the panel on the current line.</summary>
    public void Open(FormatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        IsOpen = true;
        Start(_currentLine());
    }

    /// <summary>The selection moved: formats the new current line while open.</summary>
    public void CaretMoved()
    {
        if (!IsOpen) return;
        long line = _currentLine();
        if (line != _line) Start(line);
    }

    /// <summary>The content of the lines changed (reload, rotation, other rows): formats the current line again while open.</summary>
    public void Refresh()
    {
        if (IsOpen) Start(_currentLine());
    }

    /// <summary>Stops the running job, if any (its result is dropped).</summary>
    public void Cancel()
    {
        _generation++;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    [RelayCommand]
    private void Close()
    {
        Cancel();
        IsOpen = false;
        _line = -1;
        Show(null, null);
    }

    private void Start(long line)
    {
        Cancel();
        _line = line;
        var cts = _cts = new CancellationTokenSource();
        Pending = RunAsync(_generation, line, Options, cts.Token);
    }

    private async Task RunAsync(int generation, long line, FormatOptions options, CancellationToken ct)
    {
        Result result;
        try
        {
            // Not Task.Run(…, ct): a cancelled job ends normally and its result is dropped below.
            result = await Task.Run(() => Compute(_doc, line, options, ct), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException
                                       or InvalidOperationException or ArgumentException)
        {
            result = NothingFound with { Error = ex.Message };   // the file changed or went away
        }
        if (generation != _generation) return;   // a newer job, or closed
        Show(result, line);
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
