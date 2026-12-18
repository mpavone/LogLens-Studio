using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

/// <summary>Measures process-wide memory, so it must not run beside other tests.</summary>
[CollectionDefinition(nameof(JsonFormatterMemoryTests), DisableParallelization = true)]
public sealed class JsonFormatterMemoryCollection;

[Collection(nameof(JsonFormatterMemoryTests))]
public class JsonFormatterMemoryTests
{
    private const long MiB = 1024 * 1024;

    // A small block cache, so the document's own cache does not count as formatter memory.
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false, CacheBudgetBytes = 4 * MiB };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Formats <paramref name="path"/>; returns the sink, the time to the 100th line and the peak
    /// growth of live memory (sampled with a full collection every <paramref name="sampleEvery"/> lines).</summary>
    private static async Task<(ListSink Sink, TimeSpan First100, long PeakGrowth)> FormatMeasured(string path, long sampleEvery)
    {
        using var doc = LogDocument.Open(path, Manual);
        var sink = new ListSink(keepLines: false);
        var formatter = new JsonFormatter();
        await formatter.FormatAsync(SourceText.FromUtf8("[1]"u8.ToArray()), new ListSink(), new FormatOptions(), null, Ct); // JIT

        long before = GC.GetTotalMemory(forceFullCollection: true);
        long peak = before;
        var clock = Stopwatch.StartNew();
        TimeSpan first100 = TimeSpan.MaxValue;
        sink.OnLine = lines =>
        {
            if (lines == 100) first100 = clock.Elapsed;
            if (lines % sampleEvery == 0) peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
        };
        await formatter.FormatAsync(doc, sink, new FormatOptions(), null, Ct);
        TimeSpan total = clock.Elapsed;
        peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{new FileInfo(path).Length:N0} bytes in {total.TotalMilliseconds:N0} ms, {sink.LinesWritten:N0} lines " +
            $"(first 100 after {(first100 == TimeSpan.MaxValue ? "-" : $"{first100.TotalMilliseconds:N1}")} ms), " +
            $"peak live growth {peak - before:N0} bytes");
        return (sink, first100, peak - before);
    }

    [Fact]
    public async Task HugeSingleLine_FirstLinesFast_BoundedMemory()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "huge.json");
        long objects = 0;
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.WriteByte((byte)'[');
            var item = new StringBuilder();
            while (stream.Length < 200 * MiB)
            {
                item.Clear();
                for (int i = 0; i < 1000; i++, objects++)
                {
                    if (objects > 0) item.Append(',');
                    item.Append("{\"id\":").Append(objects).Append(",\"name\":\"item ").Append(objects)
                        .Append("\",\"tags\":[\"a\",\"b\"],\"value\":1.5e3,\"ok\":true}");
                }
                stream.Write(Encoding.UTF8.GetBytes(item.ToString()));
            }
            stream.WriteByte((byte)']');
        }

        var (sink, first100, growth) = await FormatMeasured(path, sampleEvery: 2_000_000);

        Assert.Empty(sink.Errors);
        Assert.Equal(2 + objects * 10, sink.LinesWritten);   // [ and ], per object: { 5 members, 2 tags, ] and }
        Assert.True(first100 <= TimeSpan.FromMilliseconds(TimeBudget.Ms(200)), $"first 100 lines after {first100.TotalMilliseconds:N0} ms");
        Assert.True(growth < 64 * MiB, $"live memory grew by {growth:N0} bytes");
    }

    [Fact]
    public async Task HugeString_IsStreamed_WithoutHoldingIt()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "string.json");
        const long valueBytes = 256 * MiB;
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.Write("{\"s\":\""u8);
            var chunk = new byte[MiB];
            Array.Fill(chunk, (byte)'s');
            for (long written = 0; written < valueBytes; written += chunk.Length) stream.Write(chunk);
            stream.Write("\"}"u8);
        }

        var (sink, _, growth) = await FormatMeasured(path, sampleEvery: 1);

        Assert.Empty(sink.Errors);
        Assert.Equal(3, sink.LinesWritten);
        Assert.Equal(valueBytes + "  \"s\": \"\"".Length, sink.LongestLine);
        Assert.True(sink.LinePartCalls > 1);
        Assert.True(growth < 64 * MiB, $"live memory grew by {growth:N0} bytes");
    }
}
