using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Csv;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>File › Export… and the export offered when a copy is too large for the clipboard: picks the target with
/// the save picker (which confirms overwriting), runs the tab's export and tells the outcome — success and
/// cancellation in the status bar, refusals and errors in a message.</summary>
public partial class MainWindowViewModel
{
    public const string NothingToExportMessage =
        "Select some text, or show the filtered view, to choose what to export.";
    public const string ExportRunningMessage = "An export is already running in this tab.";
    public const string CopyTooLargeQuestion = "Selection too large to copy — export it to a file instead?";

    /// <summary>The question of <see cref="CopyTooLargeQuestion"/> in the CSV grid, which exports whole rows.</summary>
    public const string GridCopyTooLargeQuestion =
        "Selection too large to copy — export the selected rows to a file instead?";
    public const string ExportCancelledMessage = "Export cancelled";

    /// <summary>File › Export…: the selected tab's selection, else its filtered lines (a message when neither, as a
    /// fallback: the command is disabled then).
    /// Enabled when the selected tab has something to export (<see cref="DocumentViewModel.CanExport"/>).</summary>
    [RelayCommand(CanExecute = nameof(CanExport), AllowConcurrentExecutions = true)]
    private Task Export() => SelectedTab is not { } tab ? Task.CompletedTask
        : tab.IsGridView ? ExportGridFromAsync(tab, tab.GridExportRange(selectionOnly: false))
        : ExportFromAsync(tab, tab.ExportRange());

    private bool CanExport() => SelectedTab?.CanExport ?? false;

    private bool _exportOfferOpen;   // the too-large-copy question is shown: refused copies meanwhile ask nothing more

    partial void OnSelectedTabChanged(DocumentViewModel? oldValue, DocumentViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnSelectedTabPropertyChanged;
        if (newValue is not null) newValue.PropertyChanged += OnSelectedTabPropertyChanged;
        NotifyFormatCommands();
        NotifyGridCommands();
    }

    private void OnSelectedTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentViewModel.CanExport)) ExportCommand.NotifyCanExecuteChanged();
        if (e.PropertyName is nameof(DocumentViewModel.Format) or nameof(DocumentViewModel.IsYamlView)) NotifyFormatCommands();
        if (e.PropertyName == nameof(DocumentViewModel.IsGridView)) NotifyGridCommands();
    }

    /// <summary>A copy of <paramref name="tab"/>'s selection was refused as too large: offers to export it instead;
    /// declined, the tab shows <see cref="DocumentViewModel.CopyTooLargeNotice"/>. While the question is open, further
    /// refused copies ask nothing (one question at a time). Never throws.</summary>
    public async Task OfferExportSelectionAsync(DocumentViewModel tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_exportOfferOpen) return;
        try
        {
            bool accepted;
            _exportOfferOpen = true;
            try
            {
                accepted = await TabPrompt.ConfirmAsync("Copy", tab.IsGridView ? GridCopyTooLargeQuestion : CopyTooLargeQuestion);
            }
            finally
            {
                _exportOfferOpen = false;
            }
            if (!accepted)
            {
                tab.OnCopyTooLarge();
                return;
            }
            if (tab.IsGridView) await ExportGridFromAsync(tab, tab.GridExportRange(selectionOnly: true));
            else await ExportFromAsync(tab, tab.SelectionRange());
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"MainWindowViewModel: export offer failed: {ex}");
        }
    }

    private Task ExportFromAsync(DocumentViewModel tab, (TextPosition Start, TextPosition End, long Version)? range) =>
        RunExportAsync(tab, range is not null, target => tab.ExportAsync(range!.Value.Start, range.Value.End, range.Value.Version, target),
            "line", "lines");

    private Task ExportGridFromAsync(DocumentViewModel tab, (long FirstRow, long LastRow, long Version, CsvRecordIndex Index)? range) =>
        RunExportAsync(tab, range is not null, target => tab.ExportRecordsAsync(range!.Value.FirstRow, range.Value.LastRow,
            range.Value.Version, range.Value.Index, target), "row", "rows");

    private async Task RunExportAsync(DocumentViewModel tab, bool hasRange, Func<string, Task<long>> export, string one, string many)
    {
        if (tab.IsExporting)
        {
            await TabPrompt.ShowMessageAsync("Export", ExportRunningMessage);
            return;
        }
        if (!hasRange)
        {
            await TabPrompt.ShowMessageAsync("Export", NothingToExportMessage);
            return;
        }
        if (Dialogs is not { } dialogs) return;
        string? target;
        try
        {
            target = await dialogs.PickExportTargetAsync(tab.SuggestedExportName, Path.GetDirectoryName(tab.Path));
        }
        catch (Exception ex)
        {
            await ReportDialogFailureAsync($"Cannot show the file picker: {ex.Message}");
            return;
        }
        if (target is null || tab.IsDisposed) return;
        string message;
        try
        {
            long lines = await export(target);
            StatusMessage = $"Exported {lines.ToString("N0", CultureInfo.InvariantCulture)} {(lines == 1 ? one : many)} to {target}";
            return;
        }
        catch (Exception) when (tab.IsDisposed)
        {
            return;   // the tab was closed: the export was cancelled with it (temporary file deleted), nothing to tell
        }
        catch (OperationCanceledException)
        {
            StatusMessage = ExportCancelledMessage;
            return;
        }
        catch (ExportException ex)
        {
            message = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            message = $"Cannot export to {target}: {ex.Message}";
        }
        catch (Exception ex)
        {
            message = $"Export failed: unexpected error: {ex.Message}";
        }
        StatusMessage = message;
        await TabPrompt.ShowMessageAsync("Export failed", message);
    }
}
