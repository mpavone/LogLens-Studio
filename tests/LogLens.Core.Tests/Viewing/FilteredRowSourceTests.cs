using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

/// <summary>The rows of the filtered view: matching lines in order, chunked storage, growth while a find-all runs.</summary>
public sealed class FilteredRowSourceTests
{
    private static long[] EveryTenth(int count) => Enumerable.Range(0, count).Select(i => 10L * i + 9).ToArray();

    [Fact]
    public void MapsRowsToMatchingLines_AndBack()
    {
        var rows = new FilteredRowSource(EveryTenth(10_000));

        Assert.Equal(10_000, rows.RowCount);
        Assert.Equal(9, rows.DocumentLine(0));
        Assert.Equal(59, rows.DocumentLine(5));
        Assert.Equal(99_999, rows.DocumentLine(9_999));
        Assert.Equal(5, rows.RowOfLine(59));
        Assert.Equal(6, rows.RowOfLine(60));        // nearest later line: 69
        Assert.Equal(0, rows.RowOfLine(0));
        Assert.Equal(0, rows.RowOfLine(-3));
        Assert.Equal(9_999, rows.RowOfLine(99_990));
        Assert.Equal(-1, rows.RowOfLine(100_000));
        Assert.Equal(-1, rows.DocumentLine(10_000));
        Assert.Equal(-1, rows.DocumentLine(-1));
    }

    [Fact]
    public void Empty_HasNoRows()
    {
        var rows = new FilteredRowSource();
        Assert.Equal(0, rows.RowCount);
        Assert.Equal(-1, rows.RowOfLine(0));
        Assert.Equal(-1, rows.DocumentLine(0));
    }

    [Fact]
    public void Append_GrowsAcrossChunks_KeepsTheVersion_NotifiesOnRequest()
    {
        var rows = new FilteredRowSource();
        long version = rows.Version;
        int changed = 0;
        rows.Changed += (_, _) => changed++;
        int n = 3 * FilteredRowSource.ChunkSize + 5;
        for (int i = 0; i < n; i++) rows.Append(2L * i);

        Assert.Equal(n, rows.RowCount);
        Assert.Equal(2L * (n - 1), rows.DocumentLine(n - 1));
        Assert.Equal(FilteredRowSource.ChunkSize + 1, rows.RowOfLine(2L * FilteredRowSource.ChunkSize + 1));
        Assert.Equal(version, rows.Version);
        Assert.Equal(0, changed);
        rows.NotifyChanged();
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Append_RejectsLinesNotInIncreasingOrder()
    {
        var rows = new FilteredRowSource([3, 7]);
        Assert.Throws<ArgumentException>(() => rows.Append(7));
        Assert.Throws<ArgumentException>(() => rows.Append(5));
        Assert.Throws<ArgumentException>(() => new FilteredRowSource([-1]));
    }

    [Fact]
    public void EachSource_IsANewNumbering_DistinctFromDocumentGenerations()
    {
        var a = new FilteredRowSource();
        var b = new FilteredRowSource();
        Assert.NotEqual(a.Version, b.Version);
        Assert.True(a.Version < 0);   // document row sources use the generation (≥ 0)
        Assert.True(b.Version < 0);
    }

    [Fact]
    public void StorageBytes_ForAMillionLines_StaysWellUnder64MB()
    {
        var rows = new FilteredRowSource();
        for (long i = 0; i < 1_000_000; i++) rows.Append(i);
        Assert.InRange(rows.StorageBytes, 8_000_000, 16L << 20);
    }

    [Fact]
    public async Task ConcurrentReaders_NeverSeeAPartiallyAddedRow()
    {
        var rows = new FilteredRowSource();
        const int total = 2_000_000;
        const int readerCount = 3;
        using var started = new CountdownEvent(readerCount);
        using var stop = new CancellationTokenSource();
        long bad = 0, readsWhileGrowing = 0;
        var readers = Enumerable.Range(0, readerCount).Select(_ => Task.Run(() =>
        {
            var rnd = new Random();
            started.Signal();
            while (!stop.IsCancellationRequested)
            {
                long count = rows.RowCount;
                if (count == 0) continue;
                long row = rnd.NextInt64(count);
                if (rows.DocumentLine(row) != 3 * row + 1) Interlocked.Increment(ref bad);
                if (rows.RowOfLine(3 * row + 1) != row) Interlocked.Increment(ref bad);
                if (count < total) Interlocked.Increment(ref readsWhileGrowing);
            }
        }, TestContext.Current.CancellationToken)).ToArray();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        for (long i = 0; i < total; i++)
        {
            rows.Append(3 * i + 1);
            if (i % 100_000 == 0) Thread.Yield();
        }
        stop.Cancel();
        await Task.WhenAll(readers);
        Assert.Equal(0, bad);
        Assert.True(readsWhileGrowing > 0);
        Assert.Equal(total, rows.RowCount);
    }
}
