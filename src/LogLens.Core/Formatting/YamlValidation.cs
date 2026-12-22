using System.Text.RegularExpressions;
using LogLens.Core.Documents;
using YamlDotNet.Core;

namespace LogLens.Core.Formatting;

/// <summary>A YAML syntax error: 0-based <see cref="Line"/> and <see cref="Column"/> (chars) of the source.</summary>
public readonly record struct YamlError(long Line, long Column, string Message);

/// <summary>
/// Checks the syntax of a YAML document in the background. Only YamlDotNet's <see cref="Parser"/> is used and its
/// events are discarded: nothing is constructed, tags are not resolved and aliases are not expanded. After an error
/// the parser cannot go on, so the check resumes at the next <c>---</c> line (a new document). Memory is bounded: a
/// line longer than <see cref="MaxLineChars"/> stops the check, and only the first <see cref="MaxKeptErrors"/>
/// errors are kept.
/// </summary>
public sealed partial class YamlValidation : IDisposable
{
    public const int MaxKeptErrors = 1000;
    public const int MaxLineChars = 16 * 1024 * 1024;

    private const double ProgressStep = 0.01;

    private readonly ITextDocument _document;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<YamlError> _errors = [];
    private long _errorCount;
    private double _progress;
    private double _notified;
    private volatile bool _complete;
    private volatile string? _stopReason;

    private YamlValidation(ITextDocument document)
    {
        _document = document;
        Completion = Task.Run(RunAsync);
    }

    /// <summary>Starts the check on the thread pool.</summary>
    public static YamlValidation Start(ITextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new YamlValidation(document);
    }

    /// <summary>Completes (never faults) when the check is done, stopped or cancelled.</summary>
    public Task Completion { get; }

    /// <summary>Fraction (0..1) of the source bytes read.</summary>
    public double Progress { get { lock (_gate) return _progress; } }

    /// <summary>The source was read to the end.</summary>
    public bool IsComplete => _complete;

    /// <summary>Why the check stopped early (for example a too long line); null otherwise.</summary>
    public string? StopReason => _stopReason;

    /// <summary>All the errors found (may exceed <see cref="MaxKeptErrors"/>).</summary>
    public long ErrorCount { get { lock (_gate) return _errorCount; } }

    /// <summary>The first <see cref="MaxKeptErrors"/> errors, in line order (a snapshot).</summary>
    public IReadOnlyList<YamlError> Errors { get { lock (_gate) return [.. _errors]; } }

    /// <summary>Raised on the thread pool on new errors, every 1% of progress and at the end.</summary>
    public event EventHandler? Changed;

    /// <summary>Cancels the check.</summary>
    public void Dispose() => _cts.Cancel();

    private async Task RunAsync()
    {
        CancellationToken ct = _cts.Token;
        try
        {
            await CheckAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (LineTooLongException)
        {
            _stopReason = "a line is longer than 16 MiB";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _stopReason = "the source could not be read";
        }
        catch (Exception)
        {
            _stopReason = "the check failed unexpectedly";
        }
        if (_complete) lock (_gate) _progress = 1;
        RaiseChanged();
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        long start = 0;
        long lineBase = 0;
        while (true)
        {
            long errorLine = Parse(start, lineBase, ct);
            if (errorLine < 0)
            {
                _complete = true;
                return;
            }
            await _document.WaitForIndexAsync(ct).ConfigureAwait(false);
            // Resume at the next document start; the error line itself may be one, if it is not where this parse began.
            long from = errorLine > lineBase ? errorLine : errorLine + 1;
            long found = -1;
            for (long i = from; _document.TryGetLine(i, out LineText t, maxBytes: 16); i++)
            {
                if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                if (IsDocumentStart(t.Text))
                {
                    start = t.StartOffset;
                    lineBase = i;
                    found = i;
                    break;
                }
            }
            if (found < 0)
            {
                _complete = true;
                return;
            }
        }
    }

    /// <summary>Parses from <paramref name="start"/>; the 0-based line of the first error, or -1 at the end.</summary>
    private long Parse(long start, long lineBase, CancellationToken ct)
    {
        var source = new SourceText(_document, start);
        var reader = new SourceTextReader(source, MaxLineChars, ct);
        reader.WindowRead = () => ReportProgress(source.Progress);
        var parser = new Parser(reader);
        try
        {
            while (parser.MoveNext())
            {
            }
            return -1;
        }
        catch (YamlException e)
        {
            long line = e.Start.Line - 1 + lineBase;
            AddError(new YamlError(line, e.Start.Column - 1, CleanMessage(e.Message)));
            return line;
        }
    }

    private static bool IsDocumentStart(string text) =>
        text == "---" || text.StartsWith("--- ", StringComparison.Ordinal) || text.StartsWith("---\t", StringComparison.Ordinal);

    private static string CleanMessage(string message) => PositionPrefix().Replace(message, "");

    [GeneratedRegex(@"^(\(Line: \d+, Col: \d+, Idx: \d+\)\s*-?\s*)+")]
    private static partial Regex PositionPrefix();

    private void AddError(YamlError error)
    {
        lock (_gate)
        {
            _errorCount++;
            if (_errors.Count < MaxKeptErrors) _errors.Add(error);
        }
        RaiseChanged();
    }

    private void ReportProgress(double progress)
    {
        bool notify;
        lock (_gate)
        {
            if (progress > _progress) _progress = progress;
            notify = _progress >= _notified + ProgressStep;
            if (notify) _notified = _progress;
        }
        if (notify) RaiseChanged();
    }

    /// <summary>Invokes each handler on its own: a throwing subscriber never stops the check.</summary>
    private void RaiseChanged()
    {
        Delegate[]? handlers = Changed?.GetInvocationList();
        if (handlers is null) return;
        foreach (Delegate handler in handlers)
        {
            try { ((EventHandler)handler)(this, EventArgs.Empty); }
            catch (Exception) { }
        }
    }
}
