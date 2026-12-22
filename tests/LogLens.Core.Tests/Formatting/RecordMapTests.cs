using LogLens.Core.Formatting;

namespace LogLens.Core.Tests.Formatting;

public class RecordMapTests
{
    [Fact]
    public void RecordMap_Labels_And_Ranges()
    {
        var map = new RecordMap();
        map.Add(0, 0); map.Add(1, 4); map.Add(2, 9);
        map.UpdateLinesWritten(12);
        Assert.Equal("1", map.Label(0));
        Assert.Null(map.Label(1));
        Assert.Equal("2", map.Label(4));
        Assert.Equal(1, map.SourceLineOf(6));
        Assert.Equal((4L, 5L), map.RangeOf(1));
        Assert.Equal((9L, 3L), map.RangeOf(2));
        Assert.Equal(9, map.FirstLineOfSourceLine(2));
        Assert.Equal(-1, map.FirstLineOfSourceLine(7));
    }

    /// <summary>Record k: source line 3k + (k % 2) (blank and bad lines are skipped), first formatted line 5k + k / 7.</summary>
    private static long SourceOf(long k) => 3 * k + k % 2;

    private static long FirstOf(long k) => 5 * k + k / 7;

    [Fact]
    public void ManyRecords_EveryQueryMatches()
    {
        var map = new RecordMap();
        Assert.Equal(-1, map.SourceLineOf(0));
        Assert.Null(map.LastLabel);
        const int records = 20_000;
        for (long k = 0; k < records; k++) map.Add(SourceOf(k), FirstOf(k) + 2);   // two header lines before the first record
        map.UpdateLinesWritten(FirstOf(records) + 2);

        Assert.Equal(records, map.Count);
        Assert.Equal(-1, map.SourceLineOf(1));
        Assert.Equal(-1, map.RecordIndexOf(0));
        foreach (long k in new long[] { 0, 1, 63, 64, 65, 127, 128, 4095, 4096, 12_345, records - 1 })
        {
            long first = FirstOf(k) + 2, next = FirstOf(k + 1) + 2;
            Assert.Equal(SourceOf(k), map.SourceLineOf(first));
            Assert.Equal(SourceOf(k), map.SourceLineOf(next - 1));
            Assert.Equal(k, map.RecordIndexOf(first));
            Assert.Equal(k, map.RecordIndexOf(next - 1));
            Assert.Equal((first, next - first), map.RangeOf(k));
            Assert.Equal(first, map.FirstLineOfSourceLine(SourceOf(k)));
            Assert.Equal(-1, map.FirstLineOfSourceLine(SourceOf(k) + 1));
            Assert.Equal((SourceOf(k) + 1).ToString("N0", System.Globalization.CultureInfo.InvariantCulture), map.Label(first));
            Assert.Null(map.Label(first + 1));
        }
        Assert.Equal((-1L, 0L), map.RangeOf(records));
        Assert.Equal((SourceOf(records - 1) + 1).ToString("N0", System.Globalization.CultureInfo.InvariantCulture), map.LastLabel);
    }

    [Fact]
    public void Memory_AFewBytesPerRecord()
    {
        const int records = 2_000_000;
        var map = new RecordMap();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (long k = 0; k < records; k++) map.Add(SourceOf(k), FirstOf(k));
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"{(double)bytes / records:F2} B/record allocated");
        Assert.True(bytes <= 4L * records, $"{(double)bytes / records:F2} B/record");
        Assert.Equal(SourceOf(records - 1), map.SourceLineOf(FirstOf(records - 1)));
    }

    [Fact]
    public async Task ConcurrentReaders_SeeOnlyWholeRecords()
    {
        var map = new RecordMap();
        const int records = 300_000;
        using var done = new CancellationTokenSource();
        // The writer starts only once the reader runs; on a machine with few cores it may start late.
        using var started = new ManualResetEventSlim();
        var reader = Task.Factory.StartNew(() =>
        {
            long checks = 0;
            started.Set();
            while (!done.IsCancellationRequested || checks == 0)
            {
                long count = map.Count;
                if (count == 0) continue;
                long k = count - 1;
                Assert.Equal(SourceOf(k), map.SourceLineOf(FirstOf(k)));
                Assert.Equal(FirstOf(k), map.FirstLineOfSourceLine(SourceOf(k)));
                Assert.Equal(FirstOf(k / 2), map.RangeOf(k / 2).First);
                checks++;
            }
            return checks;
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(started.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "reader did not start");
        for (long k = 0; k < records; k++) map.Add(SourceOf(k), FirstOf(k));
        await done.CancelAsync();
        Assert.True(await reader > 0);
    }
}
