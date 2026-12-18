using System.Text;
using LogLens.Core.Documents;

namespace LogLens.Core.Csv;

/// <summary>Decodes one indexed record into cells (RFC 4180: a quote opens a quoted field only at the start of a
/// field, <c>""</c> is an escaped quote). Reads through <see cref="ITextDocument.ReadBytes"/>; never throws on
/// malformed data.</summary>
public static class CsvRecordReader
{
    public static CsvRecord Read(ITextDocument doc, CsvRecordIndex index, long record, int maxCellChars = 4096,
        int maxRecordBytes = 1 << 20)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(index);
        var (text, truncated) = Decode(doc, index, record, maxRecordBytes);
        var cells = Parse(text, index.Dialect, maxCellChars, int.MaxValue);
        return new CsvRecord(record, cells, index.IsMalformed(record), truncated);
    }

    /// <summary>Full text of one cell, up to <paramref name="maxChars"/>; empty when the record has fewer columns.</summary>
    public static string ReadCell(ITextDocument doc, CsvRecordIndex index, long record, int column, int maxChars = 65536)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        var (text, _) = Decode(doc, index, record, 1 << 20);
        var cells = Parse(text, index.Dialect, maxChars, column + 1);
        return column < cells.Count ? cells[column].Text : "";
    }

    private static (string Text, bool Truncated) Decode(ITextDocument doc, CsvRecordIndex index, long record, int maxRecordBytes)
    {
        var enc = index.Encoding;
        long start = Math.Max(index.RecordStart(record), enc.PreambleLength);
        long end = index.RecordEnd(record);
        long length = Math.Max(0, end - start);
        bool truncated = length > maxRecordBytes;
        int count = (int)Math.Min(length, maxRecordBytes);
        int unit = enc.CodeUnitSize;
        count -= count % unit;
        var buffer = new byte[count];
        int read = count == 0 ? 0 : doc.ReadBytes(start, buffer);
        read -= read % unit;
        string text = enc.Encoding.GetString(buffer, 0, read);
        if (!truncated)
        {
            // Strip only the record terminator: LF, and a CR right before it.
            if (text.EndsWith('\n')) text = text[..^1];
            if (text.EndsWith('\r')) text = text[..^1];
        }
        return (text, truncated);
    }

    private static List<CsvCell> Parse(string s, CsvDialect dialect, int maxCellChars, int maxCells)
    {
        var cells = new List<CsvCell>();
        var sb = new StringBuilder();
        char delim = dialect.Delimiter, quote = dialect.Quote;
        bool quoting = quote != CsvDialect.NoQuote;
        bool inQuotes = false, cut = false, lineBreak = false, fieldStart = true;

        void Append(char c)
        {
            if (c is '\r' or '\n') lineBreak = true;
            if (sb.Length < maxCellChars) sb.Append(c);
            else cut = true;
        }

        void EndCell()
        {
            cells.Add(new CsvCell(sb.ToString(), cut, lineBreak));
            sb.Clear();
            cut = lineBreak = false;
            fieldStart = true;
        }

        for (int i = 0; i < s.Length && cells.Count < maxCells; i++)
        {
            char c = s[i];
            if (inQuotes)
            {
                if (c == quote)
                {
                    if (i + 1 < s.Length && s[i + 1] == quote) { Append(quote); i++; }
                    else inQuotes = false;
                }
                else Append(c);
                continue;
            }
            if (c == delim) { EndCell(); continue; }
            if (quoting && c == quote && fieldStart) { inQuotes = true; fieldStart = false; continue; }
            fieldStart = false;
            Append(c);
        }
        if (cells.Count < maxCells) EndCell();
        return cells;
    }
}
