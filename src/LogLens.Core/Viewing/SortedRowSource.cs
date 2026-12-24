namespace LogLens.Core.Viewing;

/// <summary>
/// Rows in an order of their own (a sorted grid): row n shows <c>lines[n]</c>, fixed at construction. Unlike the other
/// row sources the lines are not in document order; <see cref="RowOfLine"/> still answers "the row of this line, else of
/// the nearest later line shown", through a copy of the lines in document order.
/// </summary>
/// <remarks>Immutable, so thread-safe; it never grows and never raises <see cref="Changed"/>. Its version is a new
/// negative one (as a filter's), so a swap to or from it always changes the version.</remarks>
public sealed class SortedRowSource : IRowSource
{
    private readonly long[] _lines;     // by row
    private readonly long[] _byLine;    // the lines in document order
    private readonly int[] _rowOf;      // the row of _byLine[i]

    /// <param name="lines">The document lines shown, by row: distinct, non-negative.</param>
    public SortedRowSource(IReadOnlyList<long> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        _lines = [.. lines];
        _byLine = [.. _lines];
        _rowOf = new int[_lines.Length];
        for (int i = 0; i < _rowOf.Length; i++) _rowOf[i] = i;
        Array.Sort(_byLine, _rowOf);
        Version = FilteredRowSource.NextVersion();
    }

    public long RowCount => _lines.Length;

    public long Version { get; }

    public long DocumentLine(long row) => (ulong)row < (ulong)_lines.Length ? _lines[row] : -1;

    /// <summary>The row of <paramref name="documentLine"/>, else of the first line after it that is shown; -1 when none
    /// follows.</summary>
    public long RowOfLine(long documentLine)
    {
        int i = Array.BinarySearch(_byLine, documentLine);
        if (i < 0) i = ~i;
        return i < _byLine.Length ? _rowOf[i] : -1;
    }

    /// <summary>Never raised: the rows are fixed.</summary>
    public event EventHandler? Changed
    {
        add { }
        remove { }
    }
}
