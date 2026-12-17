using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

/// <summary>Measures process-wide memory, so it runs in the non-parallel collection of the JSON memory tests.</summary>
[Collection(nameof(JsonFormatterMemoryTests))]
public class XmlFormatterMemoryTests
{
    private const long MiB = 1024 * 1024;

    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false, CacheBudgetBytes = 4 * MiB };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ListSink Sink, TimeSpan First100, long PeakGrowth)> FormatMeasured(string path, long sampleEvery)
    {
        using var doc = LogDocument.Open(path, Manual);
        var sink = new ListSink(keepLines: false);
        var formatter = new XmlFormatter();
        await formatter.FormatAsync(SourceText.FromUtf8("<a><b/></a>"u8.ToArray()), new ListSink(), new FormatOptions(), null, Ct); // JIT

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
        string path = Path.Combine(dir.Path, "huge.xml");
        long items = 0;
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.Write("<?xml version=\"1.0\"?><root>"u8);
            var chunk = new StringBuilder();
            while (stream.Length < 200 * MiB)
            {
                chunk.Clear();
                for (int i = 0; i < 1000; i++, items++)
                {
                    chunk.Append("<item id=\"").Append(items).Append("\"><name>item &amp; ").Append(items)
                        .Append("</name><tags><t>a</t><t>b</t></tags><ok/></item>");
                }
                stream.Write(Encoding.UTF8.GetBytes(chunk.ToString()));
            }
            stream.Write("</root>"u8);
        }

        var (sink, first100, growth) = await FormatMeasured(path, sampleEvery: 2_000_000);

        Assert.Empty(sink.Errors);
        Assert.Equal(3 + items * 8, sink.LinesWritten);   // declaration, <root>, </root>; 8 lines per item
        Assert.True(first100 <= TimeSpan.FromMilliseconds(TimeBudget.Ms(200)), $"first 100 lines after {first100.TotalMilliseconds:N0} ms");
        Assert.True(growth < 64 * MiB, $"live memory grew by {growth:N0} bytes");
    }

    [Fact]
    public async Task HugeTextAndAttribute_AreStreamed_WithoutHoldingThem()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "text.xml");
        const long valueBytes = 128 * MiB;
        var chunk = new byte[MiB];
        Array.Fill(chunk, (byte)'s');
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.Write("<r><a v='"u8);
            for (long written = 0; written < valueBytes; written += chunk.Length) stream.Write(chunk);
            stream.Write("'/><p>"u8);
            for (long written = 0; written < valueBytes; written += chunk.Length) stream.Write(chunk);
            stream.Write("<b/></p></r>"u8);
        }

        var (sink, _, growth) = await FormatMeasured(path, sampleEvery: 1);

        Assert.Empty(sink.Errors);
        Assert.Equal(7, sink.LinesWritten);   // <r>, <a …/>, <p>, the text, <b/>, </p>, </r>
        Assert.Equal(valueBytes + "  <a v=''/>".Length, sink.LongestLine);
        Assert.True(sink.LinePartCalls > 1);
        Assert.True(growth < 64 * MiB, $"live memory grew by {growth:N0} bytes");
    }
}
