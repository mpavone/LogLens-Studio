using System.Text;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Csv;

public class CsvCellSearchTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly CsvDialect Comma = new(',');
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fixture : IDisposable
    {
        public required TempFile File { get; init; }
        public required LogDocument Doc { get; init; }
        public required CsvRecordIndex Index { get; init; }

        public CsvCellSearch Search(SearchQuery query, int? column = null, bool skipHeader = false) =>
            new(Doc, Index, query, column, skipHeader);

        public void Dispose()
        {
            Index.Dispose();
            Doc.Dispose();
            File.Dispose();
        }
    }

    private static async Task<Fixture> Open(string text, CsvDialect? dialect = null, Encoding? enc = null)
    {
        var f = TempFile.WithText(text, enc);
        var doc = LogDocument.Open(f.Path, Manual);
        var index = CsvRecordIndex.Start(doc, dialect ?? Comma);
        await index.WaitForCompleteAsync(Ct);
        return new Fixture { File = f, Doc = doc, Index = index };
    }

    private static SearchQuery Literal(string pattern) => new(pattern);

    private static SearchQuery Regex(string pattern) => new(pattern, SearchMode.Regex);

    [Fact]
    public async Task FindNext_MovesCellByCell()
    {
        using var fx = await Open("id,a,b,c\n1,foo,x,foo\n2,y,z,w\n");
        var search = fx.Search(Literal("foo"));
        var first = await search.FindNextAsync(0, 0, 0, backward: false, Ct);
        Assert.Equal(new CsvCellHit(1, 1, 0, 3), first);
        var second = await search.FindNextAsync(1, 1, first!.Value.Start + 1, backward: false, Ct);
        Assert.Equal(new CsvCellHit(1, 3, 0, 3), second);
        Assert.Null(await search.FindNextAsync(1, 3, second!.Value.Start + 1, backward: false, Ct));
    }

    [Fact]
    public async Task FindNext_SameCell_ForwardFromChar()
    {
        using var fx = await Open("x,abab\n");
        var search = fx.Search(Literal("ab"));
        Assert.Equal(new CsvCellHit(0, 1, 0, 2), await search.FindNextAsync(0, 1, 0, false, Ct));
        Assert.Equal(new CsvCellHit(0, 1, 2, 2), await search.FindNextAsync(0, 1, 1, false, Ct));
        Assert.Null(await search.FindNextAsync(0, 1, 3, false, Ct));
    }

    [Fact]
    public async Task FindNext_Backward()
    {
        using var fx = await Open("id,a,b,c\n1,foo,x,foo\n2,y,z,w\n");
        var search = fx.Search(Literal("foo"));
        var last = await search.FindNextAsync(long.MaxValue, 0, 0, backward: true, Ct);
        Assert.Equal(new CsvCellHit(1, 3, 0, 3), last);
        var fromEnd = await search.FindNextAsync(2, 3, 1, backward: true, Ct);
        Assert.Equal(new CsvCellHit(1, 3, 0, 3), fromEnd);
        var previous = await search.FindNextAsync(1, 3, 0, backward: true, Ct);
        Assert.Equal(new CsvCellHit(1, 1, 0, 3), previous);
        Assert.Null(await search.FindNextAsync(1, 1, 0, backward: true, Ct));
    }

    [Fact]
    public async Task FindNext_SkipsHeader()
    {
        using var fx = await Open("foo,b\n1,foo\n", new CsvDialect(',', '"', HasHeader: true));
        var search = fx.Search(Literal("foo"), skipHeader: true);
        Assert.Equal(new CsvCellHit(1, 1, 0, 3), await search.FindNextAsync(0, 0, 0, false, Ct));
        Assert.Null(await search.FindNextAsync(1, 1, 0, true, Ct));
    }

    [Fact]
    public async Task Anchors_ApplyPerCell()
    {
        using var fx = await Open("\"Roma,Milano\",a\nRoma,Milano\n");
        var anchored = fx.Search(Regex("^Roma$"));
        Assert.Equal(new CsvCellHit(1, 0, 0, 4), await anchored.FindNextAsync(0, 0, 0, false, Ct));
        Assert.Null(await anchored.FindNextAsync(1, 0, 1, false, Ct));

        // A match never crosses cells: the literal is found only inside the quoted cell.
        var literal = fx.Search(Literal("Roma,Milano"));
        Assert.Equal(new CsvCellHit(0, 0, 0, 11), await literal.FindNextAsync(0, 0, 0, false, Ct));
        Assert.Null(await literal.FindNextAsync(0, 0, 1, false, Ct));
    }

    [Fact]
    public async Task Match_InsideQuotedMultiLineCell()
    {
        using var fx = await Open("a,\"line one\r\nsecond Needle\"\nb,c\n");
        Assert.Equal(2, fx.Index.RecordCount);
        var hit = await fx.Search(Literal("Needle")).FindNextAsync(0, 0, 0, false, Ct);
        Assert.Equal(new CsvCellHit(0, 1, 17, 6), hit);
        var across = await fx.Search(Regex(@"one\r\nsecond")).FindNextAsync(0, 0, 0, false, Ct);
        Assert.Equal(new CsvCellHit(0, 1, 5, 11), across);
    }

    [Fact]
    public async Task Column_LimitsTheSearch()
    {
        using var fx = await Open("foo,x,foo\nx,x,x\nfoo,x,y\n");
        var search = fx.Search(Literal("foo"), column: 2);
        Assert.Equal(new CsvCellHit(0, 2, 0, 3), await search.FindNextAsync(0, 0, 0, false, Ct));
        Assert.Null(await search.FindNextAsync(0, 2, 1, false, Ct));

        var results = new FilteredRowSource();
        Assert.False(await search.CollectAsync(results, null, Ct));
        Assert.Equal(1, results.RowCount);
        Assert.Equal(0, results.DocumentLine(0));
    }

    [Fact]
    public async Task Collect_OrderAndCap()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 40; i++) sb.Append(i).Append(i % 2 == 0 ? ",hit\n" : ",miss\n");
        using var fx = await Open(sb.ToString());
        foreach (var query in new[] { Literal("hit"), Regex("h.t") })
        {
            var search = fx.Search(query);
            search.ChunkBytes = 16;   // many small chunks, scanned in parallel
            search.MaxParallelism = 4;

            var capped = new FilteredRowSource();
            Assert.True(await search.CollectAsync(capped, null, Ct, maxRecords: 10));
            Assert.Equal(10, capped.RowCount);
            Assert.Equal(Enumerable.Range(0, 10).Select(i => 2L * i), Enumerable.Range(0, 10).Select(i => capped.DocumentLine(i)));

            var exact = new FilteredRowSource();
            Assert.False(await search.CollectAsync(exact, null, Ct, maxRecords: 20));
            Assert.Equal(20, exact.RowCount);
            Assert.Equal(38, exact.DocumentLine(19));
        }
    }

    [Fact]
    public async Task Collect_ReportsProgressEndingAtOne()
    {
        using var fx = await Open("a\nb\na\n");
        var seen = new List<double>();
        var progress = new SyncProgress(seen.Add);
        var search = fx.Search(Literal("a"));
        search.ChunkBytes = 2;
        await search.CollectAsync(new FilteredRowSource(), progress, Ct);
        Assert.NotEmpty(seen);
        Assert.Equal(1.0, seen[^1]);
        Assert.Equal(seen.Order(), seen);
    }

    [Fact]
    public async Task Collect_SkipsHeader_WhenDialectHasHeader()
    {
        var dialect = new CsvDialect(',', '"', HasHeader: true);
        using var fx = await Open("name,city\nRossi,name\nBianchi,Roma\n", dialect);
        var results = new FilteredRowSource();
        Assert.False(await fx.Search(Literal("name"), skipHeader: dialect.HasHeader).CollectAsync(results, null, Ct));
        Assert.Equal(1, results.RowCount);
        Assert.Equal(1, results.DocumentLine(0));
    }

    [Fact]
    public async Task Collect_Utf16_LiteralPreCheck()
    {
        using var fx = await Open("città,x\nRoma,città\nMilano,y\n", enc: new UnicodeEncoding(false, true));
        var results = new FilteredRowSource();
        await fx.Search(Literal("città")).CollectAsync(results, null, Ct);
        Assert.Equal([0L, 1L], Enumerable.Range(0, (int)results.RowCount).Select(i => results.DocumentLine(i)));
    }

    [Fact]
    public async Task Collect_RecordLargerThanBuffer()
    {
        string big = new('x', 100_000);
        using var fx = await Open($"a,b\n\"{big}needle\",c\nneedle,d\n");
        var results = new FilteredRowSource();
        var search = fx.Search(Literal("needle"));
        search.ChunkBytes = 4096;   // also bounds the read buffer: the big record is read on its own
        await search.CollectAsync(results, null, Ct);
        // The big cell is searched only in its first 64 KiB chars: its needle is beyond them.
        Assert.Equal([2L], Enumerable.Range(0, (int)results.RowCount).Select(i => results.DocumentLine(i)));
        var start = new FilteredRowSource();
        await fx.Search(Literal("xxx")).CollectAsync(start, null, Ct);
        Assert.Equal(1, start.RowCount);
    }

    [Fact]
    public void Matches_ListsHitsInColumnOrder()
    {
        var record = new CsvRecord(7, [new CsvCell("a-a", false, false), new CsvCell("b", false, false), new CsvCell("a", false, false)],
            false, false);
        var matcher = TextMatcher.Create(Literal("a"));
        Assert.Equal([new CsvCellHit(7, 0, 0, 1), new CsvCellHit(7, 0, 2, 1), new CsvCellHit(7, 2, 0, 1)],
            CsvCellSearch.Matches(record, matcher, null));
        Assert.Equal([new CsvCellHit(7, 2, 0, 1)], CsvCellSearch.Matches(record, matcher, 2));
        Assert.Empty(CsvCellSearch.Matches(record, matcher, 5));
    }

    [Fact]
    public async Task InvalidPattern_ThrowsOnConstruction()
    {
        using var fx = await Open("a\n");
        Assert.Throws<InvalidSearchPatternException>(() => fx.Search(Regex("(")));
    }

    [Fact]
    public async Task Collect_LiteralWithEscapedQuote()
    {
        // In the raw bytes the quote inside a quoted field is doubled: the byte pre-check must not skip the record.
        using var fx = await Open("1,x\n2,\"say \"\"hi\"\"\"\n3,y\n");
        var search = fx.Search(Literal("say \"hi"));   // raw bytes hold: say ""hi
        search.ChunkBytes = 64;   // the record is read from a buffer of several records (byte pre-check path)
        var results = new FilteredRowSource();
        Assert.False(await search.CollectAsync(results, null, Ct));
        Assert.Equal(1, results.RowCount);
        Assert.Equal(1, results.DocumentLine(0));
        Assert.Equal(new CsvCellHit(1, 1, 0, 7), await search.FindNextAsync(0, 0, 0, false, Ct));
    }

    /// <summary>A hook that rewrites the file once and waits for the rebuilt index (records retracted).</summary>
    private static Func<Task> RebuildOnce(Fixture fx)
    {
        var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Index.Rebuilt += (_, _) => rebuilt.TrySetResult();
        bool done = false;
        return async () =>
        {
            if (done) return;
            done = true;
            File.WriteAllText(fx.File.Path, "z\n");
            await fx.Doc.CheckForChangesAsync();
            await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await Poll.UntilAsync(() => fx.Index.IsComplete && fx.Index.IndexedBytes == 2, "the rebuilt index");
        };
    }

    [Fact]
    public async Task Rebuild_BeforePlanning_EndsTheSearchQuietly()
    {
        using (var fx = await Open("a\nb\na\nb\na\n"))
        {
            var search = fx.Search(Literal("a"));
            search.AfterWaitForTest = RebuildOnce(fx);
            Assert.Null(await search.FindNextAsync(1, 0, 0, false, Ct));
        }
        using (var fx = await Open("a\nb\na\nb\na\n"))
        {
            var search = fx.Search(Literal("a"));
            search.AfterWaitForTest = RebuildOnce(fx);
            Assert.False(await search.CollectAsync(new FilteredRowSource(), null, Ct));
        }
    }

    [Fact]
    public async Task Rebuild_DuringScan_AppendsNoRecordOfTheStaleChunk()
    {
        using var fx = await Open("a\nb\na\nb\na\n");
        var rebuild = RebuildOnce(fx);
        // The filter seam runs inside the chunk scan: at record 2, record 0 is already collected.
        var search = new CsvCellSearch(fx.Doc, fx.Index, Literal("a"))
        {
            RecordFilter = r =>
            {
                if (r == 2) rebuild().GetAwaiter().GetResult();
                return true;
            },
            MaxParallelism = 1,
        };
        var results = new FilteredRowSource();
        Assert.False(await search.CollectAsync(results, null, Ct));
        Assert.Equal(0, results.RowCount);   // record 0 of the old split is not kept: the owner runs again
    }

    [Fact]
    public async Task Cancelled_SearchesThrow()
    {
        using var fx = await Open("a\nb\na\n");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var search = fx.Search(Literal("a"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.CollectAsync(new FilteredRowSource(), null, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.FindNextAsync(0, 0, 0, false, cts.Token));
    }

    [Fact]
    public async Task FindNext_BackwardFromEnd_SkipsHeader()
    {
        using var fx = await Open("foo\nfoo\nbar\n", new CsvDialect(',', '"', HasHeader: true));
        var search = fx.Search(Literal("foo"), skipHeader: true);
        Assert.Equal(new CsvCellHit(1, 0, 0, 3), await search.FindNextAsync(long.MaxValue, 0, 0, true, Ct));
        Assert.Null(await search.FindNextAsync(1, 0, 0, true, Ct));
        using var headerOnly = await Open("foo\nbar\n", new CsvDialect(',', '"', HasHeader: true));
        Assert.Null(await headerOnly.Search(Literal("foo"), skipHeader: true).FindNextAsync(long.MaxValue, 0, 0, true, Ct));
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        private readonly object _gate = new();

        public void Report(double value)
        {
            lock (_gate) report(value);
        }
    }

    [Fact]
    public async Task RecordFilter_SkipsOtherRecords()
    {
        using var fx = await Open("id,a\n1,foo\n2,foo\n3,foo\n4,foo\n");
        var search = new CsvCellSearch(fx.Doc, fx.Index, Literal("foo"), skipHeader: true)
        {
            RecordFilter = r => r is 2 or 4,
            ChunkBytes = 8,   // several chunks
        };
        Assert.Equal(2, (await search.FindNextAsync(1, 0, 0, backward: false, Ct))?.Record);
        Assert.Equal(4, (await search.FindNextAsync(3, 0, 0, backward: false, Ct))?.Record);
        Assert.Null(await search.FindNextAsync(5, 0, 0, backward: false, Ct));
        Assert.Equal(2, (await search.FindNextAsync(4, 0, 0, backward: true, Ct))?.Record);
        Assert.Null(await search.FindNextAsync(2, 0, 0, backward: true, Ct));
        var results = new FilteredRowSource();
        await search.CollectAsync(results, null, Ct);
        Assert.Equal([2L, 4], Enumerable.Range(0, (int)results.RowCount).Select(r => results.DocumentLine(r)));
    }
}
