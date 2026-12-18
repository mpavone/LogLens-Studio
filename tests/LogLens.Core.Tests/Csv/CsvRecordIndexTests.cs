using System.Diagnostics;
using System.Text;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Text;

namespace LogLens.Core.Tests.Csv;

/// <summary>Holds a throughput test and a memory measurement, so it must not run beside other tests.</summary>
[CollectionDefinition(nameof(CsvRecordIndexTests), DisableParallelization = true)]
public sealed class CsvRecordIndexCollection;

[Collection(nameof(CsvRecordIndexTests))]
public class CsvRecordIndexTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly CsvDialect Comma = new(',');
    private static readonly DetectedEncoding Utf8 = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ListSink : ICsvRecordSink
    {
        private long _open = -1;
        public List<(long Start, long Next, int Fields, bool Malformed)> Records { get; } = [];
        public void RecordStart(long offset) => _open = offset;

        public void RecordEnd(long nextStart, int fieldCount, bool malformed)
        {
            Records.Add((_open, nextStart, fieldCount, malformed));
            _open = -1;
        }
    }

    /// <summary>One <see cref="CsvScanner"/> pass over all of <paramref name="data"/>, re-reads honoured.</summary>
    private static ListSink ScanOnce(byte[] data)
    {
        var sink = new ListSink();
        var scanner = new CsvScanner(Comma, Utf8);
        long pos = 0;
        while (true)
        {
            scanner.Scan(data.AsSpan((int)pos), pos, sink, final: true);
            if (scanner.ResumeOffset == data.Length) return sink;
            pos = scanner.ResumeOffset;
        }
    }

    private static async Task<(LogDocument Doc, CsvRecordIndex Index)> OpenIndexed(string path)
    {
        var doc = LogDocument.Open(path, Manual);
        var index = CsvRecordIndex.Start(doc, Comma);
        await index.WaitForCompleteAsync(Ct);
        return (doc, index);
    }

    [Fact]
    public async Task Index_MatchesScanner_OnGeneratedFile()
    {
        // TODO(Task 11): build with LogGen --format csv.
        var sb = new StringBuilder("id,level,message,extra\n");
        for (int i = 0; i < 10_000; i++)
        {
            string message = (i % 3) switch
            {
                0 => $"\"multi\nline {i}\r\nwith \"\"quotes\"\", and commas\"",
                1 => $"plain message {i} with some padding to make the file larger than one mebibyte and then some more padding",
                _ => $"\"quoted, single line {i}, padded with more text to reach the size we need\"",
            };
            sb.Append(i).Append(i % 7 == 0 ? ",ERROR," : ",INFO,").Append(message).Append(",extra column with padding text\n");
        }
        byte[] data = Encoding.UTF8.GetBytes(sb.ToString());
        Assert.True(data.Length > 1 << 20);
        var expected = ScanOnce(data).Records;

        using var f = TempFile.WithBytes(data);
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.True(index.IsComplete);
            Assert.Equal(10_001, expected.Count);
            Assert.Equal(expected.Count, index.RecordCount);
            Assert.Equal(data.Length, index.IndexedBytes);
            for (int r = 0; r < expected.Count; r++)
            {
                Assert.Equal(expected[r].Start, index.RecordStart(r));
                Assert.Equal(expected[r].Next, index.RecordEnd(r));
                Assert.Equal(expected[r].Fields, index.FieldCount(r));
                Assert.False(index.IsMalformed(r));
            }
            Assert.Equal(4, index.MaxFieldCount);
            Assert.Equal(1, index.RecordAtOffset(expected[1].Start));
            Assert.Equal(3, index.RecordAtOffset(expected[3].Start + 12)); // inside the multi-line cell
            Assert.Equal(-1, index.RecordAtOffset(data.Length));
        }
    }

    [Fact]
    public async Task Index_UnclosedQuote_OnlyOneRecordMalformed()
    {
        const int records = 50_000;
        var sb = new StringBuilder();
        var lineStarts = new long[records];
        for (int i = 0; i < records; i++)
        {
            lineStarts[i] = sb.Length; // ASCII: chars == bytes
            sb.Append(i).Append(i == 100 ? ",\"stray" : ",value").Append(",some padding text for a longer line\n");
        }
        Assert.True(sb.Length - lineStarts[101] > CsvScanner.MaxQuotedFieldBytes);

        using var f = TempFile.WithText(sb.ToString());
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(records, index.RecordCount);
            for (int r = 0; r < records; r++)
            {
                Assert.Equal(lineStarts[r], index.RecordStart(r));
                Assert.Equal(r == 100, index.IsMalformed(r));
            }
        }
    }

    [Fact]
    public async Task Index_UnclosedQuoteAtEnd_SmallFile_SplitsAtFirstLineBreak()
    {
        // The quote cannot close: at the end of data the record ends at its first LF and the rest is re-scanned.
        using var f = TempFile.WithText("a,b\n1,\"x\n2,y\n3,z\n");
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(4, index.RecordCount);
            Assert.Equal([0, 4, 9, 13], Enumerable.Range(0, 4).Select(r => index.RecordStart(r)));
            Assert.True(index.IsMalformed(1));
            Assert.False(index.IsMalformed(2));
            Assert.Equal(17, index.RecordEnd(3));
        }
    }

    [Fact]
    public async Task Index_Append_ContinuesInsideOpenQuote()
    {
        using var f = TempFile.WithText("1,\"ab");
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(1, index.RecordCount); // the last record, without a line break, is counted
            Assert.Equal(5, index.RecordEnd(0));
            long version = index.Version;

            f.AppendText("c\"\n2,x\n");
            await doc.CheckForChangesAsync();
            await Poll.UntilAsync(() => index.IndexedBytes == 12 && index.IsComplete, "the appended records");

            Assert.Equal(2, index.RecordCount);
            Assert.Equal(8, index.RecordEnd(0)); // 1,"abc"\n
            Assert.Equal(8, index.RecordStart(1));
            Assert.Equal(12, index.RecordEnd(1));
            Assert.False(index.IsMalformed(0));
            Assert.Equal(2, index.FieldCount(0));
            Assert.Equal(version, index.Version);
        }
    }

    [Fact]
    public async Task Index_Append_ExtendsUnterminatedLastRecord_KeepsItsNumber()
    {
        using var f = TempFile.WithText("a,b\n1,2");
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(2, index.RecordCount);
            f.AppendText("3,4\n5,6,7\n");
            await doc.CheckForChangesAsync();
            await Poll.UntilAsync(() => index.IndexedBytes == 17 && index.IsComplete, "the appended records");

            Assert.Equal(3, index.RecordCount);
            Assert.Equal(4, index.RecordStart(1));
            Assert.Equal(11, index.RecordStart(2));
            Assert.Equal(3, index.FieldCount(1)); // "1,23,4"
            Assert.Equal(3, index.FieldCount(2));
            Assert.Equal(2, index.FieldCount(0));
            Assert.Equal(3, index.MaxFieldCount);
        }
    }

    [Fact]
    public async Task Index_Reload_Rebuilds()
    {
        using var f = TempFile.WithText("1,a\n2,b\n3,c\n4,d\n");
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(4, index.RecordCount);
            long version = index.Version;
            var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Rebuilt += (_, _) => rebuilt.TrySetResult();

            File.WriteAllText(f.Path, "x,y,z\n");
            await doc.CheckForChangesAsync();
            await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await Poll.UntilAsync(() => index.IsComplete && index.IndexedBytes == 6, "the rebuilt index");

            Assert.NotEqual(version, index.Version);
            Assert.Equal(1, index.RecordCount);
            Assert.Equal(3, index.FieldCount(0));
            Assert.Equal(3, index.MaxFieldCount);
            Assert.Equal(6, index.RecordEnd(0));
        }
    }

    [Fact]
    public async Task Index_AppendClosesQuote_ResplitsTail_NewVersion()
    {
        // At the end of data the open quote cannot close: the tail splits it into two records.
        using var f = TempFile.WithText("1,\"x\n2,y\n");
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(2, index.RecordCount);
            long version = index.Version;
            var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Rebuilt += (_, _) => rebuilt.TrySetResult();

            f.AppendText("z\"\n"); // the quote closes: the whole file is one record, record 1 is retracted
            await doc.CheckForChangesAsync();
            await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await Poll.UntilAsync(() => index.IsComplete && index.IndexedBytes == 12, "the re-split index");

            Assert.NotEqual(version, index.Version);
            Assert.Equal(1, index.RecordCount);
            Assert.Equal(2, index.FieldCount(0));
            Assert.False(index.IsMalformed(0));
        }
    }

    [Fact]
    public async Task Index_Append_KeepsVersion_WhenNothingIsRetracted()
    {
        using var f = TempFile.WithText("a,b\n1,2");
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            long version = index.Version;
            int rebuilt = 0;
            index.Rebuilt += (_, _) => Interlocked.Increment(ref rebuilt);
            f.AppendText("\n3,4\n");
            await doc.CheckForChangesAsync();
            await Poll.UntilAsync(() => index.IsComplete && index.IndexedBytes == 12, "the appended records");
            Assert.Equal(3, index.RecordCount);
            Assert.Equal(version, index.Version);
            Assert.Equal(0, Volatile.Read(ref rebuilt));
        }
    }

    [Fact]
    public async Task Index_LengthBelowScanned_BeforeReload_StopsWithoutError()
    {
        // LogDocument publishes a truncated length before it raises Reloaded: a continuation queued meanwhile must
        // stop quietly instead of scanning backwards.
        var doc = new ByteDocument("a,b\n1,2\n"u8.ToArray());
        using var index = CsvRecordIndex.Start(doc, Comma, () => doc.Generation);
        await index.WaitForCompleteAsync(Ct);
        Assert.Equal(2, index.RecordCount);

        int calls = 0;
        doc.LengthOverride = () => Interlocked.Increment(ref calls) == 1 ? 20 : 3; // growth seen, then truncated
        doc.Raise(DocumentChangeKind.Appended);
        await index.WaitForCompleteAsync(Ct); // must not throw

        Assert.True(calls >= 2);
        Assert.Equal(2, index.RecordCount);
        Assert.Equal(8, index.IndexedBytes);
    }

    [Fact]
    public async Task Index_Deleted_StopsScanning_KeepsWhatIsIndexed()
    {
        var data = new byte[3 * CsvRecordIndex.BufferSize];
        for (int i = 0; i < data.Length; i += 4) "1,2\n"u8.CopyTo(data.AsSpan(i));
        var doc = new ByteDocument(data);
        using var gate = new ManualResetEventSlim(false);
        doc.ReadGate = gate;
        using var index = CsvRecordIndex.Start(doc, Comma, () => doc.Generation);
        await Poll.UntilAsync(() => doc.ReadsStarted > 0, "the first read");

        doc.Raise(DocumentChangeKind.Deleted);
        gate.Set();
        await index.WaitForCompleteAsync(Ct);

        Assert.True(index.IsComplete);
        Assert.Equal(CsvRecordIndex.BufferSize, index.IndexedBytes); // stopped after the read in progress
        Assert.Equal(CsvRecordIndex.BufferSize / 4, index.RecordCount);
        Assert.Equal(1, doc.ReadsStarted);

        doc.Raise(DocumentChangeKind.IndexProgress); // still deleted: no more scanning
        await index.WaitForCompleteAsync(Ct);
        Assert.Equal(1, doc.ReadsStarted);
        Assert.Equal(CsvRecordIndex.BufferSize, index.IndexedBytes);
    }

    [Fact]
    public async Task Index_StaleGenerationEvents_AreIgnored()
    {
        var doc = new ByteDocument("a,b\n"u8.ToArray()) { Generation = 1 };
        using var index = CsvRecordIndex.Start(doc, Comma, () => doc.Generation);
        await index.WaitForCompleteAsync(Ct);
        long version = index.Version;
        int rebuilt = 0;
        index.Rebuilt += (_, _) => Interlocked.Increment(ref rebuilt);

        doc.Raise(DocumentChangeKind.Reloaded, generation: 1); // the content already indexed
        doc.Data = "a,b\n1,2\n"u8.ToArray();
        doc.Raise(DocumentChangeKind.Appended, generation: 0); // an older content's growth
        await index.WaitForCompleteAsync(Ct);
        Assert.Equal(version, index.Version);
        Assert.Equal(1, index.RecordCount);

        doc.Raise(DocumentChangeKind.Appended, generation: 1);
        await index.WaitForCompleteAsync(Ct);
        Assert.Equal(2, index.RecordCount);
        Assert.Equal(version, index.Version);
        Assert.Equal(0, Volatile.Read(ref rebuilt));
    }

    [Fact]
    public async Task Index_Changed_RaisedAtCompletion()
    {
        using var f = TempFile.WithText("a,b\n1,2\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var index = CsvRecordIndex.Start(doc, Comma);
        index.Changed += (_, _) =>
        {
            if (index.IsComplete) changed.TrySetResult();
        };
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(2, index.RecordCount);
    }

    [Fact]
    public async Task Index_Throughput()
    {
        const int size = 64 << 20;
        var data = new byte[size];
        byte[] line = Encoding.ASCII.GetBytes("2026-12-18T10:00:00.000,INFO,\"service, main\",request handled in 12 ms,42\n");
        int pos = 0;
        while (pos + line.Length <= size)
        {
            line.CopyTo(data, pos);
            pos += line.Length;
        }
        data.AsSpan(pos).Fill((byte)'x');

        using var f = TempFile.WithBytes(data);
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct); // no competing line indexing while measuring

        var clock = Stopwatch.StartNew();
        using var index = CsvRecordIndex.Start(doc, Comma);
        await index.WaitForCompleteAsync(Ct);
        clock.Stop();

        Assert.True(index.IsComplete);
        Assert.Equal(size / line.Length + 1, index.RecordCount);
        double mbPerSecond = size / 1e6 / clock.Elapsed.TotalSeconds;
        TestContext.Current.TestOutputHelper?.WriteLine($"CSV record index: 64 MiB in {clock.ElapsedMilliseconds} ms = {mbPerSecond:F0} MB/s");
        Assert.True(clock.ElapsedMilliseconds <= TimeBudget.Ms(64 * 1000 / 300),
            $"64 MiB indexed in {clock.ElapsedMilliseconds} ms (budget {TimeBudget.Ms(64 * 1000 / 300)} ms)");
    }

    [Fact]
    public async Task Index_Memory_FewBytesPerRecord()
    {
        const int records = 1_000_000;
        var data = new byte[records * 4];
        for (int i = 0; i < records; i++) "1,2\n"u8.CopyTo(data.AsSpan(i * 4));

        using var f = TempFile.WithBytes(data);
        var (doc, index) = await OpenIndexed(f.Path);
        using (doc)
        using (index)
        {
            Assert.Equal(records, index.RecordCount);
            double perRecord = (double)index.ApproximateMemoryBytes / records;
            TestContext.Current.TestOutputHelper?.WriteLine($"CSV record index: {perRecord:F2} B/record");
            Assert.True(perRecord <= 4, $"{perRecord:F2} B/record");
        }
    }

    /// <summary>In-memory bytes with a settable length and generation; raises <see cref="Changed"/> synchronously
    /// on <see cref="Raise"/>. Reads wait for <see cref="ReadGate"/> when set.</summary>
    private sealed class ByteDocument(byte[] data) : ITextDocument
    {
        private int _readsStarted;

        public volatile byte[] Data = data;
        public Func<long>? LengthOverride { get; set; }
        public ManualResetEventSlim? ReadGate { get; set; }
        public long Generation { get; set; }
        public int ReadsStarted => Volatile.Read(ref _readsStarted);

        public void Raise(DocumentChangeKind kind, long? generation = null) =>
            Changed?.Invoke(this, new DocumentChangedEventArgs(kind, 0, Data.Length, generation ?? Generation));

        public DetectedEncoding Encoding => Utf8;
        public long ByteLength => LengthOverride?.Invoke() ?? Data.Length;
        public long LineCount => 0;
        public long IndexedBytes => 0;
        public bool IsIndexComplete => true;
        public LineEnding DominantLineEnding => LineEnding.Lf;
        public long LfCount => 0;
        public long CrLfCount => 0;
        public (long Line, long Bytes) LongestLine => (0, 0);
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) => throw new NotSupportedException();
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes) => throw new NotSupportedException();
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => throw new NotSupportedException();
        public long FindNextLineStart(long byteOffset) => throw new NotSupportedException();
        public long LineAtOffset(long byteOffset) => throw new NotSupportedException();

        public int ReadBytes(long offset, Span<byte> destination)
        {
            Interlocked.Increment(ref _readsStarted);
            ReadGate?.Wait(TimeSpan.FromSeconds(30));
            var bytes = Data;
            if (offset >= bytes.Length) return 0;
            int n = (int)Math.Min(destination.Length, bytes.Length - offset);
            bytes.AsSpan((int)offset, n).CopyTo(destination);
            return n;
        }

        public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<DocumentChangedEventArgs>? Changed;
    }
}
