using LogLens.Core.Viewing;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Find next/previous (spec §8 search bar): order, wrap-around, errors, cancellation, the selection and the
/// viewport reveal, and the keyboard shortcuts.</summary>
public sealed class SearchViewModelTests
{
    /// <summary>A search view model over a real document with an in-memory selection (no view).</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TempLog? _log;
        private readonly IDisposable? _doc;
        private readonly DocumentRowSource? _rows;

        public Fixture(ITextDocument doc, IRowSource rows, TempLog? log = null)
        {
            _log = log;
            _doc = doc as IDisposable;
            _rows = rows as DocumentRowSource;
            Search = new SearchViewModel(doc, () => rows, () => (Anchor, Caret), (a, c) => { Anchor = a; Caret = c; Selections++; },
                Status);
        }

        public static async Task<Fixture> OpenAsync(string text)
        {
            var log = new TempLog(text);
            var doc = LogDocument.Open(log.Path, new LogDocumentOptions { MonitorChanges = false });
            await doc.WaitForIndexAsync();
            return new Fixture(doc, new DocumentRowSource(doc), log);
        }

        public StatusBarViewModel Status { get; } = new();
        public SearchViewModel Search { get; }
        public TextPosition Anchor { get; set; }
        public TextPosition Caret { get; set; }
        public int Selections { get; private set; }

        public (long Row, int Start, int End) Selected => (Anchor.Row, Anchor.CharIndex, Caret.CharIndex);

