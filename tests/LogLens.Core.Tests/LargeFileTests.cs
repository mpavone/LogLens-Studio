using LogGen;
using LogLens.Core.Documents;
using LogLens.Core.Search;

namespace LogLens.Core.Tests;

/// <summary>
/// Opt-in (env <c>LOGLENS_LARGE_TESTS=1</c>): a 5 GiB generated log, past the 4 GiB boundary, in
/// <see cref="DataDirectory"/>. Run alone for a meaningful heap figure:
/// <c>LOGLENS_LARGE_TESTS=1 dotnet test --project tests/LogLens.Core.Tests -- --filter-class "*LargeFileTests"</c>.
/// </summary>
public class LargeFileTests
{
    private const long Size = 5L << 30;
    private const long Seed = 12;
    private const long CacheBudget = 64L * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FiveGigabyteFile_IndexesReadsAndSearchesWithBoundedMemory()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LOGLENS_LARGE_TESTS") == "1",
            "Set LOGLENS_LARGE_TESTS=1 to run the large-file test.");

        string path = DataDirectory.NewFilePath("large-test");
        try
        {
            long bytes = LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = Size, Seed = Seed, LongLines = true }, path);
            Assert.True(bytes > 4L << 30);
            long lfCount = CountLineFeeds(path);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
            await doc.WaitForIndexAsync(Ct);
            var indexTime = watch.Elapsed;
            long lines = doc.LineCount;

            long heap = GC.GetTotalMemory(forceFullCollection: true);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{bytes:N0} bytes, {lines:N0} lines, indexed in {indexTime.TotalSeconds:F2} s " +
                $"({bytes / indexTime.TotalSeconds / (1L << 30):F2} GiB/s), managed heap {heap:N0} B");
            Assert.True(heap < CacheBudget + 4 * lines,
                $"Managed heap {heap:N0} B ≥ 64 MiB + 4 B × {lines:N0} lines = {CacheBudget + 4 * lines:N0} B");

            // The file ends with a line break, so lines = LFs (a trailing LF adds no empty line).
            Assert.Equal(lfCount, lines);
            Assert.Equal(bytes, doc.ByteLength);
            var last = doc.GetLine(lines - 1);
            Assert.Equal(LogGenerator.EndMarker(Seed), last.Text);
            Assert.Equal(bytes, last.NextLineStart);

            // A line beyond 4 GiB: its start follows an LF and it contains the probed offset.
            long probe = (4L << 30) + 123_456_789;
            long line = doc.LineAtOffset(probe);
            var text = doc.GetLine(line);
            Assert.InRange(probe, text.StartOffset, text.NextLineStart - 1);
            var before = new byte[1];
            Assert.Equal(1, doc.ReadBytes(text.StartOffset - 1, before));
            Assert.Equal((byte)'\n', before[0]);

            var hits = new List<SearchHit>();
            await foreach (var hit in new SearchEngine().FindAllAsync(doc, new SearchQuery("LOGLENS-LOGGEN END OF LOG"), ct: Ct))
                hits.Add(hit);
            Assert.Equal([new SearchHit(lines - 1, 0, "LOGLENS-LOGGEN END OF LOG".Length)], hits);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static long CountLineFeeds(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0);
        var buffer = new byte[1 << 20];
        long count = 0;
        int n;
        while ((n = file.Read(buffer)) > 0) count += buffer.AsSpan(0, n).Count((byte)'\n');
        return count;
    }
}
