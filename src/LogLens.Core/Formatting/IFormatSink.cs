namespace LogLens.Core.Formatting;

/// <summary>Receives the formatted lines produced by a formatter.</summary>
public interface IFormatSink
{
    /// <summary>Number of formatted lines written so far.</summary>
    long LinesWritten { get; }

    /// <summary>Appends one line (UTF-8, without the line terminator) at the given nesting depth.</summary>
    void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset);

    /// <summary>Appends a piece of a line too long to hold whole (UTF-8, no line terminator); the line ends with
    /// <see cref="EndLine"/>. No other write may come between the pieces and <see cref="EndLine"/>.</summary>
    void WriteLinePart(ReadOnlySpan<byte> utf8);

    /// <summary>Ends the line built from <see cref="WriteLinePart"/> pieces (an empty line when there were none).</summary>
    void EndLine(int depth, long sourceOffset);

    /// <summary>Marks the next written line as the first line of the record starting at the 0-based source line.</summary>
    void BeginRecord(long sourceLine);

    /// <summary>Writes the error line (depth 0) and remembers the error.</summary>
    void WriteError(FormatError error, string formatName);

    /// <summary>Appends raw source text, splitting it at LF into lines of depth 0; <paramref name="sourceOffset"/> is the source byte offset of <c>utf8[0]</c>.</summary>
    void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset);
}
