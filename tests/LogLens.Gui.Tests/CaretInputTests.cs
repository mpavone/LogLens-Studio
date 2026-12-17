using LogLens.Core.Viewing;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using LogGen;
using LogLens.Core.Documents;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests;

/// <summary>Caret, selection and copy through the real text view (headless input, real shaping).</summary>
public sealed class CaretInputTests
{
    private sealed class Fixture(TempLog log, LogDocument doc, DocumentRowSource rows, LogTextView view, Window window)
        : IDisposable
    {
        public LogDocument Doc { get; } = doc;
        public LogTextView View { get; } = view;
        public Window Window { get; } = window;

        public void Key(Key key, RawInputModifiers modifiers = RawInputModifiers.None) =>
            Window.KeyPress(key, modifiers, PhysicalKey.None, null);

        public void Dispose()
        {
            Window.Close();
            rows.Dispose();
            Doc.Dispose();
            log.Dispose();
        }
    }

    /// <summary>Opens <paramref name="text"/> in a focused view and renders until its first rows are shaped.</summary>
    private static async Task<Fixture> OpenAsync(string text, int shapedRows = 1)
    {
        var log = new TempLog(text);
        var doc = LogDocument.Open(log.Path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync();
        var rows = new DocumentRowSource(doc);
        var view = new LogTextView { Document = doc, Rows = rows };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        view.Focus();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!Enumerable.Range(0, (int)Math.Min(shapedRows, rows.RowCount)).All(r => view.ShapedLines.TryGet(rows.Version, r, out _)))
        {
            HeadlessApp.Capture(window);
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for the rows to be shaped");
            await Task.Delay(5);
        }
        return new Fixture(log, doc, rows, view, window);
    }

    private static Point TextPoint(LogTextView view, long row, double x) =>
        new(view.GutterWidth + x, (row + 0.5) * view.LineHeight);

    [Fact]
    public void ShiftRightThrice_OnCombiningE_SelectsWholeText() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("éxy\n");
        Assert.Equal(new TextPosition(0, 0), f.View.Selection.Caret);

        for (int i = 0; i < 3; i++) f.Key(Key.Right, RawInputModifiers.Shift);

