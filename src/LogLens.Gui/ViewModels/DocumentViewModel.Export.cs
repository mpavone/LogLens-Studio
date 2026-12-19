using LogLens.Core.Documents;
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

    /// <summary>Re-evaluates <see cref="CanExport"/> (selection, filter or rows changed).</summary>
    private void UpdateCanExport()
    {
        bool now = !IsGridView && ExportRange() is not null;   // grid mode: Task 10 exports the grid
        if (now == _canExport) return;
        _canExport = now;
        OnPropertyChanged(nameof(CanExport));
    }

    /// <summary>Writes <paramref name="start"/>..<paramref name="end"/> of the rows numbered <paramref name="version"/>
    /// to <paramref name="target"/>; throws as <see cref="ExportService"/> (an <see cref="ExportException"/> also when
    /// an export already runs).</summary>
    /// <returns>The number of lines written.</returns>
    internal async Task<long> ExportAsync(TextPosition start, TextPosition end, long version, string target)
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
            var work = ExportService.ExportAsync(ExportSourceOverride ?? Document, Rows, version, start, end, target,
                progress, cts.Token, wrapStream: ExportStreamWrapper);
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
