using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests;

/// <summary>File › Open Folder and the Folder tab of the sidebar.</summary>
public sealed class FolderViewModelTests
{
    /// <summary>A folder with: logs/ (x.log), b.log (2048 bytes), A.log, .hidden.</summary>
    private sealed class Tree : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "loglens-tests", "fold-" + Guid.NewGuid().ToString("N"));

        public Tree()
        {
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "logs"));
            File.WriteAllText(System.IO.Path.Combine(Path, "logs", "x.log"), "x\n");
            File.WriteAllBytes(System.IO.Path.Combine(Path, "b.log"), new byte[2048]);
            File.WriteAllText(System.IO.Path.Combine(Path, "A.log"), "alpha\n");
            File.WriteAllText(System.IO.Path.Combine(Path, ".hidden"), "h\n");
            // A leading dot hides a file on Unix; on Windows hidden is a file attribute.
            if (OperatingSystem.IsWindows()) File.SetAttributes(System.IO.Path.Combine(Path, ".hidden"), FileAttributes.Hidden);
        }

        public string File_(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<MainWindowViewModel> OpenFolderAsync(string? folder)
    {
        var main = new MainWindowViewModel { Dialogs = new FakeDialogs { FolderToOpen = folder } };
        await main.OpenFolderCommand.ExecuteAsync(null);
        return main;
    }

    [Fact]
    public void OpenFolder_ShowsSidebar_ListsParentThenFoldersThenFiles() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = await OpenFolderAsync(tree.Path);

        Assert.True(main.IsSidebarOpen);
        Assert.Equal(SidebarPage.Folder, main.SidebarPage);
        Assert.Equal(tree.Path, main.Folder.Path);
        Assert.Null(main.Folder.Error);
        Assert.Equal(["..", "logs/", "A.log", "b.log"], main.Folder.Entries.Select(e => e.DisplayName));
        var b = main.Folder.Entries.Single(e => e.Name == "b.log");
        Assert.Equal("2.0 KB", b.SizeText);
        Assert.False(b.IsDirectory);
        Assert.True(main.Folder.Entries[0].IsParent);
    });

    [Fact]
    public void OpenFolder_Cancelled_ChangesNothing() => HeadlessApp.RunAsync(async () =>
    {
        var main = await OpenFolderAsync(null);

        Assert.False(main.IsSidebarOpen);
        Assert.Null(main.Folder.Path);
    });

    [Fact]
    public void ClickOnFile_OpensItInATab_ClickOnFolderDoesNot() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = await OpenFolderAsync(tree.Path);
        try
        {
            await main.Folder.OpenEntryCommand.ExecuteAsync(main.Folder.Entries.Single(e => e.Name == "logs"));
            Assert.Empty(main.Tabs);
            Assert.Equal(tree.Path, main.Folder.Path);

            await main.Folder.OpenEntryCommand.ExecuteAsync(main.Folder.Entries.Single(e => e.Name == "A.log"));
            Assert.Equal(tree.File_("A.log"), Assert.Single(main.Tabs).Path);
            Assert.Same(main.Tabs[0], main.SelectedTab);
        }
        finally { await main.CloseAllAsync(); }
    });

    [Fact]
    public void EnterFolder_ShowsIt_ParentGoesBack() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = await OpenFolderAsync(tree.Path);

        await main.Folder.EnterEntryCommand.ExecuteAsync(main.Folder.Entries.Single(e => e.Name == "logs"));
        Assert.Equal(tree.File_("logs"), main.Folder.Path);
        Assert.Equal(["..", "x.log"], main.Folder.Entries.Select(e => e.DisplayName));

        await main.Folder.EnterEntryCommand.ExecuteAsync(main.Folder.Entries[0]);
        Assert.Equal(tree.Path, main.Folder.Path);
    });

    [Fact]
    public void EnterOnFile_OpensIt() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = await OpenFolderAsync(tree.Path);
        try
        {
            await main.Folder.EnterEntryCommand.ExecuteAsync(main.Folder.Entries.Single(e => e.Name == "b.log"));
            Assert.Single(main.Tabs);
        }
        finally { await main.CloseAllAsync(); }
    });

    [Fact]
    public void Refresh_ShowsNewFiles_AndAnErrorWhenTheFolderIsGone() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = await OpenFolderAsync(tree.Path);

        File.WriteAllText(tree.File_("c.log"), "c\n");
        await main.Folder.RefreshCommand.ExecuteAsync(null);
        Assert.Contains(main.Folder.Entries, e => e.Name == "c.log");

        Directory.Delete(tree.Path, recursive: true);
        await main.Folder.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(main.Folder.Error);
        Assert.Empty(main.Folder.Entries);
    });

    [Fact]
    public void CloseSidebar_HidesIt() => HeadlessApp.RunAsync(async () =>
    {
        using var tree = new Tree();
        var main = await OpenFolderAsync(tree.Path);

        main.CloseSidebarCommand.Execute(null);

        Assert.False(main.IsSidebarOpen);
    });

    [Fact]
    public void OpenFolder_Unreadable_ShowsAnError() => HeadlessApp.RunAsync(async () =>
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var tree = new Tree();
        string locked = tree.File_("logs");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var main = await OpenFolderAsync(locked);

            Assert.NotNull(main.Folder.Error);
            Assert.Empty(main.Folder.Entries);
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    });
}
