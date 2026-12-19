using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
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
    public const string ExportCancelledMessage = "Export cancelled";

    /// <summary>File › Export…: the selected tab's selection, else its filtered lines (a message when neither, as a
    /// fallback: the command is disabled then).
    /// Enabled when the selected tab has something to export (<see cref="DocumentViewModel.CanExport"/>).</summary>
    [RelayCommand(CanExecute = nameof(CanExport), AllowConcurrentExecutions = true)]
    private Task Export() => SelectedTab is { } tab ? ExportFromAsync(tab, tab.ExportRange()) : Task.CompletedTask;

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
        if (e.PropertyName == nameof(DocumentViewModel.Format)) NotifyFormatCommands();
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
                accepted = await TabPrompt.ConfirmAsync("Copy", CopyTooLargeQuestion);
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
            await ExportFromAsync(tab, tab.SelectionRange());
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"MainWindowViewModel: export offer failed: {ex}");
        }
    }

    private async Task ExportFromAsync(DocumentViewModel tab, (TextPosition Start, TextPosition End, long Version)? range)
    {
        if (tab.IsExporting)
        {
            await TabPrompt.ShowMessageAsync("Export", ExportRunningMessage);
            return;
        }
        if (range is not { } r)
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
            long lines = await tab.ExportAsync(r.Start, r.End, r.Version, target);
            StatusMessage = $"Exported {lines.ToString("N0", CultureInfo.InvariantCulture)} {(lines == 1 ? "line" : "lines")} to {target}";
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
