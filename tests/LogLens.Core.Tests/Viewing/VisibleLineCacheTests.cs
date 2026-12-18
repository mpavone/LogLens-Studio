using System.Diagnostics;
using LogLens.Core.Documents;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Text;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

public sealed class VisibleLineCacheTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Miss_ReturnsFalse_ThenLinesArrive()
    {
        var doc = new FakeTextDocument(100);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(100));
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.LinesArrived += (_, _) => arrived.TrySetResult();

        Assert.False(cache.TryGet(5, out _));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(cache.TryGet(5, out var line));
        Assert.Equal(new DisplayLine(5, 5, "line 5", false, 6), line);
    }

    [Fact]
    public async Task Prefetch_FetchesWindow()
    {
        var doc = new FakeTextDocument(100);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(100));
        cache.Prefetch(10, 20);
        await Poll.UntilAsync(() => cache.TryGet(29, out _), "row 29");
        for (long r = 10; r < 30; r++)
        {
            Assert.True(cache.TryGet(r, out var line));
            Assert.Equal(FakeTextDocument.TextOf(r), line.Text);
        }
    }

    [Fact]
    public async Task OutOfRangeRows_AreNotFetched()
    {
        var doc = new FakeTextDocument(10);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(10));
        Assert.False(cache.TryGet(-1, out _));
        Assert.False(cache.TryGet(10, out _));
        cache.Prefetch(8, 100);
        await Poll.UntilAsync(() => cache.TryGet(9, out _), "row 9");
        await Task.Delay(50, Ct);
        Assert.Equal(2, doc.Reads);
    }

    [Fact]
    public async Task Capacity_EvictsLeastRecentlyUsed()
    {
        var doc = new FakeTextDocument(1000);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(1000), capacity: 8);
        cache.Prefetch(0, 4);
        await Poll.UntilAsync(() => cache.TryGet(3, out _), "row 3");
        Assert.True(cache.TryGet(0, out _)); // touch 0: most recently used
        cache.Prefetch(100, 5);
        await Poll.UntilAsync(() => cache.TryGet(104, out _), "row 104");

        Assert.True(cache.TryGet(0, out _));
        Assert.False(cache.TryGet(1, out _)); // evicted (least recently used)
    }

    [Fact]
    public async Task TruncatedLine_ReportsFullByteLength()
    {
        using var f = new TempLog(new string('x', 100_000) + "\nshort\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(doc);
        using var cache = new VisibleLineCache(doc, rows);

        cache.Prefetch(0, 2);
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1");

        Assert.True(cache.TryGet(0, out var line));
        Assert.True(line.Truncated);
        Assert.Equal(100_000, line.FullByteLength);
        Assert.Equal(LineText.DefaultMaxBytes, line.Text.Length);
        Assert.True(cache.TryGet(1, out var shortLine));
        Assert.Equal(new DisplayLine(1, 1, "short", false, 5), shortLine);
    }

    [Fact]
    public async Task UnterminatedTruncatedLastLine_ReportsFullByteLength()
    {
        using var f = new TempLog("a\n" + new string('y', 100_000));
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var cache = new VisibleLineCache(doc, new DocumentRowSource(doc));

        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1");
        Assert.True(cache.TryGet(1, out var line));
        Assert.True(line.Truncated);
        Assert.Equal(100_000, line.FullByteLength);
    }

    [Fact]
    public async Task ControlCharacters_AreMappedForDisplay()
    {
        using var f = new TempLog("a\u001Bb\tc\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var cache = new VisibleLineCache(doc, new DocumentRowSource(doc));

        await Poll.UntilAsync(() => cache.TryGet(0, out _), "row 0");
        Assert.True(cache.TryGet(0, out var line));
        Assert.Equal("a␛b\tc", line.Text);
    }

    [Fact]
    public async Task GenerationChangeDuringFetch_StaleBatchNotServed()
    {
        using var f = new TempLog("old0\nold1\nold2\nold3\n");
        using var inner = LogDocument.Open(f.Path, Manual);
        await inner.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(inner);
        var doc = new InterceptingDocument(inner);
        // After the first line of the first batch was read (old content), the file is truncated and the
        // document reloads: the rest of the batch reads the new generation, the batch is mixed and stale.
        doc.AfterFirstRead = () =>
        {
            f.Write("new0\nnew1\n");
            inner.CheckForChangesAsync().GetAwaiter().GetResult();
            inner.WaitForIndexAsync().GetAwaiter().GetResult();
        };
        using var cache = new VisibleLineCache(doc, rows, 4096, VisibleLineCache.DefaultMaxChars, () => inner.Generation);
        var served = new List<string>();
        cache.LinesArrived += (_, _) =>
        {
            // A stored stale batch would show up here as a miss (its rows keyed by the old generation).
            lock (served) served.Add(cache.TryGet(0, out var l) ? l.Text : "<miss>");
        };

        cache.Prefetch(0, 4);
        // The dropped batch is re-requested by the cache itself (no further TryGet/Prefetch needed).
        await Poll.UntilAsync(() => { lock (served) return served.Count > 0; }, "a served batch");

        Assert.Equal(1, inner.Generation);
        lock (served) Assert.All(served, s => Assert.Equal("new0", s));
        Assert.True(cache.TryGet(0, out var line0));
        Assert.Equal("new0", line0.Text);
        // Row 1 is the last (possibly growing) line: when the reload's Changed event is delivered while the retry
        // batch runs, that batch drops it by design and the next miss refetches it.
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1");
        Assert.True(cache.TryGet(1, out var line1));
        Assert.Equal("new1", line1.Text);
        Assert.False(cache.TryGet(2, out _)); // gone in the new content
        Assert.True(cache.BatchesFetched >= 2);
    }

    [Fact]
    public async Task GrowingLastLine_IsRefetched()
    {
        using var f = new TempLog("a\nb");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var rows = new DocumentRowSource(doc);
        using var cache = new VisibleLineCache(doc, rows);
        cache.Prefetch(0, 2);
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1");

        f.Append("cd\ne\n");
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);

        await Poll.UntilAsync(() => cache.TryGet(1, out var l) && l.Text == "bcd", "row 1 = bcd");
        Assert.True(cache.TryGet(0, out var line0));
        Assert.Equal("a", line0.Text);
    }

    [Fact]
    public async Task RapidPrefetch_IsCoalesced()
    {
        // Reads block until every request was made: the first batch is in flight meanwhile and the 9,999
        // later windows coalesce into one pending window.
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(1_000_000, gate);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(1_000_000));

        for (int i = 0; i < 10_000; i++) cache.Prefetch(i, 50);
        gate.Set();

        await Poll.UntilAsync(() => cache.TryGet(9_999 + 49, out _), "last window");
        Assert.True(cache.TryGet(9_999, out var first));
        Assert.Equal(FakeTextDocument.TextOf(9_999), first.Text);
        Assert.InRange(cache.BatchesFetched, 1, 49);
    }

    [Fact]
    public async Task Invalidate_DropsEntries()
    {
        var doc = new FakeTextDocument(10);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(10));
        await Poll.UntilAsync(() => cache.TryGet(0, out _), "row 0");
        cache.Invalidate();
        Assert.False(cache.TryGet(0, out _));
        await Poll.UntilAsync(() => cache.TryGet(0, out _), "row 0 again");
    }

    [Fact]
    public void Dispose_StopsServingAndIsIdempotent()
    {
        var doc = new FakeTextDocument(10);
        var cache = new VisibleLineCache(doc, new FakeRowSource(10));
        cache.Dispose();
        cache.Dispose();
        Assert.False(cache.TryGet(0, out _));
        cache.Prefetch(0, 5);
    }

    [Fact]
    public async Task CharBudget_BoundsMemory_KeepsLruOrder()
    {
        const int lineChars = 65536; // 64 KiB lines: 128 fit in the default 8,388,608-char budget
        var doc = new FakeTextDocument(1000, lineChars: lineChars);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(1000));
        cache.Prefetch(0, 100);
        await Poll.UntilAsync(() => cache.Usage.Rows == 100, "rows 0..99");
        Assert.True(cache.TryGet(0, out _)); // touch 0: most recently used
        cache.Prefetch(100, 100);
        await Poll.UntilAsync(() => cache.TryGet(199, out _), "row 199");

        var (rows, chars) = cache.Usage;
        Assert.True(chars <= VisibleLineCache.DefaultMaxChars, $"{chars} chars cached");
        Assert.Equal(VisibleLineCache.DefaultMaxChars / lineChars, rows);
        Assert.True(cache.TryGet(0, out _));    // recently used: kept
        Assert.True(cache.TryGet(150, out _));
        Assert.False(cache.TryGet(1, out _));   // least recently used: evicted
    }

    [Fact]
    public async Task LineLargerThanBudget_IsCachedAlone()
    {
        var doc = new FakeTextDocument(10, lineChars: 100);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(10), capacity: 4096, maxChars: 50);
        cache.Prefetch(0, 3);
        await Poll.UntilAsync(() => cache.TryGet(0, out _), "row 0");
        Assert.Equal((1, 100L), cache.Usage);
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1");
        Assert.Equal((1, 100L), cache.Usage);
    }

    [Fact]
    public async Task FarMiss_ReplacesWaitingWindow()
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(10_000, gate);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(10_000));
        cache.Prefetch(9_000, 1);                        // in flight, blocked
        await Poll.UntilAsync(() => doc.Reads == 1, "batch in flight");
        cache.Prefetch(0, 50);                           // waiting
        Assert.False(cache.TryGet(4_000, out _));       // far away: replaces the waiting window
        gate.Set();

        await Poll.UntilAsync(() => cache.Usage.Rows == 2, "rows 9000 and 4000");
        await Task.Delay(50, Ct);
        Assert.Equal(2, doc.Reads);
        Assert.Equal(2, cache.Usage.Rows);
    }

    [Fact]
    public async Task NearMiss_MergesWithWaitingWindow()
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(10_000, gate);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(10_000));
        cache.Prefetch(9_000, 1);
        await Poll.UntilAsync(() => doc.Reads == 1, "batch in flight");
        cache.Prefetch(0, 50);
        Assert.False(cache.TryGet(50 + 64, out _));     // gap of 64 rows: merged
        gate.Set();

        await Poll.UntilAsync(() => cache.Usage.Rows == 1 + 115, "rows 0..114 and 9000");
        await Task.Delay(50, Ct);
        Assert.Equal(1 + 115, doc.Reads);
    }

    [Fact]
    public async Task DisposeMidBatch_StopsReadingAndRaisesNothing()
    {
        var traced = new MarkerListener(FakeTextDocument.DisposedMessage);
        Trace.Listeners.Add(traced);
        try
        {
            using var gate = new ManualResetEventSlim(false);
            var doc = new FakeTextDocument(1000, gate);
            var cache = new VisibleLineCache(doc, new FakeRowSource(1000));
            int arrived = 0;
            cache.LinesArrived += (_, _) => Interlocked.Increment(ref arrived);
            cache.Prefetch(0, 50);
            await Poll.UntilAsync(() => doc.Reads == 1, "batch in flight");

            cache.Dispose();
            doc.Disposed = true; // the owner disposes the document right after the cache
            gate.Set();
            await Task.Delay(200, Ct);

            Assert.Equal(1, doc.Reads);
            Assert.Equal(0, Volatile.Read(ref arrived));
            Assert.False(traced.Seen);
        }
        finally
        {
            Trace.Listeners.Remove(traced);
        }
    }

    [Fact]
    public async Task InvalidateMidBatch_DropsTheBatch()
    {
        using var gate = new ManualResetEventSlim(false);
        var doc = new FakeTextDocument(1000, gate);
        using var cache = new VisibleLineCache(doc, new FakeRowSource(1000));
        cache.Prefetch(0, 5);
        await Poll.UntilAsync(() => doc.Reads == 1, "batch in flight");

        cache.Invalidate();
        gate.Set();
        await Poll.UntilAsync(() => cache.BatchesFetched == 1, "batch done");
        await Task.Delay(50, Ct);

        Assert.Equal(1, doc.Reads);          // stopped after the read in progress
        Assert.Equal((0, 0L), cache.Usage);  // read before Invalidate: not stored
    }

    private sealed class MarkerListener(string marker) : TraceListener
    {
        private volatile bool _seen;
        public bool Seen => _seen;
        public override void Write(string? message) { if (message?.Contains(marker) == true) _seen = true; }
        public override void WriteLine(string? message) => Write(message);
    }

    /// <summary>Delegates to a <see cref="LogDocument"/>; runs <see cref="AfterFirstRead"/> once after the first read.</summary>
    private sealed class InterceptingDocument(LogDocument inner) : ITextDocument
    {
        private int _reads;
        public Action? AfterFirstRead { get; set; }
        public DetectedEncoding Encoding => inner.Encoding;
        public long ByteLength => inner.ByteLength;
        public long LineCount => inner.LineCount;
        public long IndexedBytes => inner.IndexedBytes;
        public bool IsIndexComplete => inner.IsIndexComplete;
        public LineEnding DominantLineEnding => inner.DominantLineEnding;
        public long LfCount => inner.LfCount;
        public long CrLfCount => inner.CrLfCount;
        public (long Line, long Bytes) LongestLine => inner.LongestLine;
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) => inner.GetLine(line, maxBytes);

        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
        {
            bool ok = inner.TryGetLine(line, out text, maxBytes);
            if (Interlocked.Increment(ref _reads) == 1) AfterFirstRead?.Invoke();
            return ok;
        }

        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => inner.ReadLineAt(startOffset, maxBytes);
        public long FindNextLineStart(long byteOffset) => inner.FindNextLineStart(byteOffset);
        public long LineAtOffset(long byteOffset) => inner.LineAtOffset(byteOffset);
        public int ReadBytes(long offset, Span<byte> destination) => inner.ReadBytes(offset, destination);
        public Task WaitForIndexAsync(CancellationToken ct = default) => inner.WaitForIndexAsync(ct);
        public event EventHandler<DocumentChangedEventArgs>? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }
    }

    [Fact]
    public async Task Colorizer_ColoursFetchedLines_NextBatchCarriesTheEndState()
    {
        // No comment markers: a look-back would read every line back to line 0.
        var text = string.Concat(Enumerable.Range(0, 40).Select(i => $"  \"k{i}\": {i},\n"));
        using var f = new TempLog("{\n" + text + "}\n");
        using var inner = LogDocument.Open(f.Path, Manual);
        await inner.WaitForIndexAsync(Ct);
        var doc = new RecordingDocument(inner);
        using var cache = new VisibleLineCache(doc, new DocumentRowSource(inner)) { Colorizer = new JsonColorizer() };

        cache.Prefetch(0, 20);
        await Poll.UntilAsync(() => cache.TryGet(19, out _), "rows 0-19");
        Assert.True(cache.TryGet(5, out var row5));
        Assert.Equal([new ColorSpan(2, 4, TokenClass.Key), new ColorSpan(6, 1, TokenClass.Punctuation),
            new ColorSpan(8, 1, TokenClass.Number), new ColorSpan(9, 1, TokenClass.Punctuation)], row5.Colors);
        int reads = doc.ReadThreads.Count;

        cache.Prefetch(20, 10);
        await Poll.UntilAsync(() => cache.TryGet(29, out _), "rows 20-29");

        Assert.Equal(reads + 10, doc.ReadThreads.Count);   // its own lines only: no look-back
        Assert.True(cache.TryGet(25, out var row25));
        Assert.Equal(TokenClass.Key, row25.Colors![0].Class);
    }

    [Fact]
    public async Task ColorizerChange_RefetchesTheLines()
    {
        using var f = new TempLog("{\n  \"a\": 1\n}\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var cache = new VisibleLineCache(doc, new DocumentRowSource(doc));
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1");
        Assert.True(cache.TryGet(1, out var plain));
        Assert.Null(plain.Colors);

        cache.Colorizer = new JsonColorizer();

        Assert.False(cache.TryGet(1, out _));
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "row 1 coloured");
        Assert.True(cache.TryGet(1, out var coloured));
        Assert.NotEqual(plain, coloured);
        Assert.Equal(TokenClass.Number, coloured.Colors![^1].Class);
    }

    [Fact]
    public async Task Colorizer_TruncatedLine_NextLineNotColouredAsComment()
    {
        using var f = new TempLog("<r>\n<!-- " + new string('x', 70_000) + " -->\n<a>\n</r>\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        using var cache = new VisibleLineCache(doc, new DocumentRowSource(doc)) { Colorizer = new XmlColorizer() };

        cache.Prefetch(0, 4);
        await Poll.UntilAsync(() => cache.TryGet(3, out _), "rows");

        Assert.True(cache.TryGet(1, out var cut));
        Assert.True(cut.Truncated);
        Assert.Contains(cut.Colors!, s => s.Class == TokenClass.Comment);
        Assert.True(cache.TryGet(2, out var after));
        Assert.DoesNotContain(after.Colors!, s => s.Class == TokenClass.Comment);
    }
    /// <summary>Delegates to a <see cref="LogDocument"/>, showing only its first <see cref="VisibleLines"/> lines (a
    /// document still growing, without a change event yet).</summary>
    private sealed class GrowingDocument(LogDocument inner) : ITextDocument
    {
        public long VisibleLines { get; set; } = inner.LineCount;
        public DetectedEncoding Encoding => inner.Encoding;
        public long ByteLength => inner.ByteLength;
        public long LineCount => VisibleLines;
        public long IndexedBytes => inner.IndexedBytes;
        public bool IsIndexComplete => inner.IsIndexComplete;
        public LineEnding DominantLineEnding => inner.DominantLineEnding;
        public long LfCount => inner.LfCount;
        public long CrLfCount => inner.CrLfCount;
        public (long Line, long Bytes) LongestLine => inner.LongestLine;
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) => inner.GetLine(line, maxBytes);
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes) =>
            inner.TryGetLine(line, out text, maxBytes);
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => inner.ReadLineAt(startOffset, maxBytes);
        public long FindNextLineStart(long byteOffset) => inner.FindNextLineStart(byteOffset);
        public long LineAtOffset(long byteOffset) => inner.LineAtOffset(byteOffset);
        public int ReadBytes(long offset, Span<byte> destination) => inner.ReadBytes(offset, destination);
        public Task WaitForIndexAsync(CancellationToken ct = default) => inner.WaitForIndexAsync(ct);
        public event EventHandler<DocumentChangedEventArgs>? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }
    }

    /// <summary>Records the start state of every range call; throws <see cref="Failure"/> when set.</summary>
    private sealed class ProbeColorizer(ISyntaxColorizer inner) : ISyntaxColorizer
    {
        public List<(long FirstLine, SyntaxState? Start)> Calls { get; } = [];
        public Exception? Failure { get; set; }
        public IReadOnlyList<ColorSpan> Colorize(ITextDocument doc, long line, string text) => inner.Colorize(doc, line, text);
        public IReadOnlyList<ColorSpan> Colorize(IReadOnlyList<string> lines, int index) => inner.Colorize(lines, index);
        public IReadOnlyList<IReadOnlyList<ColorSpan>> ColorizeRange(ITextDocument doc, long firstLine, IReadOnlyList<string> texts) =>
            inner.ColorizeRange(doc, firstLine, texts);
        public IReadOnlyList<IReadOnlyList<ColorSpan>> ColorizeRange(IReadOnlyList<string> lines, int first, int count) =>
            inner.ColorizeRange(lines, first, count);

        public SyntaxRange ColorizeRange(ITextDocument doc, long firstLine, IReadOnlyList<string> texts,
            IReadOnlyList<bool>? truncated, SyntaxState? startState)
        {
            lock (Calls) Calls.Add((firstLine, startState));
            if (Failure is { } failure) throw failure;
            return inner.ColorizeRange(doc, firstLine, texts, truncated, startState);
        }
    }

    [Fact]
    public async Task Colorizer_PreviousRowStillGrowing_ItsEndStateIsNotCarried()
    {
        using var f = new TempLog("{\n  \"a\": 1,\n  \"b\": 2,\n  \"c\": 3\n}\n");
        using var inner = LogDocument.Open(f.Path, Manual);
        await inner.WaitForIndexAsync(Ct);
        var doc = new GrowingDocument(inner) { VisibleLines = 2 };   // line 1 is the last one: still growing
        var colorizer = new ProbeColorizer(new JsonColorizer());
        using var cache = new VisibleLineCache(doc, new FakeRowSource(5)) { Colorizer = colorizer };
        cache.Prefetch(0, 2);
        await Poll.UntilAsync(() => cache.TryGet(1, out _), "rows 0-1");

        doc.VisibleLines = 5;   // grown; the stored row 1 was read while it was open
        cache.Prefetch(2, 3);
        await Poll.UntilAsync(() => cache.TryGet(4, out _), "rows 2-4");

        var (firstLine, start) = Assert.Single(colorizer.Calls, c => c.FirstLine == 2);
        Assert.Null(start);   // looked back instead
        Assert.True(cache.TryGet(2, out var row2));
        Assert.Equal(TokenClass.Key, row2.Colors![0].Class);
    }

    [Fact]
    public async Task Colorizer_Throwing_RowsShowUncolouredText()
    {
        using var f = new TempLog("{\n  \"a\": 1\n}\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        var colorizer = new ProbeColorizer(new JsonColorizer()) { Failure = new InvalidOperationException("colorizer bug") };
        using var cache = new VisibleLineCache(doc, new DocumentRowSource(doc)) { Colorizer = colorizer };

        cache.Prefetch(0, 3);
        await Poll.UntilAsync(() => cache.TryGet(2, out _), "rows 0-2");
        Assert.True(cache.TryGet(1, out var row1));
        Assert.Equal("  \"a\": 1", row1.Text);
        Assert.Empty(row1.Colors!);
        int batches = cache.BatchesFetched;
        await Task.Delay(100, Ct);
        Assert.True(cache.TryGet(1, out _));
        Assert.Equal(batches, cache.BatchesFetched);   // stored: not fetched again
    }
}
