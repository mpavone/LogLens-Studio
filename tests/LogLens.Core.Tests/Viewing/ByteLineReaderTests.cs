using LogGen;
using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

public class ByteLineReaderTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LogDocument> OpenIndexed(string path)
    {
        var doc = LogDocument.Open(path, Manual);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    [Theory]
    [InlineData("a\nbb\n", 2)]
    [InlineData("a\nbb", 2)]
    [InlineData("only", 0)]
    [InlineData("only\n", 0)]
    [InlineData("", 0)]
    public async Task LastLineStart_WithAndWithoutTrailingNewline(string text, long expected)
    {
        using var f = new TempLog(text);
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(expected, ByteLineReader.LastLineStart(doc));
    }

    [Fact]
    public async Task PreviousLineStart_WalksBackToTheFirstLine()
    {
        using var f = new TempLog("a\r\nbb\r\nccc\r\n");
        using var doc = await OpenIndexed(f.Path);

        long start = ByteLineReader.LastLineStart(doc);
        var starts = new List<long> { start };
        while ((start = ByteLineReader.PreviousLineStart(doc, start)) >= 0) starts.Add(start);

        Assert.Equal([7L, 3L, 0L], starts);
        Assert.Equal(-1, ByteLineReader.PreviousLineStart(doc, 0));
    }

    [Fact]
    public async Task NextLineStart_WalksForwardAndReturnsMinusOneAtTheEnd()
    {
        using var f = new TempLog("a\r\nbb\r\nccc");
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(3, ByteLineReader.NextLineStart(doc, 0));
        Assert.Equal(7, ByteLineReader.NextLineStart(doc, 3));
        Assert.Equal(-1, ByteLineReader.NextLineStart(doc, 7));
    }

    [Fact]
    public async Task NextLineStart_TrailingNewlineIsNotALine()
    {
        using var f = new TempLog("a\nb\n");
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(2, ByteLineReader.NextLineStart(doc, 0));
        Assert.Equal(-1, ByteLineReader.NextLineStart(doc, 2));
    }

    [Fact]
    public async Task PreviousLineStart_Utf16()
    {
        string path = Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var bytes = new List<byte> { 0xFF, 0xFE };
            bytes.AddRange(Encoding.Unicode.GetBytes("a\nbb\nccc\n"));
            File.WriteAllBytes(path, bytes.ToArray());
            using var doc = await OpenIndexed(path);
            Assert.Equal(3, doc.LineCount);

            long last = ByteLineReader.LastLineStart(doc);
            long second = ByteLineReader.PreviousLineStart(doc, last);
            long first = ByteLineReader.PreviousLineStart(doc, second);

            Assert.Equal(doc.GetLine(2).StartOffset, last);
            Assert.Equal(doc.GetLine(1).StartOffset, second);
            Assert.Equal(doc.GetLine(0).StartOffset, first);
            Assert.Equal(2, first);
            Assert.Equal(-1, ByteLineReader.PreviousLineStart(doc, first));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PreviousLineStart_BeforeTheIndexReachesIt()
    {
        string path = DataDirectory.NewFilePath("byte-line-reader");
        try
        {
            LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = 50L << 20, Seed = 7 }, path);
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false, ScanBufferSize = 4096 });   // small scan buffer: slow index, deliberately not awaited

            long indexedAtStart = doc.IndexedBytes;
            var watch = Stopwatch.StartNew();
            var offsets = new List<long>();
            long start = ByteLineReader.LastLineStart(doc);
            offsets.Add(start);
            for (int i = 0; i < 1000; i++)
            {
                start = ByteLineReader.PreviousLineStart(doc, start);
                Assert.True(start >= 0);
                offsets.Add(start);
            }
            watch.Stop();
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"indexed at start {indexedAtStart:N0} of {doc.ByteLength:N0} B; complete after walk: {doc.IsIndexComplete}; {watch.ElapsedMilliseconds} ms");

            await doc.WaitForIndexAsync(Ct);
            long lines = doc.LineCount;
            for (int i = 0; i < offsets.Count; i++)
                Assert.Equal(doc.GetLine(lines - 1 - i).StartOffset, offsets[i]);
            Assert.True(watch.ElapsedMilliseconds < 200, $"took {watch.ElapsedMilliseconds} ms");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PreviousLineStart_LongLine_StopsAtTheScanCap()
    {
        using var f = new TempLog(new string('x', 3 << 20) + "\nlast\n");
        using var doc = await OpenIndexed(f.Path);
        long last = ByteLineReader.LastLineStart(doc);
        Assert.Equal((3 << 20) + 1, last);

        long previous = ByteLineReader.PreviousLineStart(doc, last);

        Assert.Equal(last - ByteLineReader.MaxBackScanBytes, previous);
    }
}
