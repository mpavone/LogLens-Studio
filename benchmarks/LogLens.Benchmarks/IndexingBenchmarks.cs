using BenchmarkDotNet.Attributes;
using LogLens.Core.Documents;

namespace LogLens.Benchmarks;

/// <summary>Open a warm 1 GiB file and build the whole line index. Target: ≥ 1 GB/s.</summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class IndexingBenchmarks
{
    private BenchmarkFile _file = null!;

    [GlobalSetup]
    public void Setup() => _file = BenchmarkFile.Create();

    [GlobalCleanup]
    public void Cleanup() => _file.Dispose();

    [Benchmark]
    public async Task<long> IndexWholeFile()
    {
        using var doc = LogDocument.Open(_file.Path, BenchmarkFile.DocumentOptions);
        await doc.WaitForIndexAsync();
        return doc.LineCount;
    }
}
