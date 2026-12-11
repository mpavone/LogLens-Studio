using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests;

/// <summary>Search › Find in Files and the Find in Files tab of the sidebar.</summary>
public sealed class FindInFilesViewModelTests
{
    /// <summary>a.log, sub/b.log, c.txt and x.bin (binary) with "error" lines.</summary>
    private sealed class Tree : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "loglens-tests", "fif-" + Guid.NewGuid().ToString("N"));

        public Tree()
        {
            Write("a.log", "x\nerror 1\n");
            Write("sub/b.log", "error 2\nerror 3\n");
            Write("c.txt", "error 4\n");
            Write("indented.cfg", "    error 5\n");
            Directory.CreateDirectory(Path);
            File.WriteAllBytes(Full("x.bin"), [(byte)'e', 0, (byte)'x']);
        }

        public string Full(string relative) => System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

        public void Write(string relative, string text)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Full(relative))!);
            File.WriteAllText(Full(relative), text);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private static MainWindowViewModel NewMain(string? folder = null) => new() { Dialogs = new FakeDialogs { FolderToOpen = folder } };

    private static FindInFilesViewModel Form(MainWindowViewModel main, string folder, string patterns, string text,
        bool subfolders = true, bool regex = false)
    {
        var f = main.FindInFiles;
        f.Folder = folder;
        f.Patterns = patterns;
        f.IncludeSubfolders = subfolders;
        f.Pattern = text;
        f.Regex = regex;
        return f;
    }

    [Fact]
    public void Search_GroupsMatchingLinesByFile_InPathOrder() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*.log", "error");

        await f.SearchCommand.ExecuteAsync(null);

        Assert.Equal(["a.log (1)", "2: error 1", "sub/b.log (2)", "1: error 2", "2: error 3"], f.Items.Select(i => i.Text));
        Assert.Equal([true, false, true, false, false], f.Items.Select(i => i.IsFile));
        Assert.Equal("3 matching lines in 2 files (2 files searched, 0 skipped)", f.Status);
        Assert.False(f.IsSearching);
        Assert.Null(f.Error);
    });

    [Fact]
    public void Search_WithoutSubfolders_OnlyTheTopFolder() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*.log", "error", subfolders: false);

        await f.SearchCommand.ExecuteAsync(null);

        Assert.Equal(["a.log (1)", "2: error 1"], f.Items.Select(i => i.Text));
    });

    [Fact]
    public void Search_RegularExpression() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*.log;*.txt", "error [34]", regex: true);

        await f.SearchCommand.ExecuteAsync(null);

        Assert.Equal(["c.txt (1)", "1: error 4", "sub/b.log (1)", "2: error 3"], f.Items.Select(i => i.Text));
    });

    [Fact]
    public void Search_PreviewDropsIndentation_SelectionKeepsTheMatchColumns() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*.cfg", "error");

        await f.SearchCommand.ExecuteAsync(null);

        var line = f.Items[1];
        Assert.Equal("1: error 5", line.Text);
        Assert.Equal((4, 5), (line.MatchStart, line.MatchLength));
    });

    [Fact]
    public void Search_BinaryFile_ListedAsSkipped() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*.bin;a.log", "e");

        await f.SearchCommand.ExecuteAsync(null);

        Assert.Equal(["a.log (1)", "2: error 1", "x.bin — skipped: binary file"], f.Items.Select(i => i.Text));
        Assert.Equal("1 matching line in 1 file (2 files searched, 1 skipped)", f.Status);
    });

    [Fact]
    public void Search_InvalidRegex_ShowsTheError_SearchesNothing() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*", "(", regex: true);

        await f.SearchCommand.ExecuteAsync(null);

        Assert.NotNull(f.Error);
        Assert.Empty(f.Items);
        Assert.False(f.IsSearching);
    });

    [Theory]
    [InlineData("", "error", FindInFilesViewModel.NoFolderMessage)]
    [InlineData("/no/such/folder/anywhere", "error", null)]
    [InlineData(".", "", FindInFilesViewModel.NoTextMessage)]
    public void Search_MissingInput_ShowsAnError(string folder, string text, string? expected) => HeadlessApp.RunAsync(async () =>
    {
        var f = Form(NewMain(), folder, "*", text);

        await f.SearchCommand.ExecuteAsync(null);

        Assert.NotNull(f.Error);
        if (expected is not null) Assert.Equal(expected, f.Error);
        Assert.Empty(f.Items);
    });

    [Fact]
    public void ActivateLine_OpensTheFile_AndSelectsTheMatch() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = NewMain();
        var f = Form(main, tree.Path, "*.log", "error 3");
        await f.SearchCommand.ExecuteAsync(null);
        try
        {
            await f.ActivateCommand.ExecuteAsync(f.Items.Single(i => i.Text == "2: error 3"));

            var tab = Assert.Single(main.Tabs);
            Assert.Equal(tree.Full("sub/b.log"), tab.Path);
            Assert.Equal((new TextPosition(1, 0), new TextPosition(1, 7)), (tab.SelectionAnchor, tab.SelectionCaret));
        }
        finally { await main.CloseAllAsync(); }
    });

    [Fact]
    public void ActivateFile_OpensIt() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = NewMain();
        var f = Form(main, tree.Path, "*.log", "error");
        await f.SearchCommand.ExecuteAsync(null);
        try
        {
            await f.ActivateCommand.ExecuteAsync(f.Items[0]);
            Assert.Equal(tree.Full("a.log"), Assert.Single(main.Tabs).Path);
        }
        finally { await main.CloseAllAsync(); }
    });

    [Fact]
    public void Stop_CancelsTheSearch() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*", "error");

        var run = f.SearchCommand.ExecuteAsync(null);
        f.StopCommand.Execute(null);
        await run;

        Assert.False(f.IsSearching);
        Assert.StartsWith(FindInFilesViewModel.StoppedPrefix, f.Status);
    });

    [Fact]
    public void FindInFilesCommand_ShowsTheTab_WithTheOpenFolderAsDefault() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = NewMain(tree.Path);
        await main.OpenFolderCommand.ExecuteAsync(null);

        main.ShowFindInFilesCommand.Execute(null);

        Assert.True(main.IsSidebarOpen);
        Assert.Equal(SidebarPage.FindInFiles, main.SidebarPage);
        Assert.Equal(tree.Path, main.FindInFiles.Folder);
    });

    [Fact]
    public void Browse_SetsTheFolder() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = NewMain(tree.Path);

        await main.FindInFiles.BrowseCommand.ExecuteAsync(null);

        Assert.Equal(tree.Path, main.FindInFiles.Folder);
    });
    [Fact]
    public void Search_InvalidRegex_IsReportedBeforeTheFolderIsListed() => HeadlessApp.RunAsync(async () =>
    {
        var f = Form(NewMain(), "/no/such/folder/anywhere", "*", "(", regex: true);
        var expected = Assert.Throws<LogLens.Core.Search.InvalidSearchPatternException>(() =>
            LogLens.Core.Search.FolderSearch.Validate(new LogLens.Core.Search.SearchQuery("(", LogLens.Core.Search.SearchMode.Regex)));

        await f.SearchCommand.ExecuteAsync(null);

        Assert.Equal(expected.Message, f.Error);
    });

    [Fact]
    public void Stop_ShowsTheStoppedSummaryAtOnce() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*", "error");

        var run = f.SearchCommand.ExecuteAsync(null);
        f.StopCommand.Execute(null);

        Assert.False(f.IsSearching);
        Assert.StartsWith(FindInFilesViewModel.StoppedPrefix, f.Status);
        await run;
        Assert.StartsWith(FindInFilesViewModel.StoppedPrefix, f.Status);
    });

    [Fact]
    public void Stop_ThenSearchWithoutText_LeavesNoStaleSummary() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var f = Form(NewMain(), tree.Path, "*", "error");

        var run = f.SearchCommand.ExecuteAsync(null);
        f.StopCommand.Execute(null);
        f.Pattern = "";
        await f.SearchCommand.ExecuteAsync(null);
        await run;

        Assert.Equal(FindInFilesViewModel.NoTextMessage, f.Error);
        Assert.Null(f.Status);
        Assert.False(f.IsSearching);
    });

    [Fact]
    public void Search_ManyMatchesInOneFile_OneFileRowWithTheTotal() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        tree.Write("big.log", string.Concat(Enumerable.Range(0, 2500).Select(i => $"error {i}\n")));
        var f = Form(NewMain(), tree.Path, "big.log", "error");

        await f.SearchCommand.ExecuteAsync(null);

        var file = Assert.Single(f.Items, i => i.IsFile);
        Assert.Equal("big.log (2,500)", file.Text);
        Assert.Equal(2501, f.Items.Count);
        Assert.Equal("2500: error 2499", f.Items[^1].Text);
        Assert.Equal("2,500 matching lines in 1 file (1 files searched, 0 skipped)", f.Status);
    });

    [Fact]
    public void CloseAll_StopsTheSearch() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = NewMain();
        var f = Form(main, tree.Path, "*", "error");

        var run = f.SearchCommand.ExecuteAsync(null);
        await main.CloseAllAsync();

        Assert.False(f.IsSearching);
        await run;
        Assert.StartsWith(FindInFilesViewModel.StoppedPrefix, f.Status);
    });
}
