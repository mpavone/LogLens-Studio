using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Viewing;
using LogLens.Gui.Grid;
using LogLens.Gui.TextView;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests.Grid;

/// <summary>Sorting the CSV grid by a column: the order, the caret kept, the header click cycle, the filter, search and
/// export in the sorted order.</summary>
public sealed class CsvGridSortTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-gridsort-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Records 1..5; by amount ascending: 3 (-2), 5 (7), 1 (10), 4 (10.5), 2 (empty, last).
    private const string Orders = "id,name,amount\n1,delta,10\n2,alpha,\n3,Charlie,-2\n4,bravo,10.5\n5,echo alpha,7\n";

    private string NewFile(string content)
    {
        string path = Path.Combine(_dir, "orders.csv");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab, CsvGridViewModel Grid)> OpenGridAsync(string path)
    {
        var main = new MainWindowViewModel { Settings = new AppSettings(), Dialogs = new FakeDialogs() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await grid.Index.WaitForCompleteAsync(Ct);
        await Poll.UntilAsync(() => grid.HeaderNames is not null, "the header names");
        Dispatcher.UIThread.RunJobs();
        return (main, tab, grid);
    }

    private static long[] Records(IRowSource rows) =>
        Enumerable.Range(0, (int)rows.RowCount).Select(r => rows.DocumentLine(r)).ToArray();

    private static async Task SortAsync(CsvGridViewModel grid, int column, bool descending)
    {
        grid.Sort(column, descending);
        await grid.Sorted;
    }

    [Fact]
    public void Sort_OrdersTheRows_AndKeepsTheCaretRecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, grid) = await OpenGridAsync(NewFile(Orders));
        grid.Select(new GridPosition(3, 1), ScrollAlign.Center);   // record 4

        await SortAsync(grid, 2, descending: false);
        Assert.Equal([3L, 5, 1, 4, 2], Records(grid.Rows));
        Assert.Equal(2, grid.SortColumn);
        Assert.False(grid.SortDescending);
        Assert.False(grid.IsSorting);
        Assert.Equal(new GridPosition(3, 1), grid.Caret);   // record 4 is row 3 now as well
        Assert.Equal(4, grid.Rows.DocumentLine(grid.Caret.Row));
        Assert.Equal("record 4 / 5", grid.StatusText());   // its data row number, not its row

        await SortAsync(grid, 1, descending: true);   // text, case ignored
        Assert.Equal([5L, 1, 3, 4, 2], Records(grid.Rows));
        Assert.Equal(4, grid.Rows.DocumentLine(grid.Caret.Row));
        await main.CloseAllAsync();
    });

    [Fact]
    public void ToggleSort_CyclesAscendingDescendingOff() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, grid) = await OpenGridAsync(NewFile(Orders));
        grid.ToggleSort(0);
        await grid.Sorted;
        Assert.Equal((0, false), (grid.SortColumn, grid.SortDescending));
        Assert.Equal([1L, 2, 3, 4, 5], Records(grid.Rows));
        grid.ToggleSort(0);
        await grid.Sorted;
        Assert.Equal((0, true), (grid.SortColumn, grid.SortDescending));
        Assert.Equal([5L, 4, 3, 2, 1], Records(grid.Rows));
        grid.ToggleSort(0);
        Assert.Null(grid.SortColumn);
        Assert.IsType<LogLens.Core.Csv.CsvRecordRowSource>(grid.Rows);
        grid.ToggleSort(1);   // another column: ascending
        await grid.Sorted;
        Assert.Equal((1, false), (grid.SortColumn, grid.SortDescending));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Sort_OfAFilter_SortsItsRows_AndAFilterChangeDropsTheSort() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile(Orders));
        tab.Search.Pattern = "alpha";
        await tab.RunFindAllCommand.ExecuteAsync(null);
        tab.FilterEnabled = true;
        Assert.Equal([2L, 5], Records(grid.Rows));

        await SortAsync(grid, 1, descending: true);
        Assert.Equal([5L, 2], Records(grid.Rows));
        Assert.True(grid.IsFiltered);

        tab.FilterEnabled = false;
        Assert.Null(grid.SortColumn);
        Assert.Equal([1L, 2, 3, 4, 5], Records(grid.Rows));
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindNext_FollowsTheSortedRows_AndWraps() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile(Orders));
        await SortAsync(grid, 1, descending: true);   // rows: 5 echo alpha, 1 delta, 3 Charlie, 4 bravo, 2 alpha
        grid.Select(new GridPosition(1, 0), ScrollAlign.Center);
        tab.Search.Pattern = "alpha";

        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(4, 1), grid.Caret);   // record 2, after the caret row
        Assert.Null(tab.Search.Message);
        await tab.Search.FindNextAsync();
        Assert.Equal(new GridPosition(0, 1), grid.Caret);   // record 5, around
        Assert.Equal(SearchViewModel.WrappedMessage, tab.Search.Message);
        await tab.Search.FindPreviousAsync();
        Assert.Equal(new GridPosition(4, 1), grid.Caret);   // backward: around again
        await main.CloseAllAsync();
    });

    [Fact]
    public void Export_WritesTheSortedOrder() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile(Orders));
        await SortAsync(grid, 2, descending: false);
        string target = Path.Combine(_dir, "out.csv");
        var rows = grid.Rows;
        long n = await ExportService.ExportRecordsAsync(tab.Document, grid.Index, rows, rows.Version, 0, rows.RowCount - 1,
            includeHeader: true, target, null, Ct);
        Assert.Equal(5, n);
        Assert.Equal(["id,name,amount", "3,Charlie,-2", "5,echo alpha,7", "1,delta,10", "4,bravo,10.5", "2,alpha,"],
            File.ReadAllLines(target));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Sort_KeepsTheCaretColumn() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile(Orders));
        var window = new Window { Width = 900, Height = 500, DataContext = main, Content = new DocumentView { DataContext = tab } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        grid.Select(new GridPosition(1, 2), ScrollAlign.Center);   // record 2, column amount
        Dispatcher.UIThread.RunJobs();

        await SortAsync(grid, 1, descending: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, grid.Caret.Column);
        Assert.Equal(2, grid.Rows.DocumentLine(grid.Caret.Row));
        var view = window.GetVisualDescendants().OfType<CsvGridView>().Single();
        Assert.Equal(grid.Caret, view.Selection.Caret);
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void ToggleSort_WhileSorting_GoesOnFromThatSort() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, grid) = await OpenGridAsync(NewFile(Orders));
        grid.ToggleSort(2);
        Assert.True(grid.IsSorting);
        grid.ToggleSort(2);   // before the first ended: descending
        await grid.Sorted;
        Assert.Equal((2, true), (grid.SortColumn, grid.SortDescending));
        await main.CloseAllAsync();
    });

    [Fact]
    public void DialectChange_DropsTheSort() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, grid) = await OpenGridAsync(NewFile(Orders));
        await SortAsync(grid, 2, descending: true);
        grid.HasHeader = false;
        await grid.DialectChanged;
        Assert.Null(grid.SortColumn);
        Assert.IsType<LogLens.Core.Csv.CsvRecordRowSource>(grid.Rows);
        await main.CloseAllAsync();
    });

    [Fact]
    public void CancelSort_LeavesTheRows() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, grid) = await OpenGridAsync(NewFile(Orders));
        grid.Sort(2, descending: false);
        Assert.True(grid.IsSorting);
        Assert.StartsWith("Sorting ", grid.StatusText());
        grid.CancelSort();
        await grid.Sorted;
        Assert.False(grid.IsSorting);
        Assert.Null(grid.SortColumn);
        Assert.Equal([1L, 2, 3, 4, 5], Records(grid.Rows));
        await main.CloseAllAsync();
    });

    [Fact]
    public void View_ShowsTheSort_AndTheContextMenuSorts() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, grid) = await OpenGridAsync(NewFile(Orders));
        var window = new Window { Width = 900, Height = 500, DataContext = main, Content = new DocumentView { DataContext = tab } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var view = window.GetVisualDescendants().OfType<CsvGridView>().Single();
        grid.Select(new GridPosition(0, 2), ScrollAlign.Center);
        Dispatcher.UIThread.RunJobs();

        var item = view.ContextMenu!.Items.OfType<MenuItem>().Single(m => m.Name == "GridSortDescendingItem");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await grid.Sorted;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((2, true), (grid.SortColumn, grid.SortDescending));
        Assert.Equal(2, view.SortColumn);
        Assert.True(view.SortDescending);
        Assert.Same(grid.Rows, view.Rows);

        // A click on a header: column 1 (the middle of its header) ascending.
        double x = (view.ColumnBorderX(0) + view.ColumnBorderX(1)) / 2;
        var p = view.TranslatePoint(new Point(x, view.RowHeight / 2), window)!.Value;
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        await grid.Sorted;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((1, false), (view.SortColumn, view.SortDescending));
        Assert.Equal([2L, 4, 3, 1, 5], Records(grid.Rows));

        var clear = view.ContextMenu.Items.OfType<MenuItem>().Single(m => m.Name == "GridClearSortItem");
        clear.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Null(view.SortColumn);
        window.Close();
        await main.CloseAllAsync();
    });
}
