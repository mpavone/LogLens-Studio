using LogLens.Core.Documents;

namespace LogLens.Core.Formatting;

/// <summary>
/// Streaming JSON formatter (comments kept, trailing commas dropped). Reads the source in windows through
/// <see cref="SourceText"/>, so memory stays bounded on any size. At the first syntax error it writes the error line,
/// then copies the rest of the source unchanged from the failing byte.
/// </summary>
public sealed class JsonFormatter : IStreamFormatter
{
    public string FormatName => "JSON";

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
        var writer = new JsonValueWriter(sink, options.Indent);
        while (source.ReadNext(ct))
        {
            if (!writer.Feed(source.Window.Span, source.WindowOffset, source.ExactOffsets, out int errorIndex))
            {
                sink.WriteError(new FormatError(source.LinesBefore(errorIndex), source.SourceOffsetAt(errorIndex),
                    writer.ErrorMessage!), FormatName);
                source.CopyRestTo(sink, errorIndex, ct);
                progress?.Report(1);
                return;
            }
            progress?.Report(source.Progress);
        }
        if (!writer.Finish())
            sink.WriteError(new FormatError(source.LinesBefore(0), source.EndOffset, writer.ErrorMessage!), FormatName);
        progress?.Report(1);
    }
}
