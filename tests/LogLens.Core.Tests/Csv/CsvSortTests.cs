using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Csv;

public class CsvSortTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fixture : IDisposable
    {
        public required TempFile File { get; init; }
        public required LogDocument Doc { get; init; }
        public required CsvRecordIndex Index { get; init; }

        public Task<long[]> Sort(IRowSource rows, int column, bool descending = false) =>
            CsvSort.SortAsync(Doc, Index, rows, column, descending, null, Ct);

        public Task<long[]> Sort(int column, bool descending = false) =>
            Sort(new CsvRecordRowSource(Index, skipHeader: true), column, descending);

        public void Dispose()
        {
            Index.Dispose();
            Doc.Dispose();
            File.Dispose();
        }
    }

    private static async Task<Fixture> Open(string text, char delimiter = ',')
    {
        var f = TempFile.WithText(text);
        var doc = LogDocument.Open(f.Path, Manual);
        var index = CsvRecordIndex.Start(doc, new CsvDialect(delimiter));
        await index.WaitForCompleteAsync(Ct);
        return new Fixture { File = f, Doc = doc, Index = index };
    }

    [Fact]
    public async Task Numbers_SortByValue_EmptyLast()
    {
        using var fx = await Open("n\n10\n9\n\n-1\n2.5e1\n");
        Assert.Equal(new long[] { 4, 2, 1, 5, 3 }, await fx.Sort(0));
        Assert.Equal(new long[] { 5, 1, 2, 4, 3 }, await fx.Sort(0, descending: true));   // empty still last
    }

    [Fact]
    public async Task Text_IgnoresCase_AndIsStable()
    {
        using var fx = await Open("name,id\nbeta,1\nAlpha,2\nalpha,3\nGamma,4\n10,5\n");
        // Not all numbers: text. "Alpha" and "alpha" tie on case, then ordinal ("Alpha" < "alpha").
        var asc = await fx.Sort(0);
        Assert.Equal([5L, 2, 3, 1, 4], asc);
        var byId = await fx.Sort(1, descending: true);
        Assert.Equal([5L, 4, 3, 2, 1], byId);
    }

    [Fact]
    public async Task EqualCells_KeepTheirRowOrder_InBothDirections()
    {
        using var fx = await Open("k\nb\na\nb\na\n");
        Assert.Equal(new long[] { 2, 4, 1, 3 }, await fx.Sort(0));
        Assert.Equal(new long[] { 1, 3, 2, 4 }, await fx.Sort(0, descending: true));
    }

    [Fact]
    public async Task DecimalComma_WithSemicolon_IsANumber()
    {
        using var fx = await Open("v\n1.234,50\n99,5\n1000\n", delimiter: ';');
        Assert.Equal(new long[] { 2, 3, 1 }, await fx.Sort(0));
    }

    [Fact]
    public async Task DecimalComma_InOneCell_MakesTheDotAThousandsSeparatorInAll()
    {
        // 1.234 is 1234 here, as in 1.234,50; unsorted by the invariant reading it would come first (1.234).
        using var fx = await Open("v\n1.234\n500\n1.234,50\n", delimiter: ';');
        Assert.Equal(new long[] { 2, 1, 3 }, await fx.Sort(0));
    }

    [Fact]
    public async Task ShortRecords_HaveAnEmptyCell()
    {
        using var fx = await Open("a,b\n1,z\n2\n3,a\n");
        Assert.Equal(new long[] { 3, 1, 2 }, await fx.Sort(1));
    }

    [Fact]
    public async Task SortsOnlyTheGivenRows()
    {
        using var fx = await Open("n\n5\n4\n3\n2\n1\n");
        var filter = new FilteredRowSource([1L, 3, 5]);
        Assert.Equal(new long[] { 5, 3, 1 }, await fx.Sort(filter, 0));
    }

    [Fact]
    public async Task Cancelled_Throws()
    {
        using var fx = await Open("n\n1\n2\n");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CsvSort.SortAsync(fx.Doc, fx.Index, new CsvRecordRowSource(fx.Index, true), 0, false, null, cts.Token));
    }

    [Fact]
    public void ParseNumber_Values()
    {
        var comma = new CsvDialect(',');
        var semicolon = new CsvDialect(';');
        Assert.Equal(-3.5, CsvColumns.ParseNumber(" -3.5 ", comma));
        Assert.Equal(1e3, CsvColumns.ParseNumber("1E3", comma));
        Assert.Null(CsvColumns.ParseNumber("1,5", comma));
        Assert.Equal(1.5, CsvColumns.ParseNumber("1,5", semicolon));
        Assert.Equal(1234.5, CsvColumns.ParseNumber("1.234,5", semicolon));
        Assert.Null(CsvColumns.ParseNumber("", comma));
        Assert.Null(CsvColumns.ParseNumber("2026-12-24", comma));
    }
}

public class SortedRowSourceTests
{
    [Fact]
    public void MapsRowsAndLines_BothWays()
    {
        var rows = new SortedRowSource([7L, 2, 9, 4]);
        Assert.Equal(4, rows.RowCount);
        Assert.True(rows.Version < 0);
        Assert.Equal(9, rows.DocumentLine(2));
        Assert.Equal(-1, rows.DocumentLine(4));
        Assert.Equal(-1, rows.DocumentLine(-1));
        Assert.Equal(2, rows.RowOfLine(9));
        Assert.Equal(1, rows.RowOfLine(2));
        Assert.Equal(3, rows.RowOfLine(3));    // not shown: the row of the next line shown (4)
        Assert.Equal(1, rows.RowOfLine(-5));   // before all: the first line (2)
        Assert.Equal(-1, rows.RowOfLine(10));  // none follows
        Assert.NotEqual(new SortedRowSource([1L]).Version, new SortedRowSource([1L]).Version);
    }
}
