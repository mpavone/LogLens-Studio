using LogLens.Core.Documents;

namespace LogLens.Core.Viewing;

/// <summary>
/// Walks line starts by byte offset, without the line index, so the end of a file can be shown
/// (and scrolled up from) before the background index reaches it. Encoding-safe because
/// <see cref="ITextDocument.FindNextLineStart"/> aligns to code units.
/// </summary>
public static class ByteLineReader
{
    /// <summary>The farthest <see cref="PreviousLineStart"/> looks back; a longer line is shown from this far back.</summary>
    public const int MaxBackScanBytes = 1 << 20;

    private const int InitialWindowBytes = 4 * 1024;

    /// <summary>Start of the last non-empty line (a trailing newline adds no empty line); 0 for an empty file.</summary>
    public static long LastLineStart(ITextDocument doc)
    {
        long length = doc.ByteLength;
        long pre = doc.Encoding.PreambleLength;
        if (length <= pre) return 0;
        return PreviousLineStart(doc, length) is var start and >= 0 ? start : pre;
    }

    /// <summary>Start of the line before the one starting at <paramref name="lineStart"/>; -1 at the first line.</summary>
    public static long PreviousLineStart(ITextDocument doc, long lineStart)
    {
        long pre = doc.Encoding.PreambleLength;
        int unit = doc.Encoding.CodeUnitSize;
        if (lineStart <= pre) return -1;

        for (long window = InitialWindowBytes; ; window = Math.Min(window * 2, MaxBackScanBytes))
        {
            long from = Math.Max(pre, lineStart - window);
            long found = -1;
            for (long s = doc.FindNextLineStart(from); s >= 0 && s < lineStart; s = doc.FindNextLineStart(s + unit))
                found = s;
            if (found >= 0) return found;
            if (from == pre) return -1;
            if (window >= MaxBackScanBytes)
                return pre + (from - pre) / unit * unit;
        }
    }

    /// <summary>Start of the line after the one at <paramref name="lineStart"/>; -1 at the end of the file.</summary>
    public static long NextLineStart(ITextDocument doc, long lineStart)
    {
        long next = doc.FindNextLineStart(lineStart + doc.Encoding.CodeUnitSize);
        return next >= 0 && next < doc.ByteLength ? next : -1;
    }
}
