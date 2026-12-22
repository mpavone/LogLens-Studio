using LogLens.Core.Documents;

namespace LogLens.Core.Formatting;

/// <summary>
/// Streaming XML formatter: one element per line, attributes as written, text-only and mixed-content elements and
/// <c>xml:space="preserve"</c> copied as written, comments, CDATA, processing instructions and the DOCTYPE on their own
/// lines, every token byte-exact (entities and character references never expanded or resolved, no DTD processed).
/// Reads the source in windows through <see cref="SourceText"/> with its own tokenizer (<see cref="XmlTokenizer"/>),
/// so memory stays bounded on any size. At the first well-formedness error it writes the error line, then copies the
/// rest of the source unchanged from the failing byte.
/// </summary>
public sealed class XmlFormatter : IStreamFormatter
{
    /// <summary>Source bytes buffered at most to decide how an element is laid out (see <see cref="XmlLookahead"/>).</summary>
    internal const int LookaheadBytes = 1 << 20;

    private readonly int _lookaheadBytes;

    public XmlFormatter()
        : this(LookaheadBytes)
    {
    }

    /// <summary>Test seam: a lookahead of <paramref name="lookaheadBytes"/>.</summary>
    internal XmlFormatter(int lookaheadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookaheadBytes);
        _lookaheadBytes = lookaheadBytes;
    }

    public string FormatName => "XML";

    public Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        return FormatAsync(new SourceText(source), sink, options, progress, ct);
    }

    /// <summary>Formats any <see cref="SourceText"/>, e.g. a payload held in memory.</summary>
    internal Task FormatAsync(SourceText source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() => Format(source, sink, options, progress, ct), ct);
    }

    private void Format(SourceText source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        CancellationToken ct)
    {
        var lookahead = new XmlLookahead(new XmlLayout(sink, options.Indent, source.ExactOffsets), _lookaheadBytes);
        var tokenizer = new XmlTokenizer(lookahead);
        while (source.ReadNext(ct))
        {
            if (!tokenizer.Feed(source.Window.Span, source.WindowOffset, source.ExactOffsets))
            {
                lookahead.Abort();
                int index = tokenizer.ErrorIndex;
                long offset = tokenizer.ErrorCarry.IsEmpty ? source.SourceOffsetAt(index) : tokenizer.ErrorOffset;
                sink.WriteError(new FormatError(source.LinesBefore(index), offset, tokenizer.ErrorMessage!), FormatName);
                source.CopyRestTo(sink, tokenizer.ErrorCarry, tokenizer.ErrorOffset, index, ct);
                progress?.Report(1);
                return;
            }
            progress?.Report(source.Progress);
        }
        if (!tokenizer.Finish())
        {
            lookahead.Abort();
            bool carry = !tokenizer.ErrorCarry.IsEmpty;
            sink.WriteError(new FormatError(source.LinesBefore(0), carry ? tokenizer.ErrorOffset : source.EndOffset,
                tokenizer.ErrorMessage!), FormatName);
            if (carry) source.CopyRestTo(sink, tokenizer.ErrorCarry, tokenizer.ErrorOffset, 0, ct);
        }
        progress?.Report(1);
    }
}
