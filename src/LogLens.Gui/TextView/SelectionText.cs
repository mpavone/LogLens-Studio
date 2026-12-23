using LogLens.Core.Folding;
using LogLens.Core.Viewing;
using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;

namespace LogLens.Gui.TextView;

/// <summary>
/// Builds the text of a selection from the document (any thread; the view runs it on the thread pool). Rows map to
/// document lines through the row source, lines are joined with <c>\n</c>, and the text is the decoded line content
/// (control chars as they are, not their display symbols; the display mapping is 1:1, so char indexes carry over).
/// A line truncated for display is copied whole: a line is first read at the display cap and, when truncated,
/// again with <c>int.MaxValue</c>. Char indexes on the first and last row refer to the display text, so a partial
/// selection of a truncated line covers its displayed part only — except that an end at or beyond the end of the
/// displayed part (or <see cref="TextPosition.LineEnd"/>) stands for the end of the full line. The result is null
/// when a line cannot be read or the rows/document generation changed meanwhile; <see cref="Result.TooLarge"/> when
/// it would exceed the char limit. Bytes give a cheap lower bound — N bytes of UTF-8 or UTF-16 (line terminators and
/// replaced invalid bytes included) decode to at least N/4 chars — checked before reading: once for the whole
/// selection when its rows show contiguous document lines (rows map to lines in increasing order, so the line span
/// equals the row span only without gaps; a filtered view with gaps skips this check), and before re-reading each
/// truncated line in full. Cancellation (<paramref name="ct"/>) throws <see cref="OperationCanceledException"/>;
/// progress (rows done / rows selected, 0..1) is reported at most once per <c>progressInterval</c> (default 250 ms).
/// Folded rows (<see cref="FoldingRowSource"/>) are copied as the contiguous lines they stand for (<see cref="Unfold"/>):
/// a collapsed row brings the whole text of its node, unless the selection is part of that row's own text.
/// </summary>
internal static class SelectionText
{
    /// <summary>Clipboard limit (spec §7.6): 64 MiB of UTF-16 = 33,554,432 chars.</summary>
    public const long MaxClipboardChars = 64L * 1024 * 1024 / 2;

    public readonly record struct Result(string? Text, bool TooLarge);

    public static Result Build(ITextDocument doc, IRowSource rows, long version, TextPosition start, TextPosition end,
        long maxChars, IProgress<double>? progress, CancellationToken ct, TimeSpan? progressInterval = null)
    {
        if (start > end) (start, end) = (end, start);
        if (start == end) return new Result(string.Empty, false);
        rows = Unfold(doc, rows, ref start, ref end);
        Func<long> generation = doc is LogDocument ld ? () => ld.Generation : static () => 0;
        long gen = generation();
        if (SpanTooLarge(doc, rows, start.Row, end.Row, maxChars)) return new Result(null, true);
        var interval = progressInterval ?? TimeSpan.FromMilliseconds(250);
        var clock = Stopwatch.StartNew();
        var nextReport = interval;
        double total = end.Row - start.Row + 1;
        var sb = new StringBuilder();
        for (long row = start.Row; row <= end.Row; row++)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Version != version || row >= rows.RowCount) return default;
            if (progress is not null && ((row - start.Row) & 255) == 0 && row > start.Row && clock.Elapsed >= nextReport)
            {
                progress.Report((row - start.Row) / total);
                nextReport = clock.Elapsed + interval;
            }
            long docLine = rows.DocumentLine(row);
            if (docLine < 0 || !doc.TryGetLine(docLine, out var shown, VisibleLineCache.MaxDisplayBytes)) return default;

