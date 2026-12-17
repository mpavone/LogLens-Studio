using LogGen;
using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;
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
    public void PreviousLineStart_OverADocumentWithNothingIndexed_WalksAllLines()
    {
        var lines = Enumerable.Range(0, 3000).Select(i => new string('a', i % 90) + i).ToArray();
        var doc = new UnindexedDocument(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var expected = new List<long>();
        long offset = 0;
        foreach (string l in lines) { expected.Add(offset); offset += l.Length + 1; }
        expected.Reverse();

        var actual = new List<long>();
        for (long s = ByteLineReader.LastLineStart(doc); s >= 0; s = ByteLineReader.PreviousLineStart(doc, s))
            actual.Add(s);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task PreviousLineStart_BeforeTheIndexReachesIt()
    {
        string path = DataDirectory.NewFilePath("byte-line-reader");
        try
        {
            LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = 50L << 20, Seed = 7 }, path);
            // Small scan buffer: slow index, deliberately not awaited.
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false, ScanBufferSize = 4096 });

            var offsets = new List<long>();
            int unindexedSteps = 0;
            long unindexedTicks = 0;

            long Step(Func<long> read)
            {
                bool wasIncomplete = !doc.IsIndexComplete;
                long before = doc.IndexedBytes;
                long t0 = Stopwatch.GetTimestamp();
                long r = read();
                long elapsed = Stopwatch.GetTimestamp() - t0;
                // Unindexed only if the index was behind the region both before and after the call.
                if (wasIncomplete && r >= 0 && before < r && doc.IndexedBytes < r)
                {
                    unindexedSteps++;
                    unindexedTicks += elapsed;
                }
                return r;
            }

            long start = Step(() => ByteLineReader.LastLineStart(doc));
            Assert.True(unindexedSteps == 1, "premise: LastLineStart must run before the index reached the end of the file");
            offsets.Add(start);
            for (int i = 0; i < 1000; i++)
            {
                long prev = start;
                start = Step(() => ByteLineReader.PreviousLineStart(doc, prev));
                Assert.True(start >= 0);
                offsets.Add(start);
            }
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{unindexedSteps} of {offsets.Count} steps read unindexed; complete after walk: {doc.IsIndexComplete}");

            // The 200 ms target (scaled: TimeBudget) applies to the steps that really ran before the index got there.
            double unindexedMs = unindexedTicks * 1000.0 / Stopwatch.Frequency;
            Assert.True(unindexedMs < TimeBudget.Ms(200),
                $"{unindexedSteps} unindexed steps took {unindexedMs:F0} ms (bound {TimeBudget.Ms(200)} ms)");

            await doc.WaitForIndexAsync(Ct);
            long lines = doc.LineCount;
            for (int i = 0; i < offsets.Count; i++)
                Assert.Equal(doc.GetLine(lines - 1 - i).StartOffset, offsets[i]);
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

    /// <summary>Raw bytes, nothing indexed; <see cref="FindNextLineStart"/> answers from the bytes alone.</summary>
    private sealed class UnindexedDocument(byte[] bytes) : ITextDocument
    {
        public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
        public long ByteLength => bytes.Length;
        public long LineCount => 0;
        public long IndexedBytes => 0;
        public bool IsIndexComplete => false;
        public LineEnding DominantLineEnding => LineEnding.Lf;
        public long LfCount => 0;
        public long CrLfCount => 0;
        public (long Line, long Bytes) LongestLine => (0, 0);

        public long FindNextLineStart(long byteOffset)
        {
            for (long o = Math.Max(0, byteOffset); o < bytes.Length; o++)
                if (o == 0 || bytes[o - 1] == (byte)'\n') return o;
            return bytes.Length;
        }

        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) => throw new NotSupportedException();
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes) => throw new NotSupportedException();
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => throw new NotSupportedException();
        public long LineAtOffset(long byteOffset) => -1;
        public int ReadBytes(long offset, Span<byte> destination) => throw new NotSupportedException();
        public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
    }
}