        Assert.Equal((new TextPosition(0, 0), new TextPosition(0, 4)), f.View.Selection.Ordered);
        Assert.Equal("éxy", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void Right_NeverStopsInsideAClusterOfTheCorpus() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("👩‍💻🇮🇹é한z\n");
        var stops = new List<int>();
        for (int i = 0; i < 6; i++)
        {
            f.Key(Key.Right);
            stops.Add(f.View.Selection.Caret.CharIndex);
        }
        Assert.Equal([5, 9, 11, 14, 15, 15], stops);
        f.Key(Key.Left);
        Assert.Equal(14, f.View.Selection.Caret.CharIndex);
    });

    [Fact]
    public void CtrlA_ThenCopy_ThreeLines() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("a\nb\nc\n");
        f.Key(Key.A, RawInputModifiers.Control);
        Assert.Equal("a\nb\nc", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void Copy_RaisesCopyEndedWhenDone() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("a\nb\nc\n");
        int ended = 0;
        f.View.CopyEnded += (_, _) => ended++;
        f.Key(Key.A, RawInputModifiers.Control);

        await f.View.CopyAsync();
        Assert.Equal(1, ended);

        var pending = f.View.GetSelectedTextAsync(CancellationToken.None);
        f.View.CancelCopy();
        Assert.Null(await pending);
        Assert.Equal(2, ended);
    });

    [Fact]
    public void CtrlC_PutsSelectionOnClipboard() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("a\nb\nc\n");
        f.Key(Key.A, RawInputModifiers.Control);
        f.Key(Key.C, RawInputModifiers.Control);
        var clipboard = TopLevel.GetTopLevel(f.View)!.Clipboard!;
        string? text = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (text != "a\nb\nc" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            text = await clipboard.TryGetTextAsync();
        }
        Assert.Equal("a\nb\nc", text);
    });

    [Fact]
    public void PartialSelectionAcrossLines_CopiesFromCaretToCaret() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("alpha\nbeta\ngamma\n", shapedRows: 3);
        f.Key(Key.Right);
        f.Key(Key.Right);                                    // (0,2)
        f.Key(Key.Down, RawInputModifiers.Shift);
        f.Key(Key.Down, RawInputModifiers.Shift);            // (2,2)
        f.Key(Key.Right, RawInputModifiers.Shift);           // (2,3)
        Assert.Equal("pha\nbeta\ngam", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void CopyOfTruncatedLine_ReturnsFullLine() => HeadlessApp.RunAsync(async () =>
    {
        string longLine = new string('x', 100_000) + "END";
        using var f = await OpenAsync(longLine + "\nshort\n");
        Assert.True(f.View.ShapedLines.TryGet(f.View.Rows!.Version, 0, out var shaped));
        Assert.True(shaped.MarkerStart > 0);

        f.Key(Key.A, RawInputModifiers.Control);
        Assert.Equal(longLine + "\nshort", await f.View.GetSelectedTextAsync(CancellationToken.None));

        // From the line start to the start of the next line: the whole line and its line break.
        f.Key(Key.Home, RawInputModifiers.Control);
        f.Key(Key.Down, RawInputModifiers.Shift);
        Assert.Equal(new TextPosition(1, 0), f.View.Selection.Caret);
        Assert.Equal(longLine + "\n", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void End_OnTruncatedLine_StopsAtMarker_AndCopiesFullLine() => HeadlessApp.RunAsync(async () =>
    {
        string longLine = new string('x', 100_000) + "END";
        using var f = await OpenAsync(longLine + "\nshort\n");
        Assert.True(f.View.ShapedLines.TryGet(f.View.Rows!.Version, 0, out var shaped));

        f.Key(Key.End, RawInputModifiers.Shift);
        Assert.Equal(shaped.MarkerStart, f.View.Selection.Caret.CharIndex);
        f.Key(Key.Right, RawInputModifiers.Shift);           // never past the marker on this row: next row
        Assert.Equal(new TextPosition(1, 0), f.View.Selection.Caret);
        f.Key(Key.Left, RawInputModifiers.Shift);
        Assert.Equal(new TextPosition(0, shaped.MarkerStart), f.View.Selection.Caret);
        // The end of the displayed part of a truncated line stands for the end of the full line.
        Assert.Equal(longLine, await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void CopyOver64MB_ReturnsNull_AndRaisesCopyTooLarge() => HeadlessApp.RunAsync(async () =>
    {
        // 36,000 lines of 1,000 chars: 36 M chars = 72 MB of UTF-16, over the 64 MB clipboard limit.
        var sb = new StringBuilder(36_000 * 1_001);
        string line = new string('y', 1_000);
        for (int i = 0; i < 36_000; i++) sb.Append(line).Append('\n');
        using var f = await OpenAsync(sb.ToString());
        int raised = 0;
        f.View.CopyTooLarge += (_, _) => raised++;

        f.Key(Key.A, RawInputModifiers.Control);
        Assert.Null(await f.View.GetSelectedTextAsync(CancellationToken.None));
        Assert.Equal(1, raised);
    });

    [Fact]
    public void Click_PlacesCaret_ShiftClickExtends_DoubleClickSelectsWord() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("hello brave world\nsecond\n", shapedRows: 2);
        double cw = f.View.CharWidth;

        f.Window.MouseDown(TextPoint(f.View, 0, 6.2 * cw), MouseButton.Left);
        f.Window.MouseUp(TextPoint(f.View, 0, 6.2 * cw), MouseButton.Left);
        Assert.Equal(new TextPosition(0, 6), f.View.Selection.Caret);
        Assert.True(f.View.Selection.IsEmpty);

        f.Window.MouseDown(TextPoint(f.View, 1, 3 * cw), MouseButton.Left, RawInputModifiers.Shift);
        f.Window.MouseUp(TextPoint(f.View, 1, 3 * cw), MouseButton.Left, RawInputModifiers.Shift);
        Assert.Equal((new TextPosition(0, 6), new TextPosition(1, 3)), f.View.Selection.Ordered);

        var p = TextPoint(f.View, 0, 13.5 * cw);
        f.Window.MouseDown(p, MouseButton.Left);
        f.Window.MouseUp(p, MouseButton.Left);
        f.Window.MouseDown(p, MouseButton.Left);
        f.Window.MouseUp(p, MouseButton.Left);
        Assert.Equal("world", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void Drag_ExtendsSelection() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("0123456789\n", shapedRows: 1);
        double cw = f.View.CharWidth;
        f.Window.MouseDown(TextPoint(f.View, 0, 2 * cw), MouseButton.Left);
        f.Window.MouseMove(TextPoint(f.View, 0, 7 * cw));
        f.Window.MouseUp(TextPoint(f.View, 0, 7 * cw), MouseButton.Left);
        Assert.Equal("23456", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void CtrlRight_MovesByWord_ShiftHomeSelectsToLineStart() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("foo.bar baz\n");
        f.Key(Key.Right, RawInputModifiers.Control);
        f.Key(Key.Right, RawInputModifiers.Control);
        f.Key(Key.Right, RawInputModifiers.Control);
        Assert.Equal(8, f.View.Selection.Caret.CharIndex);
        f.Key(Key.Home, RawInputModifiers.Shift);
        Assert.Equal("foo.bar ", await f.View.GetSelectedTextAsync(CancellationToken.None));
    });

    [Fact]
    public void Right_OnBidiLine_MovesInVisualOrder() => HeadlessApp.RunAsync(async () =>
    {
        string text = UnicodeCorpus.Samples.First(s => s.Name == "hebrew-mixed").Text;   // "WARN שגיאה 17"
        using var f = await OpenAsync(text + "\n");
        var xs = new List<double> { f.View.CaretBounds!.Value.X };
        var indexes = new List<int> { 0 };
        for (int i = 0; i < text.Length + 2 && f.View.Selection.Caret.Row == 0; i++)
        {
            var before = f.View.Selection.Caret;
            f.Key(Key.Right);
            if (f.View.Selection.Caret == before || f.View.Selection.Caret.Row != 0) break;   // at the visual end
            xs.Add(f.View.CaretBounds!.Value.X);
            indexes.Add(f.View.Selection.Caret.CharIndex);
        }
        // The caret moves right on screen at every step...
        for (int i = 1; i < xs.Count; i++) Assert.True(xs[i] > xs[i - 1], $"step {i}: x {xs[i]} <= {xs[i - 1]}");
        // ...so inside the right-to-left word the logical index goes down.
        Assert.Contains(indexes.Zip(indexes.Skip(1)), p => p.Second < p.First);
        Assert.True(indexes.Distinct().Count() >= text.Length - 1, string.Join(",", indexes));
    });

    [Fact]
    public void SelectionChange_CancelsInFlightCopy() => HeadlessApp.RunAsync(async () =>
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(1_000, gate);
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(1_000) };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            view.Selection.SelectAll(1_000);
            long before = doc.Reads;
            var copy = view.GetSelectedTextAsync(CancellationToken.None);
            await Poll.UntilAsync(() => doc.Reads > before, "the copy to start reading");
            view.Selection.MoveTo(new TextPosition(0, 1), extend: false);
            gate.Set();
            Assert.Null(await copy);
        }
        finally
        {
            gate.Set();
            window.Close();
        }
    });

    [Fact]
    public void Escape_CancelsInFlightCopy() => HeadlessApp.RunAsync(async () =>
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(1_000, gate);
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(1_000) };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        view.Focus();
        try
        {
            view.Selection.SelectAll(1_000);
            long before = doc.Reads;
            var copy = view.GetSelectedTextAsync(CancellationToken.None);
            await Poll.UntilAsync(() => doc.Reads > before, "the copy to start reading");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            gate.Set();
            Assert.Null(await copy);
            Assert.False(view.Selection.IsEmpty);   // Escape cancels the copy, it keeps the selection
        }
        finally
        {
            gate.Set();
            window.Close();
        }
    });

    /// <summary>Blocks the UI thread until <paramref name="reads"/> reports at least <paramref name="count"/>, then a
    /// little longer, so the background build has completed but its UI continuation has not run yet.</summary>
    private static void WaitForBuildBlockingUi(Func<long> reads, long count)
    {
        Assert.True(SpinWait.SpinUntil(() => reads() >= count, TimeSpan.FromSeconds(10)), "build did not read");
        Thread.Sleep(100);
    }

    [Fact]
    public void CancelAfterBuildCompleted_BeforeContinuation_ReturnsNull_NoCopyTooLarge() => HeadlessApp.RunAsync(async () =>
    {
        // 100 lines of 4 MB: refused by the pre-check after two 0-byte reads (view not attached: no line cache reads).
        var doc = new ScriptedDocument(100, 4_000_000);
        var view = new LogTextView { Document = doc, Rows = new SteppedRows(100) };
        int tooLarge = 0;
        view.CopyTooLarge += (_, _) => tooLarge++;
        view.Selection.SelectAll(100);

        var copy = view.GetSelectedTextAsync(CancellationToken.None);
        WaitForBuildBlockingUi(() => Volatile.Read(ref doc.Reads), 2);
        view.CancelCopy();
        Assert.Null(await copy);
        Assert.Equal(0, tooLarge);
    });

    [Fact]
    public void CopyCancelledAfterBuildCompleted_LeavesClipboardUntouched() => HeadlessApp.RunAsync(async () =>
    {
        var doc = new FakeTextDocument(3);
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(3) };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!Enumerable.Range(0, 3).All(r => view.ShapedLines.TryGet(0, r, out _)))
            {
                HeadlessApp.Capture(window);
                if (DateTime.UtcNow > deadline) Assert.Fail("rows not shaped");
                await Task.Delay(5);
            }
            var clipboard = TopLevel.GetTopLevel(view)!.Clipboard!;
            await clipboard.SetTextAsync("before");
            view.Selection.SelectAll(3);

            long baseline = doc.Reads;   // the line cache has all rows: from now on only the copy reads
            var copy = view.CopyAsync();
            WaitForBuildBlockingUi(() => doc.Reads, baseline + 3);
            view.CancelCopy();
            await copy;
            Assert.Equal("before", await clipboard.TryGetTextAsync());
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void CancelAfterBuildCompleted_BeforeContinuation_SelectedTextIsNull() => HeadlessApp.RunAsync(async () =>
    {
        var doc = new FakeTextDocument(3);
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(3) };   // not attached: only the copy reads
        view.Selection.SelectAll(3);

        var copy = view.GetSelectedTextAsync(CancellationToken.None);
        WaitForBuildBlockingUi(() => doc.Reads, 3);
        view.CancelCopy();
        Assert.Null(await copy);
    });

    [Fact]
    public void RightClick_OutsideSelection_MovesCaret() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("alpha beta\ngamma\n", shapedRows: 2);
        double cw = f.View.CharWidth;
        f.View.Selection.Select(new TextPosition(0, 0), new TextPosition(0, 5));

        f.Window.MouseDown(TextPoint(f.View, 1, 2.2 * cw), MouseButton.Right);
        f.Window.MouseUp(TextPoint(f.View, 1, 2.2 * cw), MouseButton.Right);

        Assert.True(f.View.Selection.IsEmpty);
        Assert.Equal(new TextPosition(1, 2), f.View.Selection.Caret);
    });

    [Fact]
    public void RightClick_InsideSelection_KeepsIt() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("alpha beta\ngamma\n", shapedRows: 2);
        double cw = f.View.CharWidth;
        f.View.Selection.Select(new TextPosition(0, 0), new TextPosition(1, 3));

        f.Window.MouseDown(TextPoint(f.View, 0, 2.2 * cw), MouseButton.Right);
        f.Window.MouseUp(TextPoint(f.View, 0, 2.2 * cw), MouseButton.Right);

        Assert.Equal((new TextPosition(0, 0), new TextPosition(1, 3)), f.View.Selection.Ordered);
    });

    [Fact]
    public void SelectionSearchText_OneRow_ReturnsText() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("alpha beta\ngamma\n", shapedRows: 2);
        f.View.Selection.Select(new TextPosition(0, 6), new TextPosition(0, 10));

        Assert.Equal("beta", f.View.SelectionSearchText(256));
        Assert.Null(f.View.SelectionSearchText(3));
    });

    [Fact]
    public void SelectionSearchText_TwoRowsOrEmpty_ReturnsNull() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("alpha beta\ngamma\n", shapedRows: 2);
        f.View.Selection.Select(new TextPosition(0, 0), new TextPosition(1, 1));
        Assert.Null(f.View.SelectionSearchText(256));

        f.View.Selection.Select(new TextPosition(0, 2), new TextPosition(0, 2));
        Assert.Null(f.View.SelectionSearchText(256));
    });

    [Fact]
    public void SelectionSearchText_WithControlCharacters_ReturnsNull() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await OpenAsync("a\u001b[0mb\n");
        f.View.Selection.Select(new TextPosition(0, 0), new TextPosition(0, 6));

        Assert.Null(f.View.SelectionSearchText(256));   // shown as "a␛[0mb": not the file's text
    });
}
