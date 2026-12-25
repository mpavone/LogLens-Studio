using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>The text commands of a tab (context menu and Edit menu): copy, select all, find / find all of the
/// selection.</summary>
public sealed class TextCommandsTests
{
    private const string Text = "x a.b( y\nz a.b( w\n";

    private static async Task<DocumentViewModel> OpenAsync(TempLog log)
    {
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        return vm;
    }

    [Fact]
    public void FindSelection_SetsLiteralPatternOpensBarAndSelectsNext() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.Search.Regex = true;
        vm.ReportSelection(new TextPosition(0, 2), new TextPosition(0, 6), "a.b(");

        await vm.FindSelectionCommand.ExecuteAsync(null);

        Assert.Equal("a.b(", vm.Search.Pattern);
        Assert.False(vm.Search.Regex);
        Assert.True(vm.Search.IsOpen);
        Assert.Equal((new TextPosition(1, 2), new TextPosition(1, 6)), (vm.SelectionAnchor, vm.SelectionCaret));
    });

    [Fact]
    public void FindAllSelection_RunsFindAll() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 2), new TextPosition(0, 6), "a.b(");

        await vm.FindAllSelectionCommand.ExecuteAsync(null);

        Assert.False(vm.FindAll.IsSearching);
        Assert.Equal(2, vm.FindAll.Results!.RowCount);
    });

    [Fact]
    public void FindCommands_DisabledWithoutSearchText() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 0), new TextPosition(1, 1), searchText: null);

        Assert.Null(vm.SelectionSearchText);
        Assert.False(vm.FindSelectionCommand.CanExecute(null));
        Assert.False(vm.FindAllSelectionCommand.CanExecute(null));
        Assert.Equal("Find Selection", vm.FindSelectionLabel);
        Assert.Equal("Find All of Selection", vm.FindAllSelectionLabel);
    });

    [Fact]
    public void SearchTextOver256Chars_IsIgnored() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 257), new string('a', 257));

        Assert.Null(vm.SelectionSearchText);
        Assert.False(vm.FindSelectionCommand.CanExecute(null));
    });

    [Fact]
    public void Labels_TruncateAt30Chars() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        string text = "0123456789abcdefghijklmnopqrstuvwxyzABCD";   // 40 chars
        vm.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 40), text);

        Assert.Equal("Find \"" + text[..30] + "…\"", vm.FindSelectionLabel);
        Assert.Equal("Find All \"" + text[..30] + "…\"", vm.FindAllSelectionLabel);
        Assert.True(vm.FindSelectionCommand.CanExecute(null));
    });

    [Fact]
    public void Copy_RaisesCopyRequested_OnlyWithSelection() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        int raised = 0;
        vm.CopyRequested += (_, _) => raised++;

        vm.ReportSelection(new TextPosition(0, 1), new TextPosition(0, 1));
        Assert.False(vm.HasSelection);
        Assert.False(vm.CopyCommand.CanExecute(null));

        vm.ReportSelection(new TextPosition(0, 1), new TextPosition(0, 3));
        Assert.True(vm.HasSelection);
        Assert.True(vm.CopyCommand.CanExecute(null));
        vm.CopyCommand.Execute(null);
        Assert.Equal(1, raised);
    });

    [Fact]
    public void SelectAll_RaisesSelectAllRequested() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        int raised = 0;
        vm.SelectAllRequested += (_, _) => raised++;

        vm.SelectAllCommand.Execute(null);

        Assert.Equal(1, raised);
    });

    [Fact]
    public void Reload_ClearsSelectionCommands() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 2), new TextPosition(0, 6), "a.b(");

        vm.OnDocumentChangedOnUi(new LogLens.Core.Documents.DocumentChangedEventArgs(
            LogLens.Core.Documents.DocumentChangeKind.Reloaded, 0, 0));

        Assert.False(vm.HasSelection);
        Assert.Null(vm.SelectionSearchText);
        Assert.False(vm.CopyCommand.CanExecute(null));
        Assert.False(vm.FindSelectionCommand.CanExecute(null));
    });

    /// <summary>The main window showing <paramref name="log"/> in a tab, with "beta" (row 0, chars 6–10) selected in
    /// the text view and reported to the tab.</summary>
    private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab, Window Window, LogTextView View)> ShowWithSelectionAsync(
        TempLog log)
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main, Width = 800, Height = 600 };
        window.Show();
        var tab = await main.OpenFileAsync(log.Path);
        Assert.NotNull(tab);
        await tab.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        LogTextView? view = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (view is null || view.LastFrame.TextRows == 0)
        {
            HeadlessApp.Capture(window);
            view = window.GetVisualDescendants().OfType<LogTextView>().SingleOrDefault();
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for the first frame");
            await Task.Delay(5);
        }
        view.Selection.Select(new TextPosition(0, 6), new TextPosition(0, 10));
        Dispatcher.UIThread.RunJobs();
        return (main, tab, window, view);
    }

    private static async Task CloseAsync(MainWindowViewModel main, Window window)
    {
        window.Close();
        await main.CloseAllAsync();
    }

    private static List<MenuItem> Items(ItemsControl menu) => menu.Items.OfType<MenuItem>().ToList();

    [Fact]
    public void SelectionChange_ReportsSearchTextToViewModel() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("alpha beta\ngamma\n");
        var (main, tab, window, _) = await ShowWithSelectionAsync(log);
        try
        {
            Assert.Equal("beta", tab.SelectionSearchText);
            Assert.Equal("Find \"beta\"", tab.FindSelectionLabel);
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void ContextMenu_HasItemsInOrder() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("alpha beta\ngamma\n");
        var (main, _, window, view) = await ShowWithSelectionAsync(log);
        try
        {
            var menu = view.ContextMenu;
            Assert.NotNull(menu);
            menu.Open(view);
            Dispatcher.UIThread.RunJobs();
            var items = Items(menu);
            Assert.Equal(["_Copy", "Select _All", "Find \"beta\"", "Find All \"beta\"", "_Export Selection…", "_Format Line",
                "Toggle _Bookmark"], items.Select(i => i.Header as string));
            Assert.Same(main.ExportCommand, items[4].Command);
            Assert.Same(main.FormatLineCommand, items[5].Command);
            Assert.True(items[5].IsVisible);   // the formatted-view feature is on by default
            Assert.DoesNotContain(items, i => i.Header is string h && (h.Contains("Cut") || h.Contains("Paste") || h.Contains("Delete")));
            menu.Close();
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void ContextMenuCopy_PutsSelectionOnClipboard() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("alpha beta\ngamma\n");
        var (main, _, window, view) = await ShowWithSelectionAsync(log);
        try
        {
            var menu = view.ContextMenu!;
            menu.Open(view);
            Dispatcher.UIThread.RunJobs();
            var copy = Items(menu)[0];
            Assert.True(copy.Command!.CanExecute(copy.CommandParameter));
            copy.Command.Execute(copy.CommandParameter);
            menu.Close();
            var clipboard = TopLevel.GetTopLevel(view)!.Clipboard!;
            string? text = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (text != "beta" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
                text = await clipboard.TryGetTextAsync();
            }
            Assert.Equal("beta", text);
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void EditMenu_Exists_WithCopyAndSelectAll() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("alpha beta\ngamma\n");
        var (main, tab, window, _) = await ShowWithSelectionAsync(log);
        try
        {
            var bar = window.GetVisualDescendants().OfType<Menu>().First();
            var top = Items(bar);
            Assert.Equal(["_File", "_Edit", "_View", "_Go", "_Search", "_Help"], top.Select(i => i.Header as string));
            var edit = Items(top[1]);
            Assert.Equal(["_Copy", "Select _All", "Find \"beta\"", "Find All \"beta\""], edit.Select(i => i.Header as string));
            Assert.Same(tab.CopyCommand, edit[0].Command);
            Assert.Same(tab.SelectAllCommand, edit[1].Command);
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void FindNextToFarMatch_ReportsSearchTextOnceTheRowArrives() => HeadlessApp.RunAsync(async () =>
    {
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < 20_000; i++) text.Append(i == 15_000 ? "needle here\n" : $"line {i}\n");
        using var log = new TempLog(text.ToString());
        var (main, tab, window, view) = await ShowWithSelectionAsync(log);
        try
        {
            tab.Search.Pattern = "needle";
            await tab.Search.FindNextAsync();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (tab.SelectionSearchText is null && DateTime.UtcNow < deadline)
            {
                HeadlessApp.Capture(window);
                await Task.Delay(10);
            }
            Assert.Equal((new TextPosition(15_000, 0), new TextPosition(15_000, 6)), view.Selection.Ordered);
            Assert.Equal("needle", tab.SelectionSearchText);
            Assert.True(tab.FindSelectionCommand.CanExecute(null));
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void GridContextMenu_HasItems_CopyAndCopyWithHeader() => HeadlessApp.RunAsync(async () =>
    {
        var dir = Directory.CreateTempSubdirectory("loglens-grid-menu-");
        string path = Path.Combine(dir.FullName, "people.csv");
        File.WriteAllText(path, "name,age\nAnna,34\nLuca,29\n");
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main, Width = 800, Height = 600 };
        window.Show();
        try
        {
            var tab = await main.OpenFileAsync(path);
            Assert.NotNull(tab);
            await tab.FormatReady;
            await tab.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
            await main.ToggleFormattedViewCommand.ExecuteAsync(null);
            Assert.True(tab.IsGridView);
            await tab.Grid!.Index.WaitForCompleteAsync(TestContext.Current.CancellationToken);
            Assert.True(tab.Grid.Dialect.HasHeader);
            await Poll.UntilAsync(() => tab.Grid.HeaderNames is not null, "the header names");
            LogLens.Gui.Grid.CsvGridView? grid = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (grid is null || grid.LastFrame.TextRows < 2)
            {
                HeadlessApp.Capture(window);
                grid = window.GetVisualDescendants().OfType<LogLens.Gui.Grid.CsvGridView>().SingleOrDefault(g => g.IsEffectivelyVisible);
                if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for the grid");
                await Task.Delay(5);
            }
            grid.Select(new(0, 0), new(1, 1), reveal: false);
            Dispatcher.UIThread.RunJobs();

            var menu = grid.ContextMenu;
            Assert.NotNull(menu);
            menu.Open(grid);
            Dispatcher.UIThread.RunJobs();
            var items = Items(menu);
            Assert.Equal(["_Copy", "Copy with _Header", "Select _All", "Sort _Ascending", "Sort _Descending", "C_lear Sort",
                "_Export Selection…"], items.Select(i => i.Header as string));
            Assert.Same(tab.CopyCommand, items[0].Command);
            Assert.Same(tab.SelectAllCommand, items[2].Command);
            Assert.Same(main.ExportCommand, items[6].Command);
            Assert.True(items[0].Command!.CanExecute(null));

            var clipboard = TopLevel.GetTopLevel(grid)!.Clipboard!;
            async Task<string?> ClipboardBecomes(string expected)
            {
                string? text = null;
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (text != expected && DateTime.UtcNow < until)
                {
                    await Task.Delay(10);
                    text = await clipboard.TryGetTextAsync();
                }
                return text;
            }
            items[0].Command!.Execute(null);
            Assert.Equal("Anna\t34\r\nLuca\t29", await ClipboardBecomes("Anna\t34\r\nLuca\t29"));
            items[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("name\tage\r\nAnna\t34\r\nLuca\t29",
                await ClipboardBecomes("name\tage\r\nAnna\t34\r\nLuca\t29"));
            menu.Close();
        }
        finally
        {
            await CloseAsync(main, window);
            dir.Delete(recursive: true);
        }
    });
}

