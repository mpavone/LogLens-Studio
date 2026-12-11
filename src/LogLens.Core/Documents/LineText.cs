namespace LogLens.Core.Documents;

/// <summary>
/// One decoded line. <see cref="Text"/> excludes the LF and a preceding CR.
/// <see cref="ContentEndOffset"/> is the end of the full line content (before its terminator),
/// even when <see cref="Text"/> is truncated. <see cref="Line"/> is -1 when not known (unindexed).
/// <see cref="ContentEndOffset"/> and <see cref="NextLineStart"/> are both -1 when the line's end
/// is not determinable yet: the line is longer than the bounded forward search and its end has
/// not been indexed (<see cref="IsTruncated"/> is then true). Retry once indexing has progressed.
/// </summary>
public readonly record struct LineText(long Line, long StartOffset, long ContentEndOffset,
    long NextLineStart, string Text, bool IsTruncated)
{
    public const int DefaultMaxBytes = 65536;
}
