using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MLogPad.Core.Documents;
using MLogPad.Core.IO;
using MLogPad.Gui.Settings;
using MLogPad.Gui.Tests.TestSupport;
using MLogPad.Gui.ViewModels;
using MLogPad.Gui.Views;

namespace MLogPad.Gui.Tests;

public sealed class LockModeViewModelTests
{
    private const string GrowingQuestion =
        "This file appears to be actively written. Locking it may make the writing application fail. Lock anyway?";

    private static Task<DocumentViewModel> OpenAsync(string path, LockMode mode, IUserPrompt? prompt) =>
        DocumentViewModel.OpenAsync(path, mode, new AppSettings(), CancellationToken.None, prompt);

    private static string Lines(int from, int count) =>
        string.Concat(Enumerable.Range(from, count).Select(i => $"line {i}\n"));

    private static async Task<LogDocument> OpenDocAsync(string path, LockMode mode)
    {
        var doc = LogDocument.Open(path, new LogDocumentOptions { LockMode = mode, MonitorChanges = false });
        await doc.WaitForIndexAsync(TestContext.Current.CancellationToken);
        return doc;
    }

    [Fact]
    public void Label_NamesTheMode_AdvisoryOnUnix()
    {
        Assert.Equal("Lock: none (advisory)", LockModeViewModel.LabelFor(LockMode.None, advisory: true));
        Assert.Equal("Lock: write (advisory)", LockModeViewModel.LabelFor(LockMode.Write, advisory: true));
        Assert.Equal("Lock: exclusive", LockModeViewModel.LabelFor(LockMode.Exclusive, advisory: false));
        Assert.Equal("Lock: detached", LockModeViewModel.LabelFor(LockMode.Detached, advisory: true));
    }

    [Fact]
    public void Label_OnThisOs_AndInStatusBar() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        await using var vm = await OpenAsync(log.Path, LockMode.Write, new FakePrompt());

