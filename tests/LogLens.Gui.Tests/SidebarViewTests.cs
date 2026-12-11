using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>The sidebar in the real main window: menus, the Folder panel's clicks, the Find in Files panel.</summary>
public sealed class SidebarViewTests
{
    private sealed class Tree : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "loglens-tests", "side-" + Guid.NewGuid().ToString("N"));

        public Tree()
        {
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "logs"));
            File.WriteAllText(System.IO.Path.Combine(Path, "app.log"), "start\nerror here\n");
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private static (MainWindowViewModel Main, MainWindow Window) Show(string? folder)
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main, Width = 1000, Height = 700 };
        window.Show();
        main.Dialogs = new FakeDialogs { FolderToOpen = folder };   // after Show: the window sets its own dialogs
        return (main, window);
    }

    private static async Task CloseAsync(MainWindowViewModel main, Window window)
    {
        window.Close();
        await main.CloseAllAsync();
    }

    private static List<MenuItem> Items(ItemsControl menu) => menu.Items.OfType<MenuItem>().ToList();

    private static void Click(Window window, Control target, int clicks = 1)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        for (int i = 0; i < clicks; i++)
        {
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<T> WaitForAsync<T>(Window window, Func<T?> get, string what) where T : class
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            HeadlessApp.Capture(window);
            if (get() is { } value) return value;
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(5);
        }
    }

    [Fact]
    public void Menus_HaveOpenFolderAndFindInFiles() => HeadlessApp.RunAsync(async () =>
    {
        var (main, window) = Show(null);
        try
        {
            var top = Items(window.GetVisualDescendants().OfType<Menu>().First());
            Assert.Contains(Items(top[0]), i => i.Header as string == "Open _Folder…" && i.Command == main.OpenFolderCommand);
            Assert.Contains(Items(top[4]), i => i.Header as string == "Find in _Files…" && i.Command == main.ShowFindInFilesCommand);
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void Sidebar_HiddenUntilAFolderIsOpened_ThenShowsItsEntries() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var (main, window) = Show(tree.Path);
        try
        {
            var sidebar = window.FindControl<Control>("Sidebar")!;
            HeadlessApp.Capture(window);
            Assert.False(sidebar.IsVisible);

            await main.OpenFolderCommand.ExecuteAsync(null);
            var panel = await WaitForAsync(window,
                () => window.GetVisualDescendants().OfType<FolderPanel>().FirstOrDefault(p => p.IsEffectivelyVisible), "folder panel");
            Assert.True(sidebar.IsVisible);
            var items = await WaitForAsync(window, () =>
            {
                var list = panel.GetVisualDescendants().OfType<ListBoxItem>().ToList();
                return list.Count == 3 ? list : null;
            }, "three entries");
            Assert.Equal(["..", "logs/", "app.log"], items.Select(i => ((FolderEntry)i.DataContext!).DisplayName));

            main.CloseSidebarCommand.Execute(null);
            HeadlessApp.Capture(window);
            Assert.False(sidebar.IsVisible);
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void FolderPanel_ClickOnAFile_OpensIt_DoubleClickOnAFolder_ShowsIt() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var (main, window) = Show(tree.Path);
        try
        {
            await main.OpenFolderCommand.ExecuteAsync(null);
            ListBoxItem Item(string name) => window.GetVisualDescendants().OfType<FolderPanel>().Single()
                .GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(i => ((FolderEntry)i.DataContext!).Name == name)!;
            await WaitForAsync(window, () => Item("app.log"), "app.log row");

            Click(window, Item("app.log"));
            await WaitForAsync(window, () => main.Tabs.FirstOrDefault(), "the tab");
            Assert.Equal(Path.Combine(tree.Path, "app.log"), main.SelectedTab!.Path);

            Click(window, Item("logs"), clicks: 2);
            await WaitForAsync(window, () => main.Folder.Path == Path.Combine(tree.Path, "logs") ? main.Folder.Path : null, "logs folder");
        }
        finally { await CloseAsync(main, window); }
    });

    [Fact]
    public void FindInFilesPanel_ShowsResults_ClickOpensTheMatch() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var (main, window) = Show(tree.Path);
        try
        {
            main.ShowFindInFilesCommand.Execute(null);
            var panel = await WaitForAsync(window,
                () => window.GetVisualDescendants().OfType<FindInFilesPanel>().FirstOrDefault(p => p.IsEffectivelyVisible), "panel");
            main.FindInFiles.Folder = tree.Path;
            main.FindInFiles.Pattern = "error";
            await main.FindInFiles.SearchCommand.ExecuteAsync(null);

            var line = await WaitForAsync(window, () => panel.GetVisualDescendants().OfType<ListBoxItem>()
                .FirstOrDefault(i => ((FindInFilesItem)i.DataContext!).Text == "2: error here"), "result row");
            Click(window, line);
            var tab = await WaitForAsync(window, () => main.Tabs.FirstOrDefault(), "the tab");
            await WaitForAsync(window, () => tab.SelectionCaret.Row == 1 ? tab : null, "the match selected");
            Assert.Equal(5, tab.SelectionCaret.CharIndex);
        }
        finally { await CloseAsync(main, window); }
    });
}
