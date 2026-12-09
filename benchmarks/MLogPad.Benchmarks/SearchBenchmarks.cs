using BenchmarkDotNet.Attributes;
using MLogPad.Core.Documents;
using MLogPad.Core.Search;

namespace MLogPad.Benchmarks;

/// <summary>
/// Count all hits in an indexed, warm 1 GiB file. Targets: literal case-sensitive ≥ 1 GB/s,
/// simple regex ≥ 200 MB/s. "Timeout" is on ~1.25 % of records (a quarter of the ERROR ones).
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class SearchBenchmarks
{
    private static readonly SearchQuery LiteralQuery = new("Timeout");
    private static readonly SearchQuery IgnoreCaseQuery = new("timeout", MatchCase: false);
    private static readonly SearchQuery RegexQuery = new("ERROR.*Timeout", SearchMode.Regex);

    private BenchmarkFile _file = null!;
    private LogDocument _doc = null!;
    private readonly SearchEngine _engine = new();

    [GlobalSetup]
    public void Setup()
    {
        _file = BenchmarkFile.Create();
        _doc = LogDocument.Open(_file.Path, BenchmarkFile.DocumentOptions);
        _doc.WaitForIndexAsync().GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _doc.Dispose();
        _file.Dispose();
    }

    [Benchmark]
    public Task<long> LiteralCaseSensitive() => _engine.CountAsync(_doc, LiteralQuery);

    [Benchmark]
    public Task<long> LiteralIgnoreCase() => _engine.CountAsync(_doc, IgnoreCaseQuery);

    [Benchmark]
    public Task<long> SimpleRegex() => _engine.CountAsync(_doc, RegexQuery);
}
