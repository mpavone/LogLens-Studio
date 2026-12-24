using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class SearchEngineTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private const string FirstDoc = "error x\nok\nx error error";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LogDocument> OpenIndexed(string path)
    {
        var doc = LogDocument.Open(path, Manual);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    private static async Task<List<SearchHit>> FindAll(SearchEngine engine, ITextDocument doc, string pattern)
    {
        var hits = new List<SearchHit>();
        await foreach (var hit in engine.FindAllAsync(doc, new SearchQuery(pattern), ct: Ct)) hits.Add(hit);
        return hits;
    }

    /// <summary>Starts <paramref name="start"/> on a dedicated thread (no synchronization context,
    /// so continuations never come back to it) and returns that thread and the started task.</summary>
    private static (Thread Thread, Task Task) StartOnDedicatedThread(Func<Task> start)
    {
        Task? task = null;
        var thread = new Thread(() => task = start());
        thread.Start();
        thread.Join();
        return (thread, task!);
    }

    private sealed class Offsets : IProgress<long>
    {
        public List<long> Values { get; } = [];
        public void Report(long value) { lock (Values) Values.Add(value); }
    }

    [Fact]
    public async Task FindNextAsync_ReportsTheOffsetsReached_InOrder()
    {
        string text = string.Concat(Enumerable.Range(0, 2000).Select(i => $"line {i}\n"));
        using var f = TempFile.WithText(text);
        using var doc = await OpenIndexed(f.Path);
        var engine = new SearchEngine(maxParallelism: 2, chunkBytes: 1024);
        long size = doc.ByteLength;

        var forward = new Offsets();
        Assert.Null(await engine.FindNextAsync(doc, new SearchQuery("zzz"), 10, 0, ct: Ct, reached: forward));
        long line11 = doc.GetLine(11, 1).StartOffset;
        Assert.True(forward.Values.Count > 1);
        Assert.Equal(forward.Values.Order(), forward.Values);
        Assert.InRange(forward.Values[0], line11 + 1, size);
        Assert.Equal(size, forward.Values[^1]);

        var backward = new Offsets();
        Assert.Null(await engine.FindNextAsync(doc, new SearchQuery("zzz"), 1990, 0, backward: true, ct: Ct, reached: backward));
        Assert.True(backward.Values.Count > 1);
        Assert.Equal(backward.Values.OrderDescending(), backward.Values);
        Assert.Equal(0, backward.Values[^1]);
    }

    [Fact]
    public async Task FindAllAsync_FromLine_SkipsEarlierLines()
    {
        using var f = TempFile.WithText("a\nerr\nerr\nb\nerr\n");
        using var doc = await OpenIndexed(f.Path);
        var hits = new List<SearchHit>();
        await foreach (var hit in new SearchEngine().FindAllAsync(doc, new SearchQuery("err"), 2, ct: Ct)) hits.Add(hit);
        Assert.Equal([2L, 4L], hits.Select(h => h.Line).ToArray());
    }

    [Fact]
    public async Task FindAllAsync_FromLinePastTheEnd_HasNoHits()
    {
        using var f = TempFile.WithText("err\nerr\n");
        using var doc = await OpenIndexed(f.Path);
        var hits = new List<SearchHit>();
        await foreach (var hit in new SearchEngine().FindAllAsync(doc, new SearchQuery("err"), 2, ct: Ct)) hits.Add(hit);
        Assert.Empty(hits);
    }

    [Fact]
    public async Task FindNext_DoesNoLineWorkOnCallerThread()
    {
        using var f = TempFile.WithText(FirstDoc);
        using var doc = await OpenIndexed(f.Path);
        var rec = new RecordingDocument(doc);
        Task<SearchHit?>? find = null;

        var (caller, task) = StartOnDedicatedThread(() =>
            find = new SearchEngine().FindNextAsync(rec, new SearchQuery("error"), 0, 0, ct: Ct));
        await task;

        Assert.Equal(new SearchHit(0, 0, 5), await find!);
        Assert.NotEmpty(rec.ReadThreads);
        Assert.DoesNotContain(caller, rec.ReadThreads);
    }

    [Fact]
    public async Task FindAllAndCount_DoNoLineWorkOnCallerThread()
    {
        using var f = TempFile.WithText(FirstDoc);
        using var doc = await OpenIndexed(f.Path);
        var rec = new RecordingDocument(doc);
        var engine = new SearchEngine();
        IAsyncEnumerator<SearchHit>? e = null;

        var (caller1, first) = StartOnDedicatedThread(() =>
        {
            e = engine.FindAllAsync(rec, new SearchQuery("error"), ct: Ct).GetAsyncEnumerator(Ct);
            return e.MoveNextAsync().AsTask();
        });
        await first;
        Assert.Equal(new SearchHit(0, 0, 5), e!.Current);
        await e.DisposeAsync();

        Task<long>? count = null;
        var (caller2, task) = StartOnDedicatedThread(() =>
            count = engine.CountAsync(rec, new SearchQuery("error"), ct: Ct));
        await task;
        Assert.Equal(3, await count!);

        Assert.NotEmpty(rec.ReadThreads);
        Assert.DoesNotContain(caller1, rec.ReadThreads);
        Assert.DoesNotContain(caller2, rec.ReadThreads);
    }

    [Theory]
    [InlineData(SearchMode.Regex)]   // line-by-line scan
    [InlineData(SearchMode.Literal)] // byte pre-filter
    public async Task FindAll_DocumentLongerThanIndex_ReturnsOnlyIndexedLines(SearchMode mode)
    {
        using var f = TempFile.WithText("a x\nb x\n");
        using var doc = await OpenIndexed(f.Path);
        f.AppendText("c x\nd x\n"); // not yet seen by the index (no check)
        // The document's length moved ahead of its index between WaitForIndexAsync and the scan.
        var rec = new RecordingDocument(doc) { ByteLengthOverride = () => new FileInfo(f.Path).Length };

        var hits = new List<SearchHit>();
        await foreach (var hit in new SearchEngine().FindAllAsync(rec, new SearchQuery("x", mode), ct: Ct))
            hits.Add(hit);

        Assert.Equal([new SearchHit(0, 2, 1), new SearchHit(1, 2, 1)], hits);
        Assert.All(hits, h => Assert.Equal("x", doc.GetLine(h.Line).Text[h.MatchStart..(h.MatchStart + h.MatchLength)]));
    }

    [Fact]
    public async Task FindAll_ReturnsHitsInOrder()
    {
        using var f = TempFile.WithText(FirstDoc);
        using var doc = await OpenIndexed(f.Path);

        var hits = await FindAll(new SearchEngine(), doc, "error");

        Assert.Equal([new SearchHit(0, 0, 5), new SearchHit(2, 2, 5), new SearchHit(2, 8, 5)], hits);
    }

    [Fact]
    public async Task FindAll_IsCaseSensitive()
    {
        using var f = TempFile.WithText(FirstDoc);
        using var doc = await OpenIndexed(f.Path);

        Assert.Empty(await FindAll(new SearchEngine(), doc, "Error"));
    }

    [Fact]
    public async Task FindAll_Utf16()
    {
        using var f = TempFile.WithText("aé\néé", new UnicodeEncoding(false, true));
        using var doc = await OpenIndexed(f.Path);

        var hits = await FindAll(new SearchEngine(), doc, "é");

        Assert.Equal([new SearchHit(0, 1, 1), new SearchHit(1, 0, 1), new SearchHit(1, 1, 1)], hits);
    }

    [Fact]
    public async Task FindAll_AcrossManyChunks_MatchesNaive()
    {
        var rng = new Random(7);
        string[] words = ["needle", "hay", "stack", "needleneedle", "neeneedle", "é", "x", ""];
        var lines = new string[5000];
        for (int i = 0; i < lines.Length; i++)
        {
            int n = rng.Next(0, 12);
            var sb = new StringBuilder();
            for (int w = 0; w < n; w++) sb.Append(words[rng.Next(words.Length)]).Append(' ');
            lines[i] = sb.ToString();
        }
        using var f = TempFile.WithText(string.Join('\n', lines));
        using var doc = await OpenIndexed(f.Path);

        var expected = new List<SearchHit>();
        var fileLines = File.ReadAllLines(f.Path);
        for (int l = 0; l < fileLines.Length; l++)
        {
            for (int i = fileLines[l].IndexOf("needle", StringComparison.Ordinal); i >= 0;
                 i = fileLines[l].IndexOf("needle", i + 6, StringComparison.Ordinal))
            {
                expected.Add(new SearchHit(l, i, 6));
            }
        }

        var hits = await FindAll(new SearchEngine(maxParallelism: 4, chunkBytes: 64), doc, "needle");

        Assert.NotEmpty(expected);
        Assert.Equal(expected, hits);
    }

    [Theory]
    [InlineData(8L * 1024 * 1024)]
    [InlineData(64L)]
    public async Task FindAll_LongLine(long chunkBytes)
    {
        var text = new StringBuilder(new string('a', 200_000));
        text.Remove(150_000, 6).Insert(150_000, "needle");
        using var f = TempFile.WithText(text + "\nshort needle");
        using var doc = await OpenIndexed(f.Path);

        var hits = await FindAll(new SearchEngine(maxParallelism: 4, chunkBytes: chunkBytes), doc, "needle");

        Assert.Equal([new SearchHit(0, 150_000, 6), new SearchHit(1, 6, 6)], hits);
    }

    [Fact]
    public async Task FindNext_Forward_And_Backward()
    {
        using var f = TempFile.WithText(FirstDoc);
        using var doc = await OpenIndexed(f.Path);
        var engine = new SearchEngine();
        var q = new SearchQuery("error");

        Assert.Equal(new SearchHit(2, 8, 5), await engine.FindNextAsync(doc, q, fromLine: 2, fromChar: 3, ct: Ct));
        Assert.Equal(new SearchHit(2, 2, 5), await engine.FindNextAsync(doc, q, 2, 8, backward: true, ct: Ct));
        Assert.Null(await engine.FindNextAsync(doc, q, 0, 0, backward: true, ct: Ct));
        Assert.Equal(new SearchHit(0, 0, 5), await engine.FindNextAsync(doc, q, 0, 0, ct: Ct));
        Assert.Equal(new SearchHit(2, 2, 5), await engine.FindNextAsync(doc, q, 0, 1, ct: Ct));
        Assert.Equal(new SearchHit(0, 0, 5), await engine.FindNextAsync(doc, q, 2, 0, backward: true, ct: Ct));
        Assert.Null(await engine.FindNextAsync(doc, q, 2, 9, ct: Ct));
    }

    [Fact]
    public async Task FindNext_AcrossChunks_WalksLikeFindAll()
    {
        using var f = TempFile.WithText(string.Join('\n', Enumerable.Range(0, 300).Select(i => i % 7 == 0 ? $"{i} ab ab" : $"{i} x")));
        using var doc = await OpenIndexed(f.Path);
        var engine = new SearchEngine(maxParallelism: 3, chunkBytes: 16);
        var q = new SearchQuery("ab");
        var all = await FindAll(engine, doc, "ab");

        var forward = new List<SearchHit>();
        for (var h = await engine.FindNextAsync(doc, q, 0, 0, ct: Ct); h is { } hit;
             h = await engine.FindNextAsync(doc, q, hit.Line, hit.MatchStart + hit.MatchLength, ct: Ct))
        {
            forward.Add(hit);
        }
        var backward = new List<SearchHit>();
        for (var h = await engine.FindNextAsync(doc, q, doc.LineCount, 0, backward: true, ct: Ct); h is { } hit;
             h = await engine.FindNextAsync(doc, q, hit.Line, hit.MatchStart, backward: true, ct: Ct))
        {
            backward.Add(hit);
        }
        backward.Reverse();

        Assert.Equal(86, all.Count);
        Assert.Equal(all, forward);
        Assert.Equal(all, backward);
    }

    [Fact]
    public async Task FindAll_ReplacementChar_SearchesDecodedText()
    {
        // UTF-16LE with BOM: "a", lone high surrogate, "b", LF, lone low surrogate.
        using var f = TempFile.WithBytes([0xFF, 0xFE, 0x61, 0, 0x00, 0xD8, 0x62, 0, 0x0A, 0, 0x00, 0xDC]);
        using var doc = await OpenIndexed(f.Path);

        var hits = await FindAll(new SearchEngine(), doc, "�");

        Assert.Equal([new SearchHit(0, 1, 1), new SearchHit(1, 0, 1)], hits);
    }

    [Fact]
    public async Task InvalidPatterns_Throw()
    {
        using var f = TempFile.WithText(FirstDoc);
        using var doc = await OpenIndexed(f.Path);
        var engine = new SearchEngine();

        Assert.Throws<InvalidSearchPatternException>(() => engine.FindAllAsync(doc, new SearchQuery(""), ct: Ct));
        Assert.Throws<InvalidSearchPatternException>(() => engine.FindAllAsync(doc, new SearchQuery("a\nb"), ct: Ct));
        Assert.Throws<InvalidSearchPatternException>(() => engine.FindAllAsync(doc, new SearchQuery("a\rb"), ct: Ct));
        await Assert.ThrowsAsync<InvalidSearchPatternException>(() => engine.FindNextAsync(doc, new SearchQuery(""), 0, 0, ct: Ct));
        await Assert.ThrowsAsync<InvalidSearchPatternException>(() => engine.CountAsync(doc, new SearchQuery("a\nb"), ct: Ct));
    }

    [Fact]
    public async Task Cancellation_StopsEnumeration()
    {
        using var f = TempFile.WithText(string.Join('\n', Enumerable.Repeat("a needle b", 10_000)));
        using var doc = await OpenIndexed(f.Path);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var engine = new SearchEngine(maxParallelism: 4, chunkBytes: 256);
        int seen = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in engine.FindAllAsync(doc, new SearchQuery("needle"), ct: cts.Token))
            {
                seen++;
                cts.Cancel();
            }
        });
        Assert.Equal(1, seen);
    }

    [Fact]
    public async Task Count_EqualsFindAll()
    {
        using var f = TempFile.WithText(FirstDoc + "\nerrorerror\n\nerro");
        using var doc = await OpenIndexed(f.Path);
        var engine = new SearchEngine(maxParallelism: 2, chunkBytes: 8);
        var progress = new List<double>();

        long count = await engine.CountAsync(doc, new SearchQuery("error"), new SyncProgress(progress), Ct);

        Assert.Equal(5, count);
        Assert.Equal((await FindAll(engine, doc, "error")).Count, count);
        Assert.Equal(1.0, progress[^1]);
        Assert.Equal(progress.Order(), progress);
    }

    private sealed class SyncProgress(List<double> values) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (values) values.Add(value);
        }
    }
}
