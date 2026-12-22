using System.Text;
using Avalonia.Threading;
using LogLens.Core.Csv;
using LogLens.Gui.Grid;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests.Grid;

/// <summary>Export of CSV grid rows (Task 10): the raw record text of the selected or filtered rows.</summary>
public sealed class CsvGridExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-grid-export-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Target => Path.Combine(_dir, "picked.csv");

    private sealed record Setup(MainWindowViewModel Main, DocumentViewModel Tab, CsvGridViewModel Grid, FakeDialogs Dialogs, FakePrompt Prompt);

    private async Task<Setup> OpenGridAsync(string content, string name = "data.csv")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        var dialogs = new FakeDialogs { ExportTarget = Target };
        var prompt = new FakePrompt(true);
        var main = new MainWindowViewModel { Settings = new AppSettings(), Dialogs = dialogs, Prompt = prompt };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await grid.Index.WaitForCompleteAsync(Ct);
        await Poll.UntilAsync(() => !grid.Dialect.HasHeader || grid.HeaderNames is not null, "the header names");
        Dispatcher.UIThread.RunJobs();
        return new Setup(main, tab, grid, dialogs, prompt);
    }

    [Fact]
    public void Export_SelectedRows_WithHeader() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\r\n1,a\r\n2,b\r\n3,c\r\n4,d\r\n");
        try
        {
            Assert.False(s.Main.ExportCommand.CanExecute(null));   // one cell selected, no filter
            s.Grid.ReportSelection(new GridPosition(1, 0), new GridPosition(2, 1));   // data rows 2 and 3
            Assert.True(s.Main.ExportCommand.CanExecute(null));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal([("data-export.csv", (string?)_dir)], s.Dialogs.ExportQuestions);
            Assert.Equal("id,name\r\n2,b\r\n3,c\r\n", File.ReadAllText(Target));
            Assert.False(new UTF8Encoding().GetPreamble().SequenceEqual(File.ReadAllBytes(Target).Take(3)));
            Assert.Equal($"Exported 3 records to {Target}", s.Main.StatusMessage);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_Filtered_AllMatching() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,x\n2,y\n3,x\n4,y\n5,x\n");
        try
        {
            s.Tab.Search.Pattern = "x";
            await s.Tab.RunFindAllCommand.ExecuteAsync(null);
            s.Tab.FilterEnabled = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, s.Grid.Rows.RowCount);
            Assert.True(s.Main.ExportCommand.CanExecute(null));   // the filter, no multi-cell selection

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal("id,name\n1,x\n3,x\n5,x\n", File.ReadAllText(Target));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_KeepsQuotedMultiLineRecords() => HeadlessApp.RunAsync(async () =>
    {
        string text = "id,note\n1,\"line one\nline two\"\n2,\"say \"\"hi\"\"\"\n3,plain";   // no final break
        var s = await OpenGridAsync(text);
        try
        {
            s.Grid.ReportSelection(new GridPosition(0, 0), new GridPosition(2, 1));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal(text, File.ReadAllText(Target));
            // The last record without a break gets one when another record follows it.
            var rows = s.Grid.Rows;
            await ExportService.ExportRecordsAsync(s.Tab.Document, s.Grid.Index, rows, rows.Version, 2, 2, false,
                Path.Combine(_dir, "last.csv"), null, Ct);
            Assert.Equal("3,plain", File.ReadAllText(Path.Combine(_dir, "last.csv")));
            await ExportService.ExportRecordsAsync(s.Tab.Document, s.Grid.Index, rows, rows.Version, 1, 2, true,
                Path.Combine(_dir, "two.csv"), null, Ct);
            Assert.Equal("id,note\n2,\"say \"\"hi\"\"\"\n3,plain", File.ReadAllText(Path.Combine(_dir, "two.csv")));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_Utf16Source_WritesUtf8() => HeadlessApp.RunAsync(async () =>
    {
        string path = Path.Combine(_dir, "u16.csv");
        File.WriteAllText(path, "a;b\r\nè;€\r\nx;y\r\n", new UnicodeEncoding(false, true));
        var main = new MainWindowViewModel { Settings = new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await grid.Index.WaitForCompleteAsync(Ct);
        try
        {
            await ExportService.ExportRecordsAsync(tab.Document, grid.Index, grid.Rows, grid.Rows.Version, 0, 1, true,
                Target, null, Ct);
            Assert.Equal(grid.Dialect.HasHeader ? "a;b\r\nè;€\r\nx;y\r\n" : "a;b\r\nè;€\r\n", File.ReadAllText(Target));
            Assert.DoesNotContain((byte)0, File.ReadAllBytes(Target));
        }
        finally
        {
            await main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_StaleVersion_FailsAndWritesNothing() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n");
        try
        {
            var ex = await Assert.ThrowsAsync<ExportException>(() => ExportService.ExportRecordsAsync(s.Tab.Document,
                s.Grid.Index, s.Grid.Rows, s.Grid.Rows.Version + 2, 0, 1, true, Target, null, Ct));
            Assert.Equal(ExportService.ChangedMessage, ex.Message);
            Assert.False(File.Exists(Target));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void CopyTooLarge_OffersExport() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n3,c\n");
        try
        {
            s.Grid.ReportSelection(new GridPosition(0, 0), new GridPosition(1, 1));

            await s.Main.OfferExportSelectionAsync(s.Tab);

            Assert.Equal([("Copy", MainWindowViewModel.CopyTooLargeQuestion)], s.Prompt.Confirms);
            Assert.Equal("id,name\n1,a\n2,b\n", File.ReadAllText(Target));
            Assert.Null(s.Tab.Notification);

            s.Prompt.Answer = false;
            await s.Main.OfferExportSelectionAsync(s.Tab);
            Assert.Equal(DocumentViewModel.CopyTooLargeNotice, s.Tab.Notification);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });
}
