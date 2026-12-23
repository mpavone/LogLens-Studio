using LogLens.Core.Formatting;
using LogLens.Core.Viewing;

namespace LogLens.Cli.Tui;

/// <summary>
/// The find-all rows of a JSON Lines formatted view: the first matching line of each record, kept up to date as the
/// matching <paramref name="lines"/> grow (the Studio does the same in its find-all panel). Thread-safe: the search
/// thread raises <see cref="FilteredRowSource.Changed"/>, the UI reads <see cref="Output"/>.
/// </summary>
internal sealed class RecordCollapse : IDisposable
{
    private readonly RecordMap _records;
    private readonly Lock _gate = new();
    private long _collapsed;        // matching rows taken in
    private long _lastRecord = -1;
    private bool _disposed;

    public RecordCollapse(FilteredRowSource lines, RecordMap records)
    {
        Lines = lines ?? throw new ArgumentNullException(nameof(lines));
        _records = records ?? throw new ArgumentNullException(nameof(records));
        lines.Changed += OnChanged;
        Refresh();
    }

    /// <summary>The matching lines this collapses.</summary>
    public FilteredRowSource Lines { get; }

    /// <summary>One row per record with a matching line: that record's first matching line.</summary>
    public FilteredRowSource Output { get; } = new();

    /// <summary>Takes in the matching lines found since the last call; raises <c>Output.Changed</c> when it grew.</summary>
    public void Refresh()
    {
        bool grew = false;
        lock (_gate)
        {
            if (_disposed) return;
            long found = Lines.RowCount;
            for (; _collapsed < found; _collapsed++)
            {
                long line = Lines.DocumentLine(_collapsed);
                long record = _records.RecordIndexOf(line);
                if (record >= 0 && record == _lastRecord) continue;
                _lastRecord = record;
                Output.Append(line);
                grew = true;
            }
        }
        if (grew) Output.NotifyChanged();
    }

    private void OnChanged(object? sender, EventArgs e) => Refresh();

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Lines.Changed -= OnChanged;
    }
}