            int from = row == start.Row ? start.CharIndex : 0;
            int to = row == end.Row ? end.CharIndex : TextPosition.LineEnd;
            string text = shown.Text;
            if (shown.IsTruncated)
            {
                // Indexes at the end of the displayed part mean the end of the full line.
                if (from >= shown.Text.Length) from = TextPosition.LineEnd;
                if (to >= shown.Text.Length) to = TextPosition.LineEnd;
                if (to == TextPosition.LineEnd && from != TextPosition.LineEnd)
                {
                    long bytes = shown.ContentEndOffset >= 0
                        ? shown.ContentEndOffset - shown.StartOffset
                        : Math.Max(0, doc.ByteLength - shown.StartOffset);
                    if (sb.Length + bytes / 4 > maxChars) return new Result(null, true);
                    if (!doc.TryGetLine(docLine, out var full, int.MaxValue) || full.IsTruncated) return default;
                    text = full.Text;
                }
            }
            from = Math.Min(from, text.Length);
            to = Math.Max(from, Math.Min(to, text.Length));
            if (row > start.Row) sb.Append('\n');
            if (sb.Length + (long)(to - from) > maxChars) return new Result(null, true);
            sb.Append(text, from, to - from);
        }
        if (rows.Version != version || generation() != gen) return default;
        return new Result(sb.ToString(), false);
    }

    /// <summary>Folded rows: the selection <paramref name="start"/>..<paramref name="end"/> (ordered) as rows of the
    /// contiguous document lines from the first selected line to the last line of the last selected row — its node's
    /// last hidden line when that row is a collapsed opening line (then up to the end of that line; while the node's
    /// end is not scanned yet, the last line scanned). A selection ending at the start of a later row ends there; a
    /// selection inside the text of one row (ending before the end of that line's text in
    /// <paramref name="doc"/>) is only that text, so the rows are returned as they are. The rows returned keep the
    /// folded rows' <see cref="IRowSource.Version"/>, so a change of the folding is still seen. Other rows are returned
    /// as they are. Reads depths and, for a one-row selection, that row's line: run it off the UI thread.</summary>
    internal static IRowSource Unfold(ITextDocument doc, IRowSource rows, ref TextPosition start, ref TextPosition end)
    {
        if (rows is not FoldingRowSource folding) return rows;
        long first = folding.DocumentLine(start.Row);
        long lastShown = folding.DocumentLine(end.Row);
        if (first < 0 || lastShown < first) return rows;   // gone meanwhile: the caller sees the change
        if (start.Row == end.Row && end.CharIndex != TextPosition.LineEnd
            && (!doc.TryGetLine(lastShown, out var shown, VisibleLineCache.MaxDisplayBytes)
                || end.CharIndex < shown.Text.Length))
            return rows;   // inside the line's own text (or the line is gone: the caller sees it)
        bool endsAtRowStart = end.Row > start.Row && end.CharIndex == 0;
        long last = endsAtRowStart ? lastShown : Math.Max(lastShown, folding.LastLineOfRow(end.Row));
        int endChar = last != lastShown ? TextPosition.LineEnd : end.CharIndex;
        start = new TextPosition(0, start.CharIndex);
        end = new TextPosition(last - first, endChar);
        return new LineRange(folding, first, last - first + 1);
    }

    /// <summary>Rows 0..<c>count</c> − 1 showing lines <c>first</c>.. of the document, numbered by
    /// <c>numbering</c>'s version.</summary>
    private sealed class LineRange(IRowSource numbering, long first, long count) : IRowSource
    {
        /// <inheritdoc/>
        public long RowCount => count;

        /// <inheritdoc/>
        public long Version => numbering.Version;

        /// <inheritdoc/>
        public long DocumentLine(long row) => row >= 0 && row < count ? first + row : -1;

        /// <inheritdoc/>
        public long RowOfLine(long documentLine) =>
            documentLine < first ? (count > 0 ? 0 : -1) : documentLine - first < count ? documentLine - first : -1;

        /// <inheritdoc/>
        public event EventHandler? Changed   // a fixed range: never raised
        {
            add { }
            remove { }
        }
    }

    /// <summary>True when rows [<paramref name="first"/>, <paramref name="last"/>] show contiguous document lines and
    /// the full lines strictly between the two ends alone have more than 4 × <paramref name="maxChars"/> bytes (two
    /// line reads of 0 bytes: only their offsets are needed).</summary>
    private static bool SpanTooLarge(ITextDocument doc, IRowSource rows, long first, long last, long maxChars)
    {
        if (last - first < 2) return false;
        long a = rows.DocumentLine(first + 1), b = rows.DocumentLine(last);
        if (a < 0 || b - a != last - first - 1) return false;   // gaps (filtered rows): no sound bound
        if (!doc.TryGetLine(a, out var from, 0) || !doc.TryGetLine(b, out var to, 0)) return false;
        return (to.StartOffset - from.StartOffset) / 4 > maxChars;
    }
}
