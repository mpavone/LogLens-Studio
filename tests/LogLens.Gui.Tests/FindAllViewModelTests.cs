using LogLens.Core.Viewing;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Core.Search;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Find all (spec §8): the matching lines in order, the 1,000,000-line cap, cancellation, previews, the
/// filtered view and jumping to a result.</summary>
public sealed class FindAllViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A find-all view model over a real document, with identity rows and an in-memory selection.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TempLog _log;
        private readonly LogDocument _doc;
        private readonly DocumentRowSource _rows;

        private Fixture(TempLog log, LogDocument doc, TimeSpan readDelay)
        {
            _log = log;
            _doc = doc;
            _rows = new DocumentRowSource(doc);
            ITextDocument searched = readDelay > TimeSpan.Zero ? new SlowTextDocument(doc, readDelay) : doc;
            // A slow document is searched in small chunks, one at a time, so the search takes a while.
            var engine = readDelay > TimeSpan.Zero ? new SearchEngine(maxParallelism: 1, chunkBytes: 64 * 1024) : null;
            FindAll = new FindAllViewModel(searched, () => _rows, (a, c) => Selected = (a, c), engine);
        }

        public static async Task<Fixture> OpenAsync(TempLog log, TimeSpan readDelay = default)
        {
            var doc = LogDocument.Open(log.Path, new LogDocumentOptions { MonitorChanges = false });
            await doc.WaitForIndexAsync(Ct);
            return new Fixture(log, doc, readDelay);
        }

        public FindAllViewModel FindAll { get; }
        public (TextPosition Anchor, TextPosition Caret)? Selected { get; private set; }

        public ValueTask DisposeAsync()
        {
            FindAll.Cancel();
            _rows.Dispose();
            _doc.Dispose();
            _log.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Lines "line {i}"; every <paramref name="every"/>-th line (i % every == every - 1) also has
    /// <paramref name="mark"/>.</summary>
    private static TempLog Log(int lines, int every, string mark = " match")
    {
        var log = new TempLog("");
        using var w = new StreamWriter(log.Path, false, new UTF8Encoding(false), 1 << 20);
        for (int i = 0; i < lines; i++)
        {
            w.Write("line ");
            w.Write(i);
            if (i % every == every - 1) w.Write(mark);
            w.Write('\n');
        }
        return log;
    }

    private static SearchQuery Literal(string pattern) => new(pattern);

    [Fact]
    public void EveryTenthLineMatching_ItemsInOrder_FilteredRows() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(Log(100_000, 10));
        int notifications = 0;
        long added = 0;
        var sw = Stopwatch.StartNew();

        var run = f.FindAll.RunAsync(Literal("match"));
        var items = f.FindAll.Items;
        ((INotifyCollectionChanged)items).CollectionChanged += (_, e) =>
        {
            Assert.Equal(NotifyCollectionChangedAction.Add, e.Action);
            Assert.Equal(added, e.NewStartingIndex);
            notifications++;
            added += e.NewItems!.Count;
        };
        await run;
        sw.Stop();

        Assert.False(f.FindAll.IsSearching);
        Assert.False(f.FindAll.Capped);
        Assert.Null(f.FindAll.Error);
        Assert.Equal(10_000, f.FindAll.MatchingLines);
        Assert.Equal(10_000, items.Count);
        Assert.Equal(10_000, added);
        Assert.InRange(notifications, 1, 2 + 10 * sw.Elapsed.TotalSeconds);   // batches, at most ~10 per second
        for (int i = 0; i < items.Count; i++) Assert.Equal(10L * i + 9, items[i].DocumentLine);
        Assert.Equal(60, items[5].LineNumber);
        var rows = f.FindAll.Results!;
        Assert.Equal(10_000, rows.RowCount);
        Assert.Equal(59, rows.DocumentLine(5));
        Assert.Equal(99_999, rows.DocumentLine(9_999));
        Assert.Equal("10,000 matching lines", f.FindAll.Summary);
    });

    [Fact]
    public void DenseFile_StopsAtOneMillionMatchingLines() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(Log(1_200_000, 1));

        await f.FindAll.RunAsync(Literal("line"));

        Assert.True(f.FindAll.Capped);
        Assert.Equal(1_000_000, f.FindAll.MatchingLines);
        Assert.Equal(1_000_000, f.FindAll.Items.Count);
        Assert.Equal(1_000_000, f.FindAll.Results!.RowCount);
        Assert.Equal(999_999, f.FindAll.Results.DocumentLine(999_999));
        Assert.Equal("Showing the first 1,000,000 matching lines", FindAllViewModel.CappedNote);
        // Ruling R3: the result storage (chunked longs), not process memory, is measured.
        Assert.True(f.FindAll.Results.StorageBytes < 64L << 20, $"{f.FindAll.Results.StorageBytes} bytes");
    });

    [Fact]
    public void NewRun_ReplacesTheResults_WithANewNumbering() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(Log(1_000, 10));
        await f.FindAll.RunAsync(Literal("match"));
        var first = f.FindAll.Results!;
        var firstItems = f.FindAll.Items;
        Assert.Equal(100, first.RowCount);

        await f.FindAll.RunAsync(Literal("line 5"));

        var second = f.FindAll.Results!;
        Assert.NotSame(first, second);
        Assert.NotEqual(first.Version, second.Version);
        Assert.NotSame(firstItems, f.FindAll.Items);
        Assert.Equal(111, second.RowCount);   // 5, 50-59, 500-599
        Assert.Equal(111, f.FindAll.MatchingLines);
        Assert.Equal(5, f.FindAll.Items[0].DocumentLine);
        Assert.Equal(100, first.RowCount);
    });

    [Fact]
    public void InvalidRegex_SetsError_NoResults() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(Log(100, 10));
        await f.FindAll.RunAsync(new SearchQuery("match(", SearchMode.Regex));
        Assert.Contains("Invalid regular expression", f.FindAll.Error);
        Assert.Equal(0, f.FindAll.MatchingLines);
        Assert.False(f.FindAll.IsSearching);
    });

    [Fact]
    public void Preview_IsLoadedLazily_AroundTheFirstHit() => HeadlessApp.RunAsync(async () =>
    {
        var log = new TempLog("short match line\n" + new string('x', 10_000) + " the match is here " + new string('y', 5_000) + "\n");
        await using var f = await Fixture.OpenAsync(log);
        await f.FindAll.RunAsync(Literal("match"));
        Assert.Equal(2, f.FindAll.Items.Count);

        var shortItem = f.FindAll.Items[0];
        var longItem = f.FindAll.Items[1];
        _ = shortItem.Preview;   // reading it (a binding) starts the load
        _ = longItem.Preview;
        await Poll.UntilAsync(() => shortItem.Preview is not null && longItem.Preview is not null, "previews");

        Assert.Equal("short match line", shortItem.Preview);
        Assert.True(longItem.Preview!.Length <= FindAllViewModel.MaxPreviewChars);
        Assert.Contains("x the match is here y", longItem.Preview);
        Assert.StartsWith("…", longItem.Preview);
        Assert.EndsWith("…", longItem.Preview);
        Assert.Same(longItem, f.FindAll.Items[1]);   // realized items are kept, not reloaded
    });

    [Fact]
    public void MakePreview_KeepsShortLines_MapsControlChars_CutsLongOnes()
    {
        Assert.Equal("a␀b c", FindAllViewModel.MakePreview("a\0b\tc", 0, 1));
        string text = new string('a', 1000) + "HIT" + new string('b', 1000);
        string p = FindAllViewModel.MakePreview(text, 1000, 3);
        Assert.True(p.Length <= FindAllViewModel.MaxPreviewChars);
        Assert.Contains("aHITb", p);
        string atEnd = FindAllViewModel.MakePreview(text, 2000, 3);
        Assert.EndsWith("b", atEnd);
        Assert.True(atEnd.Length <= FindAllViewModel.MaxPreviewChars);
        Assert.StartsWith("a", FindAllViewModel.MakePreview(text, 0, 1));
    }

    // ---- Through the tab and its views ----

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

    private static async Task<(DocumentViewModel Vm, Window Window, LogTextView View)> ShowAsync(TempLog log)
    {
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await vm.Document.WaitForIndexAsync(Ct);
        var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = vm } };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        long lines = vm.Document.LineCount;
        await RenderUntilAsync(window, () => view.Viewport.RowCount == lines && view.LastFrame.TextRows > 0, "first frame");
        return (vm, window, view);
    }

    private static bool InView(LogTextView view, long row) =>
        row >= view.Viewport.TopRow && row < view.Viewport.TopRow + view.Viewport.VisibleRows;

    [Fact]
    public void Filter_ShowsOnlyMatchingLines_WithRealLineNumbers_AndKeepsTheCurrentLineInView() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100_000, 10);
        var (vm, window, view) = await ShowAsync(log);
        await using var _ = vm;
        view.ScrollToRow(4990, ScrollAlign.Top);
        view.Select(new TextPosition(5000, 2), new TextPosition(5000, 2), reveal: false);
        await RenderUntilAsync(window, () => view.LastFrame.FirstRow == 4990, "scrolled");

        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal(10_000, vm.FindAll.MatchingLines);
        Assert.True(vm.FindAll.IsOpen);

        vm.FilterEnabled = true;
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0 && view.Rows == vm.FindAll.Results, "filtered frame");
        Assert.Same(vm.FindAll.Results, vm.Rows);
        Assert.Equal(10_000, view.Viewport.RowCount);
        // Line 5000 is hidden: the caret goes to the nearest shown line after it (5009 = row 500), kept in view.
        Assert.Equal(new TextPosition(500, 0), view.Selection.Caret);
        Assert.True(InView(view, 500), $"top {view.Viewport.TopRow}");
        Assert.Equal(6, view.GutterDigits);   // real line numbers (up to 100,000), not row numbers (10,000)

        // Selection in the filtered view maps through the document line when the filter is turned off.
        view.Select(new TextPosition(700, 2), new TextPosition(700, 4), reveal: true);
        await RenderUntilAsync(window, () => InView(view, 700), "row 700");
        vm.FilterEnabled = false;
        await RenderUntilAsync(window, () => view.Rows == vm.Rows && view.LastFrame.TextRows > 0, "unfiltered frame");
        Assert.IsType<DocumentRowSource>(vm.Rows);
        Assert.Equal(new TextPosition(7009, 2), view.Selection.Anchor);
        Assert.Equal(new TextPosition(7009, 4), view.Selection.Caret);
        Assert.True(InView(view, 7009), $"top {view.Viewport.TopRow}");
        window.Close();
    });

    [Fact]
    public void AFindAllWithNoMatches_WhileFiltered_TurnsTheFilterOff_AndKeepsTheCaretLine() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100_000, 10);
        var (vm, window, view) = await ShowAsync(log);
        await using var _ = vm;
        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);
        vm.FilterEnabled = true;
        await RenderUntilAsync(window, () => view.Rows == vm.FindAll.Results && view.LastFrame.TextRows > 0, "filtered frame");
        view.Select(new TextPosition(500, 2), new TextPosition(500, 4), reveal: true);   // line 5009
        await RenderUntilAsync(window, () => InView(view, 500), "row 500");

        vm.Search.Pattern = "no such text";
        await vm.RunFindAllCommand.ExecuteAsync(null);

        Assert.Equal(0, vm.FindAll.MatchingLines);
        Assert.False(vm.FilterEnabled);   // spec: no results, no filter (never a blank view)
        Assert.IsType<DocumentRowSource>(vm.Rows);
        await RenderUntilAsync(window, () => view.Rows == vm.Rows && view.LastFrame.TextRows > 0, "unfiltered frame");
        Assert.Equal(new TextPosition(5009, 2), view.Selection.Anchor);
        Assert.Equal(new TextPosition(5009, 4), view.Selection.Caret);
        Assert.True(InView(view, 5009), $"top {view.Viewport.TopRow}");
        window.Close();
    });

    [Fact]
    public void ActivatingAHitBeyondTheDisplayCap_PutsTheCaretAtTheTruncationMarker() => HeadlessApp.RunAsync(async () =>
    {
        // Line 1: 70,000 'x' then "match" — the hit is past the 64 KiB display cap.
        using var log = new TempLog("first\n" + new string('x', 70_000) + " match\nlast\n");
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await using var _ = vm;
        await vm.Document.WaitForIndexAsync(Ct);
        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.FindAll.MatchingLines);

        await vm.FindAll.ActivateAsync(vm.FindAll.Items[0]);

        int shown = vm.Document.GetLine(1, VisibleLineCache.MaxDisplayBytes).Text.Length;
        Assert.Equal(VisibleLineCache.MaxDisplayBytes, shown);   // ASCII: one char per byte, cut at the cap
        Assert.Equal(new TextPosition(1, shown), vm.SelectionAnchor);
        Assert.Equal(new TextPosition(1, shown), vm.SelectionCaret);
    });

    [Fact]
    public void ActivatingAResult_CentersItsLine_AndSelectsTheHit_InBothViews() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100_000, 10);
        var (vm, window, view) = await ShowAsync(log);
        await using var _ = vm;
        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);

        await vm.FindAll.ActivateAsync(vm.FindAll.Items[700]);
        HeadlessApp.Capture(window);
        Assert.Equal(new TextPosition(7009, 10), view.Selection.Anchor);
        Assert.Equal(new TextPosition(7009, 15), view.Selection.Caret);
        Assert.Equal(7009 - (view.Viewport.VisibleRows - 1) / 2, view.Viewport.TopRow);

        vm.FilterEnabled = true;
        HeadlessApp.Capture(window);
        await vm.FindAll.ActivateAsync(vm.FindAll.Items[3000]);
        HeadlessApp.Capture(window);
        Assert.Equal(new TextPosition(3000, 11), view.Selection.Anchor);   // line 30009
        Assert.Equal(3000 - (view.Viewport.VisibleRows - 1) / 2, view.Viewport.TopRow);
        vm.FilterEnabled = false;

        // Enter on a result in the panel.
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ResultList");
        await RenderUntilAsync(window, () => list.ContainerFromIndex(0) is not null, "result list");
        list.SelectedIndex = 4;
        list.ContainerFromIndex(4)!.Focus();
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await Poll.UntilAsync(() => view.Selection.Anchor == new TextPosition(49, 8), "line 49 selected");
        Assert.Equal(new TextPosition(49, 13), view.Selection.Caret);

        // Double-click on another result.
        var item = list.ContainerFromIndex(2)!;
        var point = item.TranslatePoint(new Point(20, item.Bounds.Height / 2), window)!.Value;
        for (int click = 0; click < 2; click++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
        await Poll.UntilAsync(() => view.Selection.Anchor == new TextPosition(29, 8), "line 29 selected");
        Assert.Equal(29 - (view.Viewport.VisibleRows - 1) / 2, view.Viewport.TopRow);
        window.Close();
    });

    [Fact]
    public void ChangingTheQuery_CancelsARunningFindAll() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100_000, 10);
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await using var _ = vm;
        await vm.Document.WaitForIndexAsync(Ct);
        vm.Search.Pattern = "match";

        var run = vm.RunFindAllCommand.ExecuteAsync(null);   // the search itself runs on the thread pool
        Assert.True(vm.FindAll.IsSearching);
        vm.Search.Pattern = "something else";
        Assert.False(vm.FindAll.IsSearching);
        await run;
        Assert.StartsWith("Cancelled", vm.FindAll.Summary);
        Assert.Equal("match", vm.FindAll.Query?.Pattern);   // the results found so far stay, with their query
    });

    [Fact]
    public void AltEnter_RunsFindAllWithTheSearchBarQuery() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000, 10);
        var main = new MainWindowViewModel();
        var tab = await main.OpenFileAsync(log.Path);
        Assert.NotNull(tab);
        await tab!.Document.WaitForIndexAsync(Ct);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");
        view.Focus();
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        Dispatcher.UIThread.RunJobs();
        window.KeyTextInput("match");

        window.KeyPress(Key.Enter, RawInputModifiers.Alt, PhysicalKey.Enter, null);
        await Poll.UntilAsync(() => tab.FindAll.MatchingLines == 100 && !tab.FindAll.IsSearching, "find all");
        Assert.True(tab.FindAll.IsOpen);
        Assert.Equal("match", tab.FindAll.Query?.Pattern);
        window.Close();
    });

    [Fact]
    public void Reload_DropsTheResults_AndTheFilter() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000, 10);
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await using var _ = vm;
        await vm.Document.WaitForIndexAsync(Ct);
        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);
        vm.FilterEnabled = true;
        Assert.IsType<FilteredRowSource>(vm.Rows);

        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.Reloaded, 0, 0));

        Assert.False(vm.FilterEnabled);
        Assert.IsType<DocumentRowSource>(vm.Rows);
        Assert.Null(vm.FindAll.Results);
        Assert.Empty(vm.FindAll.Items);
        Assert.Equal(0, vm.FindAll.MatchingLines);
    });

    [Fact]
    public void Filter_CannotBeEnabledWithoutResults() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100, 10);
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await using var _ = vm;
        vm.FilterEnabled = true;
        Assert.False(vm.FilterEnabled);
        Assert.IsType<DocumentRowSource>(vm.Rows);
    });

    /// <summary>Timing: one at a time, apart from the parallel tests (<see cref="SerialCollection"/>).</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing
    {
        [Fact]
        [Trait("Category", "Timing")]
        public void Cancel_MidRun_StopsWithin200ms() => HeadlessApp.RunAsync(async () =>
        {
            // 64 KiB chunks read with a 10 ms delay each: the search takes seconds and can be cancelled midway.
            await using var f = await Fixture.OpenAsync(Log(1_000_000, 1000, " needle7"), TimeSpan.FromMilliseconds(10));
            var run = f.FindAll.RunAsync(new SearchQuery(@"ne+dle\d", SearchMode.Regex));
            await Poll.UntilAsync(() => f.FindAll.MatchingLines > 0, "first results");
            Assert.True(f.FindAll.IsSearching, "the search ended before it could be cancelled");

            var sw = Stopwatch.StartNew();
            f.FindAll.Cancel();
            await run;
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 200, $"cancel took {sw.ElapsedMilliseconds} ms");
            Assert.False(f.FindAll.IsSearching);
            long count = f.FindAll.Results!.RowCount;
            Assert.InRange(count, 1, 999);
            await Task.Delay(300, Ct);
            Assert.Equal(count, f.FindAll.Results.RowCount);   // nothing is added after the cancel
            Assert.StartsWith("Cancelled", f.FindAll.Summary);
        });
    }
}
