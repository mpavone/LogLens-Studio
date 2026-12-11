using BenchmarkDotNet.Attributes;

namespace LogLens.Benchmarks;

/// <summary>
/// The <c>loglens</c> commands over a warm 1 GiB file, output discarded (see <see cref="CliSink"/>); each
/// invocation opens, indexes and closes the file like a real run. Targets: <c>lines</c> ≥ 300 MB/s,
/// <c>search</c> printing few hits ≥ 1 GB/s (literal), regex ≥ 200 MB/s (the Phase 1 Core target).
/// "for order 42" is on 914 of 9,345,653 lines (0.0098 %); the regex matches 810 of them.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class CliBenchmarks
{
    public const string LiteralPattern = "for order 42";
    public const string RegexPattern = "ERROR .* for order 42[0-9]{4}";

    private BenchmarkFile _file = null!;

    [GlobalSetup]
    public void Setup() => _file = BenchmarkFile.Create();

    [GlobalCleanup]
    public void Cleanup() => _file.Dispose();

    /// <returns>Bytes written to stdout.</returns>
    [Benchmark]
    public long Lines_WholeFile() => CliSink.Run(["lines", _file.Path]).Bytes;

    [Benchmark]
    public long Search_Literal_FewHits() => CliSink.Run(["search", LiteralPattern, _file.Path]).Bytes;

    [Benchmark]
    public long Search_Regex_FewHits() => CliSink.Run(["search", "-E", RegexPattern, _file.Path]).Bytes;
}
