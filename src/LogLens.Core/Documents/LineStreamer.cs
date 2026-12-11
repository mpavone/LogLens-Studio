using System.Buffers;

namespace LogLens.Core.Documents;

/// <summary>Receives one line of <see cref="LineStreamer.ReadLines(ITextDocument, long, long, LineAction, CancellationToken)"/>:
/// its 0-based number and its text, valid only during the call. Return false to stop.</summary>
public delegate bool LineAction(long line, ReadOnlySpan<char> text);

/// <summary>
/// Reads runs of consecutive indexed lines fast: the document is read in large buffers, split at LFs and
/// each line decoded into a reused char buffer, so there is no per-line string, cache lookup or index lookup
/// (unlike calling <see cref="ITextDocument.GetLine"/> per line). The text is exactly what
/// <c>GetLine(line, int.MaxValue).Text</c> returns: whole lines, without LF or CR+LF. A line longer than the
/// buffer is read whole through <see cref="ITextDocument.GetLine"/>.
/// Only indexed lines are delivered: a range reaching past <see cref="ITextDocument.LineCount"/> (e.g. while
/// indexing is still running, or bytes appended after the last indexed line) is clipped to it.
/// </summary>
public static class LineStreamer
{
    internal const int DefaultBufferSize = 1 << 20;
    private const int InitialCharBuffer = 4096;

    /// <summary>Passes lines <paramref name="firstLine"/> .. <paramref name="firstLine"/> + <paramref name="count"/> - 1
    /// (clipped to <see cref="ITextDocument.LineCount"/>) to <paramref name="onLine"/>, in order.</summary>
    /// <returns>The number of lines passed. Fewer than asked when <paramref name="onLine"/> returned false or the
    /// file shrank or changed under the read.</returns>
    public static long ReadLines(ITextDocument doc, long firstLine, long count, LineAction onLine,
        CancellationToken ct = default) => ReadLines(doc, firstLine, count, onLine, DefaultBufferSize, ct);

    internal static long ReadLines(ITextDocument doc, long firstLine, long count, LineAction onLine, int bufferSize,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(onLine);
        ArgumentOutOfRangeException.ThrowIfNegative(firstLine);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ct.ThrowIfCancellationRequested();

        long stop = firstLine + Math.Min(count, Math.Max(0, doc.LineCount - firstLine));
        if (firstLine >= stop || !doc.TryGetLine(firstLine, out var first, 0)) return 0;

        var units = new CodeUnits(doc.Encoding);
        var encoding = doc.Encoding.Encoding;
        int unit = units.Size;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        char[] chars = ArrayPool<char>.Shared.Rent(InitialCharBuffer);
        try
        {
            long line = firstLine;
            long pos = first.StartOffset;
            while (line < stop)
            {
                ct.ThrowIfCancellationRequested();
                int n = doc.ReadBytes(pos, buffer.AsSpan(0, bufferSize));
                var span = buffer.AsSpan(0, n);
                int lineStart = 0;
                while (line < stop)
                {
                    int lf = units.IndexOfLf(span[lineStart..]);
                    if (lf < 0) break;
                    lf += lineStart;
                    int contentEnd = lf > lineStart && units.IsUnit(span, lf - unit, '\r') ? lf - unit : lf;
                    if (!Deliver(span[lineStart..contentEnd], line++)) return line - firstLine;
                    lineStart = lf + unit;
                }
                if (line >= stop) break;

                if (n < bufferSize)
                {
                    // End of the file: what follows the last LF is the unterminated last line (a short read
                    // that is not the end means the file shrank: stop).
                    if (pos + n >= doc.ByteLength) Deliver(span[lineStart..], line++);
                    break;
                }
                if (lineStart == 0)
                {
                    // No LF in a full buffer: a long line; let the document read it whole.
                    var text = doc.GetLine(line, int.MaxValue);
                    if (!onLine(line++, text.Text)) break;
                    if (text.NextLineStart <= pos) break; // end unknown: the document changed
                    pos = text.NextLineStart;
                    continue;
                }
                pos += lineStart;
            }
            return line - firstLine;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            ArrayPool<byte>.Shared.Return(buffer);
        }

        bool Deliver(ReadOnlySpan<byte> bytes, long number)
        {
            int max = encoding.GetMaxCharCount(bytes.Length);
            if (max > chars.Length)
            {
                ArrayPool<char>.Shared.Return(chars);
                chars = ArrayPool<char>.Shared.Rent(max);
            }
            int decoded = encoding.GetChars(bytes, chars);
            return onLine(number, chars.AsSpan(0, decoded));
        }
    }
}
