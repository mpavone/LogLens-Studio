using LogLens.Core.Viewing;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using LogLens.Core.Documents;
using LogLens.Core.Text;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests;

public sealed class LogTextViewTests
{
    private static Window Show(LogTextView view)
    {
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        return window;
    }

    /// <summary>Renders frames (letting posted work run between them) until <paramref name="condition"/> holds.</summary>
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

    private static bool Shaped(LogTextView view, long row, out ShapedLine line) =>
        view.ShapedLines.TryGet(view.Rows!.Version, row, out line!);

    private static string ShapedText(LogTextView view, long row) =>
        Shaped(view, row, out var line) ? line.Text : "<none>";

    [Fact]
    public void FirstFrame_ShowsLineOneText() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(1000), Rows = new FakeRowSource(1000) };
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "first page shaped");

        Assert.Equal(0, view.LastFrame.FirstRow);
        Assert.Equal("line 0", ShapedText(view, 0));
        Assert.True(view.Viewport.VisibleRows > 10);
        window.Close();
    });

    [Fact]
    public void ScrollToRow_Top_RendersFromThatRow() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(1000), Rows = new FakeRowSource(1000) };
        var window = Show(view);
        HeadlessApp.Capture(window);

        view.ScrollToRow(500, ScrollAlign.Top);
        Assert.Equal(500, view.Viewport.TopRow);

        await RenderUntilAsync(window, () => view.LastFrame.FirstRow == 500 && view.LastFrame.TextRows > 0
            && Shaped(view, 500, out _), "row 500 rendered");
        Assert.Equal("line 500", ShapedText(view, 500));
        window.Close();
    });

    [Fact]
    public void CtrlEnd_ShowsLastRow_CtrlHome_ShowsFirst_PageDown_MovesPage() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(1000), Rows = new FakeRowSource(1000) };
        var window = Show(view);
        HeadlessApp.Capture(window);
        view.Focus();

        window.KeyPress(Key.End, RawInputModifiers.Control, PhysicalKey.End, null);
        Assert.True(view.Viewport.IsAtEnd);
        await RenderUntilAsync(window, () => Shaped(view, 999, out _) && view.LastFrame.LastRow == 999, "last row rendered");
        Assert.Equal("line 999", ShapedText(view, 999));

        window.KeyPress(Key.Home, RawInputModifiers.Control, PhysicalKey.Home, null);
        Assert.Equal(0, view.Viewport.TopRow);

        window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, null);
        Assert.Equal(view.Viewport.VisibleRows - 1, view.Viewport.TopRow);
        window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, null);
        Assert.Equal(0, view.Viewport.TopRow);
        window.Close();
    });

    [Fact]
    public void MouseWheel_ScrollsThreeRows_ShiftScrollsHorizontally() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(1000, lineChars: 400), Rows = new FakeRowSource(1000) };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.Viewport.WidestLine > 1000, "long lines measured");

        window.MouseWheel(new Point(300, 200), new Vector(0, -1), RawInputModifiers.None);
        Assert.Equal(3, view.Viewport.TopRow);
        window.MouseWheel(new Point(300, 200), new Vector(0, 1), RawInputModifiers.None);
        Assert.Equal(0, view.Viewport.TopRow);

        window.MouseWheel(new Point(300, 200), new Vector(0, -1), RawInputModifiers.Shift);
        Assert.Equal(0, view.Viewport.TopRow);
        Assert.Equal(3 * view.CharWidth, view.Viewport.HorizontalOffset, 3);
        window.Close();
    });

    [Fact]
    public void TenMegabyteLine_HorizontalExtentIsMeasuredWidth_TruncationMarkerDim() => HeadlessApp.RunAsync(async () =>
    {
        const int size = 10 * 1024 * 1024;
        using var log = new TempLog(new string('x', size) + "\nshort\n");
        using var doc = LogDocument.Open(log.Path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync();
        using var rows = new DocumentRowSource(doc);
        var view = new LogTextView { Document = doc, Rows = rows };
        var window = Show(view);

        await RenderUntilAsync(window, () => Shaped(view, 0, out _) && view.Viewport.WidestLine > 0, "long line shaped");
        Assert.True(Shaped(view, 0, out var line));
        string marker = string.Format(DisplayText.TruncationFormat, size);
        Assert.EndsWith(marker, line.Text);
        Assert.Equal(VisibleLineCache.MaxDisplayBytes, line.MarkerStart);
        Assert.Equal(line.Text.Length - marker.Length, line.MarkerStart);

        double measured = line.Layout.WidthIncludingTrailingWhitespace;
        Assert.Equal(measured, view.Viewport.WidestLine, 3);
        Assert.Equal(measured - view.TextAreaWidth, view.HorizontalScrollBar.Maximum, 3);
        Assert.True(view.HorizontalScrollBar.Maximum > 100_000);

        // The marker run is drawn with the dim brush, the text with the normal one.
        var runs = line.Layout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>().ToList();
        Assert.Contains(runs, r => ReferenceEquals(r.Properties.ForegroundBrush, view.ShapedLines.Settings!.DimForeground)
            && r.Text.ToString().Contains("line truncated"));
        Assert.Contains(runs, r => ReferenceEquals(r.Properties.ForegroundBrush, view.ShapedLines.Settings!.Foreground));
        window.Close();
    });

    [Fact]
    public void Gutter_ThousandLines_IsFourDigitsWide() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(1000), Rows = new FakeRowSource(1000) };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");

        Assert.Equal(4, view.GutterDigits);
        Assert.Equal((4 + 2) * view.CharWidth, view.GutterWidth, 3);
        Assert.True(Shaped(view, 0, out var first));
        Assert.Equal("1", first.LineNumber!.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>()
            .Aggregate("", (s, r) => s + r.Text.ToString()));

        view.ShowLineNumbers = false;
        HeadlessApp.Capture(window);
        Assert.Equal(0, view.GutterWidth);
        window.Close();
    });

    [Theory]
    [InlineData("\tX", 1, 4)]
    [InlineData("ab\tY", 3, 4)]
    [InlineData("abcd\tY", 5, 8)]       // a tab at a stop advances a whole stop
    [InlineData("abcde\tY", 6, 8)]
    [InlineData("a\tb\tY", 4, 8)]
    public void Tabs_AdvanceToNextColumnStop(string text, int charIndex, int expectedColumn) => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new ListDocument([text]), Rows = new FakeRowSource(1), TabWidth = 4 };
        var window = Show(view);
        await RenderUntilAsync(window, () => Shaped(view, 0, out _), "tab line shaped");

        Assert.True(Shaped(view, 0, out var line));
        Assert.Equal(expectedColumn * view.CharWidth, line.Layout.HitTestTextPosition(charIndex).X, 1);
        window.Close();
    });

    [Fact]
    public void FallbackGlyphs_KeepThePrimaryFontBaseline() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new ListDocument(["abc", "abc 日本語 خطأ"]), Rows = new FakeRowSource(2) };
        var window = Show(view);
        await RenderUntilAsync(window, () => Shaped(view, 1, out _), "rows shaped");

        Assert.True(Shaped(view, 0, out var ascii));
        Assert.True(Shaped(view, 1, out var mixed));
        if (Math.Abs(ascii.Layout.Baseline - mixed.Layout.Baseline) < 0.05)
            Assert.Skip("No fallback font with another baseline installed (CJK or Arabic): nothing to check.");
        Assert.Equal(ascii.Layout.Baseline + ascii.TextOffsetY, mixed.Layout.Baseline + mixed.TextOffsetY, 3);
        window.Close();
    });

    [Fact]
    public void Render_NeverReadsLinesOnUiThread() => HeadlessApp.RunAsync(async () =>
    {
        var doc = new UiThreadCheckingDocument(5000);
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(5000) };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "first page");
        view.Focus();
        view.ScrollToRow(2500, ScrollAlign.Center);
        await RenderUntilAsync(window, () => Shaped(view, 2500, out _), "row 2500");
        window.KeyPress(Key.End, RawInputModifiers.Control, PhysicalKey.End, null);
        await RenderUntilAsync(window, () => Shaped(view, 4999, out _), "last row");

        Assert.True(doc.Reads > 0);
        Assert.Equal(0, doc.UiThreadReads);
        window.Close();
    });

    [Fact]
    public void ViewportChange_PrefetchesPageAboveAndBelow() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(10_000), Rows = new FakeRowSource(10_000) };
        var window = Show(view);
        HeadlessApp.Capture(window);

        view.ScrollToRow(5000, ScrollAlign.Top);
        int page = view.Viewport.RenderedRows;
        // Rows never drawn: one page above and below the viewport arrive through the prefetch.
        await Poll.UntilAsync(() => view.LineCache!.TryGet(5000 - page, out _) && view.LineCache!.TryGet(5000 + 2 * page - 1, out _),
            "margin rows");
        window.Close();
    });

    [Fact]
    public void RowSourceVersionChange_ResetsHorizontalExtent() => HeadlessApp.RunAsync(async () =>
    {
        var doc = new ListDocument(Enumerable.Repeat(new string('w', 500), 50).ToArray());
        var rows = new MutableRowSource(50);
        var view = new LogTextView { Document = doc, Rows = rows };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.Viewport.WidestLine > 1000, "wide lines measured");
        view.Viewport.SetHorizontal(500);
        Assert.Equal(500, view.Viewport.HorizontalOffset);

        doc.Lines = Enumerable.Repeat("short", 50).ToArray();
        rows.BumpVersion();
        await RenderUntilAsync(window, () => view.Viewport.WidestLine is > 0 and < 200, "extent reset to short lines");
        Assert.Equal(0, view.Viewport.HorizontalOffset);
        window.Close();
    });

    [Fact]
    public void RowsGrow_ScrollBarFollows() => HeadlessApp.RunAsync(async () =>
    {
        var rows = new MutableRowSource(100);
        var view = new LogTextView { Document = new FakeTextDocument(100_000), Rows = rows };
        var window = Show(view);
        HeadlessApp.Capture(window);
        Assert.Equal(100 - view.Viewport.VisibleRows, view.VerticalScrollBar.Maximum);
        Assert.Equal(view.Viewport.VisibleRows, view.VerticalScrollBar.ViewportSize);

        rows.SetRowCount(5000);   // raised on a pool thread
        await RenderUntilAsync(window, () => view.Viewport.RowCount == 5000, "row count");
        Assert.Equal(5000 - view.Viewport.VisibleRows, view.VerticalScrollBar.Maximum);

        view.VerticalScrollBar.Value = 1234;   // user drags the thumb
        Assert.Equal(1234, view.Viewport.TopRow);
        window.Close();
    });

    [Fact]
    public void ScrollByOneRow_DoesNotReshapeRowsThatStayVisible() => HeadlessApp.RunAsync(async () =>
    {
        var doc = new ListDocument(Enumerable.Range(0, 200).Select(i => new string((char)('a' + i % 26), 60_000)).ToArray());
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(200) };
        var window = new Window { Width = 800, Height = 900, Content = view };
        window.Show();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "page shaped");
        Assert.True(view.Viewport.RenderedRows >= 40);
        Assert.True(view.ShapedLines.Chars > ShapedLineCache.DefaultMaxChars);   // the page alone exceeds the budget

        // Down: the new row is drawn last. Up: the new row is drawn first, before the rows that stay visible.
        foreach (var (delta, firstRow) in new[] { (1L, 1L), (1L, 2L), (-1L, 1L), (-1L, 0L) })
        {
            int shapes = view.ShapedLines.ShapeCount;
            view.Viewport.ScrollRows(delta);
            await RenderUntilAsync(window, () => view.LastFrame.FirstRow == firstRow && view.LastFrame.TextRows == view.Viewport.RenderedRows,
                "scrolled page");
            Assert.True(shapes + 1 == view.ShapedLines.ShapeCount, $"scroll {delta} to {firstRow}: {view.ShapedLines.ShapeCount - shapes} rows shaped");
        }
        window.Close();
    });

    [Fact]
    [Trait("Category", "Timing")]
    public void PageOfLongLines_ShapedOverSeveralFrames_WithinBudget() => HeadlessApp.RunAsync(async () =>
    {
        var doc = new ListDocument(Enumerable.Range(0, 100).Select(i => new string((char)('a' + i % 26), 65_536)).ToArray());
        var view = new LogTextView { Document = doc, Rows = new FakeRowSource(100) };
        var frames = new List<FrameInfo>();
        view.FrameRendered = frames.Add;
        var window = Show(view);
        int rendered = 0;
        // The view schedules the next frames itself until the page is complete.
        await RenderUntilAsync(window, () => (rendered = view.Viewport.RenderedRows) > 0 && view.LastFrame.TextRows == rendered,
            "page completed");
        Assert.True(rendered > 20);

        var shapingFrames = frames.Where(f => f.ShapedRows > 0).ToList();
        Assert.Equal(rendered, shapingFrames.Sum(f => f.ShapedRows));
        Assert.True(shapingFrames.Count >= 3, $"page shaped in {shapingFrames.Count} frame(s)");
        Assert.All(shapingFrames, f => Assert.True(f.ShapedRows < rendered / 2, $"{f.ShapedRows} rows shaped in one frame"));
        // Budget 8 ms + one row (~30 ms warm at this length); generous for Debug/CI.
        Assert.All(shapingFrames, f => Assert.True(f.ShapingMs < 300, $"frame spent {f.ShapingMs:F0} ms shaping"));
        window.Close();
    });

    [Fact]
    public void DefaultFont_FirstInstalledOfList_ElseMonospace()
    {
        Assert.Equal("DejaVu Sans Mono", LogTextView.ResolveDefaultFontName(["Arial", "dejavu sans mono", "Consolas"]));
        Assert.Equal("Cascadia Mono", LogTextView.ResolveDefaultFontName(["Consolas", "Cascadia Mono"]));
        Assert.Equal("monospace", LogTextView.ResolveDefaultFontName(["Arial"]));
    }

    [Fact]
    public void FontSettings_ChangeLineHeightAndReshape() => HeadlessApp.RunAsync(async () =>
    {
        var view = new LogTextView { Document = new FakeTextDocument(100), Rows = new FakeRowSource(100), FontSize = 12 };
        var window = Show(view);
        await RenderUntilAsync(window, () => Shaped(view, 0, out _), "first frame");
        double small = view.LineHeight;
        var oldSettings = view.ShapedLines.Settings;
        double oldWidest = view.Viewport.WidestLine;
        Assert.True(oldWidest > 0);
        view.Viewport.ReportLineWidth(5000);
        view.Viewport.SetHorizontal(300);

        view.FontSize = 24;
        Assert.Equal(0, view.Viewport.WidestLine);        // widths measured with the old font no longer apply
        await RenderUntilAsync(window, () => Shaped(view, 0, out _) && !ReferenceEquals(view.ShapedLines.Settings, oldSettings), "reshaped");
        Assert.True(view.LineHeight > small * 1.5);
        Assert.Equal(0, view.Viewport.HorizontalOffset);
        Assert.Equal(24, view.ShapedLines.Settings!.FontSize);
        window.Close();
    });

    [Fact]
    public void DocumentView_AppliesFontSettings() => HeadlessApp.Run(() =>
    {
        var docView = new LogLens.Gui.Views.DocumentView();
        var view = docView.FindControl<LogTextView>("TextView")!;
        docView.ApplySettings(new LogLens.Gui.Settings.AppSettings { FontFamily = "DejaVu Sans Mono", FontSize = 16, TabWidth = 8 });
        Assert.Equal("DejaVu Sans Mono", view.FontFamily!.Name);
        Assert.Equal(16, view.FontSize);
        Assert.Equal(8, view.TabWidth);
        docView.ApplySettings(new LogLens.Gui.Settings.AppSettings());
        Assert.Null(view.FontFamily);
    });

    /// <summary>Lines from a replaceable array.</summary>
    private sealed class ListDocument(string[] lines) : ITextDocument
    {
        public volatile string[] Lines = lines;
        public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
        public long ByteLength => Lines.Length * 1024L;
        public long LineCount => Lines.Length;
        public long IndexedBytes => ByteLength;
        public bool IsIndexComplete => true;
        public LineEnding DominantLineEnding => LineEnding.Lf;
        public long LfCount => LineCount;
        public long CrLfCount => 0;
        public (long Line, long Bytes) LongestLine => (0, 1024);
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
            TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
        {
            var l = Lines;
            if (line < 0 || line >= l.Length) { text = default; return false; }
            text = new LineText(line, line * 1024, line * 1024 + l[line].Length, (line + 1) * 1024, l[line], false);
            return true;
        }
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => GetLine(startOffset / 1024, maxBytes);
        public long FindNextLineStart(long byteOffset) => byteOffset;
        public long LineAtOffset(long byteOffset) => byteOffset / 1024;
        public int ReadBytes(long offset, Span<byte> destination) => 0;
        public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
    }

    /// <summary>Counts reads made on the UI thread (they must never happen).</summary>
    private sealed class UiThreadCheckingDocument(long lineCount) : ITextDocument
    {
        private readonly FakeTextDocument _inner = new(lineCount);
        private long _uiReads;
        public long UiThreadReads => Interlocked.Read(ref _uiReads);
        public long Reads => _inner.Reads;
        public DetectedEncoding Encoding => _inner.Encoding;
        public long ByteLength => _inner.ByteLength;
        public long LineCount => _inner.LineCount;
        public long IndexedBytes => _inner.IndexedBytes;
        public bool IsIndexComplete => true;
        public LineEnding DominantLineEnding => LineEnding.Lf;
        public long LfCount => _inner.LfCount;
        public long CrLfCount => 0;
        public (long Line, long Bytes) LongestLine => _inner.LongestLine;
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
            TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
        {
            if (Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref _uiReads);
            return _inner.TryGetLine(line, out text, maxBytes);
        }
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => _inner.ReadLineAt(startOffset, maxBytes);
        public long FindNextLineStart(long byteOffset) => _inner.FindNextLineStart(byteOffset);
        public long LineAtOffset(long byteOffset) => _inner.LineAtOffset(byteOffset);
        public int ReadBytes(long offset, Span<byte> destination) => 0;
        public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
    }

    /// <summary>Identity rows whose count and version change on demand; Changed is raised on a pool thread.</summary>
    private sealed class MutableRowSource(long rowCount) : IRowSource
    {
        private long _rows = rowCount, _version;
        public long RowCount => Interlocked.Read(ref _rows);
        public long Version => Interlocked.Read(ref _version);
        public long DocumentLine(long row) => row;
        public long RowOfLine(long documentLine) => documentLine < RowCount ? Math.Max(0, documentLine) : -1;
        public event EventHandler? Changed;
        public void SetRowCount(long rows) { Interlocked.Exchange(ref _rows, rows); Raise(); }
        public void BumpVersion() { Interlocked.Increment(ref _version); Raise(); }
        private void Raise() => Task.Run(() => Changed?.Invoke(this, EventArgs.Empty)).Wait();
    }
}
