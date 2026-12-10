using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using MLogPad.Core.IO;
using MLogPad.Gui.Settings;
using MLogPad.Gui.Tests.TestSupport;
using MLogPad.Gui.ViewModels;
using MLogPad.Gui.Views;

namespace MLogPad.Gui.Tests;

public sealed class OpenFileTests
{
    private static MainWindowViewModel NewMain(List<string> messages) =>
        new() { Prompt = new RecordingPrompt(messages) };

    private sealed class RecordingPrompt(List<string> messages) : IUserPrompt
    {
        public Task ShowMessageAsync(string title, string message)
        {
            messages.Add(message);
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
    }

    [Fact]
    public void MissingFile_ShowsErrorMessage_NoTabAdded() => HeadlessApp.RunAsync(async () =>
    {
        var messages = new List<string>();
        var main = NewMain(messages);
        string path = Path.Combine(Path.GetTempPath(), "mlogpad-missing-" + Guid.NewGuid().ToString("N") + ".log");

        var tab = await main.OpenFileAsync(path);

        Assert.Null(tab);
        Assert.Empty(main.Tabs);
        Assert.Equal([$"{path}: No such file or directory"], messages);
    });

    [Fact]
    public void Directory_ShowsIsADirectory() => HeadlessApp.RunAsync(async () =>
    {
        var messages = new List<string>();
        var main = NewMain(messages);
        string dir = Directory.CreateTempSubdirectory("mlogpad-dir-").FullName;
        try
        {
            await main.OpenFileAsync(dir);
            Assert.Empty(main.Tabs);
            Assert.Equal([$"{dir}: Is a directory"], messages);
        }
        finally
        {
            Directory.Delete(dir);
        }
    });

    [Fact]
    public void ErrorMessages_MatchTheCli()
    {
        Assert.Equal("No such file or directory", OpenErrorMessage.Describe(new FileNotFoundException("x")));
        Assert.Equal("No such file or directory", OpenErrorMessage.Describe(new DirectoryNotFoundException("x")));
        Assert.Equal("Is a directory", OpenErrorMessage.Describe(new PathIsDirectoryException("/d")));
        Assert.Equal("Permission denied", OpenErrorMessage.Describe(new UnauthorizedAccessException("x")));
        Assert.Equal("File is locked by another process (exclusive)",
            OpenErrorMessage.Describe(new FileLockException("/f", LockMode.Exclusive, new IOException("busy"))));
        Assert.Equal("boom", OpenErrorMessage.Describe(new IOException("boom")));
    }

    [Fact]
    public void OpenFiles_AddsTabsInOrder_SelectsLast_UsesDefaultLockMode() => HeadlessApp.RunAsync(async () =>
    {
        using var one = new TempLog("1\n");
        using var two = new TempLog("2\n");
        var main = new MainWindowViewModel { Settings = new AppSettings { DefaultLockMode = "detached" } };

        await main.OpenFilesAsync([one.Path, two.Path]);

        Assert.Equal([Path.GetFileName(one.Path), Path.GetFileName(two.Path)], main.Tabs.Select(t => t.Title).ToArray());
        Assert.Same(main.Tabs[1], main.SelectedTab);
        Assert.All(main.Tabs, t => Assert.Equal(LockMode.Detached, t.Document.LockMode));
        foreach (var t in main.Tabs.ToList()) await main.CloseTabCommand.ExecuteAsync(t);
    });

    [Fact]
    public void CloseTab_RemovesAndDisposes_FileCanBeOpenedExclusively() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("a\nb\n");
        var main = new MainWindowViewModel();
        var tab = await main.OpenFileAsync(log.Path, LockMode.Exclusive);
        Assert.NotNull(tab);

        await main.CloseTabCommand.ExecuteAsync(tab);

        Assert.Empty(main.Tabs);
        Assert.Null(main.SelectedTab);
        Assert.True(tab!.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => tab.Document.ChangeLockMode(LockMode.None));
        // The handle is gone: an exclusive open succeeds (Windows: sharing; Unix: flock).
        using (new FileStream(log.Path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
    });

    [Fact]
    public void CloseTab_SelectsNeighbour() => HeadlessApp.RunAsync(async () =>
    {
        using var a = new TempLog("a\n");
        using var b = new TempLog("b\n");
        using var c = new TempLog("c\n");
        var main = new MainWindowViewModel();
        await main.OpenFilesAsync([a.Path, b.Path, c.Path]);
        main.SelectedTab = main.Tabs[1];

        await main.CloseTabCommand.ExecuteAsync(main.Tabs[1]);

        Assert.Equal(2, main.Tabs.Count);
        Assert.Same(main.Tabs[1], main.SelectedTab);
        foreach (var t in main.Tabs.ToList()) await main.CloseTabCommand.ExecuteAsync(t);
    });

    [Fact]
    public void CtrlW_ClosesSelectedTab() => HeadlessApp.RunAsync(async () =>
    {
        using var a = new TempLog("a\n");
        using var b = new TempLog("b\n");
        var main = new MainWindowViewModel();
        await main.OpenFilesAsync([a.Path, b.Path]);
        var closing = main.Tabs[1];
        var window = new MainWindow { DataContext = main };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, "w");
        await Poll.UntilAsync(() => closing.IsDisposed, "tab disposed");

        var remaining = Assert.Single(main.Tabs);
        Assert.Same(remaining, main.SelectedTab);
        window.Close();
        await Poll.UntilAsync(() => remaining.IsDisposed, "remaining tab disposed on window close");
        Assert.Empty(main.Tabs);
    });

    [Fact]
    public void MainWindow_ShowsErrorDialog() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main };
        window.Show();
        string path = Path.Combine(Path.GetTempPath(), "mlogpad-missing-" + Guid.NewGuid().ToString("N") + ".log");

        var open = main.OpenFileAsync(path);
        await Poll.UntilAsync(() => window.OwnedWindows.OfType<MessageDialog>().Any(), "dialog shown");
        var dialog = window.OwnedWindows.OfType<MessageDialog>().Single();
        Assert.Equal($"{path}: No such file or directory", dialog.Message);
        dialog.Close();
        await open;
        Assert.Empty(main.Tabs);
        window.Close();
    });

    [Fact]
    public void UnexpectedOpenError_ShowsGenericError_AndOpensTheNextFile() => HeadlessApp.RunAsync(async () =>
    {
        using var good = new TempLog("ok\n");
        var messages = new List<string>();
        var main = NewMain(messages);
        main.OpenOverride = (path, mode, ct) => path == "bad.log"
            ? throw new InvalidOperationException("kaboom")
            : DocumentViewModel.OpenAsync(path, mode, main.Settings, ct);

        await main.OpenFilesAsync(["bad.log", good.Path]);

        Assert.Equal(["bad.log: Unexpected error: kaboom"], messages);
        var tab = Assert.Single(main.Tabs);
        Assert.Equal(good.Path, tab.Path);
        await main.CloseTabCommand.ExecuteAsync(tab);
    });

    [Fact]
    public void UnexpectedOpenError_FaultedTask_IsReportedToo() => HeadlessApp.RunAsync(async () =>
    {
        var messages = new List<string>();
        var main = NewMain(messages);
        main.OpenOverride = async (_, _, _) => { await Task.Yield(); throw new NullReferenceException("null!"); };

        Assert.Null(await main.OpenFileAsync("x.log"));

        Assert.Equal(["x.log: Unexpected error: null!"], messages);
        Assert.Equal("x.log: Unexpected error: null!", main.StatusMessage);
    });
}
