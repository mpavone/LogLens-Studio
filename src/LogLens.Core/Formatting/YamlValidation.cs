using System.Text.RegularExpressions;
using LogLens.Core.Documents;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace LogLens.Core.Formatting;

/// <summary>A YAML syntax error: 0-based <see cref="Line"/> and <see cref="Column"/> (chars) of the source.</summary>
public readonly record struct YamlError(long Line, long Column, string Message);

/// <summary>
/// Checks the syntax of a YAML document in the background. Only YamlDotNet's <see cref="Parser"/> is used and its
/// events are discarded: nothing is constructed, tags are not resolved and aliases are not expanded. After an error
/// the parser cannot go on, so the check resumes at the next <c>---</c> line (a new document), in the same read of the
/// source. Memory and time are bounded: a line longer than <see cref="MaxLineChars"/> stops the check, nesting deeper
/// than <see cref="MaxNestingDepth"/> levels is an error (the check resumes at the next document), and only the first
/// <see cref="MaxKeptErrors"/> errors are kept.
/// <para>Error lines are lines of the document: they count LFs only, as the line index does, although the parser also
/// breaks lines at a lone CR, NEL, LS and PS; an error the parser reports at the end of the stream, after a final LF,
/// is on the last line. Only an error reported more than <see cref="SourceTextReader.KeepChars"/> chars behind what
/// the parser had read (the start of a huge token) keeps the parser's own line count from the start of its document,
/// so it may drift by the lone CR, NEL, LS or PS line breaks before it.</para>
/// </summary>
public sealed partial class YamlValidation : IDisposable
{
    public const int MaxKeptErrors = 1000;
    public const int MaxLineChars = 16 * 1024 * 1024;
    internal const int MaxNestingDepth = 1000;

    private const double ProgressStep = 0.01;
    private const int EventsPerCancellationCheck = 4096;
    private const string NestingMessage = "nesting deeper than 1,000 levels";
    private const string FlowIndentMessage =
        "While scanning a plain scalar in a flow collection, found a line not indented more than the enclosing block.";

    private readonly ITextDocument _document;
    private readonly bool _completeLinesOnly;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<YamlError> _errors = [];
    private long _errorCount;
    private double _progress;
    private double _notified;
    private volatile bool _complete;
    private volatile string? _stopReason;

    private YamlValidation(ITextDocument document, bool completeLinesOnly)
    {
        _document = document;
        _completeLinesOnly = completeLinesOnly;
        Completion = Task.Run(Run);
    }

    /// <summary>Starts the check on the thread pool.</summary>
    public static YamlValidation Start(ITextDocument document) => Start(document, completeLinesOnly: false);

    /// <summary>Starts the check on the thread pool. <paramref name="completeLinesOnly"/>: a UTF-8 source is checked
    /// only up to the end of its last complete line, so the partial last line of a growing (followed) document is not
    /// reported as an error before it is complete.</summary>
    public static YamlValidation Start(ITextDocument document, bool completeLinesOnly)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new YamlValidation(document, completeLinesOnly);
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

    private void Run()
    {
        CancellationToken ct = _cts.Token;
        try
        {
            Check(ct);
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

    /// <summary>One read of the source: a parser from the start, then after each error a new parser on the same reader
    /// from the next document start.</summary>
    private void Check(CancellationToken ct)
    {
        var source = new SourceText(_document) { CompleteLinesOnly = _completeLinesOnly };
        var reader = new SourceTextReader(source, MaxLineChars, ct);
        reader.WindowRead = () => ReportProgress(source.Progress);
        long start = 0;      // position (chars) where the current parser began
        long lineBase = 0;   // its line
        while (true)
        {
            if (Parse(reader, start, lineBase, ct) is not { } error)
            {
                _complete = true;
                return;
            }
            // Resume at the next document start; the error line itself may be one, if it is not where this parse began.
            long from;
            bool skipFirstLine;
            if (error.Position < reader.HeldStart)
            {
                // Reported at the start of a huge token: no document start lies between it and what the parser read.
                from = reader.HeldStart;
                skipFirstLine = true;
            }
            else if (error.Line > lineBase && reader.LineStartOf(error.Position) is >= 0 and var lineStart)
            {
                from = lineStart;
                skipFirstLine = false;
            }
            else
            {
                from = Math.Max(start, reader.HeldStart);
                skipFirstLine = true;
            }
            start = reader.SkipToDocumentStart(from, skipFirstLine);
            if (start < 0)
            {
                _complete = true;
                return;
            }
            lineBase = reader.LinesBefore(start);
        }
    }

    private readonly record struct Stop(long Position, long Line);

    /// <summary>Parses from the reader's position (<paramref name="start"/>, on line <paramref name="lineBase"/>) and
    /// records the first error; where and on which line it is, or null at the end.</summary>
    private Stop? Parse(SourceTextReader reader, long start, long lineBase, CancellationToken ct)
    {
        var scanner = new Scanner(reader);
        var parser = new Parser(scanner);
        int depth = 0;
        int events = 0;
        try
        {
            while (parser.MoveNext())
            {
                if (++events % EventsPerCancellationCheck == 0) ct.ThrowIfCancellationRequested();
                if (parser.Current is SequenceStart or MappingStart)
                {
                    if (++depth > MaxNestingDepth)
                        return Record(reader, start, lineBase, parser.Current.Start, NestingMessage);
                }
                else if (parser.Current is SequenceEnd or MappingEnd) depth--;
            }
            return null;
        }
        catch (YamlException e)
        {
            return Record(reader, start, lineBase, e.Start, CleanMessage(e.Message));
        }
        catch (InvalidOperationException e) when (e.GetType() == typeof(InvalidOperationException)
                                                  && e.TargetSite?.DeclaringType == typeof(Scanner))
        {
            // YamlDotNet's scanner (ScanPlainScalar) throws a bare InvalidOperationException, not a YamlException, when
            // a line inside a flow collection is not indented more than the enclosing block (as in "b: [1, 2" then
            // "c: 3" on the next line, typical of an unclosed flow). It is a syntax error, at the scanner's position:
            // the start of that line's text. Only that exact exception from the scanner: ObjectDisposedException (an
            // InvalidOperationException) and anything else still end the check as before.
            return Record(reader, start, lineBase, scanner.CurrentPosition, FlowIndentMessage);
        }
    }

    /// <summary>Adds the error at <paramref name="mark"/> (relative to <paramref name="start"/>) with its document line
    /// and column, from the chars the reader still holds.</summary>
    private Stop Record(SourceTextReader reader, long start, long lineBase, Mark mark, string message)
    {
        long position = Math.Min(start + mark.Index, reader.HeldEnd);
        long line, column;
        if (position >= reader.HeldStart)
        {
            line = reader.LinesBefore(position);
            long at = position;
            // At the end of the stream after a final LF: the last line, at its end.
            if (position == reader.HeldEnd && position > reader.HeldStart && reader.LinesBefore(position - 1) < line)
            {
                line--;
                at = position - 1;
            }
            long lineStart = reader.LineStartOf(at);
            column = lineStart >= 0 ? at - lineStart : mark.Column - 1;
        }
        else
        {
            line = lineBase + mark.Line - 1;
            column = mark.Column - 1;
        }
        AddError(new YamlError(line, column, message));
        return new Stop(position, line);
    }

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
