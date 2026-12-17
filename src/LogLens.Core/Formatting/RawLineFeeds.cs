using LogLens.Core.Documents;
using LogLens.Core.Text;

namespace LogLens.Core.Formatting;

/// <summary>
/// Finds LF code units in the raw source bytes of a document (an LF byte, or a UTF-16 LF code unit at a code-unit
/// boundary), so a formatter knows exact source offsets of line starts in any encoding. Offsets given must be at a
/// code-unit boundary (see <see cref="AlignDown"/>).
/// </summary>
internal static class RawLineFeeds
{
    public const int BufferBytes = 64 * 1024;   // even, so chunks keep UTF-16 code units whole

    /// <summary><paramref name="offset"/> moved back to the start of the code unit it falls in.</summary>
    public static long AlignDown(DetectedEncoding encoding, long offset)
    {
        int unit = encoding.CodeUnitSize;
        long from = encoding.PreambleLength;
        return offset <= from ? offset : offset - (offset - from) % unit;
    }

    /// <summary>The offset just past the last LF in [<paramref name="from"/>, <paramref name="to"/>), or -1;
    /// scans backwards, so only the bytes after that LF are read.</summary>
    public static long LastLineEnd(ITextDocument document, long from, long to, byte[] buffer)
    {
        int unit = document.Encoding.CodeUnitSize;
        bool bigEndian = document.Encoding.Kind == TextEncodingKind.Utf16BE;
        to = AlignDown(document.Encoding, to);
        long position = to;
        while (position > from)
        {
            int count = (int)Math.Min(buffer.Length, position - from);
            long start = position - count;
            Span<byte> chunk = buffer.AsSpan(0, Read(document, start, buffer.AsSpan(0, count)));
            if (chunk.Length < count) return -1;   // the source shrank: nothing safe to report
            int lf = LastLf(chunk, unit, bigEndian);
            if (lf >= 0) return start + lf + unit;
            position = start;
        }
        return -1;
    }

    /// <summary>The offset just past the <paramref name="count"/>-th (≥ 1) LF from <paramref name="from"/> on,
    /// or -1 when there are fewer.</summary>
    public static long AfterLineFeeds(ITextDocument document, long from, long count, byte[] buffer)
    {
        int unit = document.Encoding.CodeUnitSize;
        bool bigEndian = document.Encoding.Kind == TextEncodingKind.Utf16BE;
        long position = from;
        while (true)
        {
            int read = Read(document, position, buffer);
            read -= read % unit;
            if (read == 0) return -1;
            ReadOnlySpan<byte> chunk = buffer.AsSpan(0, read);
            int index = 0;
            while ((index = NextLf(chunk, index, unit, bigEndian)) >= 0)
            {
                index += unit;
                if (--count == 0) return position + index;
            }
            position += read;
        }
    }

    private static int Read(ITextDocument document, long offset, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = document.ReadBytes(offset + read, destination[read..]);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }

    /// <summary>The index of the first LF code unit at or after <paramref name="from"/> (a code-unit boundary).</summary>
    private static int NextLf(ReadOnlySpan<byte> chunk, int from, int unit, bool bigEndian)
    {
        while (from < chunk.Length)
        {
            int lf = chunk[from..].IndexOf((byte)'\n');
            if (lf < 0) return -1;
            lf += from;
            if (unit == 1) return lf;
            int start = lf - (bigEndian ? 1 : 0);
            if (start % 2 == 0 && start >= 0 && chunk[start + (bigEndian ? 0 : 1)] == 0) return start;
            from = lf + 1;
        }
        return -1;
    }

    private static int LastLf(ReadOnlySpan<byte> chunk, int unit, bool bigEndian)
    {
        int end = chunk.Length;
        while (end > 0)
        {
            int lf = chunk[..end].LastIndexOf((byte)'\n');
            if (lf < 0) return -1;
            if (unit == 1) return lf;
            int start = lf - (bigEndian ? 1 : 0);
            if (start % 2 == 0 && start >= 0 && start + 1 < chunk.Length && chunk[start + (bigEndian ? 0 : 1)] == 0)
                return start;
            end = lf;
        }
        return -1;
    }
}
