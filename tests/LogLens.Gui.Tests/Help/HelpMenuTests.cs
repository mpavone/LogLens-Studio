using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Gui.Help;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests.Help;

/// <summary>The Help menu: its items, what they open, the About and shortcuts windows, and the facts they show.</summary>
public sealed class HelpMenuTests
{
    [Theory]
    [InlineData("1.1.0+ef4b2a3c0ffee", "1.1.0")]
    [InlineData("1.2.0", "1.2.0")]
    [InlineData("1.2.0-beta.1+abc", "1.2.0-beta.1")]
    [InlineData(null, "0.0.0")]
    [InlineData("", "0.0.0")]
    public void Version_DropsTheBuildMetadata(string? informational, string expected) =>
        Assert.Equal(expected, AppInfo.VersionOf(informational));

    [Fact]
    public void Urls_PointAtTheProjectAndThisVersionsGuide()
    {
        Assert.Equal("https://github.com/mpavone/LogLens-Studio/blob/v1.1.0/docs/gui.md", AppInfo.GuideUrlOf("1.1.0"));
        Assert.Equal("https://github.com/mpavone/LogLens-Studio/issues", AppInfo.IssuesUrl);
        Assert.Equal("https://github.com/mpavone/LogLens-Studio/issues/new?template=bug_report.yml&version=1.2.0-beta.1",
            AppInfo.BugReportUrlOf("1.2.0-beta.1"));
        Assert.Equal("https://github.com/mpavone/LogLens-Studio/issues/new?template=feature_request.yml",
            AppInfo.FeatureRequestUrl);
        Assert.DoesNotContain("+", AppInfo.GuideUrl, StringComparison.Ordinal);
        Assert.EndsWith("/THIRD-PARTY-NOTICES.txt", AppInfo.OnlineUrlOf(AppInfo.NoticesFile), StringComparison.Ordinal);
    }

    [Fact]
    public void ShippedFiles_AreLookedForNextToTheProgramThenWhereTheInstallerPutsThem()
    {
        string bin = Path.Combine(Path.GetTempPath(), "inst", "bin");
        var places = AppInfo.ShippedFileCandidates("LICENSE", bin, "/xdg", "/home/u").ToList();
        Assert.Equal(
        [
            Path.Combine(bin, "LICENSE"),
            Path.Combine(Path.GetTempPath(), "inst", "share", "doc", "loglens", "LICENSE"),
            Path.Combine("/xdg", "doc", "loglens", "LICENSE"),
            Path.Combine("/home/u", ".local", "share", "doc", "loglens", "LICENSE"),
            Path.Combine("/usr/local/share/doc/loglens", "LICENSE"),
        ], places);
        Assert.DoesNotContain(AppInfo.ShippedFileCandidates("LICENSE", bin, null, ""), p => p.StartsWith("/xdg", StringComparison.Ordinal));
    }

