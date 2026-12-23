using System.Text;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Folding;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Folding with the real window (M5 Task 4): the text view keeps the selection the tab sets after a fold
/// change, and the fold key bindings and the Ctrl+K chord reach the selected tab.</summary>
public sealed class FoldingWindowTests : IDisposable
{
    /// <summary>Formatted: 0 {, 1 "a": [, 2 1,, 3 2, 4 ], 5 "b": [, 6 3,, 7 4, 8 ], 9 "c": 5, 10 }.</summary>
    private const string TwoArrays = "{\"a\":[1,2],\"b\":[3,4],\"c\":5}\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-foldw-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The formatted view of <paramref name="content"/> in a shown window, its copy and depths complete.</summary>
    private async Task<(MainWindow Window, MainWindowViewModel Main, DocumentViewModel Tab, LogTextView View)> OpenAsync(
        string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        var main = new MainWindowViewModel { Settings = new() };
        var source = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(source);
        await source.FormatReady;
        await source.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var tab = main.SelectedTab!;
        var session = tab.Session!;
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        long lines = session.Records is { Count: > 0 } records ? records.RangeOf(records.Count - 1) is var (first, count) ? first + count : 0 : 1;
        await Poll.UntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return tab.Document.IsIndexComplete && tab.Document.LineCount >= lines && tab.Depths is { } d && d.Count == tab.Document.LineCount;
        }, "the copy and its depths");
        var window = new MainWindow { DataContext = main };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var view = window.GetVisualDescendants().OfType<LogTextView>().First(v => v.IsEffectivelyVisible);
        Assert.Same(tab.Rows, view.Rows);
        return (window, main, tab, view);
    }

    /// <summary>Renders until the posted refreshes ran (the view syncs its rows there).</summary>
    private static async Task RenderAsync(MainWindow window)
    {
        for (int i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            HeadlessApp.Capture(window);
            await Task.Delay(10, Ct);
        }
    }

    private static async Task CloseAsync(MainWindow window, MainWindowViewModel main)
    {
        window.Close();
        await main.CloseAllAsync();
    }

    [Fact]
    public void FindNext_IntoCollapsedNode_TheViewSelectsTheMatch() => HeadlessApp.RunAsync(async () =>
    {
        var text = string.Concat(Enumerable.Range(0, 100).Select(i => $"{{\"i\":{i}}}\n"));
        var (window, main, tab, view) = await OpenAsync("l.jsonl", text);
        tab.CollapseToLevelCommand.Execute(1);
        await RenderAsync(window);
        long line = tab.CopyRecords!.RangeOf(50).First + 1;   // "  \"i\": 50"

        tab.Search.Pattern = "\"i\": 50";
        await tab.Search.FindNextAsync();
        await RenderAsync(window);
        Assert.Same(tab.Folding, view.Rows);
        Assert.Equal(view.Rows!.Version, tab.Rows.Version);
        Assert.Equal(line, view.Rows.DocumentLine(view.Selection.Caret.Row));
        Assert.Equal(2, view.Selection.Anchor.CharIndex);
        Assert.Equal(view.Selection.Caret, tab.SelectionCaret);
        await CloseAsync(window, main);
    });

    [Fact]
    public void SecondCollapse_TheViewKeepsTheCaretLine() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, tab, view) = await OpenAsync("x.json", TwoArrays);
        tab.ToggleFold(1);   // rows: 0, 1, 5, 6, 7, 8, 9, 10
        await RenderAsync(window);
        view.Select(new TextPosition(6, 2), new TextPosition(6, 2), reveal: true);   // line 9 "  \"c\": 5"
        Assert.Equal(9, tab.Rows.DocumentLine(tab.SelectionCaret.Row));

        tab.ToggleFold(5);   // rows: 0, 1, 5, 9, 10
        await RenderAsync(window);
        Assert.Equal(new TextPosition(3, 2), view.Selection.Caret);
        Assert.Equal(9, view.Rows!.DocumentLine(view.Selection.Caret.Row));
        Assert.Equal(view.Selection.Caret, tab.SelectionCaret);
        await CloseAsync(window, main);
    });

    [Theory]
    [InlineData(Key.OemOpenBrackets, PhysicalKey.BracketLeft, Key.OemCloseBrackets, PhysicalKey.BracketRight)]
    [InlineData(Key.OemMinus, PhysicalKey.Minus, Key.OemPlus, PhysicalKey.Equal)]
    [InlineData(Key.Subtract, PhysicalKey.NumPadSubtract, Key.Add, PhysicalKey.NumPadAdd)]
    public void FoldKeys_CollapseAndExpand(Key collapse, PhysicalKey collapsePhysical, Key expand, PhysicalKey expandPhysical) =>
        HeadlessApp.RunAsync(async () =>
        {
            var (window, main, tab, view) = await OpenAsync("x.json", TwoArrays);
            view.Select(new TextPosition(1, 0), new TextPosition(1, 0), reveal: true);

            window.KeyPress(collapse, RawInputModifiers.Control | RawInputModifiers.Shift, collapsePhysical, null);
            await Poll.UntilAsync(() => tab.Folding is { } f && f.MarkerOf(1) == FoldMarker.Collapsed, "the collapse");
            await RenderAsync(window);
            Assert.Equal(1, view.Rows!.DocumentLine(view.Selection.Caret.Row));

            window.KeyPress(expand, RawInputModifiers.Control | RawInputModifiers.Shift, expandPhysical, null);
            await Poll.UntilAsync(() => tab.Folding is null, "the expand");
            await CloseAsync(window, main);
        });

    /// <summary>Depths whose lines from <paramref name="held"/> on are read off the UI thread only once
    /// <see cref="Release"/> was called (the background scan waits there), so a scan that has not reached a line yet is
    /// certain. The UI thread's reads (the drawn rows' fold markers, Ruling M5-2) are not held.</summary>
    private sealed class HeldDepths(IDepthSource inner, long held) : IDepthSource, IDisposable
    {
        private readonly ManualResetEventSlim _released = new();

        public long Count => inner.Count;

        public bool IsComplete => inner.IsComplete;

        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public int Read(long firstLine, Span<byte> into)
        {
            if (firstLine + into.Length > held && !Dispatcher.UIThread.CheckAccess()) _released.Wait(TimeSpan.FromSeconds(30));
            return inner.Read(firstLine, into);
        }

        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
            (inner as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void CtrlK_ThenDigit_LargeView_TheViewKeepsTheCaretRecord() => HeadlessApp.RunAsync(async () =>
    {
        // 25,000 records of 4 lines: 100,000 lines; the scan beyond the first block waits until released.
        var text = string.Concat(Enumerable.Range(0, 25_000).Select(i => $"{{\"i\":{i}}}\n"));
        var (window, main, tab, view) = await OpenAsync("big.jsonl", text);
        var depths = new HeldDepths(new CopyDepthSource(tab.Document.Path + ".depth", tab.Document, () => true), 64 * 1024);
        tab.UseDepthsForTest(depths);
        long line = tab.CopyRecords!.RangeOf(24_000).First + 1;   // inside record 24,000
        view.Focus();
        view.Select(new TextPosition(line, 0), new TextPosition(line, 0), reveal: true);
        await RenderAsync(window);
        Assert.True(view.IsKeyboardFocusWithin);
        Assert.Equal(line, tab.Rows.DocumentLine(tab.SelectionCaret.Row));

        window.KeyPress(Key.K, RawInputModifiers.Control, PhysicalKey.K, "k");
        window.KeyPress(Key.D1, RawInputModifiers.None, PhysicalKey.Digit1, "1");
        Assert.NotNull(tab.Folding);
        Assert.True(tab.Folding!.ScanProgress < 1);   // the caret's record is not scanned yet
        await RenderAsync(window);
        depths.Release();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (view.Selection.Caret.Row != 24_000)
        {
            Assert.True(DateTime.UtcNow < deadline, $"the view's caret on record 24,000 (at row {view.Selection.Caret.Row})");
            await RenderAsync(window);
        }
        Assert.Same(tab.Folding, view.Rows);
        Assert.Equal(line - 1, view.Rows!.DocumentLine(view.Selection.Caret.Row));
        Assert.Equal(view.Selection.Caret, tab.SelectionCaret);
        await CloseAsync(window, main);
    });

    [Fact]
    public void CtrlK_ThenDigit_CollapsesToLevel() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, tab, _) = await OpenAsync("x.json", TwoArrays);

        window.KeyPress(Key.K, RawInputModifiers.Control, PhysicalKey.K, "k");
        window.KeyPress(Key.D2, RawInputModifiers.None, PhysicalKey.Digit2, "2");
        Assert.Equal(1, tab.Folding?.State.Level);
        Assert.Equal(5, tab.Rows.RowCount);   // 0, 1, 5, 9, 10

        window.KeyPress(Key.K, RawInputModifiers.Control, PhysicalKey.K, "k");
        window.KeyPress(Key.D0, RawInputModifiers.None, PhysicalKey.Digit0, "0");
        Assert.Null(tab.Folding);
        await CloseAsync(window, main);
    });
}
