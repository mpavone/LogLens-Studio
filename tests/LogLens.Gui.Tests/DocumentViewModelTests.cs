using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogGen;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

public sealed class DocumentViewModelTests
{
    private static Task<DocumentViewModel> OpenAsync(string path, LockMode mode = LockMode.None) =>
        DocumentViewModel.OpenAsync(path, mode, new AppSettings(), CancellationToken.None);

    private static string Lines(int from, int count) =>
        string.Concat(Enumerable.Range(from, count).Select(i => $"line {i}\n"));

    private static async Task WaitIndexedAsync(DocumentViewModel vm)
    {
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        await Poll.UntilAsync(() => !vm.Status.Lines.Contains("indexing"), "status without indexing");
    }

    private static async Task RenderUntilAsync(Window window, Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            HeadlessApp.Capture(window);
            if (condition()) return;
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(5);
        }
    }

    [Fact]
    public void Status_DescribesEncodingLineEndingSizeLinesReadModeAndFollow() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("a\r\nb\r\nc\r\n");
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);

        Assert.Equal("UTF-8", vm.Status.Encoding);
        Assert.Equal("CRLF", vm.Status.LineEnding);
        Assert.Equal("9 B", vm.Status.Size);
        Assert.Equal("3 lines", vm.Status.Lines);
        Assert.Equal("", vm.Status.ReadMode);   // None, the default, is not shown
        Assert.Null(vm.Status.ExternalChange);
        Assert.Equal("View", vm.Status.Mode);
        Assert.Equal("", vm.Status.FileState);
        Assert.Equal("Follow: off", vm.Status.FollowState);
        Assert.Equal(log.Path, vm.Path);
        Assert.Equal(Path.GetFileName(log.Path), vm.Title);

        vm.Follow = true;
        Assert.True(vm.Document.Follow);
        Assert.Equal("Follow: on", vm.Status.FollowState);
    });

    [Fact]
    public void StatusFormatting_SizesAndLineCounts()
    {
        Assert.Equal("1,023 B", StatusBarViewModel.FormatSize(1023));
        Assert.Equal("1.5 KB", StatusBarViewModel.FormatSize(1536));
        Assert.Equal("2.0 GB", StatusBarViewModel.FormatSize(2L << 30));
        Assert.Equal("1 line", StatusBarViewModel.FormatLines(1, null));
        Assert.Equal("1,234,567 lines", StatusBarViewModel.FormatLines(1_234_567, null));
        Assert.Equal("1,234,567 lines (indexing 42%)", StatusBarViewModel.FormatLines(1_234_567, 42));
    }

    [Fact]
    public void CopyProgress_ShownInStatusAndCleared()
    {
        var status = new StatusBarViewModel();
        status.SetCopyProgress(0.42);
        Assert.Equal("Copying 42%", status.Activity);
        status.SetCopyProgress(null);
        Assert.Null(status.Activity);
    }

    [Fact]
    public void Append_WithFollow_RowsGrowAndScrollsToEnd() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        long before = vm.Rows.RowCount;
        vm.Follow = true;
        int scrolls = 0;
        vm.ScrollToEndRequested += (_, _) => scrolls++;

        log.Append(Lines(10, 3));
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Rows.RowCount == before + 3, "rows +3");
        await Poll.UntilAsync(() => scrolls > 0, "scroll to end");
        await WaitIndexedAsync(vm);
        Assert.Equal("13 lines", vm.Status.Lines);
    });

    [Fact]
    public void Append_WithoutFollow_DoesNotScroll() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        int scrolls = 0;
        vm.ScrollToEndRequested += (_, _) => scrolls++;

        log.Append(Lines(10, 3));
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Rows.RowCount == 13, "rows +3");
        await WaitIndexedAsync(vm);
        Assert.Equal(0, scrolls);
    });

    [Fact]
    public void Rotation_WithFollow_NotifiesAndScrollsToEnd() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        string rotated = log.Path + ".1";
        try
        {
            await using var vm = await OpenAsync(log.Path);
            await WaitIndexedAsync(vm);
            vm.Follow = true;
            int scrolls = 0;
            vm.ScrollToEndRequested += (_, _) => scrolls++;

            File.Move(log.Path, rotated);
            log.Write("new 1\nnew 2\n");
            await vm.Document.CheckForChangesAsync();
            await Poll.UntilAsync(() => vm.Notification is not null, "notification");

            Assert.Equal("File rotated — now showing the new file", vm.Notification);
            await Poll.UntilAsync(() => scrolls > 0, "scroll to end");
            await WaitIndexedAsync(vm);
            Assert.Equal("2 lines", vm.Status.Lines);
            Assert.Equal("", vm.Status.FileState);
        }
        finally
        {
            File.Delete(rotated);
        }
    });

    [Fact]
    public void Truncate_ReloadsWithNotification_KeepsTopRow() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 1000));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        vm.ReportViewport(500, 0);
        var requested = new List<long>();
        vm.ScrollToRowRequested += (_, row) => requested.Add(row);

        log.Write(Lines(0, 800));
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Notification is not null, "notification");
        Assert.Equal("File was truncated or replaced — reloaded", vm.Notification);
        await WaitIndexedAsync(vm);
        await Poll.UntilAsync(() => requested.Count > 0, "scroll request");

        Assert.Equal(500, requested[^1]);
        Assert.Equal(500, vm.TopRow);
        // The status bar refreshes at most 10 times a second: wait for the refresh after the reload.
        await Poll.UntilAsync(() => vm.Status.Lines == "800 lines", "status shows the reloaded line count");
    });

    [Fact]
    public void ViewportReports_FromAnOlderGeneration_AreIgnored() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 100));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        vm.ReportViewport(50, 12);
        vm.ReportSelection(new TextPosition(51, 1), new TextPosition(52, 2));
        Assert.Equal(50, vm.TopRow);
        Assert.Equal(12, vm.HorizontalOffset);
        Assert.Equal(new TextPosition(52, 2), vm.SelectionCaret);

        log.Write(Lines(0, 90));
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Notification is not null, "reload");
        await WaitIndexedAsync(vm);

        Assert.Equal(50, vm.TopRow);
        Assert.Equal(0, vm.HorizontalOffset);
        Assert.Equal(default, vm.SelectionCaret);
        Assert.Equal(default, vm.SelectionAnchor);
    });

    [Fact]
    public void Delete_SetsFileState() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);

        File.Delete(log.Path);
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Status.FileState != "", "file state");

        Assert.Equal("File deleted or moved", vm.Status.FileState);
    });

    [Fact]
    public void Delete_Detached_FileNotAvailable() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 10));
        await using var vm = await OpenAsync(log.Path, LockMode.Detached);
        await WaitIndexedAsync(vm);
        Assert.Equal("Detached", vm.Status.ReadMode);

        File.Delete(log.Path);
        await vm.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => vm.Status.FileState != "", "file state");

        Assert.Equal("File not available", vm.Status.FileState);
    });

    [Fact]
    public void BinaryFile_OpensWithWarning() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog("header\nab\0cd\n");
        await using var vm = await OpenAsync(log.Path);
        Assert.Equal(DocumentViewModel.BinaryWarning, vm.Notification);
        Assert.Equal("This looks like a binary file", vm.Notification);

        vm.DismissNotificationCommand.Execute(null);
        Assert.Null(vm.Notification);
    });

    [Fact]
    public void TextFile_NoNotification() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        await using var vm = await OpenAsync(log.Path);
        Assert.Null(vm.Notification);
    });

    [Fact]
    public void Dispose_DisposesDocument_StopsReacting() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        var vm = await OpenAsync(log.Path);
        await vm.DisposeAsync();
        Assert.True(vm.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => vm.Document.ChangeLockMode(LockMode.None));
        await vm.DisposeAsync(); // idempotent
    });

    [Fact]
    public void SwitchingTabs_RestoresScrollPositionAndSelection() => HeadlessApp.RunAsync(async () =>
    {
        using var one = new TempLog(string.Concat(Enumerable.Range(0, 5000).Select(i => $"line {i} {new string('x', 300)}\n")));
        using var two = new TempLog(Lines(0, 50));
        var main = new MainWindowViewModel();
        await main.OpenFilesAsync([one.Path, two.Path]);
        var first = main.Tabs[0];
        await WaitIndexedAsync(first);
        await WaitIndexedAsync(main.Tabs[1]);
        main.SelectedTab = first;
        var window = new MainWindow { DataContext = main, Width = 800, Height = 600 };
        window.Show();
        LogTextView View() => window.GetVisualDescendants().OfType<LogTextView>().Single(v => v.IsVisible);
        await RenderUntilAsync(window, () => View().LastFrame.TextRows > 0, "first tab frame");

        View().ScrollToRow(1234, ScrollAlign.Top);
        View().Selection.Select(new TextPosition(1240, 2), new TextPosition(1241, 3));
        await RenderUntilAsync(window, () => View().Viewport.WidestLine > 1000, "long lines measured");
        View().Viewport.SetHorizontal(200);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1234, first.TopRow);
        Assert.Equal(200, first.HorizontalOffset);

        main.SelectedTab = main.Tabs[1];
        await RenderUntilAsync(window, () => View().Rows == main.Tabs[1].Rows && View().LastFrame.TextRows > 0, "second tab");
        Assert.Equal(0, View().Viewport.TopRow);

        main.SelectedTab = first;
        await RenderUntilAsync(window, () => View().Rows == first.Rows && View().LastFrame.TextRows > 0, "first tab again");
        Assert.Equal(1234, View().Viewport.TopRow);
        await RenderUntilAsync(window, () => View().Viewport.HorizontalOffset == 200, "horizontal offset restored");
        Assert.Equal(new TextPosition(1240, 2), View().Selection.Anchor);
        Assert.Equal(new TextPosition(1241, 3), View().Selection.Caret);
        var tabs = main.Tabs.ToList();
        window.Close();
        await Poll.UntilAsync(() => tabs.All(t => t.IsDisposed), "tabs disposed on window close");
    });

    [Fact]
    public void FollowInView_ScrollsViewToEndOnAppend() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 200));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = vm } };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");
        Assert.Equal(0, view.Viewport.TopRow);

        vm.Follow = true;
        log.Append(Lines(200, 100));
        await vm.Document.CheckForChangesAsync();
        await RenderUntilAsync(window, () => view.Viewport.RowCount == 300 && view.Viewport.IsAtEnd, "view at end of 300 rows");
        window.Close();
    });

    private static DocumentChangedEventArgs Event(DocumentChangeKind kind) => new(kind, 0, 0);

    [Fact]
    public void ReloadRestore_AbandonedWhenTheUserScrolls() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 1000));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        vm.ReportViewport(500, 0);
        var requested = new List<long>();
        vm.ScrollToRowRequested += (_, row) => requested.Add(row);

        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Reloaded));   // 1000 rows: fewer than 500 + margin
        Assert.Equal([500L], requested);
        Assert.True(vm.IsRestoringTopRow);

        vm.OnUserScrolled();
        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.IndexProgress));
        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.IndexCompleted));

        Assert.Equal([500L], requested);
        Assert.False(vm.IsRestoringTopRow);
        vm.ReportViewport(20, 0);   // reports count again
        Assert.Equal(20, vm.TopRow);
    });

    [Fact]
    public void ReloadRestore_SkippedWithFollow_ScrollsToEnd() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 1000));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        vm.ReportViewport(500, 0);
        vm.Follow = true;
        var requested = new List<long>();
        int toEnd = 0;
        vm.ScrollToRowRequested += (_, row) => requested.Add(row);
        vm.ScrollToEndRequested += (_, _) => toEnd++;

        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Reloaded));
        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.IndexProgress));

        Assert.Empty(requested);
        Assert.False(vm.IsRestoringTopRow);
        Assert.True(toEnd > 0);
        Assert.Equal(long.MaxValue, vm.TopRow);
    });

    [Fact]
    public void ReloadRestore_WheelInTheView_AbandonsIt() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 1000));
        await using var vm = await OpenAsync(log.Path);
        await WaitIndexedAsync(vm);
        var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = vm } };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");
        vm.ReportViewport(500, 0);

        vm.OnDocumentChangedOnUi(Event(DocumentChangeKind.Reloaded));
        Assert.True(vm.IsRestoringTopRow);
        window.MouseWheel(new Avalonia.Point(200, 200), new Avalonia.Vector(0, -1));

        Assert.False(vm.IsRestoringTopRow);
        window.Close();
    });

    [Fact]
    public void Open_DisposesTheDocument_WhenBuildingTheTabFails() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(0, 3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DocumentViewModel.OpenAsync(log.Path, LockMode.None,
            new AppSettings(), (_, _) => throw new InvalidOperationException("boom"), CancellationToken.None));

        // The document's handle is closed: an exclusive open succeeds (Windows: sharing; Unix: flock).
        using (new FileStream(log.Path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
    });

    /// <summary>Timing: one at a time, apart from the parallel tests (<see cref="SerialCollection"/>).</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing
    {
        [Fact]
        [Trait("Category", "Timing")]
        public void LargeFile_OpensAndRendersFirstFrameQuickly_StatusShowsIndexing() => HeadlessApp.RunAsync(async () =>
        {
            bool large = Environment.GetEnvironmentVariable("LOGLENS_LARGE_TESTS") == "1";
            long size = large ? 2L << 30 : 200L << 20;
            string path = Path.Combine(Path.GetTempPath(), "loglens-studio-large-" + Guid.NewGuid().ToString("N") + ".log");
            try
            {
                await Task.Run(() => LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = size, Seed = 7 }, path));
                // Warm up: JIT, fonts and window creation outside the measurement; the file is in the page cache.
                await using (var warm = await OpenAsync(path))
                {
                    var w = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = warm } };
                    w.Show();
                    var v = w.GetVisualDescendants().OfType<LogTextView>().Single();
                    await RenderUntilAsync(w, () => v.LastFrame.TextRows > 0, "warm-up frame");
                    w.Close();
                }

                var clock = Stopwatch.StartNew();
                var vm = await OpenAsync(path);
                long openMs = clock.ElapsedMilliseconds;
                string statusAtOpen = vm.Status.Lines;
                var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = vm } };
                window.Show();
                var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
                await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame with text");
                long firstFrameMs = clock.ElapsedMilliseconds;

                Assert.Contains("indexing", statusAtOpen);
                Assert.True(openMs <= 200, $"OpenAsync took {openMs} ms");
                Assert.True(firstFrameMs <= 200, $"first frame after {firstFrameMs} ms");

                // Status updates while indexing are throttled to at most 10 per second.
                int updates = 0;
                vm.Status.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StatusBarViewModel.Lines)) updates++; };
                var indexing = Stopwatch.StartNew();
                await WaitIndexedAsync(vm);
                double seconds = indexing.Elapsed.TotalSeconds;
                Assert.True(updates <= seconds * 10 + 3, $"{updates} status updates in {seconds:F2} s");
                Assert.DoesNotContain("indexing", vm.Status.Lines);

                // Copying everything is refused (> 64 MB) with a notification.
                view.Focus();
                window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
                await view.CopyAsync();
                Assert.Equal(DocumentViewModel.CopyTooLargeNotice, vm.Notification);

                window.Close();
                await vm.DisposeAsync();
            }
            finally
            {
                File.Delete(path);
            }
        });
    }
}
