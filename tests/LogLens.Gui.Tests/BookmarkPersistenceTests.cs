using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests;

/// <summary>The bookmarks of the plain view are kept in the settings for the next start: given back to the same file
/// (or the file grown at the end), dropped for another file, removed with the last bookmark.</summary>
public sealed class BookmarkPersistenceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-bm-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SettingsDir => Path.Combine(_dir, "settings");

    private string NewLog(int lines = 20, string word = "line")
    {
        string path = Path.Combine(_dir, "app.log");
        File.WriteAllLines(path, Enumerable.Range(0, lines).Select(i => $"{word} {i}"));
        return path;
    }

    /// <summary>A start of LogLens Studio: settings read from the store, <paramref name="path"/> opened and indexed.</summary>
    private async Task<(MainWindowViewModel Main, DocumentViewModel Tab)> StartAsync(string path)
    {
        var store = new SettingsStore(SettingsDir);
        var main = new MainWindowViewModel { Settings = store.Load().Settings, Store = store };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.Document.WaitForIndexAsync(Ct);
        await main.BookmarksSettled;
        return (main, tab);
    }

    private static void Toggle(DocumentViewModel tab, long row)
    {
        tab.ReportSelection(new TextPosition(row, 0), new TextPosition(row, 0));
        tab.ToggleBookmark();
    }

    private static async Task StopAsync(MainWindowViewModel main)
    {
        await main.BookmarksSettled;
        await main.SettingsSaved;
        await main.CloseAllAsync();
    }

    [Fact]
    public void Bookmarks_AreGivenBack_AtTheNextStart() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewLog();
        var (main, tab) = await StartAsync(path);
        Assert.Empty(tab.Bookmarks);
        Toggle(tab, 3);
        Toggle(tab, 12);
        await StopAsync(main);

        (main, tab) = await StartAsync(path);
        Assert.Equal([3L, 12L], tab.Bookmarks.Order());
        tab.NextBookmark();
        Assert.Equal(3, tab.SelectionCaret.Row);
        await StopAsync(main);
    });

    [Fact]
    public void Bookmarks_AreGivenBack_ToTheFileGrownAtTheEnd() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewLog();
        var (main, tab) = await StartAsync(path);
        Toggle(tab, 5);
        await StopAsync(main);
        File.AppendAllLines(path, ["appended 1", "appended 2"]);

        (main, tab) = await StartAsync(path);
        Assert.Equal([5L], tab.Bookmarks);
        await StopAsync(main);
    });

    [Fact]
    public void Bookmarks_OfAnotherFile_AreDropped() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewLog();
        var (main, tab) = await StartAsync(path);
        Toggle(tab, 5);
        await StopAsync(main);
        NewLog(30, "other");   // replaced: another start of the file

        (main, tab) = await StartAsync(path);
        Assert.Empty(tab.Bookmarks);
        await StopAsync(main);
        Assert.Empty(new SettingsStore(SettingsDir).Load().Settings.Bookmarks);
    });

    [Fact]
    public void Bookmarks_OfAShrunkFile_AreDropped() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewLog(20);
        var (main, tab) = await StartAsync(path);
        Toggle(tab, 5);
        await StopAsync(main);
        NewLog(10);   // the same start, but shorter: not the file grown at the end

        (main, tab) = await StartAsync(path);
        Assert.Empty(tab.Bookmarks);
        await StopAsync(main);
    });

    [Fact]
    public void RemovingTheLastBookmark_RemovesTheEntry() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewLog();
        var (main, tab) = await StartAsync(path);
        Toggle(tab, 5);
        await main.BookmarksSettled;
        Assert.Single(main.Settings.Bookmarks);
        Toggle(tab, 5);
        await StopAsync(main);
        Assert.Empty(new SettingsStore(SettingsDir).Load().Settings.Bookmarks);
    });

    [Fact]
    public void Bookmarks_OfAFileNoLongerRecent_AreNotKept() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewLog();
        var (main, tab) = await StartAsync(path);
        Toggle(tab, 5);
        await main.BookmarksSettled;
        await StopAsync(main);
        File.Delete(path);   // gone: opening it removes it from the recent files

        var store = new SettingsStore(SettingsDir);
        main = new MainWindowViewModel { Settings = store.Load().Settings, Store = store };
        Assert.Null(await main.OpenFileAsync(path, ct: Ct));
        await StopAsync(main);
        Assert.Empty(new SettingsStore(SettingsDir).Load().Settings.Bookmarks);
    });

    [Fact]
    public void Load_InvalidBookmarkEntries_AreDroppedWithWarning()
    {
        string path = NewLog();
        var good = SavedBookmarks.Capture(path, [1, 2])!;
        var store = new SettingsStore(SettingsDir);
        store.Save(new AppSettings
        {
            RecentFiles = [path, "/x/b.log"],
            Bookmarks = new Dictionary<string, SavedBookmarks>
            {
                [path] = good,
                ["/x/b.log"] = good with { Head = "short" },
            },
        });
        var (s, warning) = store.Load();
        Assert.Contains("bookmarks", warning);
        Assert.Equal([path], s.Bookmarks.Keys);
        Assert.Equal([1L, 2L], s.Bookmarks[path].Lines);
    }
}
