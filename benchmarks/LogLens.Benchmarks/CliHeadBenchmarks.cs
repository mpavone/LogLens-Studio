using System.Diagnostics;
using BenchmarkDotNet.Attributes;

namespace LogLens.Benchmarks;

/// <summary>
/// <c>loglens head</c> (10 lines) on a warm 5 GiB file. Target: first output ≤ 300 ms. The 10 lines fit in
/// the 64 KiB stdout buffer, so the first bytes reach stdout when the command flushes at its end (before the
/// document is closed); the benchmark's mean is the whole command including closing the file (which stops
/// the indexing that opening started), an upper bound. The time to the first bytes is measured with a
/// Stopwatch in every invocation (warm-up included) and summarised in the log at cleanup ("first output").
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 1, iterationCount: 5)]
public class CliHeadBenchmarks
{
    private const long FileSize = 5L << 30;

    private BenchmarkFile _file = null!;
    private readonly List<double> _firstOutputMs = [];

    [GlobalSetup]
    public void Setup() => _file = BenchmarkFile.Create(FileSize);

    [GlobalCleanup]
    public void Cleanup()
    {
        _file.Dispose();
        if (_firstOutputMs.Count > 0)
            Console.WriteLine($"// first output of head on {FileSize >> 30} GiB: min {_firstOutputMs.Min():F3} ms, " +
                              $"mean {_firstOutputMs.Average():F3} ms, max {_firstOutputMs.Max():F3} ms " +
                              $"over {_firstOutputMs.Count} invocations");
    }

    /// <returns>Bytes written to stdout.</returns>
    [Benchmark]
    public long Head_On5GB_FirstOutput()
    {
        var sink = CliSink.Run(["head", "-n", "10", _file.Path]);
        _firstOutputMs.Add(sink.FirstWriteTicks * 1000.0 / Stopwatch.Frequency);
        return sink.Bytes;
    }
}