        public ValueTask DisposeAsync()
        {
            Search.Cancel();
            _rows?.Dispose();
            _doc?.Dispose();
            _log?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private const string ThreeLines = "alpha error one error\nnothing here\nerror two\n";

    [Fact]
    public void FindNext_GoesThroughHitsInOrder_WithinAndAcrossLines_ThenWraps() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        f.Search.Pattern = "error";

        await f.Search.FindNextAsync();
        Assert.Equal((0L, 6, 11), f.Selected);
        Assert.Null(f.Search.Message);
        await f.Search.FindNextAsync();
        Assert.Equal((0L, 16, 21), f.Selected);
        await f.Search.FindNextAsync();
        Assert.Equal((2L, 0, 5), f.Selected);
        Assert.Null(f.Search.Message);

        await f.Search.FindNextAsync();
        Assert.Equal((0L, 6, 11), f.Selected);
        Assert.Equal(SearchViewModel.WrappedMessage, f.Search.Message);
        Assert.Equal("Search wrapped", f.Status.Search);

        await f.Search.FindNextAsync();
        Assert.Equal((0L, 16, 21), f.Selected);
        Assert.Null(f.Search.Message);
        Assert.Null(f.Status.Search);
        Assert.False(f.Search.IsSearching);
    });

    [Fact]
    public void FindPrevious_GoesBackwards_AndWrapsToTheLastHit() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        f.Search.Pattern = "error";
        f.Anchor = f.Caret = new TextPosition(0, 6);   // caret before the first hit

        await f.Search.FindPreviousAsync();
        Assert.Equal((2L, 0, 5), f.Selected);
        Assert.Equal(SearchViewModel.WrappedMessage, f.Search.Message);
        await f.Search.FindPreviousAsync();
        Assert.Equal((0L, 16, 21), f.Selected);
        Assert.Null(f.Search.Message);
        await f.Search.FindPreviousAsync();
        Assert.Equal((0L, 6, 11), f.Selected);
        await f.Search.FindNextAsync();
        Assert.Equal((0L, 16, 21), f.Selected);
    });

    [Fact]
    public void FindNext_StartsAtTheCaret() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        f.Search.Pattern = "error";
        f.Anchor = f.Caret = new TextPosition(1, 3);

        await f.Search.FindNextAsync();
        Assert.Equal((2L, 0, 5), f.Selected);
    });

    [Fact]
    public void NotFound_SetsMessage_KeepsSelection() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        f.Anchor = f.Caret = new TextPosition(1, 2);
        f.Search.Pattern = "zzz";

        await f.Search.FindNextAsync();
        Assert.Equal(SearchViewModel.NotFoundMessage, f.Search.Message);
        Assert.Equal("Not found", f.Status.Search);
        Assert.Equal(0, f.Selections);
        Assert.Equal(new TextPosition(1, 2), f.Caret);
    });

    [Fact]
    public void InvalidRegex_SetsError_NoSearch_ClearedByTheNextEdit() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        f.Search.Regex = true;
        f.Search.Pattern = "error(";

        await f.Search.FindNextAsync();
        Assert.NotNull(f.Search.Error);
        Assert.Contains("Invalid regular expression", f.Search.Error);
        Assert.Equal(0, f.Selections);
        Assert.Null(f.Search.Message);
        Assert.Null(f.Search.Highlighter);

        f.Search.Pattern = "e(r+)or";
        Assert.Null(f.Search.Error);
        await f.Search.FindNextAsync();
        Assert.Equal((0L, 6, 11), f.Selected);
        Assert.NotNull(f.Search.Highlighter);
    });

    [Fact]
    public void WholeWord_And_MatchCase_AreApplied() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync("errors ERR err\n");
        f.Search.Pattern = "err";
        f.Search.WholeWord = true;

        await f.Search.FindNextAsync();
        Assert.Equal((0L, 7, 10), f.Selected);   // case-insensitive by default
        f.Search.MatchCase = true;
        await f.Search.FindNextAsync();
        Assert.Equal((0L, 11, 14), f.Selected);
        await f.Search.FindNextAsync();
        Assert.Equal((0L, 11, 14), f.Selected);
        Assert.Equal(SearchViewModel.WrappedMessage, f.Search.Message);
    });

    [Fact]
    public void EmptyPattern_DoesNothing() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        await f.Search.FindNextAsync();
        Assert.Equal(0, f.Selections);
        Assert.Null(f.Search.Error);
        Assert.Null(f.Search.Message);
    });

    [Fact]
    public void MatchBeyondTheDisplayedPart_PutsTheCaretAtTheTruncationMarker() => HeadlessApp.RunAsync(async () =>
    {
        string longLine = new string('a', 70_000) + "needle";
        await using var f = await Fixture.OpenAsync("first\n" + longLine + "\nlast needle\n");
        f.Search.Pattern = "needle";

        await f.Search.FindNextAsync();
        Assert.Equal(new TextPosition(1, VisibleLineCache.MaxDisplayBytes), f.Anchor);
        Assert.Equal(f.Anchor, f.Caret);
        Assert.Equal(SearchViewModel.BeyondDisplayMessage, f.Search.Message);

        // The next search continues after the hidden match instead of finding it again.
        await f.Search.FindNextAsync();
        Assert.Equal((2L, 5, 11), f.Selected);
        await f.Search.FindPreviousAsync();
        Assert.Equal(new TextPosition(1, VisibleLineCache.MaxDisplayBytes), f.Caret);
    });

    [Fact]
    public void FindNext_OnTheUiThread_NeverBlocksTheDispatcher() => HeadlessApp.RunAsync(async () =>
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(100, gate);
        await using var f = new Fixture(doc, new FakeRowSource(100));
        f.Search.Pattern = "line 7";
        f.Anchor = f.Caret = new TextPosition(7, 0);   // the fake document is searched through its lines only

        var search = f.Search.FindNextAsync();
        Assert.False(search.IsCompleted);
        Assert.True(f.Search.IsSearching);

        bool pumped = false;
        Dispatcher.UIThread.Post(() => pumped = true);
        await Poll.UntilAsync(() => pumped, "a dispatcher job while the search waits");
        Assert.False(search.IsCompleted);

        gate.Set();
        await search;
        Assert.Equal((7L, 0, 6), f.Selected);
        Assert.False(f.Search.IsSearching);
    });

    [Fact]
    public void Cancel_And_NewSearch_CancelTheRunningSearch() => HeadlessApp.RunAsync(async () =>
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(100, gate);
        await using var f = new Fixture(doc, new FakeRowSource(100));
        f.Search.Pattern = "line 7";
        f.Anchor = f.Caret = new TextPosition(7, 0);   // the fake document is searched through its lines only

        var first = f.Search.FindNextAsync();
        f.Search.Cancel();
        gate.Set();
        await first;
        Assert.Equal(0, f.Selections);
        Assert.False(f.Search.IsSearching);
        Assert.Null(f.Search.Message);

        gate.Reset();
        var second = f.Search.FindNextAsync();
        f.Search.Pattern = "line 9";
        f.Anchor = f.Caret = new TextPosition(9, 0);
        var third = f.Search.FindNextAsync();   // replaces the second one
        gate.Set();
        await Task.WhenAll(second, third);
        Assert.Equal(1, f.Selections);
        Assert.Equal((9L, 0, 6), f.Selected);
    });

    [Fact]
    public void CancelledSearch_SwallowsAnyWorkerException() => HeadlessApp.RunAsync(async () =>
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(100, gate);
        await using var f = new Fixture(doc, new FakeRowSource(100));
        f.Search.Pattern = "line 7";
        f.Anchor = f.Caret = new TextPosition(7, 0);

        var search = f.Search.FindNextAsync();
        f.Search.Cancel();   // e.g. the tab is closed or reloaded mid-search
        doc.FailWith = () => new FormatException("unexpected failure of a cancelled search");
        gate.Set();
        await search;        // does not throw: nothing of a cancelled search reaches the app

        Assert.Equal(0, f.Selections);
        Assert.Null(f.Search.Error);
        Assert.Null(f.Search.Message);
        Assert.False(f.Search.IsSearching);
    });

    [Fact]
    public void SlowSearch_ShowsSearchingInTheStatusBar() => HeadlessApp.RunAsync(async () =>
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(100, gate);
        await using var f = new Fixture(doc, new FakeRowSource(100));
        f.Search.Pattern = "line 7";
        f.Anchor = f.Caret = new TextPosition(7, 0);

        var search = f.Search.FindNextAsync();
        await Poll.UntilAsync(() => f.Status.Search == SearchViewModel.SearchingMessage, "searching state");
        gate.Set();
        await search;
        Assert.Null(f.Status.Search);
    });

    [Fact]
    public void SearchingText_ShowsThePercentage()
    {
        Assert.Equal("Searching…", SearchViewModel.SearchingText(-1));
        Assert.Equal("Searching… 0%", SearchViewModel.SearchingText(0));
        Assert.Equal("Searching… 42%", SearchViewModel.SearchingText(0.429));
        Assert.Equal("Searching… 100%", SearchViewModel.SearchingText(1.5));
    }

    [Theory]
    // size 1000, start at 400: forward searches 400→1000, then wrapped 0→400; backward 400→0, then wrapped 1000→400.
    [InlineData(false, false, 400, 0)]
    [InlineData(false, false, 700, 30)]
    [InlineData(false, false, 1000, 60)]
    [InlineData(false, true, 200, 80)]
    [InlineData(false, true, 400, 100)]
    [InlineData(true, false, 100, 30)]
    [InlineData(true, false, 0, 40)]
    [InlineData(true, true, 700, 70)]
    [InlineData(true, true, 400, 100)]
    public void SearchProgress_IsThePartOfTheFileSearched_WrappingIncluded(bool backward, bool wrapped, long offset, int percent)
    {
        var progress = new SearchViewModel.SearchProgress();
        Assert.Equal(-1, progress.Fraction);
        progress.Pass(400, 1000, backward, wrapped).Report(offset);
        Assert.Equal(percent / 100.0, progress.Fraction, 3);
    }

    [Fact]
    public void Close_CancelsAndClearsHighlights() => HeadlessApp.RunAsync(async () =>
    {
        await using var f = await Fixture.OpenAsync(ThreeLines);
        f.Search.OpenCommand.Execute(null);
        Assert.True(f.Search.IsOpen);
        f.Search.Pattern = "zzz";
        await f.Search.FindNextAsync();
        Assert.Equal("Not found", f.Status.Search);
        f.Search.Pattern = "error";
        await f.Search.FindNextAsync();
        Assert.NotNull(f.Search.Highlighter);

        f.Search.CloseCommand.Execute(null);
        Assert.False(f.Search.IsOpen);
        Assert.Null(f.Search.Highlighter);
        Assert.Null(f.Status.Search);
    });

    // ---- Through the real views ----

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

    private static string Lines(int count, int needleLine) =>
        string.Concat(Enumerable.Range(0, count).Select(i => i == needleLine ? $"line {i} the needle here\n" : $"line {i}\n"));

    [Fact]
    public void Match_IsSelectedInTheView_AndRevealedWithMinimalScroll() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Lines(1000, 800));
        await using var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = vm } };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.Viewport.RowCount == 1000 && view.LastFrame.TextRows > 0, "first frame");

        vm.Search.Pattern = "needle";
        await vm.Search.FindNextAsync();

        Assert.Equal(new TextPosition(800, 13), view.Selection.Anchor);
        Assert.Equal(new TextPosition(800, 19), view.Selection.Caret);
        Assert.Equal(800 - view.Viewport.VisibleRows + 1, view.Viewport.TopRow);   // last fully visible row
        Assert.Equal(view.Selection.Caret, vm.SelectionCaret);
        Assert.Same(vm.Search.Highlighter, view.Highlighter);
        window.Close();
    });

    [Fact]
    public void Shortcuts_CtrlF_Enter_ShiftEnter_F3_Esc() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(ThreeLines);
        var main = new MainWindowViewModel();
        var tab = await main.OpenFileAsync(log.Path);
        Assert.NotNull(tab);
        await tab!.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");
        view.Focus();

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(tab.Search.IsOpen);
        var box = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PatternBox");
        Assert.True(box.IsFocused);

        window.KeyTextInput("error");
        Assert.Equal("error", tab.Search.Pattern);
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await Poll.UntilAsync(() => view.Selection.Caret == new TextPosition(0, 11), "first hit (Enter)");
        window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
        await Poll.UntilAsync(() => view.Selection.Caret == new TextPosition(0, 21), "second hit (F3)");
        window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
        await Poll.UntilAsync(() => view.Selection.Caret == new TextPosition(0, 11), "previous hit (Shift+Enter)");
        window.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, null);
        await Poll.UntilAsync(() => view.Selection.Caret == new TextPosition(2, 5), "previous hit, wrapped (Shift+F3)");

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(tab.Search.IsOpen);
        Assert.True(view.IsFocused);
        Assert.Null(view.Highlighter);
        window.Close();
    });
}
