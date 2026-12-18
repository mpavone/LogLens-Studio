using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Csv;

public class CsvRecordRowSourceTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RowSource_RowsAreDataRecords()
    {
        using var f = TempFile.WithText("name,city\nRossi,Roma\nBianchi,Milano\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = CsvRecordIndex.Start(doc, new CsvDialect(',', '"', HasHeader: true));
        await index.WaitForCompleteAsync(Ct);

        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        Assert.Equal(2, rows.RowCount);
        Assert.Equal(1, rows.DocumentLine(0));
        Assert.Equal(2, rows.DocumentLine(1));
        Assert.Equal(-1, rows.DocumentLine(2));
        Assert.Equal(-1, rows.DocumentLine(-1));
        Assert.Equal(0, rows.RowOfLine(1));
        Assert.Equal(1, rows.RowOfLine(2));
        Assert.Equal(-1, rows.RowOfLine(0));   // the header has no row
        Assert.Equal(-1, rows.RowOfLine(3));

        using var all = new CsvRecordRowSource(index, skipHeader: false);
        Assert.Equal(3, all.RowCount);
        Assert.Equal(0, all.DocumentLine(0));
        Assert.Equal(0, all.RowOfLine(0));
        Assert.NotEqual(rows.Version, all.Version);   // a different numbering of the same records
    }

    [Fact]
    public async Task RowSource_HeaderOnlyAndEmpty_HaveNoRows()
    {
        using var f = TempFile.WithText("name,city\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = CsvRecordIndex.Start(doc, new CsvDialect(','));
        await index.WaitForCompleteAsync(Ct);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        Assert.Equal(0, rows.RowCount);
        Assert.Equal(-1, rows.DocumentLine(0));

        using var e = TempFile.WithText("");
        using var emptyDoc = LogDocument.Open(e.Path, Manual);
        using var emptyIndex = CsvRecordIndex.Start(emptyDoc, new CsvDialect(','));
        await emptyIndex.WaitForCompleteAsync(Ct);
        using var none = new CsvRecordRowSource(emptyIndex, skipHeader: true);
        Assert.Equal(0, none.RowCount);
        Assert.Equal(-1, none.RowOfLine(0));
    }

    [Fact]
    public async Task RowSource_FollowsIndexGrowthAndReload()
    {
        using var f = TempFile.WithText("a,b\n1,2\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = CsvRecordIndex.Start(doc, new CsvDialect(','));
        await index.WaitForCompleteAsync(Ct);
        using var rows = new CsvRecordRowSource(index, skipHeader: true);
        Assert.Equal(1, rows.RowCount);
        long version = rows.Version;
        int changed = 0;
        rows.Changed += (_, _) => Interlocked.Increment(ref changed);

        f.AppendText("3,4\n5,6\n");
        await doc.CheckForChangesAsync();
        await Poll.UntilAsync(() => rows.RowCount == 3 && Volatile.Read(ref changed) > 0, "the appended rows");
        Assert.Equal(version, rows.Version);

        File.WriteAllText(f.Path, "x\n");
        await doc.CheckForChangesAsync();
        await Poll.UntilAsync(() => rows.Version != version && index.IsComplete && index.IndexedBytes == 2, "the rebuilt index");
        Assert.Equal(0, rows.RowCount);
    }
}