    [Fact]
    public void ShippedFile_FoundNextToTheProgram()
    {
        string dir = Directory.CreateTempSubdirectory("loglens-help-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "LICENSE"), "MIT");
            Assert.Equal(Path.Combine(dir, "LICENSE"),
                AppInfo.ShippedFileCandidates("LICENSE", dir, null, "").FirstOrDefault(File.Exists));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Shortcuts_OnMacOS_UseCmdExceptCtrlInsertAndWordMoves()
    {
        Assert.Equal("Cmd+Shift+B", KeyboardShortcuts.ToMac("Ctrl+Shift+B"));
        Assert.Equal("Cmd+C, Ctrl+Insert", KeyboardShortcuts.ToMac("Ctrl+C, Ctrl+Insert"));
        Assert.Equal("Cmd+K, then 0", KeyboardShortcuts.ToMac("Ctrl+K, then 0"));
        Assert.StartsWith("arrows; Ctrl+Left/Right by word (Alt on macOS)",
            KeyboardShortcuts.ToMac("arrows; Ctrl+Left/Right by word (Alt on macOS); Home/End line start/end"), StringComparison.Ordinal);
        Assert.Same(KeyboardShortcuts.All, KeyboardShortcuts.ForPlatform(macOS: false));
        Assert.DoesNotContain(KeyboardShortcuts.ForPlatform(macOS: true), s => s.Keys.Contains("Ctrl+O", StringComparison.Ordinal));
    }

    /// <summary>The window's list and the guide's table say the same: every shortcut has its row in docs/gui.md.</summary>
    [Fact]
    public void Shortcuts_MatchTheUserGuide()
    {
        string guide = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "gui.md"));
        foreach (var s in KeyboardShortcuts.All)
            Assert.True(guide.Contains($"| {s.Action} | {s.Keys} |", StringComparison.Ordinal),
                $"docs/gui.md has no row \"| {s.Action} | {s.Keys} |\"");
        Assert.Equal(KeyboardShortcuts.All.Count, KeyboardShortcuts.All.Select(s => s.Action).Distinct().Count());
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "LogLens.slnx"))) return dir.FullName;
        throw new InvalidOperationException("LogLens.slnx not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Commands_OpenTheirPagesAndDialogs() => HeadlessApp.RunAsync(async () =>
    {
        var dialogs = new FakeDialogs();
        var main = new MainWindowViewModel { Dialogs = dialogs };

        await main.OpenGuideCommand.ExecuteAsync(null);
        await main.ReportBugCommand.ExecuteAsync(null);
        await main.RequestFeatureCommand.ExecuteAsync(null);
        await main.ViewIssuesCommand.ExecuteAsync(null);
        await main.OpenProjectPageCommand.ExecuteAsync(null);
        await main.ShowShortcutsCommand.ExecuteAsync(null);
        await main.ShowAboutCommand.ExecuteAsync(null);

        Assert.Equal([AppInfo.GuideUrl, AppInfo.BugReportUrl, AppInfo.FeatureRequestUrl, AppInfo.IssuesUrl, AppInfo.RepositoryUrl], dialogs.OpenedUrls);
        Assert.Equal(1, dialogs.ShortcutsCalls);
        Assert.Equal(1, dialogs.AboutCalls);
        Assert.Null(main.StatusMessage);
    });

    [Fact]
    public void Browser_ThatCannotStart_LeavesTheAddressInTheStatusBar() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel { Dialogs = new FakeDialogs { UrlOpens = false } };
        await main.ViewIssuesCommand.ExecuteAsync(null);
        Assert.Equal($"Could not open the browser: {AppInfo.IssuesUrl}", main.StatusMessage);

        main.StatusMessage = null;
        main.Dialogs = new FakeDialogs { Failure = new InvalidOperationException("no launcher") };
        await main.OpenGuideCommand.ExecuteAsync(null);
        Assert.Equal($"Could not open the browser: {AppInfo.GuideUrl}", main.StatusMessage);
    });

    [Fact]
    public void Dialog_ThatFails_IsReported() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel { Dialogs = new FakeDialogs { Failure = new InvalidOperationException("boom") } };
        await main.ShowAboutCommand.ExecuteAsync(null);
        Assert.Equal("Cannot show the About dialog: boom", main.StatusMessage);
    });

    [Fact]
    public void Menu_IsLastAndHasF1() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main, Width = 1000, Height = 700 };
        window.Show();
        var dialogs = new FakeDialogs();
        main.Dialogs = dialogs;   // after Show: the window sets its own dialogs
        try
        {
            var top = window.GetVisualDescendants().OfType<Menu>().First().Items.OfType<MenuItem>().ToList();
            Assert.Equal("_Help", top[^1].Header);
            var items = top[^1].Items.OfType<MenuItem>().ToList();
            Assert.Equal(["_User Guide", "_Keyboard Shortcuts", "_Report a Bug…", "Request a _Feature…", "_View Issues",
                    "LogLens on _GitHub", "_About LogLens Studio"],
                items.Select(i => (string)i.Header!).ToArray());
            Assert.Same(main.OpenGuideCommand, items[0].Command);
            Assert.Same(main.ShowShortcutsCommand, items[1].Command);
            Assert.Same(main.ReportBugCommand, items[2].Command);
            Assert.Same(main.RequestFeatureCommand, items[3].Command);
            Assert.Same(main.ViewIssuesCommand, items[4].Command);
            Assert.Same(main.OpenProjectPageCommand, items[5].Command);
            Assert.Same(main.ShowAboutCommand, items[6].Command);

            window.KeyPress(Avalonia.Input.Key.F1, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.F1, null);
            Dispatcher.UIThread.RunJobs();
            await Poll.UntilAsync(() => dialogs.OpenedUrls.Count == 1, "F1 opens the guide");
            Assert.Equal(AppInfo.GuideUrl, dialogs.OpenedUrls[0]);
        }
        finally
        {
            window.Close();
            await main.CloseAllAsync();
        }
    });

    /// <summary>The shortcuts stay open beside the main window while working with it, once, and close with it.</summary>
    [Fact]
    public void ShortcutsWindow_IsNotModal_OpensOnce_AndClosesWithTheProgram() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main, Width = 1000, Height = 700 };
        window.Show();
        try
        {
            var dialogs = Assert.IsType<WindowDialogs>(main.Dialogs);
            var shown = main.ShowShortcutsCommand.ExecuteAsync(null);
            Assert.True(shown.IsCompleted);   // not modal: the command does not wait for the window to close
            await shown;
            var shortcuts = Assert.IsType<ShortcutsDialog>(dialogs.ShortcutsWindow);
            Assert.True(shortcuts.IsVisible);
            Assert.Same(window, shortcuts.Owner);

            main.ToggleLineNumbersCommand.Execute(null);   // the main window still works
            Assert.False(main.ShowLineNumbers);

            await main.ShowShortcutsCommand.ExecuteAsync(null);
            Assert.Same(shortcuts, dialogs.ShortcutsWindow);   // brought to the front, not a second one
            Assert.Single(window.OwnedWindows.OfType<ShortcutsDialog>());

            var closed = new TaskCompletionSource();
            shortcuts.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(shortcuts.IsVisible);
            Assert.Null(dialogs.ShortcutsWindow);
        }
        finally
        {
            window.Close();
            await main.CloseAllAsync();
        }
    });

    [Fact]
    public void ShortcutsWindow_ClosedByTheUser_OpensAgain() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main, Width = 1000, Height = 700 };
        window.Show();
        try
        {
            var dialogs = Assert.IsType<WindowDialogs>(main.Dialogs);
            await main.ShowShortcutsCommand.ExecuteAsync(null);
            var first = dialogs.ShortcutsWindow!;
            first.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(dialogs.ShortcutsWindow);
            await main.ShowShortcutsCommand.ExecuteAsync(null);
            Assert.NotNull(dialogs.ShortcutsWindow);
            Assert.NotSame(first, dialogs.ShortcutsWindow);
            Assert.True(dialogs.ShortcutsWindow!.IsVisible);
        }
        finally
        {
            window.Close();
            await main.CloseAllAsync();
        }
    });

    [Fact]
    public void ShortcutsWindow_ListsEveryShortcutUnderItsGroup() => HeadlessApp.RunAsync(() =>
    {
        var window = new ShortcutsDialog(KeyboardShortcuts.ForPlatform(macOS: true));
        window.Show();
        try
        {
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            foreach (var s in window.Shortcuts)
            {
                Assert.Contains(s.Action, texts);
                Assert.Contains(s.Keys, texts);
            }
            Assert.Contains("Help", texts);
            Assert.Contains("Cmd+O", texts);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public void AboutWindow_ShowsTheVersion() => HeadlessApp.RunAsync(() =>
    {
        var window = new AboutDialog();
        window.Show();
        try
        {
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("LogLens Studio", texts);
            Assert.Contains($"Version {AppInfo.Version}", texts);
            Assert.Contains("Copyright (c) 2026 mpavone", texts);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}
