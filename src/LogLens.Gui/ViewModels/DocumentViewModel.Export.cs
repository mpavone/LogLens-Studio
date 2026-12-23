using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Folding;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// Export of a tab (UI thread): what File › Export… writes (the selection, else every filtered row), whether there is
/// anything (<see cref="CanExport"/>), and the running export — one at a time, on the thread pool
/// (<see cref="ExportService"/>), with its progress in the status bar and cancelled by <see cref="CancelExport"/> (Esc
/// in the text view, closing the tab: the document is disposed only once the export stopped reading it).
/// </summary>
public partial class DocumentViewModel
{
    /// <summary>How long closing the tab waits for a cancelled export to stop before disposing the document.</summary>
    internal static readonly TimeSpan ExportStopBound = TimeSpan.FromSeconds(5);

    private CancellationTokenSource? _exportCts;
    private Task _exportWork = Task.CompletedTask;   // the service's task of the running (or last) export
    private bool _canExport;

    /// <summary>Test seam: the document read by the export (default <see cref="Document"/>).</summary>
    internal ITextDocument? ExportSourceOverride { get; set; }

    /// <summary>Test seam: wraps the export's temporary file stream.</summary>
    internal Func<Stream, Stream>? ExportStreamWrapper { get; set; }

    /// <summary>There is something to export: a non-empty selection, or the filtered view with rows
    /// (<see cref="ExportRange"/> not null). Raises <see cref="System.ComponentModel.INotifyPropertyChanged.PropertyChanged"/>
    /// when it changes.</summary>
    public bool CanExport => _canExport;

    /// <summary>True while an export of this tab runs.</summary>
    public bool IsExporting => _exportCts is not null;

    /// <summary>Cancels the running export, if any (its temporary file is deleted, the target left untouched).</summary>
    public void CancelExport() => _exportCts?.Cancel();

    /// <summary>"&lt;name&gt;-export.log" for the document "&lt;name&gt;.ext".</summary>
    internal string SuggestedExportName => System.IO.Path.GetFileNameWithoutExtension(_baseTitle) +
        (IsGridView ? "-export.csv" : "-export.log");

    /// <summary>The ordered selection and the rows' version it belongs to; null when the selection is empty.</summary>
    internal (TextPosition Start, TextPosition End, long Version)? SelectionRange()
    {
        var (a, c) = (SelectionAnchor, SelectionCaret);
        if (a == c) return null;
        return a < c ? (a, c, _rowsVersion) : (c, a, _rowsVersion);
    }

    /// <summary>What File › Export… writes: the selection, else (filtered view) every filtered row, else (folded view)
    /// every line of the document, collapsed or not (numbered by the document rows); null when none of these.</summary>
    internal (TextPosition Start, TextPosition End, long Version)? ExportRange()
    {
        if (SelectionRange() is { } selection) return selection;
        if (Rows is FoldingRowSource)
        {
            long lines = _documentRows.RowCount;
            return lines == 0 ? null
                : (new TextPosition(0, 0), new TextPosition(lines - 1, TextPosition.LineEnd), _documentRows.Version);
        }
        if (!FilterEnabled || Rows.RowCount == 0) return null;
        return (new TextPosition(0, 0), new TextPosition(Rows.RowCount - 1, TextPosition.LineEnd), Rows.Version);
    }

    /// <summary>Grid mode: the view rows to export. With the filter shown (and not <paramref name="selectionOnly"/>)
    /// every filtered row, whatever the selection; otherwise the selected rows (a single cell: its row). Null when
    /// the grid has no rows. Carries the rows' version and the index, as they are now.</summary>
    internal (long FirstRow, long LastRow, long Version, CsvRecordIndex Index)? GridExportRange(bool selectionOnly)
    {
        if (Grid is not { } grid) return null;
        var rows = grid.Rows;
        long count = rows.RowCount;
        if (count == 0) return null;
        if (!selectionOnly && grid.IsFiltered) return (0, count - 1, rows.Version, grid.Index);
        long a = Math.Clamp(grid.Anchor.Row, 0, count - 1), c = Math.Clamp(grid.Caret.Row, 0, count - 1);
        return (Math.Min(a, c), Math.Max(a, c), rows.Version, grid.Index);
    }

    /// <summary>Writes the grid rows <paramref name="firstRow"/>..<paramref name="lastRow"/> (see
    /// <see cref="GridExportRange"/>) to <paramref name="target"/>; throws as <see cref="ExportService"/>.</summary>
    /// <returns>The number of data rows written (the header not counted).</returns>
    internal Task<long> ExportRecordsAsync(long firstRow, long lastRow, long version, CsvRecordIndex index, string target) =>
        RunExportAsync((doc, progress, ct) => ExportService.ExportRecordsAsync(doc, index, Grid!.Rows, version, firstRow,
            lastRow, includeHeader: Grid!.Dialect.HasHeader, target, progress, ct, ExportStreamWrapper));

    /// <summary>Re-evaluates <see cref="CanExport"/> (selection, filter or rows changed).</summary>
    private void UpdateCanExport()
    {
        bool now = IsGridView ? GridExportRange(selectionOnly: false) is not null : ExportRange() is not null;
        if (now == _canExport) return;
        _canExport = now;
        OnPropertyChanged(nameof(CanExport));
    }

    /// <summary>Writes <paramref name="start"/>..<paramref name="end"/> of the rows numbered <paramref name="version"/>
    /// to <paramref name="target"/>; throws as <see cref="ExportService"/> (an <see cref="ExportException"/> also when
    /// an export already runs).</summary>
    /// <returns>The number of lines written.</returns>
    /// <remarks>The whole folded view (<see cref="ExportRange"/>) is numbered by the document rows.</remarks>
    internal Task<long> ExportAsync(TextPosition start, TextPosition end, long version, string target)
    {
        var rows = Rows is FoldingRowSource && version == _documentRows.Version ? _documentRows : Rows;
        return RunExportAsync((doc, progress, ct) => ExportService.ExportAsync(doc, rows, version, start, end, target,
            progress, ct, wrapStream: ExportStreamWrapper));
    }

    private async Task<long> RunExportAsync(Func<ITextDocument, IProgress<double>, CancellationToken, Task<long>> start)
    {
        if (IsExporting) throw new ExportException(MainWindowViewModel.ExportRunningMessage);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var cts = new CancellationTokenSource();
        _exportCts = cts;
        // Reports are posted to the UI thread; one may arrive after the export ended.
        var progress = new Progress<double>(p => { if (ReferenceEquals(_exportCts, cts)) Status.SetExportProgress(p); });
        Status.SetExportProgress(0);
        try
        {
            var work = start(ExportSourceOverride ?? Document, progress, cts.Token);
            _exportWork = work;
            return await work;
        }
        finally
        {
            _exportCts = null;
            cts.Dispose();
            Status.SetExportProgress(null);
        }
    }

    /// <summary>Closing: cancels the export and waits (at most <see cref="ExportStopBound"/>) until it stopped reading
    /// the document and deleted its temporary file. Never throws.</summary>
    private async Task StopExportAsync()
    {
        CancelExport();
        var work = _exportWork;
        if (work.IsCompleted) return;
        await Task.WhenAny(work, Task.Delay(ExportStopBound)).ConfigureAwait(false);
    }
}
