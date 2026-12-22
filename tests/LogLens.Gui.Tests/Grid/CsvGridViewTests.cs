using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Text;
using LogLens.Gui.Grid;
using LogLens.Gui.Tests.TestSupport;

namespace LogLens.Gui.Tests.Grid;

public sealed class CsvGridViewTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    /// <summary>A CSV file opened and fully indexed, with its rows (header skipped when <c>header</c>).</summary>
    internal sealed class CsvFixture : IDisposable
    {
        public TempLog Log { get; }
        public LogDocument Doc { get; }
        public CsvRecordIndex Index { get; }
        public CsvRecordRowSource Rows { get; }

        /// <summary>Record 0 is the header (skipped by <see cref="Rows"/>).</summary>
        public bool Header => Rows.DocumentLine(0) == 1 || (Rows.RowCount == 0 && Index.RecordCount > 0);

        private CsvFixture(TempLog log, LogDocument doc, CsvRecordIndex index, CsvRecordRowSource rows)
        {
            Log = log;
            Doc = doc;
            Index = index;
            Rows = rows;
        }

        public static async Task<CsvFixture> OpenAsync(string text, bool header, char delimiter = ',')
        {
            var log = new TempLog(text);
            var doc = LogDocument.Open(log.Path, Manual);
            await doc.WaitForIndexAsync();
            var index = CsvRecordIndex.Start(doc, new CsvDialect(delimiter, '"', header));
            await index.WaitForCompleteAsync(CancellationToken.None);
            return new CsvFixture(log, doc, index, new CsvRecordRowSource(index, skipHeader: header));
        }

        public void Dispose()
        {
            Rows.Dispose();
            Index.Dispose();
            Doc.Dispose();
            Log.Dispose();
        }
    }

    internal static Window Show(CsvGridView view)
    {
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        return window;
    }

    /// <summary>Renders frames (letting posted work run between them) until <paramref name="condition"/> holds.</summary>
    internal static async Task RenderUntilAsync(Window window, Func<bool> condition, string what, int delayMs = 5)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            HeadlessApp.Capture(window);
            if (condition()) return;
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(delayMs);
        }
    }

    private static CsvGridView Grid(CsvFixture f, IReadOnlyList<string>? names = null) =>
        new() { Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = names, HasHeader = f.Header };

    private static string? Text(CsvGridView view, long row, int column) => view.DrawnCell(row, column)?.Text;

    [Fact]
    public void Grid_DrawsHeaderAndRowNumbers() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("name,age\nalice,30\nbob,4\n", header: true);
        var view = Grid(f, ["name", "age"]);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 2, "both rows");

        Assert.Equal("name", Text(view, -1, 0));
        Assert.Equal("age", Text(view, -1, 1));
        Assert.Equal(CellStyle.Header, view.DrawnCell(-1, 0)!.Style);
        Assert.Equal("1", Text(view, 0, -1));       // data rows numbered from 1 (M4)
        Assert.Equal("2", Text(view, 1, -1));
        Assert.Equal("alice", Text(view, 0, 0));
        Assert.Equal("4", Text(view, 1, 1));
        Assert.Equal(0, view.LastFrame.FirstRow);
        Assert.Equal(1, view.LastFrame.LastRow);
        Assert.Equal(0, view.LastFrame.FirstColumn);
        Assert.Equal(1, view.LastFrame.LastColumn);
        Assert.Equal(4, view.LastFrame.DrawnCells);
        Assert.True(view.RowHeight > 0);
        // A file under 1,000 rows: the sample ends with its last row once the index is complete.
        await RenderUntilAsync(window, () => view.SampleComplete, "the width sample");
        window.Close();
    });

    [Fact]
    public void Grid_NoHeader_ShowsLetters() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("name,age,x\nalice,30,y\n", header: false);
        var view = Grid(f);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 2, "both rows");

        Assert.Equal("A", Text(view, -1, 0));
        Assert.Equal("B", Text(view, -1, 1));
        Assert.Equal("C", Text(view, -1, 2));
        Assert.Equal(CellStyle.Header, view.DrawnCell(-1, 0)!.Style);
        Assert.Equal("name", Text(view, 0, 0));     // record 0 is data
        Assert.Equal("1", Text(view, 0, -1));
        Assert.Equal("2", Text(view, 1, -1));
        window.Close();
    });

    [Fact]
    public void Grid_NumbersRightAligned() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a;b;c\ntext;1.234,50;-3e5\n", header: true, delimiter: ';');
        var view = Grid(f, ["a", "amount in euro", "exponent"]);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 1, "the row");

        Assert.Equal(TextAlignment.Left, view.DrawnCell(0, 0)!.Alignment);
        Assert.Equal(TextAlignment.Right, view.DrawnCell(0, 1)!.Alignment);   // decimal comma with ';'
        Assert.Equal(TextAlignment.Right, view.DrawnCell(0, 2)!.Alignment);
        // In a column wider than the text, a number starts right of the cell's left edge, text at it.
        Assert.True(view.DrawnCell(0, 1)!.Layout.TextLines[0].Start > 4 * view.CharWidth);
        Assert.Equal(0, view.DrawnCell(0, 0)!.Layout.TextLines[0].Start);
        window.Close();
    });

    [Fact]
    public void Grid_LineBreakShownAsArrow_LongTextEllipsis() => HeadlessApp.RunAsync(async () =>
    {
        string longText = new('w', 300);
        using var f = await CsvFixture.OpenAsync($"a,b\n\"one\r\ntwo\nthree\",{longText}\n", header: true);
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 1, "the row");

        Assert.Equal("one↵two↵three", Text(view, 0, 0));
        Assert.False(view.DrawnCell(0, 0)!.Collapsed);
        var cell = view.DrawnCell(0, 1)!;
        Assert.True(cell.Collapsed);                                     // cut with the ellipsis
        Assert.True(cell.Layout.WidthIncludingTrailingWhitespace <= view.ColumnWidth(1));
        Assert.Equal(CsvColumns.MaxWidth, view.ColumnChars(1));          // estimate clamped to 60
        window.Close();
    });

    [Fact]
    public void Grid_RaggedRow_MarkedAndExtraColumn() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a,b\n1,2\n1,2,3\n\n9\n", header: true);
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 4, "four rows");

        Assert.Equal(3, view.ColumnCount);                               // max(names, MaxFieldCount)
        Assert.Equal("C", Text(view, -1, 2));
        Assert.Equal(CellStyle.Dim, view.DrawnCell(-1, 2)!.Style);       // beyond the header names
        Assert.Equal("3", Text(view, 1, 2));

        Assert.Null(view.RowWarning(0));
        Assert.Equal(CellStyle.RowNumber, view.DrawnCell(0, -1)!.Style);
        Assert.Equal("3 fields, header has 2", view.RowWarning(1));
        Assert.Equal("2 ⚠", Text(view, 1, -1));
        Assert.Equal(CellStyle.Warning, view.DrawnCell(1, -1)!.Style);
        Assert.Null(view.RowWarning(2));                                 // an empty line is just empty (M5)
        Assert.Equal("3", Text(view, 2, -1));
        Assert.Equal("1 fields, header has 2", view.RowWarning(3));
        window.Close();
    });

    [Fact]
    public void Grid_MalformedRow_Marked() => HeadlessApp.RunAsync(async () =>
    {
        var sb = new StringBuilder("a,b\nx,\"open\n");
        while (sb.Length < (1 << 20) + 4096) sb.Append("filler line\n");
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: true);
        Assert.True(f.Index.IsMalformed(1));
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 2, "the rows");

        Assert.Equal("Malformed record", view.RowWarning(0));
        Assert.Equal("1 ⚠", Text(view, 0, -1));
        Assert.Equal(CellStyle.Warning, view.DrawnCell(0, -1)!.Style);
        window.Close();
    });

    [Fact]
    public void Grid_WideFile_DrawsVisibleColumnsOnly() => HeadlessApp.RunAsync(async () =>
    {
        const int columns = 2000;
        var sb = new StringBuilder();
        for (int r = 0; r < 50; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                if (c > 0) sb.Append(',');
                sb.Append('r').Append(r).Append('c').Append(c);
            }
            sb.Append('\n');
        }
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: false);
        var view = Grid(f);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "first page");
        Assert.Equal(columns, view.ColumnCount);
        var frame = view.LastFrame;
        int drawnColumns = frame.LastColumn - frame.FirstColumn + 1;
        Assert.InRange(drawnColumns, 2, 30);
        Assert.True(frame.DrawnCells <= view.Viewport.RenderedRows * 30, $"{frame.DrawnCells} cells drawn");
        Assert.Equal("r0c0", Text(view, 0, 0));

        view.ScrollToCell(0, 1500);
        Assert.True(view.Viewport.LeftColumn > 1400);
        await RenderUntilAsync(window, () => view.LastFrame.FirstColumn <= 1500 && view.LastFrame.LastColumn >= 1500
            && Text(view, 0, 1500) == "r0c1500", "column 1500");
        frame = view.LastFrame;
        Assert.InRange(frame.LastColumn - frame.FirstColumn + 1, 2, 30);
        Assert.Equal("BER", Text(view, -1, 1499));                       // letters beyond Z
        window.Close();
    });

    [Fact]
    public void Grid_HugeColumnCount_CappedAt16384() => HeadlessApp.RunAsync(async () =>
    {
        // Two records of 100,000 fields: the layout holds the first 16,384 columns only (M15); the caret stops there.
        const int columns = 100_000;
        string line = string.Join(',', Enumerable.Range(0, columns).Select(c => c.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        using var f = await CsvFixture.OpenAsync(line + "\n" + line + "\n", header: false);
        var view = Grid(f);
        var window = Show(view);

        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first page");
        Assert.Equal(CsvGridView.MaxColumns, view.ColumnCount);
        view.ScrollToCell(0, columns - 1);
        await RenderUntilAsync(window, () => Text(view, 0, CsvGridView.MaxColumns - 1) == "16383", "the last column");
        Assert.True(view.LastFrame.LastColumn < CsvGridView.MaxColumns);
        // Display reads decode the shown columns only (R3), and the width sample completes.
        Assert.True(view.RecordCache!.TryPeek(0, out var rec));
        Assert.Equal(CsvGridView.MaxColumns, rec.Cells.Count);
        await RenderUntilAsync(window, () => view.SampleComplete, "the width sample");
        window.Close();
    });

    [Fact]
    public void Grid_VeryWideEmptyRows_ScreenStaysCached_SampleCompletes() => HeadlessApp.RunAsync(async () =>
    {
        // 12,000 empty columns: ~384 K chars a row in the record cache, so a screen of rows is over its 8 Mi budget.
        // The rendered rows are pinned: the screen stays cached, nothing is fetched again, the sample reaches Done.
        const int columns = 12_000, records = 600;
        var line = new string(',', columns - 1) + "\n";
        var sb = new StringBuilder(line.Length * records);
        for (int r = 0; r < records; r++) sb.Append(line);
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: false);
        var view = Grid(f);
        var window = new Window { Width = 800, Height = 1400, Content = view };
        window.Show();
        await RenderUntilAsync(window, () => view.RecordCache is not null, "the cache");
        int arrivals = 0;
        view.RecordCache!.RecordsArrived += (_, _) => Interlocked.Increment(ref arrivals);
        view.ScrollToRow(300, LogLens.Gui.TextView.ScrollAlign.Top);

        await RenderUntilAsync(window, () => view.LastFrame.FirstRow == 300 && view.LastFrame.TextRows == view.Viewport.RenderedRows,
            "the whole screen drawn");
        Assert.True(view.Viewport.RenderedRows * (long)columns * LogLens.Core.Viewing.VisibleRecordCache.CellOverheadChars
            > LogLens.Core.Viewing.VisibleRecordCache.DefaultMaxChars, $"premise: {view.Viewport.RenderedRows} rows fit the budget");
        await RenderUntilAsync(window, () => view.SampleComplete, "the width sample");
        int before = Volatile.Read(ref arrivals);
        for (int i = 0; i < 20; i++)
        {
            HeadlessApp.Capture(window);
            await Task.Delay(10);
            Assert.Equal(view.Viewport.RenderedRows, view.LastFrame.TextRows);
        }
        Assert.Equal(before, Volatile.Read(ref arrivals));   // quiet: no row fetched again
        window.Close();
    });

    [Fact]
    public void Grid_WideFile_WidthSampleKeepsVisibleRowsCached() => HeadlessApp.RunAsync(async () =>
    {
        // 1,200 records of ~16,000 chars: all of them would be ~19 Mi chars, over the record cache's 8 Mi budget.
        const int columns = 2000, records = 1200;
        var sb = new StringBuilder(records * columns * 8);
        for (int r = 0; r < records; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                if (c > 0) sb.Append(',');
                sb.Append('r').Append(r).Append('c').Append(c);
            }
            sb.Append('\n');
        }
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: false);
        var view = Grid(f);
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "first page");
        await RenderUntilAsync(window, () => view.SampleComplete, "the width sample");
        int requests = view.SampleRequests;
        long cap = LogLens.Core.Viewing.VisibleRecordCache.DefaultMaxChars / 4;
        Assert.True(view.SampledChars <= cap + 20_000, $"{view.SampledChars} chars sampled");

        foreach (long row in new long[] { 300, 700, 1100, 0 })
        {
            view.ScrollToCell(row, 0);
            await RenderUntilAsync(window, () => view.LastFrame.FirstRow <= row && view.LastFrame.LastRow >= row
                && view.LastFrame.TextRows == view.LastFrame.LastRow - view.LastFrame.FirstRow + 1, $"row {row}");
        }
        for (int i = 0; i < 20; i++)
        {
            HeadlessApp.Capture(window);
            await Task.Delay(10);
        }
        Assert.Equal(requests, view.SampleRequests);       // no further sample requests after the scrolls
        for (long r = view.Viewport.TopRow; r < view.Viewport.TopRow + view.Viewport.RenderedRows; r++)
            Assert.True(view.RecordCache!.TryPeek(r, out _), $"row {r} evicted");
        window.Close();
    });

    [Fact]
    public void Grid_EmptyAndHeaderOnly() => HeadlessApp.RunAsync(async () =>
    {
        using (var empty = await CsvFixture.OpenAsync("", header: true))
        {
            var view = Grid(empty);
            var window = Show(view);
            HeadlessApp.Capture(window);
            await Task.Delay(50);
            HeadlessApp.Capture(window);
            Assert.Equal(0, view.ColumnCount);
            Assert.Equal(0, view.LastFrame.TextRows);
            Assert.Equal(0, view.LastFrame.DrawnCells);
            window.Close();
        }

        using var f = await CsvFixture.OpenAsync("a,b\n", header: true);
        Assert.Equal(0, f.Rows.RowCount);
        var grid = Grid(f, ["a", "b"]);
        var w = Show(grid);
        await RenderUntilAsync(w, () => Text(grid, -1, 1) == "b", "the header");
        Assert.Equal("a", Text(grid, -1, 0));
        Assert.Equal(0, grid.LastFrame.TextRows);
        Assert.Equal(-1, grid.LastFrame.LastRow);
        grid.ScrollToCell(5, 1);   // nothing to scroll to: no crash
        HeadlessApp.Capture(w);
        w.Close();
    });

    [Fact]
    public void Grid_ResizeAndFit() => HeadlessApp.RunAsync(async () =>
    {
        var sb = new StringBuilder("a,b\n");
        for (int i = 0; i < 60; i++) sb.Append("x,").Append(i == 3 ? new string('y', 30) : "z").Append('\n');
        sb.Append("x,").Append(new string('q', 300)).Append('\n');   // far below the first screen
        for (int i = 0; i < 100; i++) sb.Append("x,z\n");
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: true);
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "first page");
        await RenderUntilAsync(window, () => view.ColumnChars(1) == CsvColumns.MaxWidth, "the estimate over the sample");
        Assert.Equal(CsvColumns.MinWidth, view.ColumnChars(0));

        // Drag the border between columns 0 and 1 by 50 px.
        double before = view.ColumnWidth(0);
        double border = view.ColumnBorderX(0);
        double y = view.RowHeight / 2;
        window.MouseDown(new Point(border, y), MouseButton.Left);
        window.MouseMove(new Point(border + 25, y));
        window.MouseMove(new Point(border + 50, y));
        window.MouseUp(new Point(border + 50, y), MouseButton.Left);
        Assert.Equal(before + 50, view.ColumnWidth(0), 3);
        HeadlessApp.Capture(window);

        // Double-click the border after column 1: fits the visible rows (30 chars, the 300-char row is not visible).
        double border1 = view.ColumnBorderX(1);
        window.MouseDown(new Point(border1, y), MouseButton.Left);
        window.MouseUp(new Point(border1, y), MouseButton.Left);
        window.MouseDown(new Point(border1, y), MouseButton.Left);
        window.MouseUp(new Point(border1, y), MouseButton.Left);
        Assert.InRange(view.ColumnChars(1), 30, 31);

        // Fit clamps to 200 chars, and to 4 for a narrow column.
        view.ScrollToCell(60, 1);
        await RenderUntilAsync(window, () => Text(view, 60, 1) is not null, "the long row");
        view.FitColumn(1);
        Assert.Equal(200, view.ColumnChars(1));
        view.FitColumn(0);
        Assert.Equal(4, view.ColumnChars(0));
        window.Close();
    });

    [Fact]
    public void Grid_NeverReadsOnUiThread() => HeadlessApp.RunAsync(async () =>
    {
        var sb = new StringBuilder("id,name,value\n");
        for (int i = 0; i < 5000; i++) sb.Append(i).Append(",name ").Append(i).Append(',').Append(i * 3).Append('\n');
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: true);
        var doc = new UiThreadCheckingDocument(f.Doc);
        var view = new CsvGridView { HasHeader = true, Document = doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["id", "name", "value"] };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == view.Viewport.RenderedRows, "first page");
        view.ScrollToCell(2500, 2);
        await RenderUntilAsync(window, () => Text(view, 2500, 0) == "2500", "row 2500");
        view.ScrollToCell(4999, 0);
        await RenderUntilAsync(window, () => Text(view, 4999, 0) == "4999", "the last row");

        Assert.True(doc.Reads > 0);
        Assert.Equal(0, doc.UiThreadReads);
        window.Close();
    });

    [Fact]
    public void Grid_RecordsArriving_Redraws_ReplacingIndexRecreatesCache() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a,b\n1,2\n", header: true);
        using var g = await CsvFixture.OpenAsync("c,d\n7,8\n9,0\n", header: true);
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);
        await RenderUntilAsync(window, () => Text(view, 0, 1) == "2", "first file");
        var first = view.RecordCache;
        Assert.NotNull(first);
        int created = view.CachesCreated;

        view.HeaderNames = ["c", "d"];
        view.Document = g.Doc;
        view.Rows = g.Rows;
        view.Index = g.Index;
        Assert.Null(view.RecordCache);   // created once the batch of changes is done, not per mismatched combination
        await RenderUntilAsync(window, () => Text(view, 1, 0) == "9" && Text(view, -1, 0) == "c", "second file");
        Assert.NotSame(first, view.RecordCache);
        Assert.Equal(created + 1, view.CachesCreated);
        window.Close();
        Assert.Null(view.RecordCache);   // disposed on detach
    });

    [Fact]
    public void Grid_IndexAppendAndRebuild_NoStaleRowsOrWidths() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a,b\n1,2\n", header: true);
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);
        await RenderUntilAsync(window, () => Text(view, 0, 1) == "2", "the first row");

        f.Log.Append("3,4\n");
        await f.Doc.CheckForChangesAsync();
        await RenderUntilAsync(window, () => Text(view, 1, 0) == "3" && view.LastFrame.LastRow == 1, "the appended row");
        Assert.Equal("2", Text(view, 1, -1));

        // Rewritten with one record and a wide first column: rebuilt index, new widths, no row of the old content.
        f.Log.Write("a,b\n" + new string('w', 24) + ",q\n");
        await f.Doc.CheckForChangesAsync();
        await RenderUntilAsync(window, () => Text(view, 0, 1) == "q" && view.LastFrame.LastRow == 0, "the rebuilt rows");
        Assert.Equal(1, view.LastFrame.TextRows);
        Assert.Null(view.DrawnCell(1, 0));
        await RenderUntilAsync(window, () => view.ColumnChars(0) == 24, "the re-estimated width");
        window.Close();
    });

    [Fact]
    public void Grid_SmallFile_AppendedRowsJoinWidthSample() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a,b\n1,2\n", header: true);
        var view = Grid(f, ["a", "b"]);
        var window = Show(view);
        await RenderUntilAsync(window, () => view.SampleComplete, "the width sample of the small file");
        Assert.Equal(CsvColumns.MinWidth, view.ColumnChars(0));

        // Fewer than 1,000 rows were sampled: a row appended later still widens its column.
        f.Log.Append(new string('w', 30) + ",4\n");
        await f.Doc.CheckForChangesAsync();
        await RenderUntilAsync(window, () => view.ColumnChars(0) == 30, "the appended row in the estimate");
        await RenderUntilAsync(window, () => view.SampleComplete, "the sample caught up again");
        window.Close();
    });

    [Fact]
    public void GridViewport_SetSize_RaisesChangedOnce()
    {
        var layout = new GridLayout();
        layout.SetCount(3, _ => 100);
        var viewport = new GridViewport(layout);
        viewport.SetRowCount(1000);
        int changes = 0;
        viewport.Changed += (_, _) => changes++;

        viewport.SetSize(150, 300, 20);   // width and rows both change
        Assert.Equal(1, changes);
        Assert.Equal(15, viewport.VisibleRows);
        viewport.SetSize(150, 300, 20);
        Assert.Equal(1, changes);
    }

    /// <summary>Counts byte reads made on the UI thread (they must never happen).</summary>
    internal sealed class UiThreadCheckingDocument(ITextDocument inner) : ITextDocument
    {
        private long _reads, _uiReads;
        public long Reads => Interlocked.Read(ref _reads);
        public long UiThreadReads => Interlocked.Read(ref _uiReads);
        public DetectedEncoding Encoding => inner.Encoding;
        public long ByteLength => inner.ByteLength;
        public long LineCount => inner.LineCount;
        public long IndexedBytes => inner.IndexedBytes;
        public bool IsIndexComplete => inner.IsIndexComplete;
        public LineEnding DominantLineEnding => inner.DominantLineEnding;
        public long LfCount => inner.LfCount;
        public long CrLfCount => inner.CrLfCount;
        public (long Line, long Bytes) LongestLine => inner.LongestLine;
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) { Count(); return inner.GetLine(line, maxBytes); }
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
        {
            Count();
            return inner.TryGetLine(line, out text, maxBytes);
        }
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) { Count(); return inner.ReadLineAt(startOffset, maxBytes); }
        public long FindNextLineStart(long byteOffset) => inner.FindNextLineStart(byteOffset);
        public long LineAtOffset(long byteOffset) => inner.LineAtOffset(byteOffset);
        public int ReadBytes(long offset, Span<byte> destination) { Count(); return inner.ReadBytes(offset, destination); }
        public Task WaitForIndexAsync(CancellationToken ct = default) => inner.WaitForIndexAsync(ct);
        public event EventHandler<DocumentChangedEventArgs>? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        private void Count()
        {
            Interlocked.Increment(ref _reads);
            if (Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref _uiReads);
        }
    }

    /// <summary>Timing: one at a time, apart from the parallel tests (<see cref="SerialCollection"/>).</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing
    {
        private const int Records = 1_000_000;

        private static Task<CsvFixture> MillionAsync()
        {
            var sb = new StringBuilder(Records * 40);
            sb.Append("id,name,amount,note\n");
            for (int i = 0; i < Records; i++)
                sb.Append(i).Append(",user").Append(i % 977).Append(',').Append(i * 0.25).Append(",some note ").Append(i % 13).Append('\n');
            return CsvFixture.OpenAsync(sb.ToString(), header: true);
        }

        [Fact]
        [Trait("Category", "Timing")]
        public void Grid_FirstScreen() => HeadlessApp.RunAsync(async () =>
        {
            using var f = await MillionAsync();
            Assert.Equal(Records, f.Rows.RowCount);
            var view = new CsvGridView { HasHeader = true, Document = f.Doc, Rows = f.Rows, HeaderNames = ["id", "name", "amount", "note"] };
            var window = Show(view);
            HeadlessApp.Capture(window);

            var sw = Stopwatch.StartNew();
            view.Index = f.Index;
            await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "the first screen", delayMs: 1);
            sw.Stop();
            TestContext.Current.SendDiagnosticMessage($"Grid_FirstScreen: {sw.Elapsed.TotalMilliseconds:F1} ms");
            Console.WriteLine($"Grid_FirstScreen: {sw.Elapsed.TotalMilliseconds:F1} ms");
            Assert.True(sw.ElapsedMilliseconds <= TimeBudget.Ms(200), $"first screen took {sw.ElapsedMilliseconds} ms");
            window.Close();
        });

        [Fact]
        [Trait("Category", "Timing")]
        public void Grid_ScrollJump_P95() => HeadlessApp.RunAsync(async () =>
        {
            using var f = await MillionAsync();
            var view = new CsvGridView { HasHeader = true, Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["id", "name", "amount", "note"] };
            var window = Show(view);
            await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "the first screen");

            var random = new Random(42);
            var times = new List<double>();
            for (int i = 0; i < 100; i++)
            {
                long row = random.NextInt64(Records);
                int column = random.Next(4);
                var sw = Stopwatch.StartNew();
                view.ScrollToCell(row, column);
                await RenderUntilAsync(window, () => view.DrawnCell(row, column) is not null
                    && view.LastFrame.FirstRow <= row && view.LastFrame.LastRow >= row, $"row {row}", delayMs: 1);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            double p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
            TestContext.Current.SendDiagnosticMessage($"Grid_ScrollJump_P95: p95 {p95:F1} ms, median {times[50]:F1} ms, max {times[^1]:F1} ms");
            Console.WriteLine($"Grid_ScrollJump_P95: p95 {p95:F1} ms, median {times[50]:F1} ms, max {times[^1]:F1} ms");
            Assert.True(p95 <= TimeBudget.Ms(50), $"p95 {p95:F1} ms");
            window.Close();
        });
    }
}
