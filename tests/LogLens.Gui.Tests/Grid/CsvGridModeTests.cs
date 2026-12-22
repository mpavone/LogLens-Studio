using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Csv;
using LogLens.Core.Formatting;
using LogLens.Core.Text;
using LogLens.Gui.Grid;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests.Grid;

/// <summary>The CSV grid mode of a Studio tab (Task 8): the toggle, the kept place, the dialect bar, the encoding
/// reopen, View As, the feature switch, follow and the status bar.</summary>
public sealed class CsvGridModeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-grid-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewFile(string name, string content, Encoding? encoding = null)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        return path;
    }

    private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab)> OpenAsync(string path, AppSettings? settings = null)
    {
        var main = new MainWindowViewModel { Settings = settings ?? new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, tab);
    }

    /// <summary>Toggles the grid on and waits until its index is complete and the header (if any) is read.</summary>
    private static async Task<CsvGridViewModel> GridOnAsync(MainWindowViewModel main, DocumentViewModel tab)
    {
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(tab.IsGridView);
        var grid = tab.Grid!;
        await ReadyAsync(grid);
        return grid;
    }

    private static async Task ReadyAsync(CsvGridViewModel grid)
    {
        await grid.Index.WaitForCompleteAsync(Ct);
        await Poll.UntilAsync(() => !grid.Dialect.HasHeader || grid.HeaderNames is not null, "the header names");
        Dispatcher.UIThread.RunJobs();
    }

    private static string Csv(int rows) =>
        "id,name\n" + string.Concat(Enumerable.Range(0, rows).Select(i => $"{i},n{i}\n"));

    [Fact]
    public void Toggle_Csv_ShowsGrid_TitleSuffix() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", "a,b\n1,2\n3,4\n"));
        Assert.Equal(DocumentFormat.Csv, tab.Format!.Format);
        Assert.True(main.ToggleFormattedViewCommand.CanExecute(null));

        var grid = await GridOnAsync(main, tab);

        Assert.Same(tab, main.SelectedTab);
        Assert.Equal([tab], main.Tabs);
        Assert.Null(tab.Session);
        Assert.Equal("x.csv · grid", tab.Title);
        Assert.Equal(new CsvDialect(',', '"', true), grid.Dialect);
        Assert.Equal(["a", "b"], grid.HeaderNames);
        Assert.Equal(2, grid.Rows.RowCount);
        Assert.Same(tab.Document, grid.Document);
        Assert.Equal([Path.Combine(_dir, "x.csv")], Directory.EnumerateFiles(_dir));   // no copy
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_Back_ShowsText() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(10)));
        await GridOnAsync(main, tab);

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);

        Assert.False(tab.IsGridView);
        Assert.Equal("x.csv", tab.Title);
        Assert.Null(tab.Status.Record);
        Assert.Same(tab, main.SelectedTab);
        // Search, find all, go to, export and bookmarks work again.
        Assert.True(tab.Search.OpenCommand.CanExecute(null));
        Assert.True(tab.ToggleBookmarkCommand.CanExecute(null));
        Assert.True(main.GoToLineCommand.CanExecute(null));
        await main.CloseAllAsync();
    });

    [Fact]
    public void GridMode_DisablesTextOnlyCommands() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(10)));
        tab.ReportSelection(new(0, 0), new(1, 0), "x");
        Assert.True(main.ExportCommand.CanExecute(null));
        Assert.False(main.GoToColumnCommand.CanExecute(null));
        await GridOnAsync(main, tab);

        // Search, find all, the filter and go to work on the grid (Task 9).
        Assert.True(tab.Search.OpenCommand.CanExecute(null));
        Assert.True(tab.Search.FindNextCommand.CanExecute(null));
        Assert.True(tab.RunFindAllCommand.CanExecute(null));
        Assert.True(tab.ToggleFilterCommand.CanExecute(null));
        Assert.True(main.GoToLineCommand.CanExecute(null));
        Assert.True(main.GoToColumnCommand.CanExecute(null));
        Assert.False(tab.ToggleBookmarkCommand.CanExecute(null));
        Assert.False(tab.NextBookmarkCommand.CanExecute(null));
        Assert.False(tab.PreviousBookmarkCommand.CanExecute(null));
        Assert.False(tab.FindSelectionCommand.CanExecute(null));
        Assert.True(main.ExportCommand.CanExecute(null));   // exports the caret row (M14)
        Assert.True(main.ChangeEncodingCommand.CanExecute("UTF-8"));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_MultiLineRecords_KeepsThePlace() => HeadlessApp.RunAsync(async () =>
    {
        // Record 0 = the header (line 0); record r ≥ 1 spans lines 3r - 2 .. 3r.
        var text = new StringBuilder("id,text\n");
        for (int r = 1; r <= 1_000; r++) text.Append(r).Append(",\"first ").Append(r).Append("\nsecond\nthird\"\n");
        var (main, tab) = await OpenAsync(NewFile("multi.csv", text.ToString()));
        tab.ReportViewport(3 * 500 - 1, 0);   // the middle line of record 500

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await tab.GridPositionReady;
        Assert.Equal(499, grid.TopRow);   // record 500 = data row 500 = view row 499
        Assert.Equal(500, grid.Rows.DocumentLine(grid.TopRow));

        grid.ReportViewport(699);          // record 700 on top
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        await tab.GridPositionReady;
        Assert.False(tab.IsGridView);
        Assert.Equal(3 * 700 - 2, tab.TopRow);   // its first line
        await main.CloseAllAsync();
    });

    [Fact]
    public void DialectBar_ChangeDelimiter_Rebuilds() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", "a;b;c\n1;2;3\n4;5;6\n"));
        var grid = await GridOnAsync(main, tab);
        Assert.Equal(';', grid.Dialect.Delimiter);
        Assert.Equal(["a", "b", "c"], grid.HeaderNames);
        var first = grid.Index;

        grid.DelimiterChoice = ",";
        await grid.DialectChanged;
        await ReadyAsync(grid);

        Assert.NotSame(first, grid.Index);
        Assert.Equal(',', grid.Index.Dialect.Delimiter);
        Assert.Equal(1, grid.Index.MaxFieldCount);
        Assert.Equal(["a;b;c"], grid.HeaderNames);
        await Poll.UntilAsync(() => first.IsDisposed, "the old index disposed");

        // A quote change rebuilds too; the custom delimiter is one character.
        var second = grid.Index;
        grid.QuoteChoice = "None";
        await grid.DialectChanged;
        Assert.NotSame(second, grid.Index);
        Assert.Equal(CsvDialect.NoQuote, grid.Dialect.Quote);
        grid.DelimiterChoice = CsvGridViewModel.CustomDelimiterChoice;
        grid.CustomDelimiter = "5";
        await grid.DialectChanged;
        await ReadyAsync(grid);
        Assert.Equal('5', grid.Dialect.Delimiter);
        Assert.Equal(2, grid.Index.MaxFieldCount);   // "4;" and ";6"
        // The dialect bar's choice lasts while the tab is open: toggling keeps it.
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Equal('5', tab.Grid!.Dialect.Delimiter);
        await main.CloseAllAsync();
    });

    [Fact]
    public void DialectBar_HeaderOff_ShowsLetters() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(300)));
        var window = new MainWindow { DataContext = main };
        window.Show();
        var grid = await GridOnAsync(main, tab);
        var view = window.GetVisualDescendants().OfType<CsvGridView>().Single();
        Assert.True(view.IsEffectivelyVisible);
        Assert.False(window.GetVisualDescendants().OfType<LogLens.Gui.TextView.LogTextView>().Single().IsEffectivelyVisible);
        Assert.Single(window.GetVisualDescendants().OfType<CsvDialectBar>());
        Assert.Single(window.GetVisualDescendants().OfType<CsvCellDetailsBar>());
        await CsvGridViewTests.RenderUntilAsync(window, () => view.DrawnCell(-1, 0)?.Text == "id", "the header names");
        Assert.Equal("1", view.DrawnCell(0, -1)?.Text);
        var index = grid.Index;
        var headerBox = window.GetVisualDescendants().OfType<CsvDialectBar>().Single().FindControl<CheckBox>("HeaderBox")!;
        Assert.True(headerBox.IsChecked);

        headerBox.IsChecked = false;   // through the dialect bar
        await grid.DialectChanged;
        await ReadyAsync(grid);

        Assert.Same(index, grid.Index);   // no rebuild
        Assert.Null(grid.HeaderNames);
        Assert.Equal(301, grid.Rows.RowCount);
        await CsvGridViewTests.RenderUntilAsync(window, () => view.DrawnCell(-1, 0)?.Text == "A" && view.DrawnCell(0, 0)?.Text == "id",
            "the letters and the header record as row 1");
        Assert.Equal("1", view.DrawnCell(0, -1)?.Text);
        Assert.Equal(["A", "B"], new[] { view.DrawnCell(-1, 0)?.Text, view.DrawnCell(-1, 1)?.Text });

        // Away from the top, a header change keeps the top record: record 100 = row 100 now, row 99 with the header.
        grid.ShowRowAtTop(100);
        await CsvGridViewTests.RenderUntilAsync(window, () => view.LastFrame.FirstRow == 100 && view.LastFrame.TextRows > 0, "row 100 on top");
        grid.HasHeader = true;
        await grid.DialectChanged;
        await CsvGridViewTests.RenderUntilAsync(window, () => view.LastFrame.FirstRow == 99 && view.LastFrame.TextRows > 0
            && view.DrawnCell(99, 0)?.Text == "99" && view.DrawnCell(99, -1)?.Text == "100",
            $"record 100 still on top ({view.LastFrame})");
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Encoding_ReopenFails_BoxShowsEncodingInUse() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("x.csv", Csv(10));
        var (main, tab) = await OpenAsync(path);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var prompt = new FakePrompt();
        main.Prompt = prompt;
        var grid = await GridOnAsync(main, tab);
        Dispatcher.UIThread.RunJobs();
        var box = window.GetVisualDescendants().OfType<CsvDialectBar>().Single().FindControl<ComboBox>("EncodingBox")!;
        Assert.Equal("Auto", box.SelectedItem);

        File.Delete(path);   // the reopen cannot open it
        box.SelectedItem = "UTF-16 LE";   // the user's choice
        await Poll.UntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return prompt.Messages.Count > 0 && Equals(box.SelectedItem, "Auto");
        }, "the failure reported and the box back to the encoding in use");

        Assert.Equal("Cannot reopen file", prompt.Messages.Single().Title);
        Assert.Same(tab, main.SelectedTab);
        Assert.Equal("Auto", grid.EncodingChoice);
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Encoding_Utf16_Reopens_KeepsGrid() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(500), new UnicodeEncoding(false, true)));
        var grid = await GridOnAsync(main, tab);
        grid.ReportViewport(200);
        var oldDoc = tab.Document;
        var oldIndex = grid.Index;

        await main.ChangeEncodingCommand.ExecuteAsync("UTF-16 LE");

        var reopened = main.SelectedTab!;
        Assert.NotSame(tab, reopened);
        Assert.Equal([reopened], main.Tabs);
        Assert.True(tab.IsDisposed);
        Assert.True(oldDoc.IsDisposed);
        Assert.True(oldIndex.IsDisposed);
        Assert.True(reopened.IsGridView);
        Assert.Equal("x.csv · grid", reopened.Title);
        Assert.Equal(TextEncodingKind.Utf16LE, reopened.Document.Encoding.Kind);
        Assert.Equal("UTF-16 LE", reopened.Status.Encoding);
        var regrid = reopened.Grid!;
        Assert.Equal("UTF-16 LE", regrid.EncodingChoice);
        await reopened.GridPositionReady;
        Assert.Equal(200, regrid.TopRow);
        await ReadyAsync(regrid);
        Assert.Equal(["id", "name"], regrid.HeaderNames);
        Assert.Equal(500, regrid.Rows.RowCount);

        await main.ChangeEncodingCommand.ExecuteAsync("Auto");   // back to detection
        Assert.Equal("Auto", main.SelectedTab!.Grid!.EncodingChoice);
        Assert.True(main.SelectedTab.IsGridView);
        await main.CloseAllAsync();
    });

    [Fact]
    public void ViewAs_Csv_DetectsSemicolon() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("data.txt", "name;age;city\nbob;30;rome\nann;25;milan\n"));

        main.ViewAsCommand.Execute(DocumentFormat.Csv);
        await tab.FormatReady;

        Assert.Equal(DocumentFormat.Csv, tab.Format!.Format);
        Assert.Equal(';', tab.Format.Delimiter);
        Assert.Equal("CSV ;", tab.Status.FormatLabel);
        var grid = await GridOnAsync(main, tab);
        Assert.Equal(';', grid.Dialect.Delimiter);

        // View As TSV re-detects with a tab: the grid follows.
        main.ViewAsCommand.Execute(DocumentFormat.Tsv);
        await tab.FormatReady;
        await grid.DialectChanged;
        Assert.Equal('\t', tab.Grid!.Dialect.Delimiter);
        // View As Text leaves the grid.
        main.ViewAsCommand.Execute(DocumentFormat.Text);
        Assert.False(tab.IsGridView);
        Assert.Equal("data.txt", tab.Title);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FeatureOff_GridClosed_ToggleDisabled() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(10)));
        var grid = await GridOnAsync(main, tab);
        var index = grid.Index;

        await main.ToggleFormattedViewEnabledCommand.ExecuteAsync(null);

        Assert.False(tab.IsGridView);
        Assert.Null(tab.Grid);
        Assert.Equal("x.csv", tab.Title);
        Assert.Null(tab.Status.Record);
        Assert.False(main.ToggleFormattedViewCommand.CanExecute(null));
        Assert.False(main.ChangeEncodingCommand.CanExecute("UTF-8"));
        await Poll.UntilAsync(() => grid.IsDisposed && index.IsDisposed, "the grid and its index disposed");
        await main.CloseAllAsync();
    });

    [Fact]
    public void FeatureOff_InGrid_KeepsThePlace() => HeadlessApp.RunAsync(async () =>
    {
        // Record r ≥ 1 spans lines 3r - 2 .. 3r: the text's place is record 700's first line.
        var text = new StringBuilder("id,text\n");
        for (int r = 1; r <= 1_000; r++) text.Append(r).Append(",\"first ").Append(r).Append("\nsecond\nthird\"\n");
        var (main, tab) = await OpenAsync(NewFile("multi.csv", text.ToString()));
        var grid = await GridOnAsync(main, tab);
        await tab.GridPositionReady;
        var index = grid.Index;
        grid.ReportViewport(699);   // record 700 on top

        await main.ToggleFormattedViewEnabledCommand.ExecuteAsync(null);
        await tab.GridPositionReady;

        Assert.False(tab.IsGridView);
        Assert.Null(tab.Grid);
        Assert.Equal(3 * 700 - 2, tab.TopRow);
        await Poll.UntilAsync(() => grid.IsDisposed && index.IsDisposed, "the grid and its index disposed");
        await main.CloseAllAsync();
    });

    [Fact]
    public void Grid_Follow_ShowsAppendedRecords() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("grow.csv", Csv(200));
        var (main, tab) = await OpenAsync(path);
        var window = new MainWindow { DataContext = main };
        window.Show();
        await GridOnAsync(main, tab);
        var view = window.GetVisualDescendants().OfType<CsvGridView>().Single();
        await CsvGridViewTests.RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "the first page");
        tab.Follow = true;
        await CsvGridViewTests.RenderUntilAsync(window, () => view.LastFrame.LastRow == 199, "the last record");

        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            stream.Write(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(200, 50).Select(i => $"{i},n{i}\n"))));

        await CsvGridViewTests.RenderUntilAsync(window, () => view.LastFrame.LastRow == 249 && view.DrawnCell(249, 0)?.Text == "249",
            "the appended records at the bottom");
        Assert.True(view.Viewport.IsAtEnd);
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void StatusBar_RecordOfCaret() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(1_500)));
        var grid = await GridOnAsync(main, tab);

        Assert.Equal("record 1 / 1,500", tab.Status.Record);
        grid.ReportCaret(new GridPosition(1_233, 1));
        Assert.Equal("record 1,234 / 1,500", tab.Status.Record);

        grid.HasHeader = false;   // the header record becomes data row 1
        await grid.DialectChanged;
        Dispatcher.UIThread.RunJobs();
        grid.ReportCaret(new GridPosition(1_233, 0));
        Assert.Equal("record 1,234 / 1,501", tab.Status.Record);

        Assert.Equal("Indexing records 42%", CsvGridViewModel.IndexingText(420, 1_000));
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Null(tab.Status.Record);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Grid_RowNumbers_AreDataRows() => HeadlessApp.RunAsync(async () =>
    {
        // M4/M10: under a row source whose rows are not the data rows, the number is the record less the header.
        var f = await CsvGridViewTests.CsvFixture.OpenAsync(Csv(20), header: true);
        using var _ = f;
        var view = new CsvGridView { Document = f.Doc, Index = f.Index, Rows = new LogLens.Core.Viewing.FilteredRowSource([5, 9]), HasHeader = true };
        // Records 5 and 9 = data rows 5 and 9.
        Assert.Equal(5, view.DataRowNumber(0));
        Assert.Equal(9, view.DataRowNumber(1));
        view.HasHeader = false;
        Assert.Equal(6, view.DataRowNumber(0));
    });

    [Fact]
    public void DialectChange_CancelsPendingMapping() => HeadlessApp.RunAsync(async () =>
    {
        // Large enough that the index cannot reach the last lines before the dialect changes.
        var text = new StringBuilder("id,name\n");
        for (int i = 0; i < 1_200_000; i++) text.Append(i).Append(",name ").Append(i).Append('\n');
        var (main, tab) = await OpenAsync(NewFile("big.csv", text.ToString()));
        tab.ReportViewport(1_199_990, 0);

        var mapping = tab.ShowGridAsync();   // not awaited: the mapping is pending
        var grid = tab.Grid!;
        Assert.False(mapping.IsCompleted);   // waiting for the index to reach the top line

        grid.DelimiterChoice = ";";          // the old index is disposed: its place means nothing now

        await mapping.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await grid.DialectChanged;
        Assert.Equal(0, grid.TopRow);        // the rebuilt grid starts at the top
        await grid.Index.WaitForCompleteAsync(Ct);
        // The grid had its place (the top), so going back to text maps it instead of keeping the text's place.
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        await tab.GridPositionReady.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, tab.TopRow);   // record 1, the first data row, starts on line 1
        await main.CloseAllAsync();
    });

    [Fact]
    public void StatusBar_FormatLabel_FollowsDialectBar() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", "a;b\n1;2\n"));
        Assert.Equal("CSV ;", tab.Status.FormatLabel);
        var grid = await GridOnAsync(main, tab);
        Assert.Equal("CSV ;", tab.Status.FormatLabel);

        grid.DelimiterChoice = ",";
        await grid.DialectChanged;
        Assert.Equal("CSV ,", tab.Status.FormatLabel);
        grid.DelimiterChoice = "Tab";
        await grid.DialectChanged;
        Assert.Equal("TSV", tab.Status.FormatLabel);

        // The text view shows the detected format again.
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Equal("CSV ;", tab.Status.FormatLabel);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Equal("TSV", tab.Status.FormatLabel);
        await main.CloseAllAsync();
    });

    [Fact]
    public void StatusBar_Follow_LeavesIndexingWhenCaughtUp() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("grow.csv", Csv(200));
        var (main, tab) = await OpenAsync(path);
        var grid = await GridOnAsync(main, tab);
        tab.Follow = true;
        Assert.Equal("record 1 / 200", tab.Status.Record);

        int rows = 200;
        for (int round = 0; round < 5; round++)
        {
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                stream.Write(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(rows, 30).Select(i => $"{i},n{i}\n"))));
            rows += 30;
            await Task.Delay(30, Ct);
        }

        string expected = $"record 1 / {rows}";
        await Poll.UntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return tab.Status.Record == expected;
        }, $"the status to leave indexing ({tab.Status.Record})");
        Assert.True(grid.Index.IsComplete);
        await main.CloseAllAsync();
    });

    [Fact]
    public void ViewAsCsv_MillionColumns_ShowsTheFirst16384() => HeadlessApp.RunAsync(async () =>
    {
        // One line of 1,000,000 fields (e.g. minified JSON viewed as CSV): the grid caps its columns (M15).
        const int Fields = 1_000_000;
        var fields = Enumerable.Repeat("1", Fields).ToArray();
        fields[500_000] = fields[600_000] = "x";
        var (main, tab) = await OpenAsync(NewFile("wide.txt", string.Join(',', fields) + "\n"));
        main.ViewAsCommand.Execute(DocumentFormat.Csv);
        await tab.FormatReady;
        var grid = await GridOnAsync(main, tab);
        grid.HasHeader = false;
        await grid.DialectChanged;
        await ReadyAsync(grid);

        Assert.Equal(Fields, grid.Index.MaxFieldCount);
        Assert.Equal(CsvGridView.MaxColumns, grid.ColumnCount);
        Assert.Equal(CsvGridView.MaxColumns + 1, tab.Search.ColumnChoices.Count);
        Assert.Equal("Showing the first 16,384 of 1,000,000 columns", tab.Status.Columns);

        // "All columns" still searches every cell: a hit past the last column selects the last column, and the next
        // find goes on from the hit.
        tab.Search.Pattern = "x";
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(0, CsvGridView.MaxColumns - 1), grid.Caret);
        Assert.Null(tab.Search.Message);
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(0, CsvGridView.MaxColumns - 1), grid.Caret);
        Assert.Null(tab.Search.Message);
        await tab.Search.FindNextAsync();
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);

        // Back to text: no notice.
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Null(tab.Status.Columns);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Grid_FewColumns_NoColumnsNotice() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.csv", Csv(10)));
        await GridOnAsync(main, tab);
        Assert.Null(tab.Status.Columns);
        await main.CloseAllAsync();
    });
}
