using System.Text;
using MLogPad.Core.Documents;

namespace MLogPad.Gui.TextView;

/// <summary>
/// Builds the text of a selection from the document (any thread; the view runs it on the thread pool). Rows map to
/// document lines through the row source, lines are joined with <c>\n</c>, and the text is the decoded line content
/// (control chars as they are, not their display symbols; the display mapping is 1:1, so char indexes carry over).
/// A line truncated for display is copied whole: a line is first read at the display cap and, when truncated,
/// again with <c>int.MaxValue</c>. Char indexes on the first and last row refer to the display text, so a partial
/// selection of a truncated line covers its displayed part only — except that an end at or beyond the end of the
/// displayed part (or <see cref="TextPosition.LineEnd"/>) stands for the end of the full line. The result is null
/// when a line cannot be read or the rows/document generation changed meanwhile; <see cref="Result.TooLarge"/> when
/// it would exceed the char limit (checked before reading a long line: a line of N bytes has at least N/4 chars).
/// </summary>
internal static class SelectionText
{
    /// <summary>Clipboard limit (spec §7.6): 64 MiB of UTF-16 = 33,554,432 chars.</summary>
    public const long MaxClipboardChars = 64L * 1024 * 1024 / 2;

    public readonly record struct Result(string? Text, bool TooLarge);

    public static Result Build(ITextDocument doc, IRowSource rows, long version, TextPosition start, TextPosition end,
        long maxChars, CancellationToken ct)
    {
        if (start > end) (start, end) = (end, start);
        if (start == end) return new Result(string.Empty, false);
        Func<long> generation = doc is LogDocument ld ? () => ld.Generation : static () => 0;
        long gen = generation();
        var sb = new StringBuilder();
        for (long row = start.Row; row <= end.Row; row++)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Version != version || row >= rows.RowCount) return default;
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
}
