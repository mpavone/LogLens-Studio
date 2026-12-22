using LogLens.Core.Documents;

namespace LogLens.Core.Formatting;

/// <summary>Formats a whole source document into a sink, streaming: memory stays bounded on any size.</summary>
public interface IStreamFormatter
{
    /// <summary>The format name used in error lines, e.g. <c>JSON</c>.</summary>
    string FormatName { get; }

    /// <summary>Formats <paramref name="source"/> into <paramref name="sink"/>, reporting the fraction of the source
    /// read so far. Formatting stops at the first syntax error: the sink then gets the error line and the rest of the
    /// source copied unchanged.</summary>
    Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        CancellationToken ct);
}
