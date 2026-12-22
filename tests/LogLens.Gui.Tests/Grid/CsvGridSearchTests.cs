using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Csv;
using LogLens.Core.Viewing;
using LogLens.Gui.Grid;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests.Grid;

/// <summary>Search, filter, find all, go to row and go to column in the CSV grid mode of a Studio tab (Task 9).</summary>
public sealed class CsvGridSearchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-gridsearch-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // alpha: record 1 column 1, record 2 column 2, record 4 columns 1 and 2.
    private const string Cities = "id,name,city\n1,alpha,rome\n2,beta,alpha town\n3,gamma,milan\n4,alphabet,alpha\n";

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab, CsvGridViewModel Grid)> OpenGridAsync(string path,
        FakeDialogs? dialogs = null)
    {
        var main = new MainWindowViewModel { Settings = new AppSettings(), Dialogs = dialogs ?? new FakeDialogs() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(tab.IsGridView);
        var grid = tab.Grid!;
        await ReadyAsync(grid);
        return (main, tab, grid);
    }

    private static async Task ReadyAsync(CsvGridViewModel grid)
    {
        await grid.Index.WaitForCompleteAsync(Ct);
        await Poll.UntilAsync(() => !grid.Dialect.HasHeader || grid.HeaderNames is not null, "the header names");
        Dispatcher.UIThread.RunJobs();
    }

    private static string Csv(int rows) =>
        "id,name\n" + string.Concat(Enumerable.Range(0, rows).Select(i => $"{i},n{i}\n"));

    private static long[] Records(IRowSource rows) =>
        Enumerable.Range(0, (int)rows.RowCount).Select(r => rows.DocumentLine(r)).ToArray();

    private static async Task FindAllAsync(DocumentViewModel tab, string pattern)
    {
        tab.Search.Pattern = pattern;
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.False(tab.FindAll.IsSearching);
    }

    [Fact]
    public void FindNext_CellByCell_Wraps() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("c.csv", Cities));
        Assert.True(tab.Search.OpenCommand.CanExecute(null));
        Assert.True(tab.Search.FindNextCommand.CanExecute(null));
        tab.Search.Pattern = "alpha";

        // From the caret cell (0, 0), forward: the next matching cells, one per F3, then around.
        var expected = new GridPosition[] { new(0, 1), new(1, 2), new(3, 1), new(3, 2) };
        foreach (var cell in expected)
        {
            await tab.Search.FindNextAsync();
            Assert.Equal(cell, grid.Caret);
            Assert.Null(tab.Search.Message);
        }
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(0, 1), grid.Caret);
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Status.Search);

        // Backward from (0, 1): around to the last matching cell, then the one before.
        await tab.Search.FindPreviousAsync();
        Assert.Equal(new GridPosition(3, 2), grid.Caret);
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);
        await tab.Search.FindPreviousAsync();
        Assert.Equal(new GridPosition(3, 1), grid.Caret);
        Assert.Null(tab.Search.Message);

        // The header is not data: "name" finds nothing; neither does a missing text.
        tab.Search.Pattern = "city";
        await tab.Search.FindNextAsync();
        Assert.Equal(SearchViewModel.NotFoundMessage, tab.Search.Message);
        Assert.Equal(new GridPosition(3, 1), grid.Caret);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindNext_InsideMultiLineCell() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("m.csv",
            "id,text\n1,\"first line\nsecond needle\"\n2,plain\n3,\"a\nb\nthe needle c\"\n"));
        Assert.Equal(3, grid.Rows.RowCount);
        tab.Search.Pattern = "needle";

        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(0, 1), grid.Caret);
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(2, 1), grid.Caret);   // data row 3, though it starts on text line 6
        Assert.Equal(3, grid.Rows.DocumentLine(2));
        Assert.Equal("record 3 / 3", tab.Status.Record);

        // Regex anchors bind to the cell, not to the text lines.
        tab.Search.Regex = true;
        tab.Search.Pattern = "^a\\nb";
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(2, 1), grid.Caret);
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Highlights_MatchingCells() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("c.csv", Cities));
        var window = new MainWindow { DataContext = main };
        window.Show();
        var view = window.GetVisualDescendants().OfType<CsvGridView>().Single();
        await CsvGridViewTests.RenderUntilAsync(window, () => view.LastFrame.TextRows == 4, "the rows");

        tab.Search.Pattern = "alpha";
        await tab.Search.FindNextAsync();

        Assert.NotNull(view.Highlighter);
        Assert.Same(tab.Search.Highlighter, view.Highlighter);
        Assert.Null(view.ColumnFilter);
        Assert.Equal(new GridPosition(0, 1), view.Selection.Caret);   // the current match is selected
        await CsvGridViewTests.RenderUntilAsync(window, () =>
                view.DrawnCell(0, 1)?.Highlights.Count == 1 && view.DrawnCell(1, 2)?.Highlights.Count == 1
                && view.DrawnCell(3, 1)?.Highlights.Count == 1 && view.DrawnCell(3, 2)?.Highlights.Count == 1,
            "the matching cells highlighted");
        Assert.Empty(view.DrawnCell(1, 1)!.Highlights);   // beta
        Assert.Empty(view.DrawnCell(0, 2)!.Highlights);   // rome

        // Limited to the city column: only its matches are highlighted.
        tab.Search.SelectedColumnIndex = 3;
        await tab.Search.FindNextAsync();
        Assert.Equal(2, view.ColumnFilter);
        Assert.Equal(new GridPosition(1, 2), view.Selection.Caret);
        await CsvGridViewTests.RenderUntilAsync(window, () =>
                view.DrawnCell(0, 1)?.Highlights.Count == 0 && view.DrawnCell(3, 2)?.Highlights.Count == 1,
            "only the city column highlighted");

        // The search bar's column chooser follows the choice, also when its items are made again.
        var box = window.GetVisualDescendants().OfType<SearchBar>().Single().FindControl<ComboBox>("ColumnBox")!;
        Assert.True(box.IsVisible);
        Assert.Equal(3, box.SelectedIndex);
        box.SelectedIndex = 1;
        Assert.Equal(1, tab.Search.SelectedColumnIndex);
        grid.HasHeader = false;
        await grid.DialectChanged;
        await ReadyAsync(grid);
        Assert.Equal(["All columns", "A", "B", "C"], box.Items.Cast<string>());
        Assert.Equal(1, box.SelectedIndex);
        Assert.Equal(1, tab.Search.SelectedColumnIndex);

        tab.Search.CloseCommand.Execute(null);
        Assert.Null(view.Highlighter);
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void ColumnChooser_LimitsFilter() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("c.csv", Cities));
        Assert.True(tab.Search.IsGridMode);
        Assert.Equal(["All columns", "id", "name", "city"], tab.Search.ColumnChoices);
        Assert.Equal(0, tab.Search.SelectedColumnIndex);

        await FindAllAsync(tab, "alpha");
        tab.FilterEnabled = true;
        Assert.Equal([1L, 2, 4], Records(grid.Rows));

        tab.Search.SelectedColumnIndex = 3;   // city
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.True(tab.FilterEnabled);
        Assert.Equal([2L, 4], Records(grid.Rows));

        tab.Search.SelectedColumnIndex = 2;   // name
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal([1L, 4], Records(grid.Rows));

        // Without a header the choices are the letters; the chooser is off in the text view.
        grid.HasHeader = false;
        await grid.DialectChanged;
        await ReadyAsync(grid);
        Assert.Equal(["All columns", "A", "B", "C"], tab.Search.ColumnChoices);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.False(tab.Search.IsGridMode);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Filter_ShowsMatchingRecordsOnly() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("n.csv", Csv(100)));
        var all = grid.Rows;
        grid.ReportCaret(new GridPosition(51, 1));   // record 52 = n51

        await FindAllAsync(tab, "n5");
        tab.FilterEnabled = true;

        // n5, n50 … n59: records 6 and 51 … 60, numbered as data rows.
        var filter = Assert.IsType<FilteredRowSource>(grid.Rows);
        Assert.Equal([6L, .. Enumerable.Range(51, 10).Select(i => (long)i)], Records(filter));
        Assert.Equal(6, CsvGridView.DataRowOfRecord(filter.DocumentLine(0), hasHeader: true));
        Assert.Equal(new GridPosition(2, 1), grid.Caret);   // the caret's record kept
        Assert.Equal("record 52 / 100", tab.Status.Record);

        // Off: all the records again, the caret's record kept.
        grid.ReportCaret(new GridPosition(4, 1));   // record 54
        tab.FilterEnabled = false;
        Assert.Same(all, grid.Rows);
        Assert.Equal(new GridPosition(53, 1), grid.Caret);

        // A header change while filtered searches again: no stale rows.
        tab.FilterEnabled = true;
        grid.HasHeader = false;
        await grid.DialectChanged;
        await Poll.UntilAsync(() => !tab.FindAll.IsSearching, "the find all run again");
        Dispatcher.UIThread.RunJobs();
        Assert.True(tab.FilterEnabled);
        var refiltered = Assert.IsType<FilteredRowSource>(grid.Rows);
        Assert.NotSame(filter, refiltered);
        Assert.Equal([6L, .. Enumerable.Range(51, 10).Select(i => (long)i)], Records(refiltered));
        Assert.Equal(7, CsvGridView.DataRowOfRecord(refiltered.DocumentLine(0), hasHeader: false));

        // A delimiter change rebuilds the index: the filter is made again over the new records.
        grid.DelimiterChoice = ";";
        await grid.DialectChanged;
        await ReadyAsync(grid);
        await Poll.UntilAsync(() => !tab.FindAll.IsSearching && tab.FindAll.Results is { RowCount: 11 }, "the find all over the new index");
        Dispatcher.UIThread.RunJobs();
        var rebuilt = Assert.IsType<FilteredRowSource>(grid.Rows);
        Assert.Same(tab.FindAll.Results, rebuilt);
        Assert.Equal([6L, .. Enumerable.Range(51, 10).Select(i => (long)i)], Records(rebuilt));
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindAll_ListsRecords_ClickSelects() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("c.csv", Cities));

        await FindAllAsync(tab, "alpha");

        Assert.True(tab.FindAll.IsOpen);
        Assert.Equal("3 matching records", tab.FindAll.Summary);
        Assert.Equal(3, tab.FindAll.Items.Count);
        Assert.Equal(["Record 1", "Record 2", "Record 4"], tab.FindAll.Items.Select(i => i.Label));
        var second = tab.FindAll.Items[1];
        _ = second.Preview;
        await Poll.UntilAsync(() => second.Preview is not null, "the preview");
        Assert.Equal("2 │ beta │ alpha town", second.Preview);

        await tab.FindAll.ActivateAsync(tab.FindAll.Items[2]);
        Assert.Equal(new GridPosition(3, 1), grid.Caret);   // the record's first matching cell
        await tab.FindAll.ActivateAsync(second);
        Assert.Equal(new GridPosition(1, 2), grid.Caret);

        // Limited to a column: the first matching cell in it.
        tab.Search.SelectedColumnIndex = 3;
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal(["Record 2", "Record 4"], tab.FindAll.Items.Select(i => i.Label));
        await tab.FindAll.ActivateAsync(tab.FindAll.Items[1]);
        Assert.Equal(new GridPosition(3, 2), grid.Caret);

        // Capped.
        tab.Search.SelectedColumnIndex = 0;
        tab.FindAll.MaxMatchingRecords = 2;
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal("2 matching records (capped)", tab.FindAll.Summary);
        Assert.True(tab.FindAll.Capped);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindAll_TextResults_DroppedInGridMode() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel { Settings = new AppSettings() };
        var tab = (await main.OpenFileAsync(NewFile("c.csv", Cities), ct: Ct))!;
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await FindAllAsync(tab, "alpha");
        Assert.Equal(3, tab.FindAll.Items.Count);
        var textItem = tab.FindAll.Items[0];
        tab.FilterEnabled = true;

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await ReadyAsync(grid);

        // The lines found in the text are not records: dropped, the text filter off.
        Assert.False(tab.FilterEnabled);
        Assert.Null(tab.FindAll.Results);
        Assert.Empty(tab.FindAll.Items);
        Assert.True(tab.FindAll.IsOpen);
        var before = (tab.SelectionAnchor, tab.SelectionCaret);
        await tab.FindAll.ActivateAsync(textItem);   // a stale item moves nothing
        Assert.Equal(before, (tab.SelectionAnchor, tab.SelectionCaret));
        Assert.Equal(default, grid.Caret);

        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal(["Record 1", "Record 2", "Record 4"], tab.FindAll.Items.Select(i => i.Label));

        // And back: the records are not lines.
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Null(tab.FindAll.Results);
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal("3 matching lines", tab.FindAll.Summary);
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToRow_UsesRecordNumbers() => HeadlessApp.RunAsync(async () =>
    {
        // Record 0 = the header (line 0); record r ≥ 1 spans lines 3r - 2 .. 3r.
        var text = new StringBuilder("id,text\n");
        for (int r = 1; r <= 1_000; r++) text.Append(r).Append(",\"first ").Append(r).Append("\nsecond\nthird\"\n");
        var dialogs = new FakeDialogs { LineAnswer = 500 };
        var (main, tab, grid) = await OpenGridAsync(NewFile("multi.csv", text.ToString()), dialogs);
        grid.ReportCaret(new GridPosition(3, 1));
        Assert.True(main.GoToLineCommand.CanExecute(null));

        await main.GoToLineCommand.ExecuteAsync(null);

        Assert.Equal((1_000L, false), dialogs.LineQuestions[^1]);   // data rows, not text lines
        Assert.Equal(new GridPosition(499, 0), grid.Caret);         // data row 500, column A
        Assert.Equal(500, grid.Rows.DocumentLine(499));
        Assert.Equal("record 500 / 1,000", tab.Status.Record);

        // Beyond the end: the last row. Without the header, data row 500 is record 499.
        dialogs.LineAnswer = 5_000;
        await main.GoToLineCommand.ExecuteAsync(null);
        Assert.Equal(new GridPosition(999, 0), grid.Caret);
        grid.HasHeader = false;
        await grid.DialectChanged;
        await ReadyAsync(grid);
        dialogs.LineAnswer = 500;
        await main.GoToLineCommand.ExecuteAsync(null);
        Assert.Equal((1_001L, false), dialogs.LineQuestions[^1]);
        Assert.Equal(new GridPosition(499, 0), grid.Caret);
        Assert.Equal(499, grid.Rows.DocumentLine(499));

        // Under a filter: the nearest shown record at or after it.
        tab.Search.Pattern = "first 7";   // records 7, 70 … 79, 700 … 799
        await tab.RunFindAllCommand.ExecuteAsync(null);
        tab.FilterEnabled = true;
        dialogs.LineAnswer = 100;   // record 99, not shown: record 700 is the next one
        await main.GoToLineCommand.ExecuteAsync(null);
        Assert.Equal(700, grid.Rows.DocumentLine(grid.Caret.Row));
        Assert.Equal(0, grid.Caret.Column);
        Assert.Equal("Row 100 is not in the filtered view — went to row 701", tab.Status.Navigation);
        dialogs.LineAnswer = 701;   // shown: no notice
        await main.GoToLineCommand.ExecuteAsync(null);
        Assert.Equal(700, grid.Rows.DocumentLine(grid.Caret.Row));
        Assert.Null(tab.Status.Navigation);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindNext_FreshGrid_IncludesCaretCell() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("a.csv", "name,id\nalpha,1\nalpha two,2\nbeta,3\n"));
        Assert.True(grid.Dialect.HasHeader);
        tab.Search.Pattern = "alpha";

        await tab.Search.FindNextAsync();   // the caret cell (0, 0) was not selected by a search: it counts
        Assert.Equal(new GridPosition(0, 0), grid.Caret);
        Assert.Null(tab.Search.Message);
        await tab.Search.FindNextAsync();   // now it was: left
        Assert.Equal(new GridPosition(1, 0), grid.Caret);

        // The user moves onto a matching cell: it counts again.
        grid.ReportCaret(new GridPosition(0, 0));
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(0, 0), grid.Caret);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindNext_UnderFilter_SkipsHiddenRecords() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("c.csv", Cities));
        tab.Search.SelectedColumnIndex = 3;   // city: records 2 and 4
        await FindAllAsync(tab, "alpha");
        tab.FilterEnabled = true;
        Assert.Equal([2L, 4], Records(grid.Rows));
        tab.Search.SelectedColumnIndex = 0;
        Assert.Equal(new GridPosition(0, 0), grid.Caret);

        // Record 1 (name "alpha") is hidden: never selected, forward or backward.
        var forward = new GridPosition[] { new(0, 2), new(1, 1), new(1, 2), new(0, 2) };
        foreach (var cell in forward)
        {
            await tab.Search.FindNextAsync();
            Assert.Equal(cell, grid.Caret);
        }
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);
        await tab.Search.FindPreviousAsync();
        Assert.Equal(new GridPosition(1, 2), grid.Caret);
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);
        await tab.Search.FindPreviousAsync();
        Assert.Equal(new GridPosition(1, 1), grid.Caret);
        await tab.Search.FindPreviousAsync();
        Assert.Equal(new GridPosition(0, 2), grid.Caret);
        Assert.Null(tab.Search.Message);
        await main.CloseAllAsync();
    });

    [Fact]
    public void ColumnChooser_DelimiterChange_ResetsToAllColumns_HeaderKeeps() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("c.csv", Cities));
        tab.Search.SelectedColumnIndex = 3;   // city
        await FindAllAsync(tab, "alpha");
        await tab.Search.FindNextAsync();
        tab.FilterEnabled = true;
        Assert.Equal([2L, 4], Records(grid.Rows));
        Assert.Equal(2, tab.Search.HighlightColumn);

        // A delimiter change splits the records anew: every column, the filter run again unscoped.
        grid.DelimiterChoice = ";";
        await grid.DialectChanged;
        await ReadyAsync(grid);
        await Poll.UntilAsync(() => !tab.FindAll.IsSearching, "the find all run again");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, tab.Search.SelectedColumnIndex);
        Assert.Null(tab.Search.Column);
        Assert.Null(tab.Search.HighlightColumn);
        Assert.Null(tab.FindAll.Column);
        Assert.True(tab.FilterEnabled);
        Assert.Equal([1L, 2, 4], Records(grid.Rows));

        // Back to ",": choose city again; a header change keeps the column (same split).
        grid.DelimiterChoice = ",";
        await grid.DialectChanged;
        await ReadyAsync(grid);
        await Poll.UntilAsync(() => !tab.FindAll.IsSearching, "the find all run again");
        Dispatcher.UIThread.RunJobs();
        tab.Search.SelectedColumnIndex = 3;
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal([2L, 4], Records(grid.Rows));
        grid.HasHeader = false;
        await grid.DialectChanged;
        await ReadyAsync(grid);
        await Poll.UntilAsync(() => !tab.FindAll.IsSearching, "the find all run again");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, tab.Search.SelectedColumnIndex);
        Assert.Equal(2, tab.FindAll.Column);
        Assert.Equal([2L, 4], Records(grid.Rows));
        await main.CloseAllAsync();
    });

    [Fact]
    public void LeaveGrid_WhileFiltered_KeepsTopRecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile("n.csv", Csv(100)));
        await FindAllAsync(tab, "n5");
        tab.FilterEnabled = true;   // records 6, 51 … 60
        grid.ReportViewport(5);      // record 55 on top

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);

        Assert.False(tab.IsGridView);
        Assert.False(tab.FilterEnabled);
        Assert.Equal(55, tab.TopRow);   // record 55 starts on line 55
        await main.CloseAllAsync();
    });

    [Fact]
    public void TailResplit_RunsFindAllAgain_FilterFollows() => HeadlessApp.RunAsync(async () =>
    {
        // Record 2 opens a quote that does not close: the index ends it at its first line break for now.
        string path = NewFile("open.csv", "id,note\n1,alpha\n2,\"x\n3,alpha\n4,alpha\n");
        var (main, tab, grid) = await OpenGridAsync(path);
        await FindAllAsync(tab, "alpha");
        tab.FilterEnabled = true;
        Assert.Equal([1L, 3, 4], Records(grid.Rows));
        var index = grid.Index;
        long version = index.Version;

        // The quote closes in appended data: records 3 and 4 become part of record 2 (a re-split, no reload).
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            stream.Write(Encoding.UTF8.GetBytes("y\"\n5,alpha\n"));
        await Poll.UntilAsync(() => index.Version != version && index.RecordCount == 4, "the re-split");
        await Poll.UntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return !tab.FindAll.IsSearching && Records(grid.Rows) is [1, 2, 3];
        }, "find all run again on the re-split records");

        Assert.Same(index, grid.Index);
        Assert.True(tab.FilterEnabled);
        Assert.Equal(3, tab.FindAll.MatchingLines);
        await main.CloseAllAsync();
    });

    [Fact]
    public void DialectChange_InTextView_KeepsTextSearch() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder("id,name\n");
        for (int i = 0; i < 600_000; i++) text.Append(i).Append(",name ").Append(i).Append('\n');
        var (main, tab, grid) = await OpenGridAsync(NewFile("big.csv", text.ToString()));
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);   // back to text; the grid is kept
        Assert.False(tab.IsGridView);
        tab.Search.Pattern = "not there";

        var search = tab.Search.FindNextAsync();   // running on the thread pool
        grid.DelimiterChoice = ";";                 // e.g. View As CSV re-detecting: not the text's business
        await search;

        Assert.Equal(SearchViewModel.NotFoundMessage, tab.Search.Message);   // finished, not cancelled
        await grid.DialectChanged;
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToColumn_ByHeaderName_AndLetter() => HeadlessApp.RunAsync(async () =>
    {
        var dialogs = new FakeDialogs();
        var (main, tab, grid) = await OpenGridAsync(NewFile("w.csv",
            "id,name,city,country\n1,a,b,c\n2,d,e,f\n3,g,h,i\n"), dialogs);
        grid.ReportCaret(new GridPosition(2, 0));
        Assert.True(main.GoToColumnCommand.CanExecute(null));

        foreach (var (answer, column) in new[] { ("NAME", 1), ("c", 2), ("D", 3), ("cou", 3), ("Ci", 2), (" id ", 0) })
        {
            dialogs.ColumnAnswer = answer;
            await main.GoToColumnCommand.ExecuteAsync(null);
            Assert.Equal(new GridPosition(2, column), grid.Caret);   // same row
        }
        Assert.Null(tab.Status.Navigation);

        dialogs.ColumnAnswer = null;   // cancelled
        await main.GoToColumnCommand.ExecuteAsync(null);
        Assert.Equal(new GridPosition(2, 0), grid.Caret);

        // In the text view there is no column to go to.
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.False(main.GoToColumnCommand.CanExecute(null));
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToColumn_Unknown_Message() => HeadlessApp.RunAsync(async () =>
    {
        var dialogs = new FakeDialogs { ColumnAnswer = "zzz" };
        var (main, tab, grid) = await OpenGridAsync(NewFile("w.csv", "id,name\n1,a\n"), dialogs);
        grid.ReportCaret(new GridPosition(0, 1));

        await main.GoToColumnCommand.ExecuteAsync(null);

        Assert.Equal("No column named zzz", tab.Status.Navigation);
        Assert.Equal(new GridPosition(0, 1), grid.Caret);
        dialogs.ColumnAnswer = "C";   // a letter beyond the columns
        await main.GoToColumnCommand.ExecuteAsync(null);
        Assert.Equal("No column named C", tab.Status.Navigation);
        dialogs.ColumnAnswer = "id";
        await main.GoToColumnCommand.ExecuteAsync(null);
        Assert.Null(tab.Status.Navigation);
        Assert.Equal(new GridPosition(0, 0), grid.Caret);
        await main.CloseAllAsync();
    });

    /// <summary>Timing: one at a time, apart from the parallel tests (<see cref="SerialCollection"/>).</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing
    {
        [Fact]
        [Trait("Category", "Timing")]
        public async Task FindNext_UnderFilter_NotFound_ScansOnce()
        {
            // 1,000,000 records (~14 MB), every one matching "hidden" but none of the shown ones: a find next walks
            // the file once, not a search per hidden hit (7 s before the fix).
            const int Records = 1_000_000;
            var sb = new StringBuilder("id,note\n");
            for (int i = 0; i < Records; i++) sb.Append(i).Append(i % 1000 == 0 ? ",shown\n" : ",hidden\n");
            using var csv = await CsvGridViewTests.CsvFixture.OpenAsync(sb.ToString(), header: true);
            var filter = new FilteredRowSource(Enumerable.Range(0, Records / 1000).Select(k => 1L + k * 1000L).ToList());
            var scope = new GridScope(csv.Doc, csv.Index, filter, HasHeader: true);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var outcome = await CsvGridSearch.FindAsync(scope, new Core.Search.SearchQuery("hidden"), null, column: null,
                fromRecord: 1, fromColumn: 1, backward: false, timeout.Token);
            sw.Stop();

            Assert.Null(outcome.Hit);
            Assert.True(sw.ElapsedMilliseconds <= TimeBudget.Ms(300), $"not found took {sw.ElapsedMilliseconds} ms");

            // A shown hit is still found, past hidden ones, both ways.
            var found = await CsvGridSearch.FindAsync(scope, new Core.Search.SearchQuery("shown"), null, column: null,
                fromRecord: 1, fromColumn: 2, backward: false, timeout.Token);
            Assert.Equal(1001, found.Hit?.Record);
            Assert.Equal(1, found.Row);
            var back = await CsvGridSearch.FindAsync(scope, new Core.Search.SearchQuery("shown"), null, column: null,
                fromRecord: 1, fromColumn: 0, backward: true, timeout.Token);
            Assert.True(back.Wrapped);
            Assert.Equal(999_001, back.Hit?.Record);
        }
    }
}
