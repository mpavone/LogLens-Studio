using System.Text;
using LogLens.Core.Csv;

namespace LogLens.Cli.Output;

/// <summary>
/// Prints CSV records as aligned columns: cells padded to the column width and separated by two spaces. A cell wider
/// than its column is printed whole (the rest of its row shifts): the command never loses data. Line breaks inside a
/// cell show as <c>↵</c> (<see cref="CsvColumns.Display"/>).
/// </summary>
internal sealed class CsvColumnsWriter(LineWriter writer, int[] widths)
{
    /// <summary>The widest a column is padded to.</summary>
    public const int MaxColumnWidth = 40;

    /// <summary>The records that decide the column widths.</summary>
    public const int SampleRecords = 1000;

    private readonly StringBuilder _line = new();

    /// <summary>Column widths from a sample of records: the longest cell, from <see cref="CsvColumns.MinWidth"/> to <see cref="MaxColumnWidth"/>.</summary>
    public static int[] ChooseWidths(IReadOnlyList<CsvRecord> sample)
    {
        var widths = CsvColumns.EstimateWidths(sample);
        for (int i = 0; i < widths.Length; i++) widths[i] = Math.Min(widths[i], MaxColumnWidth);
        return widths;
    }

    public void WriteRow(IReadOnlyList<CsvCell> cells)
    {
        _line.Clear();
        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0) _line.Append("  ");
            string text = CsvColumns.Display(cells[i].Text);
            _line.Append(text);
            int width = i < widths.Length ? widths[i] : 0;
            if (text.Length < width && i < cells.Count - 1) _line.Append(' ', width - text.Length);
        }
        _line.Append('\n');
        foreach (var chunk in _line.GetChunks()) writer.Write(chunk.Span);
    }
}
