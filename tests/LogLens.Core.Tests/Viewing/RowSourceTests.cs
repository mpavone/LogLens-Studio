using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

public sealed class RowSourceTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DocumentRowSource_IsIdentity()
    {
        using var f = new TempLog("a\nb\nc\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(doc);

        Assert.Equal(doc.LineCount, rows.RowCount);
        Assert.Equal(3, rows.RowCount);
        Assert.Equal(2, rows.DocumentLine(2));
        Assert.Equal(1, rows.RowOfLine(1));
        Assert.Equal(0, rows.RowOfLine(-5));
        Assert.Equal(-1, rows.RowOfLine(3));
    }

    [Fact]
    public async Task DocumentRowSource_EmptyDocument_HasNoRowOfLine()
    {
        using var f = new TempLog("");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(doc);
        Assert.Equal(0, rows.RowCount);
        Assert.Equal(-1, rows.RowOfLine(0));
        Assert.Equal(-1, rows.RowOfLine(-1));
    }

    [Fact]
    public async Task DocumentRowSource_GrowthRaisesChanged()
    {
        using var f = new TempLog("a\nb\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(doc);
        long version = rows.Version;
        int changed = 0;
        rows.Changed += (_, _) => Interlocked.Increment(ref changed);

        f.Append("c\nd\n");
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);

        await Poll.UntilAsync(() => Volatile.Read(ref changed) > 0, "Changed");
        Assert.Equal(4, rows.RowCount);
        Assert.Equal(version, rows.Version); // growth does not renumber rows
    }

    [Fact]
    public async Task DocumentRowSource_ReloadChangesVersion()
    {
        using var f = new TempLog("a\nb\nc\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(doc);
        long version = rows.Version;
        int changed = 0;
        rows.Changed += (_, _) => Interlocked.Increment(ref changed);

        f.Write("x\n");
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);

        await Poll.UntilAsync(() => Volatile.Read(ref changed) > 0, "Changed");
        Assert.NotEqual(version, rows.Version);
        Assert.Equal(1, rows.RowCount);
    }

    [Fact]
    public async Task DocumentRowSource_DisposeUnsubscribes()
    {
        using var f = new TempLog("a\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var rows = new DocumentRowSource(doc);
        int changed = 0;
        rows.Changed += (_, _) => Interlocked.Increment(ref changed);
        rows.Dispose();

        f.Append("b\n");
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);
        await Task.Delay(100, Ct);
        Assert.Equal(0, Volatile.Read(ref changed));
    }
}
