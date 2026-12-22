using System.Text;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

public sealed class VisibleRecordCacheTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<CsvRecordIndex> IndexAsync(LogDocument doc)
    {
        var index = CsvRecordIndex.Start(doc, new CsvDialect(',', '"', HasHeader: true));
        await index.WaitForCompleteAsync(Ct);
        return index;
    }

    [Fact]
    public async Task TryGet_MissThenArrives()
    {
        using var f = TempFile.WithText("a,b\n1,x\n2,y\n3,z\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.RecordsArrived += (_, _) => arrived.TrySetResult();

        Assert.False(cache.TryGet(1, out _));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(cache.TryGet(1, out var rec));
        Assert.Equal(2, rec.Record);
        Assert.Equal("y", rec.Cells[1].Text);
        Assert.False(cache.TryGet(3, out _));   // beyond the rows
    }

    [Fact]
    public async Task TryPeek_MissSchedulesNothing_HitReturnsRecord()
    {
        using var f = TempFile.WithText("a,b\n1,x\n2,y\n3,z\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        var rec = new RecordingDocument(doc);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(rec, index, rows);

        Assert.False(cache.TryPeek(1, out _));
        await Task.Delay(200, Ct);
        Assert.Empty(rec.ReadThreads);   // nothing was fetched
        Assert.Equal(0, cache.Usage.Rows);

        cache.Prefetch(0, 3);
        await Poll.UntilAsync(() => cache.TryPeek(2, out _), "the records");
        Assert.True(cache.TryPeek(1, out var r));
        Assert.Equal("y", r.Cells[1].Text);
    }

    [Fact]
    public async Task NeverReadsOnCallerThread()
    {
        using var f = TempFile.WithText("a,b\n1,x\n2,y\n3,z\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        var rec = new RecordingDocument(doc);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(rec, index, rows);

        // A dedicated caller thread (a test continuation could itself run on a pool thread).
        Thread? caller = null;
        bool ok = false;
        var t = new Thread(() =>
        {
            caller = Thread.CurrentThread;
            cache.Prefetch(0, 3);
            for (int i = 0; i < 1000 && !ok; i++)
            {
                ok = cache.TryGet(0, out _) && cache.TryGet(2, out _);
                if (!ok) Thread.Sleep(10);
            }
        });
        t.Start();
        t.Join();
        Assert.True(ok);

        Assert.NotEmpty(rec.ReadThreads);
        Assert.DoesNotContain(caller!, rec.ReadThreads);
    }

    [Fact]
    public async Task RebuildDropsStaleEntries()
    {
        using var f = TempFile.WithText("a,b\n1,x\n2,y\n3,z\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows);
        cache.Prefetch(0, 3);
        await Poll.UntilAsync(() => cache.TryGet(2, out _), "the records");
        long version = index.Version;
        var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Rebuilt += (_, _) => rebuilt.TrySetResult();

        File.WriteAllText(f.Path, "a,b\nq,w\n");
        await doc.CheckForChangesAsync();
        await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Poll.UntilAsync(() => index.IsComplete && index.IndexedBytes == 8, "the rebuilt index");

        Assert.NotEqual(version, index.Version);
        Assert.Equal(1, rows.RowCount);
        await Poll.UntilAsync(() => cache.TryGet(0, out var r) && r.Cells[0].Text == "q", "the new record");
        Assert.False(cache.TryGet(2, out _));
        Assert.Equal(1, cache.Usage.Rows);
    }

    [Fact]
    public async Task LastRecordGrowing_IsRefetched()
    {
        using var f = TempFile.WithText("a,b\n1,2\n3,4");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows);
        cache.Prefetch(0, 10);
        await Poll.UntilAsync(() => cache.TryGet(1, out var r) && r.Cells.Count == 2, "the records");
        Assert.True(cache.TryGet(1, out var before));
        Assert.Equal("4", before.Cells[1].Text);
        // The grid repaints on RecordsArrived: the growth itself must raise it (not a later TryGet miss).
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.RecordsArrived += (_, _) => arrived.TrySetResult();

        f.AppendText("5,6\n");   // the unterminated record grows: 3,45,6 -> three cells
        await doc.CheckForChangesAsync();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Poll.UntilAsync(() => cache.TryGet(1, out var r) && r.Cells[1].Text == "45", "the grown record");
        Assert.True(cache.TryGet(0, out var first));
        Assert.Equal("2", first.Cells[1].Text);
    }

    [Fact]
    public async Task Budget_EvictsByChars()
    {
        // Rows of 101-102 text chars plus two cells' overhead; a 700-char budget holds four.
        var sb = new StringBuilder("a,b\n");
        for (int i = 0; i < 20; i++) sb.Append(i).Append(',').Append(new string('x', 100)).Append('\n');
        using var f = TempFile.WithText(sb.ToString());
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows, capacity: 100, maxChars: 700);

        cache.Prefetch(0, 4);
        await Poll.UntilAsync(() => cache.Usage.Rows == 4, "rows 0-3");
        Assert.True(cache.TryGet(0, out _));
        Assert.True(cache.TryGet(3, out _));

        cache.Prefetch(10, 4);
        await Poll.UntilAsync(() => cache.TryGet(13, out _), "row 13");
        var (n, chars) = cache.Usage;
        Assert.True(chars <= 700, $"{n} rows, {chars} chars");
        Assert.False(cache.TryGet(0, out _));   // the least recently used rows were evicted
    }

    [Fact]
    public async Task Budget_WideEmptyRows_ChargesPerCellOverhead()
    {
        // 2,000 empty columns: the cells' text is 0 chars, but each cell object costs memory. The budget must
        // count it, so the rows kept stay near the intended heap (default budget = 16 MB of chars).
        const int Columns = 2000, Rows = 3000;
        var line = new string(',', Columns - 1) + "\n";
        var sb = new StringBuilder(line.Length * (Rows + 1));
        for (int i = 0; i <= Rows; i++) sb.Append(line);
        using var f = TempFile.WithText(sb.ToString());
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows);

        int arrivals = 0;
        cache.RecordsArrived += (_, _) => Interlocked.Increment(ref arrivals);
        for (int first = 0, batch = 1; first < Rows; first += 1000, batch++)
        {
            cache.Prefetch(first, 1000);
            int expected = batch;
            await Poll.UntilAsync(() => Volatile.Read(ref arrivals) >= expected, $"batch at row {first}");
        }
        var (n, chars) = cache.Usage;
        Assert.True(chars <= VisibleRecordCache.DefaultMaxChars + (long)Columns * VisibleRecordCache.CellOverheadChars,
            $"{n} rows, {chars} chars");
        // Estimated heap at ~64 bytes per cell (cell object, list slot, string header) stays within the budget's bytes.
        long estimatedBytes = (long)n * Columns * 64;
        Assert.True(estimatedBytes <= 2L * VisibleRecordCache.DefaultMaxChars + Columns * 64L,
            $"{n} rows x {Columns} cells ~ {estimatedBytes / (1 << 20)} MiB");
    }

    [Fact]
    public async Task Pin_WideRows_ScreenStaysCached_FetchingStops()
    {
        // 5,000 empty columns: ~160 K chars a row, so the 8 Mi-char budget holds ~52 rows, less than a 70-row screen.
        // Pinned, the screen stays cached and the fetching stops; memory is bounded by the budget plus the screen.
        const int Columns = 5000, Rows = 1500, Top = 1000, Screen = 70;
        var line = new string(',', Columns - 1) + "\n";
        var sb = new StringBuilder(line.Length * (Rows + 1));
        for (int i = 0; i <= Rows; i++) sb.Append(line);
        using var f = TempFile.WithText(sb.ToString());
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows);
        int arrivals = 0;
        cache.RecordsArrived += (_, _) => Interlocked.Increment(ref arrivals);

        // As the grid does: pin the screen, prefetch a page around it, then "render" (TryGet the screen) on arrivals.
        cache.Pin(Top, Screen);
        cache.Prefetch(Top - Screen, 3 * Screen);
        bool Render()
        {
            bool all = true;
            for (int r = Top; r < Top + Screen; r++) all &= cache.TryGet(r, out _);
            return all;
        }
        await Poll.UntilAsync(Render, "the whole screen cached");

        int before = Volatile.Read(ref arrivals);
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(10, Ct);
            Assert.True(Render(), "a screen row was evicted");
        }
        Assert.Equal(before, Volatile.Read(ref arrivals));   // quiet: nothing fetched again

        long perRow = (long)Columns * VisibleRecordCache.CellOverheadChars;
        var (n, chars) = cache.Usage;
        Assert.True(chars <= Math.Max(VisibleRecordCache.DefaultMaxChars, Screen * perRow) + perRow, $"{n} rows, {chars} chars");
    }

    [Fact]
    public async Task MaxCells_DecodesTheFirstFieldsOnly()
    {
        using var f = TempFile.WithText("a,b,c,d\n1,2,3,4\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = await IndexAsync(doc);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        using var cache = new VisibleRecordCache(doc, index, rows, maxCells: 2);
        cache.Prefetch(0, 1);
        await Poll.UntilAsync(() => cache.TryPeek(0, out _), "row 0");
        Assert.True(cache.TryPeek(0, out var rec));
        Assert.Equal(["1", "2"], rec.Cells.Select(c => c.Text));
    }
}
