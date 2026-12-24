using System.Globalization;
using LogLens.Core.Documents;
using LogLens.Core.Viewing;

namespace LogLens.Core.Csv;

/// <summary>
/// Sorts the rows of the CSV grid by one column: the records the rows show now (a snapshot), in a new order. A column
/// whose non-empty cells are all numbers (<see cref="CsvColumns.IsNumber"/>) sorts by value, any other by text (the
/// current culture, case ignored, then ordinal). Empty cells come last in both directions; equal cells keep their row
/// order. Each record is read up to <paramref name="column"/>, its cell cut at <see cref="MaxKeyChars"/>.
/// </summary>
public static class CsvSort
{
    /// <summary>The most rows a sort takes (the keys are held in memory).</summary>
    public const long MaxRows = 2_000_000;

    /// <summary>Chars of a cell compared.</summary>
    public const int MaxKeyChars = 64;

    /// <summary>Bytes of a record read for its key.</summary>
    private const int MaxRecordBytes = 1 << 20;

    /// <summary>Thread pool: the records of <paramref name="rows"/> (rows 0 to its count now) ordered by
    /// <paramref name="column"/>. Progress goes from 0 to 1 (reading the keys, then sorting).</summary>
    /// <exception cref="ArgumentOutOfRangeException">More than <see cref="MaxRows"/> rows, or a negative column.</exception>
    public static Task<long[]> SortAsync(ITextDocument doc, CsvRecordIndex index, IRowSource rows, int column, bool descending,
        IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        long count = rows.RowCount;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxRows, nameof(rows));
        return Task.Run(() => Sort(doc, index, rows, (int)count, column, descending, progress, ct), ct);
    }

    private static long[] Sort(ITextDocument doc, CsvRecordIndex index, IRowSource rows, int count, int column,
        bool descending, IProgress<double>? progress, CancellationToken ct)
    {
        var records = new long[count];
        var texts = new string[count];
        int n = 0;
        for (long row = 0; row < count; row++)
        {
            if ((row & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(0.9 * row / Math.Max(1, count));
            }
            long record = rows.DocumentLine(row);
            if (record < 0) continue;   // the rows changed under the sort: the rest is not ours
            var cells = CsvRecordReader.Read(doc, index, record, MaxKeyChars, MaxRecordBytes, column + 1).Cells;
            records[n] = record;
            texts[n] = column < cells.Count ? cells[column].Text.Trim() : "";
            n++;
        }
        ct.ThrowIfCancellationRequested();

        // Numbers when every non-empty cell is one. With ';' a decimal comma in any cell makes '.' a thousands
        // separator in all of them ("1.234" next to "1.234,50").
        bool decimalComma = false;
        if (index.Dialect.Delimiter == ';')
            for (int i = 0; i < n && !decimalComma; i++) decimalComma = texts[i].Contains(',');
        double[]? numbers = new double[n];
        for (int i = 0; i < n && numbers is not null; i++)
        {
            if (texts[i].Length == 0) continue;
            if (CsvColumns.ParseNumber(texts[i], index.Dialect, decimalComma) is { } value) numbers[i] = value;
            else numbers = null;
        }

        var order = new int[n];
        for (int i = 0; i < n; i++) order[i] = i;
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        int sign = descending ? -1 : 1;
        Comparison<int> comparison = (a, b) =>
        {
            bool emptyA = texts[a].Length == 0, emptyB = texts[b].Length == 0;
            if (emptyA != emptyB) return emptyA ? 1 : -1;   // empty cells last
            int c = 0;
            if (!emptyA)
            {
                c = numbers is not null
                    ? numbers[a].CompareTo(numbers[b])
                    : compare.Compare(texts[a], texts[b], CompareOptions.IgnoreCase) is var k && k != 0
                        ? k
                        : string.CompareOrdinal(texts[a], texts[b]);
                c *= sign;
            }
            return c != 0 ? c : a.CompareTo(b);   // stable: equal cells keep their row order
        };
        Array.Sort(order, comparison);
        ct.ThrowIfCancellationRequested();
        progress?.Report(1);
        var sorted = new long[n];
        for (int i = 0; i < n; i++) sorted[i] = records[order[i]];
        return sorted;
    }
}
