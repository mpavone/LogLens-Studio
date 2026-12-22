using System.Text;
using CommunityToolkit.Mvvm.Input;

namespace LogLens.Gui.ViewModels;

/// <summary>The CSV grid mode of a tab (View › Formatted View on a CSV/TSV tab), the dialect bar's encoding, which
/// reopens the tab's document, and go to row / column in the grid.</summary>
public partial class MainWindowViewModel
{
    /// <summary>The <see cref="Encoding"/> of a dialect bar choice (<see cref="CsvGridViewModel.EncodingChoices"/>); null
    /// for <see cref="CsvGridViewModel.AutoEncoding"/> (detected) and unknown names.</summary>
    public static Encoding? EncodingFor(string choice)
    {
        switch (choice)
        {
            case "UTF-8": return new UTF8Encoding(false);
            case "UTF-16 LE": return new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
            case "UTF-16 BE": return new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
            case "Windows-1252":
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);   // idempotent
                return Encoding.GetEncoding(1252);
            case "ISO-8859-1": return Encoding.Latin1;
            default: return null;
        }
    }

    /// <summary>The dialect bar's encoding: reopens the selected grid tab's document with
    /// <paramref name="choice"/> (one of <see cref="CsvGridViewModel.EncodingChoices"/>) in the same place of the tab
    /// strip, keeping grid mode, the dialect and the top record; the old tab and its document are disposed. An open
    /// failure is reported and changes nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeEncoding))]
    private async Task ChangeEncoding(string? choice)
    {
        if (SelectedTab is not { IsGridView: true } tab || choice is null || !CsvGridViewModel.EncodingChoices.Contains(choice)
            || choice == tab.EncodingChoice || tab.GridPlace() is not { } place)
            return;
        DocumentViewModel reopened;
        try
        {
            reopened = await DocumentViewModel.OpenAsync(tab.Path, tab.Document.LockMode, Settings, EncodingFor(choice),
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string message = OpenErrorMessage.IsOpenFailure(ex) ? OpenErrorMessage.Describe(ex) : ex.Message;
            await TabPrompt.ShowMessageAsync("Cannot reopen file", $"{tab.Path}: {message}");
            return;
        }
        if (tab.IsDisposed || !tab.IsGridView || !Tabs.Contains(tab))
        {
            await reopened.DisposeAsync();   // closed or switched meanwhile
            return;
        }
        reopened.EncodingChoice = choice;
        reopened.AdoptFormat(tab);
        reopened.Follow = tab.Follow;
        Replace(tab, reopened);
        _ = reopened.ShowGridAsync(place.Dialect, place.TopRecord);
        await tab.DisposeAsync();
    }

    private bool CanChangeEncoding(string? choice) => SelectedTab is { IsGridView: true };

    /// <summary>Go to Line in grid mode: asks a 1-based data row (the data-record count as the range: the header is
    /// not a row, M4) and selects column A of it.</summary>
    private async Task GoToGridRowAsync(DocumentViewModel tab, IAppDialogs dialogs)
    {
        var grid = tab.Grid!;
        long? row = await dialogs.AskLineNumberAsync(grid.DataRowCount, !grid.Index.IsComplete);
        if (row is { } n && ReferenceEquals(tab, SelectedTab) && tab is { IsDisposed: false, IsGridView: true }
            && ReferenceEquals(grid, tab.Grid))
            await tab.GoToGridRowAsync(n);
    }

    /// <summary>Go › Go to Column… (Ctrl+Shift+G, grid mode): asks a header name or a column letter and goes to that
    /// column in the caret's row (see <see cref="DocumentViewModel.GoToGridColumn"/>).</summary>
    [RelayCommand(CanExecute = nameof(CanGoToColumn))]
    private async Task GoToColumn()
    {
        if (SelectedTab is not { IsGridView: true } tab || Dialogs is not { } dialogs) return;
        string? text = await dialogs.AskColumnAsync();
        if (text is null || !ReferenceEquals(tab, SelectedTab) || tab is not { IsDisposed: false, IsGridView: true }) return;
        tab.GoToGridColumn(text);
    }

    private bool CanGoToColumn() => SelectedTab is { IsGridView: true };

    private void NotifyGridCommands()
    {
        ChangeEncodingCommand.NotifyCanExecuteChanged();
        GoToColumnCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
    }
}
