using System.Globalization;
using System.Text;
using LogLens.Core.Viewing;

namespace LogLens.Core.Csv;

/// <summary>Column helpers for the grid: spreadsheet-style names, width estimates, number detection and display text.</summary>
public static class CsvColumns
{
    public const int MinWidth = 4;
    public const int MaxWidth = 60;

    /// <summary>A, B, … Z, AA, AB, … (spreadsheet column names for 0-based <paramref name="column"/>).</summary>
    public static string Name(int column)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        var sb = new StringBuilder();
        for (int n = column + 1; n > 0; n = (n - 1) / 26) sb.Insert(0, (char)('A' + (n - 1) % 26));
        return sb.ToString();
    }

    /// <summary>Width in characters per column: the longest displayed cell of <paramref name="sample"/>, clamped to
    /// <see cref="MinWidth"/>–<see cref="MaxWidth"/>.</summary>
    public static int[] EstimateWidths(IReadOnlyList<CsvRecord> sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        int columns = 0;
        foreach (var r in sample) columns = Math.Max(columns, r.Cells.Count);
        var widths = new int[columns];
        foreach (var r in sample)
            for (int i = 0; i < r.Cells.Count; i++)
                widths[i] = Math.Max(widths[i], Math.Min(r.Cells[i].Text.Length, MaxWidth));
        for (int i = 0; i < widths.Length; i++) widths[i] = Math.Clamp(widths[i], MinWidth, MaxWidth);
        return widths;
    }

    /// <summary>Integer, decimal or exponent in invariant culture; with delimiter <c>;</c> also decimal comma with
    /// optional <c>.</c> thousands separators (<c>1.234,50</c>). Empty cells, dates and text are not numbers.</summary>
    public static bool IsNumber(string cell, CsvDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        if (cell is null) return false;
        var s = cell.AsSpan().Trim();
        if (s.Length == 0) return false;
        if (s[0] is '+' or '-') s = s[1..];
        if (IsInvariant(s)) return true;
        return dialect.Delimiter == ';' && IsDecimalComma(s);
    }

    /// <summary>The value of a cell <see cref="IsNumber"/> accepts; null for any other cell. With
    /// <paramref name="decimalComma"/> (delimiter <c>;</c> only) a <c>.</c> is a thousands separator, so that
    /// <c>1.234</c> reads as in <c>1.234,50</c> (a whole column is read one way).</summary>
    public static double? ParseNumber(string cell, CsvDialect dialect, bool decimalComma = false)
    {
        if (!IsNumber(cell, dialect)) return null;
        var s = cell.AsSpan().Trim();
        if (!(decimalComma && dialect.Delimiter == ';')
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return value;
        // A decimal comma (delimiter ';'): "1.234,50" → 1234.50.
        string normal = s.ToString().Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        return double.TryParse(normal, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : null;
    }

    private static bool IsInvariant(ReadOnlySpan<char> s)
    {
        int i = 0, digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i])) { i++; digits++; }
        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i])) { i++; digits++; }
        }
        if (digits == 0) return false;
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            i++;
            if (i < s.Length && s[i] is '+' or '-') i++;
            int exp = 0;
            while (i < s.Length && char.IsAsciiDigit(s[i])) { i++; exp++; }
            if (exp == 0) return false;
        }
        return i == s.Length;
    }

    private static bool IsDecimalComma(ReadOnlySpan<char> s)
    {
        int comma = s.IndexOf(',');
        var integer = comma < 0 ? s : s[..comma];
        if (comma >= 0)
        {
            var frac = s[(comma + 1)..];
            if (frac.Length == 0) return false;
            foreach (char c in frac) if (!char.IsAsciiDigit(c)) return false;
        }
        if (integer.Length == 0) return false;
        if (integer.IndexOf('.') < 0)
        {
            foreach (char c in integer) if (!char.IsAsciiDigit(c)) return false;
            return true;
        }
        // Thousands: 1-3 digits, then groups of exactly 3.
        int group = 0, groups = 0;
        foreach (char c in integer)
        {
            if (c == '.')
            {
                if (groups == 0 ? group is < 1 or > 3 : group != 3) return false;
                groups++;
                group = 0;
            }
            else if (char.IsAsciiDigit(c)) group++;
            else return false;
        }
        return group == 3;
    }

    /// <summary>Cell text for one grid line: each line break (CR, LF or CRLF) becomes a single <c>↵</c>, other
    /// control characters as <see cref="DisplayText.ForDisplay"/>.</summary>
    public static string Display(string cellText)
    {
        ArgumentNullException.ThrowIfNull(cellText);
        if (cellText.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            var sb = new StringBuilder(cellText.Length);
            for (int i = 0; i < cellText.Length; i++)
            {
                char c = cellText[i];
                if (c == '\r')
                {
                    sb.Append('↵');
                    if (i + 1 < cellText.Length && cellText[i + 1] == '\n') i++;
                }
                else if (c == '\n') sb.Append('↵');
                else sb.Append(c);
            }
            cellText = sb.ToString();
        }
        return DisplayText.ForDisplay(cellText);
    }
}
