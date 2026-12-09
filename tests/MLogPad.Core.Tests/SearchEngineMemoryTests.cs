using MLogPad.Core.Documents;
using MLogPad.Core.Search;
using MLogPad.Core.Tests.TestSupport;

namespace MLogPad.Core.Tests;

/// <summary>Measures process-wide allocation, so it must not run beside other tests.</summary>
[CollectionDefinition(nameof(SearchEngineMemoryTests), DisableParallelization = true)]
public sealed class SearchEngineMemoryCollection;

[Collection(nameof(SearchEngineMemoryTests))]
public class SearchEngineMemoryTests
{
    private const int HitsPerLine = 63;
    private const int Lines = 64 * 1024; // 4 MiB of 'e' lines: about 4.1 M hits
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TempFile WriteDenseFile()
    {
        var line = new byte[HitsPerLine + 1];
        Array.Fill(line, (byte)'e');
        line[^1] = (byte)'\n';
        var bytes = new byte[line.Length * Lines];
        for (int i = 0; i < Lines; i++) line.CopyTo(bytes, i * line.Length);
        return TempFile.WithBytes(bytes);
    }

    [Theory]
    [InlineData(SearchMode.Literal)]
    [InlineData(SearchMode.Regex)]
    public async Task Count_DenseMatches_DoesNotMaterializeHits(SearchMode mode)
    {
        using var f = WriteDenseFile();
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var engine = new SearchEngine(maxParallelism: 4, chunkBytes: 1 << 20);
        var query = new SearchQuery("e", mode);
        await engine.CountAsync(doc, query, ct: Ct); // warm up (JIT, pools, regex)

        long before = GC.GetTotalAllocatedBytes(precise: true);
        long count = await engine.CountAsync(doc, query, ct: Ct);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        const long hits = (long)HitsPerLine * Lines;
        Assert.Equal(hits, count);
        // Materialized hits would take at least hits x 16 bytes (about 66 MB).
        Assert.True(allocated < hits, // under one byte per hit
             $"allocated {allocated:N0} bytes for {hits:N0} hits");
    }

    [Theory]
    [InlineData(SearchMode.Literal)]
    [InlineData(SearchMode.Regex)]
    public async Task FindAll_DenseMatches_BuffersBoundedHitsPerChunk_InFileOrder(SearchMode mode)
    {
        using var f = WriteDenseFile();
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        const int cap = 1000;
        var engine = new SearchEngine(maxParallelism: 4, chunkBytes: 1 << 20, maxBufferedHits: cap);

        long n = 0;
        await foreach (var hit in engine.FindAllAsync(doc, new SearchQuery("e", mode), ct: Ct))
        {
            Assert.Equal(new SearchHit(n / HitsPerLine, (int)(n % HitsPerLine), 1), hit);
            n++;
        }

        Assert.Equal((long)HitsPerLine * Lines, n);
        Assert.InRange(engine.PeakChunkHits, 1, cap + HitsPerLine - 1);
    }
}
