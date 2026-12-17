namespace LogLens.Core.Formatting;

/// <summary>Receives the formatted lines produced by a formatter.</summary>
public interface IFormatSink
{
    /// <summary>Number of formatted lines written so far.</summary>
    long LinesWritten { get; }

    /// <summary>Appends one line (UTF-8, without the line terminator) at the given nesting depth.</summary>
    void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset);

    /// <summary>Marks the next written line as the first line of the record starting at the 0-based source line.</summary>
    void BeginRecord(long sourceLine);

    /// <summary>Writes the error line (depth 0) and remembers the error.</summary>
    void WriteError(FormatError error, string formatName);

    /// <summary>Appends raw source text, splitting it at LF into lines of depth 0; <paramref name="sourceOffset"/> is the source byte offset of <c>utf8[0]</c>.</summary>
    void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset);
}
