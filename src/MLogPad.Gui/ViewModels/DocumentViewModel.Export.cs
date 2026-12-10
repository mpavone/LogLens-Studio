using MLogPad.Gui.TextView;

namespace MLogPad.Gui.ViewModels;

/// <summary>
/// Export of a tab (UI thread): what File › Export… writes (the selection, else every filtered row), and the running
/// export — one at a time, on the thread pool (<see cref="ExportService"/>), with its progress in the status bar and
/// cancelled by <see cref="CancelExport"/> (Esc in the text view, closing the tab).
/// </summary>
public partial class DocumentViewModel
{
    private CancellationTokenSource? _exportCts;

    /// <summary>True while an export of this tab runs.</summary>
    public bool IsExporting => _exportCts is not null;

    /// <summary>Cancels the running export, if any (its temporary file is deleted, the target left untouched).</summary>
    public void CancelExport() => _exportCts?.Cancel();

    /// <summary>"&lt;name&gt;-export.log" for the document "&lt;name&gt;.ext".</summary>
    internal string SuggestedExportName => System.IO.Path.GetFileNameWithoutExtension(Title) + "-export.log";

    /// <summary>The ordered selection and the rows' version it belongs to; null when the selection is empty.</summary>
    internal (TextPosition Start, TextPosition End, long Version)? SelectionRange()
    {
        var (a, c) = (SelectionAnchor, SelectionCaret);
        if (a == c) return null;
        return a < c ? (a, c, _rowsVersion) : (c, a, _rowsVersion);
    }

    /// <summary>What File › Export… writes: the selection, else (filtered view) every filtered row; null when neither.</summary>
    internal (TextPosition Start, TextPosition End, long Version)? ExportRange()
    {
        if (SelectionRange() is { } selection) return selection;
        if (!FilterEnabled || Rows.RowCount == 0) return null;
        return (new TextPosition(0, 0), new TextPosition(Rows.RowCount - 1, TextPosition.LineEnd), Rows.Version);
    }

    /// <summary>Writes <paramref name="start"/>..<paramref name="end"/> of the rows numbered <paramref name="version"/>
    /// to <paramref name="target"/>; throws as <see cref="ExportService"/> (an <see cref="ExportException"/> also when
    /// an export already runs).</summary>
    /// <returns>The number of lines written.</returns>
    internal async Task<long> ExportAsync(TextPosition start, TextPosition end, long version, string target)
    {
        if (IsExporting) throw new ExportException(MainWindowViewModel.ExportRunningMessage);
        var cts = new CancellationTokenSource();
        _exportCts = cts;
        // Reports are posted to the UI thread; one may arrive after the export ended.
        var progress = new Progress<double>(p => { if (ReferenceEquals(_exportCts, cts)) Status.SetExportProgress(p); });
        Status.SetExportProgress(0);
        try
        {
            return await ExportService.ExportAsync(Document, Rows, version, start, end, target, progress, cts.Token);
        }
        finally
        {
            _exportCts = null;
            cts.Dispose();
            Status.SetExportProgress(null);
        }
    }
}
