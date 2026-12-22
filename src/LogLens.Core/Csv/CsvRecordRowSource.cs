using LogLens.Core.Viewing;

namespace LogLens.Core.Csv;

/// <summary>
/// Rows of the CSV grid: row n shows the n-th data record. <see cref="DocumentLine"/> returns the <b>record index</b>
/// (the grid's meaning of "document line" everywhere), so with <c>skipHeader</c> row 0 is record 1 and the header
/// (record 0) has no row. The header choice is the caller's (it can be toggled without rebuilding the index:
/// <see cref="CsvDialect.HasHeader"/> is not read).
/// </summary>
/// <remarks>
/// Thread-safe: every member only reads the index's published state. <see cref="Version"/> follows
/// <see cref="CsvRecordIndex.Version"/> (changes on a rebuild or a re-split; within one version rows only grow) and
/// also encodes <c>skipHeader</c>, so two sources over the same index that number the records differently never share
/// a version; it is ≥ 0, so it never equals a <see cref="FilteredRowSource"/>'s. <see cref="Changed"/> is raised on the
/// index's <see cref="CsvRecordIndex.Changed"/> and <see cref="CsvRecordIndex.Rebuilt"/> (thread pool).
/// </remarks>
public sealed class CsvRecordRowSource : IRowSource, IDisposable
{
    private readonly CsvRecordIndex _index;
    private readonly int _first;   // record shown at row 0

    public CsvRecordRowSource(CsvRecordIndex index, bool skipHeader)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _first = skipHeader ? 1 : 0;
        _index.Changed += OnIndexChanged;
        _index.Rebuilt += OnIndexChanged;
    }

    /// <summary>Data records indexed so far (the header excluded when skipped).</summary>
    public long RowCount => Math.Max(0, _index.RecordCount - _first);

    public long Version => _index.Version * 2 + _first;

    /// <summary>The record shown at <paramref name="row"/>; -1 outside [0, <see cref="RowCount"/>).</summary>
    public long DocumentLine(long row) => (ulong)row < (ulong)RowCount ? row + _first : -1;

    /// <summary>The row showing <paramref name="documentLine"/> (a record index); -1 for the skipped header and for
    /// records not indexed yet. A negative record maps to row 0 when there is one.</summary>
    public long RowOfLine(long documentLine)
    {
        long count = _index.RecordCount;
        if (documentLine >= count || count <= _first) return -1;
        if (_first == 1 && documentLine == 0) return -1;
        return Math.Max(0, documentLine - _first);
    }

    public event EventHandler? Changed;

    public void Dispose()
    {
        _index.Changed -= OnIndexChanged;
        _index.Rebuilt -= OnIndexChanged;
    }

    private void OnIndexChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);
}