        Assert.Equal([LockMode.Detached, LockMode.None, LockMode.Write, LockMode.Exclusive], vm.Lock.Modes);
        Assert.Equal(LockMode.Write, vm.Lock.Current);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Assert.Contains("(advisory)", vm.Lock.Label);
        else
            Assert.DoesNotContain("advisory", vm.Lock.Label);
        Assert.StartsWith("Lock: write", vm.Lock.Label);
        Assert.Same(vm.Lock, vm.Status.Lock);
    });

    [Fact]
    public void Change_RunsOffTheUiThread_UpdatesModeAndLabel() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var prompt = new FakePrompt();
        await using var vm = await OpenAsync(log.Path, LockMode.None, prompt);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        var changed = new List<string?>();
        vm.Lock.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(await vm.Lock.ChangeAsync(LockMode.Exclusive));

        Assert.Equal(LockMode.Exclusive, vm.Lock.Current);
        Assert.Equal(LockMode.Exclusive, vm.Document.LockMode);
        Assert.StartsWith("Lock: exclusive", vm.Lock.Label);
        Assert.Contains(nameof(LockModeViewModel.Label), changed);
        Assert.Null(vm.Lock.Error);
        Assert.Empty(prompt.Confirms);
        Assert.Empty(prompt.Messages);
        Assert.False(vm.Lock.IsBusy);
    });

    [Fact]
    public void RefusedChange_KeepsModeAndReportsError() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var prompt = new FakePrompt();
        await using var vm = await OpenAsync(log.Path, LockMode.Detached, prompt);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);

        bool ok;
        using (new FileStream(log.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            ok = await vm.Lock.ChangeAsync(LockMode.Exclusive);

        Assert.False(ok);
        Assert.Equal(LockMode.Detached, vm.Lock.Current);
        Assert.Equal(LockMode.Detached, vm.Document.LockMode);
        Assert.Equal("Lock: detached", vm.Lock.Label);
        Assert.NotNull(vm.Lock.Error);
        Assert.Contains("locked by another process", vm.Lock.Error);
        var (title, message) = Assert.Single(prompt.Messages);
        Assert.Equal("Cannot change the lock mode", title);
        Assert.Equal(vm.Lock.Error, message);
    });

    [Fact]
    public void GrowingFile_AsksBeforeLocking_DeclinedKeepsMode() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        var prompt = new FakePrompt(answer: false);
        await using var vm = await OpenAsync(log.Path, LockMode.None, prompt);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);

        log.Append(Lines(10, 5));
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Rows.RowCount == 15, "appended rows");

        Assert.False(await vm.Lock.ChangeAsync(LockMode.Write));

        var (_, question) = Assert.Single(prompt.Confirms);
        Assert.Equal(GrowingQuestion, question);
        Assert.Equal(LockMode.None, vm.Lock.Current);
        Assert.Equal(LockMode.None, vm.Document.LockMode);
        Assert.Null(vm.Lock.Error);
    });

    [Fact]
    public void GrowingFile_Confirmed_Locks() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        var prompt = new FakePrompt(answer: true);
        await using var vm = await OpenAsync(log.Path, LockMode.None, prompt);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);

        log.Append(Lines(10, 5));   // not yet seen by a check: the length on disk tells

        Assert.True(await vm.Lock.ChangeAsync(LockMode.Exclusive));
        Assert.Single(prompt.Confirms);
        Assert.Equal(LockMode.Exclusive, vm.Document.LockMode);
    });

    [Fact]
    public void GrowthOlderThanFiveSeconds_OrLoweringTheLock_DoesNotAsk() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        using var doc = await OpenDocAsync(log.Path, LockMode.None);
        var prompt = new FakePrompt(answer: false);
        var time = new ManualTime();
        var lockVm = new LockModeViewModel(doc, prompt, () => false, time) { MandatoryLocks = false };

        lockVm.NoteGrowth();
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.False(await lockVm.ChangeAsync(LockMode.Write));   // grew 4 s ago: asked, declined
        Assert.Single(prompt.Confirms);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await lockVm.ChangeAsync(LockMode.Write));    // 6 s ago: not asked
        Assert.Single(prompt.Confirms);

        lockVm.NoteGrowth();
        Assert.True(await lockVm.ChangeAsync(LockMode.Detached)); // lowering never asks
        Assert.True(await lockVm.ChangeAsync(LockMode.None));
        Assert.Single(prompt.Confirms);
        Assert.Equal(LockMode.None, doc.LockMode);
    });

    [Fact]
    public void MandatoryLocksWithFollow_WarnsAboutRotation() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        using var doc = await OpenDocAsync(log.Path, LockMode.None);
        var prompt = new FakePrompt(answer: false);
        var lockVm = new LockModeViewModel(doc, prompt, () => true, new ManualTime()) { MandatoryLocks = true };

        Assert.False(await lockVm.ChangeAsync(LockMode.Write));
        Assert.Equal("Locking will make the logger's rotation fail. Lock anyway?", prompt.Confirms[^1].Message);

        lockVm.NoteGrowth();
        Assert.False(await lockVm.ChangeAsync(LockMode.Exclusive));
        Assert.Equal("This file appears to be actively written. Locking it may make the writing application fail. " +
                     "Locking will make the logger's rotation fail. Lock anyway?", prompt.Confirms[^1].Message);

        var advisory = new LockModeViewModel(doc, prompt, () => true, new ManualTime()) { MandatoryLocks = false };
        Assert.True(await advisory.ChangeAsync(LockMode.Write));   // advisory locks do not break rotation
        Assert.Equal(2, prompt.Confirms.Count);
    });

    [Fact]
    public void NoPrompt_ConfirmationNeeded_DeclinesAndKeepsMode() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        using var doc = await OpenDocAsync(log.Path, LockMode.None);
        var lockVm = new LockModeViewModel(doc, prompt: null, () => false, new ManualTime()) { MandatoryLocks = false };

        lockVm.NoteGrowth();
        Assert.False(await lockVm.ChangeAsync(LockMode.Write));
        Assert.Equal(LockMode.None, doc.LockMode);
    });

    [Fact]
    public void StatusBarSelector_ChangesTheSelectedTabsMode() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var main = new MainWindowViewModel();
        var tab = await main.OpenFileAsync(log.Path, LockMode.None);
        Assert.NotNull(tab);
        await tab!.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var button = window.GetVisualDescendants().OfType<DropDownButton>().Single(b => b.Name == "LockModeButton");
        Assert.Equal(tab.Lock.Label, button.Content);
        var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
        flyout.ShowAt(button);
        Dispatcher.UIThread.RunJobs();
        var item = flyout.Items.OfType<MenuItem>().Single(i => Equals(i.CommandParameter, LockMode.Detached));
        Assert.NotNull(item.Command);
        item.Command!.Execute(item.CommandParameter);
        await Poll.UntilAsync(() => tab.Document.LockMode == LockMode.Detached, "lock mode changed from the menu");
        await Poll.UntilAsync(() => Equals(button.Content, "Lock: detached"), "indicator updated");
        flyout.Hide();

        window.Close();
        await Poll.UntilAsync(() => tab.IsDisposed, "tab disposed on window close");
    });

    [Fact]
    public void ConfirmDialog_YesAndNo() => HeadlessApp.RunAsync(async () =>
    {
        var window = new Window();
        window.Show();
        var prompt = new DialogPrompt(window);

        var asked = prompt.ConfirmAsync("Lock", "Lock anyway?");
        await Poll.UntilAsync(() => window.OwnedWindows.OfType<MessageDialog>().Any(), "question shown");
        var dialog = window.OwnedWindows.OfType<MessageDialog>().Single();
        Assert.Equal("Lock anyway?", dialog.Message);
        dialog.Answer(true);
        Assert.True(await asked);

        asked = prompt.ConfirmAsync("Lock", "Again?");
        await Poll.UntilAsync(() => window.OwnedWindows.OfType<MessageDialog>().Any(), "second question shown");
        window.OwnedWindows.OfType<MessageDialog>().Single().Close();   // closing the window is No
        Assert.False(await asked);
        window.Close();
    });

    /// <summary>Holds a confirmation open until the test answers it.</summary>
    private sealed class PendingPrompt : IUserPrompt
    {
        public TaskCompletionSource<bool> Answer { get; } = new();
        public List<string> Messages { get; } = [];
        public bool Asked { get; private set; }

        public Task ShowMessageAsync(string title, string message)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(string title, string message)
        {
            Asked = true;
            return Answer.Task;
        }
    }

    [Fact]
    public void ClosedTab_ChangeReturnsFalseSilently() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var prompt = new FakePrompt();
        var vm = await OpenAsync(log.Path, LockMode.None, prompt);
        await vm.DisposeAsync();

        Assert.False(await vm.Lock.ChangeAsync(LockMode.Exclusive));

        Assert.Empty(prompt.Messages);
        Assert.Null(vm.Lock.Error);
        Assert.False(vm.Lock.IsBusy);
    });

    [Fact]
    public void TabClosedWhileConfirming_NoLockAndNoError() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        var prompt = new PendingPrompt();
        var vm = await OpenAsync(log.Path, LockMode.None, prompt);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        log.Append(Lines(10, 5));

        var change = vm.Lock.ChangeAsync(LockMode.Exclusive);
        await Poll.UntilAsync(() => prompt.Asked, "confirmation asked");
        await vm.DisposeAsync();
        prompt.Answer.SetResult(true);

        Assert.False(await change);
        Assert.Empty(prompt.Messages);
        Assert.Null(vm.Lock.Error);
        using (new FileStream(log.Path, FileMode.Open, FileAccess.Read, FileShare.None)) { }   // nothing locked
    });

    [Fact]
    public void ArgumentFailure_KeepsModeAndReportsError() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var prompt = new FakePrompt();
        await using var vm = await OpenAsync(log.Path, LockMode.None, prompt);

        Assert.False(await vm.Lock.ChangeAsync((LockMode)42));   // Core rejects an undefined mode (ArgumentException)

        Assert.Equal(LockMode.None, vm.Lock.Current);
        Assert.NotNull(vm.Lock.Error);
        Assert.Single(prompt.Messages);
        Assert.False(vm.Lock.IsBusy);
    });
}
