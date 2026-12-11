using BenchmarkDotNet.Attributes;
using LogLens.Core.Documents;

namespace LogLens.Benchmarks;

/// <summary>
/// Open a warm 1 GiB file and read its first line (no index needed), then close it (which stops
/// the background indexing just started). Target: ≤ 200 ms.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class OpenBenchmarks
{
    private BenchmarkFile _file = null!;

    [GlobalSetup]
    public void Setup() => _file = BenchmarkFile.Create();

    [GlobalCleanup]
    public void Cleanup() => _file.Dispose();

    [Benchmark]
    public string OpenAndReadFirstLine()
    {
        using var doc = LogDocument.Open(_file.Path, BenchmarkFile.DocumentOptions);
        return doc.ReadLineAt(0).Text;
    }
}
