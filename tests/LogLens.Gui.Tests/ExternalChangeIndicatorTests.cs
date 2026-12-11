using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>LogLens never locks files (spec §7.1, §8): the status bar shows a transient "Modified by another program"
/// indicator when the file grows or is rewritten, and the read mode only when it is Detached.</summary>
public sealed class ExternalChangeIndicatorTests
{
    private const string Modified = "Modified by another program";

    private static Task<DocumentViewModel> OpenAsync(string path, TimeProvider time, LockMode mode = LockMode.None) =>
        DocumentViewModel.OpenAsync(path, mode, new AppSettings(), (doc, binary) => new DocumentViewModel(doc, binary, time),
            CancellationToken.None);

    private static string Lines(int from, int count) =>
        string.Concat(Enumerable.Range(from, count).Select(i => $"line {i}\n"));

    private static DocumentChangedEventArgs Event(DocumentChangeKind kind) => new(kind, 0, 0);

    /// <summary>Moves the clock and runs what its timers posted to the UI thread.</summary>
    private static void Advance(ManualTime time, double seconds)
    {
        time.Advance(TimeSpan.FromSeconds(seconds));
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void Append_ShowsIndicator_ClearedAfterFiveSeconds() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        var time = new ManualTime();
        await using var vm = await OpenAsync(log.Path, time);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(vm.Status.ExternalChange);   // opening and indexing are not a modification

        log.Append(Lines(10, 5));
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Status.ExternalChange == Modified, "indicator after an append");
        Assert.Equal(Modified, DocumentViewModel.ModifiedNotice);
        Assert.Null(vm.Notification);   // no dialog, no notification bar

        Advance(time, 4.9);
        Assert.Equal(Modified, vm.Status.ExternalChange);
        Advance(time, 0.1);
        Assert.Null(vm.Status.ExternalChange);
    });

    [Fact]
    public void EachChange_RestartsTheTimer_ReloadCountsToo() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var time = new ManualTime();
        await using var vm = await OpenAsync(log.Path, time);

        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Appended));
        Advance(time, 4);
        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Reloaded));
        Assert.Equal(DocumentViewModel.ReloadedNotice, vm.Notification);   // the existing notification stays
        Advance(time, 4);
        Assert.Equal(Modified, vm.Status.ExternalChange);
        Advance(time, 1);
        Assert.Null(vm.Status.ExternalChange);
    });

    [Theory]
    [InlineData(DocumentChangeKind.IndexProgress)]
    [InlineData(DocumentChangeKind.IndexCompleted)]
    [InlineData(DocumentChangeKind.Rotated)]
    [InlineData(DocumentChangeKind.Deleted)]
    public void OtherEvents_DoNotShowTheIndicator(DocumentChangeKind kind) => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        await using var vm = await OpenAsync(log.Path, new ManualTime());

        vm.OnDocumentChangedOnUi(Event(kind));

        Assert.Null(vm.Status.ExternalChange);
    });

    [Fact]
    public void DisposedTab_TimerDoesNothing() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var time = new ManualTime();
        var vm = await OpenAsync(log.Path, time);
        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Appended));
        await vm.DisposeAsync();

        Advance(time, 10);

        Assert.Equal(Modified, vm.Status.ExternalChange);   // untouched after dispose (timer stopped)
    });

    [Theory]
    [InlineData(LockMode.None, "")]
    [InlineData(LockMode.Detached, "Detached")]
    public void ReadMode_ShownOnlyWhenDetached(LockMode mode, string expected) => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        await using var vm = await OpenAsync(log.Path, new ManualTime(), mode);

        Assert.Equal(expected, vm.Status.ReadMode);
    });

    [Fact]
    public void StatusBar_HasNoLockSelector_ShowsIndicatorAndDetached() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var time = new ManualTime();
        await using var vm = await OpenAsync(log.Path, time, LockMode.Detached);
        var window = new Window { Width = 1100, Height = 100, Content = new StatusBar { DataContext = vm.Status } };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(window.GetVisualDescendants().OfType<DropDownButton>());
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Text is { } s && (s.Contains("Lock", StringComparison.OrdinalIgnoreCase) || s.Contains("advisory")));
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Detached" && t.IsVisible);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Modified && t.IsVisible);

        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Appended));
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Modified && t.IsVisible);

        Advance(time, 5);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Modified && t.IsVisible);
        window.Close();
    });
}
