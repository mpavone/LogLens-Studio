using System.Text.Json;
using MLogPad.Gui.Settings;
using MLogPad.Gui.Tests.TestSupport;
using MLogPad.Gui.ViewModels;

namespace MLogPad.Gui.Tests;

/// <summary>Recent files: most recent first, at most 20, one entry per full path, kept in settings.json.</summary>
public sealed class RecentFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-recent-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private MainWindowViewModel NewMain(FakePrompt? prompt = null)
    {
        var store = new SettingsStore(_dir);
        var (settings, _) = store.Load();
        return new MainWindowViewModel { Settings = settings, Store = store, Prompt = prompt };
    }

    [Fact]
    public void OpenedFiles_AreListedMostRecentFirst_WithoutDuplicates_AndPersisted() => HeadlessApp.RunAsync(async () =>
    {
        using var a = new TempLog("a\n");
        using var b = new TempLog("b\n");
        var main = NewMain();

        await main.OpenFilesAsync([a.Path, b.Path]);
        Assert.Equal([b.Path, a.Path], main.RecentFiles.ToArray());

        // Re-opening (here through a relative path to the open file) moves it to the top, once.
        await main.OpenFileAsync(Path.GetRelativePath(Environment.CurrentDirectory, a.Path));
        Assert.Equal([a.Path, b.Path], main.RecentFiles.ToArray());
        Assert.Equal([a.Path, b.Path], main.Settings.RecentFiles.ToArray());
        await main.SettingsSaved;
        await main.CloseAllAsync();

        var reloaded = NewMain();
        Assert.Equal([a.Path, b.Path], reloaded.RecentFiles.ToArray());
    });

    [Fact]
    public void TheListKeepsTheTwentyMostRecent() => HeadlessApp.RunAsync(async () =>
    {
        var logs = Enumerable.Range(0, 22).Select(i => new TempLog($"{i}\n")).ToList();
        try
        {
            var main = NewMain();
            foreach (var log in logs)
            {
                var tab = await main.OpenFileAsync(log.Path);
                await main.CloseTabCommand.ExecuteAsync(tab);
            }

            Assert.Equal(RecentFileList.MaxCount, main.RecentFiles.Count);
            Assert.Equal(logs.Skip(2).Reverse().Select(l => l.Path).ToArray(), main.RecentFiles.ToArray());
            await main.SettingsSaved;
            Assert.Equal(main.RecentFiles.ToArray(), NewMain().RecentFiles.ToArray());
        }
        finally
        {
            logs.ForEach(l => l.Dispose());
        }
    });

    [Fact]
    public void OpeningAMissingRecentFile_ReportsIt_AndRemovesItFromTheList() => HeadlessApp.RunAsync(async () =>
    {
        using var kept = new TempLog("k\n");
        var gone = new TempLog("g\n");
        var prompt = new FakePrompt();
        var main = NewMain(prompt);
        await main.OpenFilesAsync([gone.Path, kept.Path]);
        await main.CloseAllAsync();
        gone.Dispose();

        await main.OpenRecentCommand.ExecuteAsync(gone.Path);

        Assert.Equal([$"{gone.Path}: No such file or directory"], prompt.Messages.Select(m => m.Message).ToArray());
        Assert.Empty(main.Tabs);
        Assert.Equal([kept.Path], main.RecentFiles.ToArray());
        await main.SettingsSaved;
        Assert.Equal([kept.Path], NewMain().RecentFiles.ToArray());
    });

    [Fact]
    public void OpenRecent_OpensTheFile() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("x\n");
        var main = NewMain();
        await main.OpenFileAsync(log.Path);
        await main.CloseAllAsync();

        await main.OpenRecentCommand.ExecuteAsync(log.Path);

        Assert.Equal(log.Path, Assert.Single(main.Tabs).Path);
        await main.CloseAllAsync();
    });

    [Fact]
    public void AFailedSave_IsReportedInTheStatus_NotThrown() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("x\n");
        string notADir = Path.Combine(_dir, "file");
        File.WriteAllText(notADir, "");
        var main = new MainWindowViewModel { Store = new SettingsStore(notADir) };

        await main.OpenFileAsync(log.Path);
        await main.SettingsSaved;

        Assert.StartsWith("Could not save settings", main.StatusMessage);
        Assert.Equal([log.Path], main.RecentFiles.ToArray());
        await main.CloseAllAsync();
    });

    [Fact]
    public void AnUnexpectedSaveFailure_DoesNotBreakLaterSaves() => HeadlessApp.RunAsync(async () =>
    {
        using var a = new TempLog("a\n");
        using var b = new TempLog("b\n");
        // A NUL in the directory: Save throws ArgumentException (neither IOException nor UnauthorizedAccessException).
        var main = new MainWindowViewModel { Store = new SettingsStore(Path.Combine(_dir, "bad\0dir")) };

        await main.OpenFileAsync(a.Path);
        await main.SettingsSaved;   // does not throw
        Assert.StartsWith("Could not save settings", main.StatusMessage);
        main.StatusMessage = null;
        await main.OpenFileAsync(b.Path);
        await main.SettingsSaved;   // the chain is not faulted: the next save runs (and fails the same way)

        Assert.StartsWith("Could not save settings", main.StatusMessage);
        Assert.Equal([b.Path, a.Path], main.RecentFiles.ToArray());
        await main.CloseAllAsync();
    });

    [Fact]
    public void FlushSettings_WaitsForPendingSaves_WithinTheBound() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("x\n");
        var main = NewMain();
        await main.OpenFileAsync(log.Path);   // queues a save

        Assert.True(await main.FlushSettingsAsync(TimeSpan.FromSeconds(2)));

        Assert.True(main.SettingsSaved.IsCompleted);
        Assert.Equal([log.Path], NewMain().RecentFiles.ToArray());
        await main.CloseAllAsync();
    });

    [Fact]
    public void ClosingTheWindow_SavesPendingSettings() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("x\n");
        var main = NewMain();
        var window = new MLogPad.Gui.Views.MainWindow { DataContext = main };
        window.Show();
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        await main.OpenFileAsync(log.Path);

        window.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(main.SettingsSaved.IsCompleted);
        Assert.Equal([log.Path], NewMain().RecentFiles.ToArray());
        await Poll.UntilAsync(() => main.Tabs.Count == 0, "tabs closed");
    });

    [Fact]
    public void Settings_SanitizesTheRecentList()
    {
        Directory.CreateDirectory(_dir);
        var entries = new List<string?> { "/x/a.log", null, " ", "/x/b.log", "/x/a.log" };
        entries.AddRange(Enumerable.Range(0, 25).Select(i => $"/y/{i}.log"));
        File.WriteAllText(Path.Combine(_dir, "settings.json"), JsonSerializer.Serialize(new { recentFiles = entries }));

        var (s, warning) = new SettingsStore(_dir).Load();

        Assert.Equal(RecentFileList.MaxCount, s.RecentFiles.Count);
        Assert.Equal(["/x/a.log", "/x/b.log", "/y/0.log"], s.RecentFiles.Take(3).ToArray());
        Assert.Contains("recentFiles", warning);
    }

    [Fact]
    public void Settings_AValidRecentList_IsKeptWithoutAWarning()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"recentFiles\":[\"/x/a.log\",\"/x/b.log\"]}");

        var (s, warning) = new SettingsStore(_dir).Load();

        Assert.Null(warning);
        Assert.Equal(["/x/a.log", "/x/b.log"], s.RecentFiles.ToArray());
    }
}
