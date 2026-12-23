using LogLens.Core.Folding;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Folding;

/// <summary>The suffix shown after a collapsed node: JSON items and keys, XML closing tag, YAML hidden lines, progress
/// while the end is searched, and the bounded cache.</summary>
public sealed class FoldSummariesTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string?> FinalSuffix(FoldSummaries summaries, long line)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            string? s = summaries.SuffixOf(line);
            if (s is null || !s.StartsWith(" …", StringComparison.Ordinal) || s.Length > 2 && !s.EndsWith('%')) return s;
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for the suffix of line " + line);
            await Task.Delay(10, Ct);
        }
    }

    private static (LinesDocument Doc, MemoryDepthSource Depths) Build(params (string Text, byte Depth)[] lines)
    {
        var depths = new MemoryDepthSource([.. lines.Select(l => l.Depth)]);
        depths.Complete();
        return (new LinesDocument(lines.Length, n => lines[n].Text), depths);
    }

    [Fact]
    public async Task Suffix_JsonArray()
    {
        var lines = new List<(string, byte)> { ("  \"items\": [", 0) };
        for (int i = 0; i < 1204; i++) lines.Add(("    1,", 1));
        lines.Add(("  ],", 0));
        var (doc, depths) = Build([.. lines]);
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Equal(" … 1,204 items ],", await FinalSuffix(summaries, 0));
    }

    [Fact]
    public async Task Suffix_JsonObject_OneKey()
    {
        var (doc, depths) = Build(("{", 0), ("  \"a\": 1", 1), ("}", 0));
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Equal(" … 1 key }", await FinalSuffix(summaries, 0));
    }

    [Fact]
    public async Task Suffix_Json_ChildrenAreCountedNotTheirLines()
    {
        var (doc, depths) = Build(("[", 0), ("  {", 1), ("    \"a\": 1,", 2), ("  },", 1), ("  {", 1), ("    \"b\": 2", 2), ("  }", 1), ("]", 0));
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Equal(" … 2 items ]", await FinalSuffix(summaries, 0));
    }

    [Fact]
    public async Task Suffix_Xml()
    {
        var (doc, depths) = Build(("<order id=\"42\">", 0), ("  <a/>", 1), ("  <b/>", 1), ("</order>", 0));
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Equal(" … </order>", await FinalSuffix(summaries, 0));
    }

    [Theory]
    [InlineData(12, " … (12 lines)")]
    [InlineData(1, " … (1 line)")]
    public async Task Suffix_Yaml_HiddenLines(int hidden, string expected)
    {
        var lines = new List<(string, byte)> { ("key:", 0) };
        for (int i = 0; i < hidden; i++) lines.Add(("  item: 1", 1));
        lines.Add(("next: 1", 0));
        var (doc, depths) = Build([.. lines]);
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Indented);

        Assert.Equal(expected, await FinalSuffix(summaries, 0));
    }

    [Fact]
    public void Suffix_NotAnOpener_IsNull()
    {
        var (doc, depths) = Build(("{", 0), ("  \"a\": 1", 1), ("}", 0));
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Null(summaries.SuffixOf(1));
        Assert.Null(summaries.SuffixOf(2));
        Assert.Null(summaries.SuffixOf(-1));
    }

    [Fact]
    public async Task Suffix_UnknownEnd_WaitsForDepths()
    {
        var depths = new MemoryDepthSource(0, 1, 1);
        var doc = new LinesDocument(5, n => n switch { 0 => "[", 4 => "]", _ => "  1," });
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Equal(" …", summaries.SuffixOf(0));
        await Task.Delay(100, Ct);   // the worker has scanned what exists; it must not have finished
        Assert.StartsWith(" … ", summaries.SuffixOf(0));
        Assert.EndsWith("%", summaries.SuffixOf(0));

        depths.Append(1, 0);
        depths.Complete();

        Assert.Equal(" … 3 items ]", await FinalSuffix(summaries, 0));
    }

    [Fact]
    public async Task Suffix_HugeNode_ProgressThenFinal()
    {
        const int Lines = 2_000_000;
        var bytes = new byte[Lines];
        Array.Fill(bytes, (byte)1);
        bytes[0] = 0;
        bytes[^1] = 0;
        var depths = new MemoryDepthSource(bytes);
        depths.Complete();
        var doc = new LinesDocument(Lines, n => n == 0 ? "[" : n == Lines - 1 ? "]" : "1,");
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);
        using var arrived = new ManualResetEventSlim();
        summaries.Arrived += (_, _) => arrived.Set();

        string? first = summaries.SuffixOf(0);

        Assert.True(first == " …" || System.Text.RegularExpressions.Regex.IsMatch(first!, @"^ … \d+%$"), first);
        Assert.True(arrived.Wait(Timeout, Ct));
        Assert.Equal(" … 1,999,998 items ]", await FinalSuffix(summaries, 0));
    }

    [Fact]
    public async Task Cache_IsBounded()
    {
        var bytes = new byte[4000];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 2);
        var depths = new MemoryDepthSource(bytes);
        depths.Complete();
        var doc = new LinesDocument(4000, n => n % 2 == 0 ? "{" : "  \"a\": 1");
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        for (int i = 0; i < 2000; i++) Assert.NotNull(summaries.SuffixOf(i * 2L));

        Assert.True(summaries.Count <= 1024, "Count " + summaries.Count);
        await FinalSuffix(summaries, 3998);
        Assert.True(summaries.Count <= 1024);
    }

    /// <summary>Depths whose worker-side reads of the first node throw (a replaced .depth file).</summary>
    private sealed class FailingDepths(MemoryDepthSource inner) : IDepthSource
    {
        public long Count => inner.Count;
        public bool IsComplete => inner.IsComplete;
        public event EventHandler? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }

        public int Read(long firstLine, Span<byte> into) =>
            firstLine == 1 && into.Length != 2 ? throw new IOException("replaced") : inner.Read(firstLine, into);
    }

    [Fact]
    public async Task FailingRead_DoesNotStopTheWorker()
    {
        var inner = new MemoryDepthSource(0, 1, 0, 0, 1, 0);
        inner.Complete();
        var doc = new LinesDocument(6, n => n == 0 || n == 3 ? "{" : n == 1 || n == 4 ? "  \"a\": 1" : "}");
        using var summaries = new FoldSummaries(doc, new FailingDepths(inner), FoldKind.Closing);
        summaries.Arrived += (_, _) => throw new InvalidOperationException("subscriber");

        Assert.Equal(" …", summaries.SuffixOf(0));
        Assert.Equal(" … 1 key }", await FinalSuffix(summaries, 3));
    }

    /// <summary>Depths whose worker-side reads return nothing while <see cref="Dead"/> (a disposed or truncated .depth
    /// file) and count the reads.</summary>
    private sealed class DeadDepths(MemoryDepthSource inner) : IDepthSource
    {
        private int _reads;
        public volatile bool Dead;
        public int Reads => Volatile.Read(ref _reads);
        public long Count => inner.Count;
        public bool IsComplete => inner.IsComplete;
        public event EventHandler? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }

        public int Read(long firstLine, Span<byte> into)
        {
            if (into.Length == 2) return inner.Read(firstLine, into);
            Interlocked.Increment(ref _reads);
            return Dead ? 0 : inner.Read(firstLine, into);
        }
    }

    private static async Task<int> SettledReads(DeadDepths depths)
    {
        var deadline = DateTime.UtcNow + Timeout;
        int before = depths.Reads;
        while (true)
        {
            await Task.Delay(200, Ct);
            int after = depths.Reads;
            if (after == before) return after;
            if (DateTime.UtcNow > deadline) Assert.Fail("The worker kept reading: " + after + " reads");
            before = after;
        }
    }

    [Fact]
    public async Task ReadReturnsNothing_TheWorkerParks()
    {
        var inner = new MemoryDepthSource(0, 1, 1, 1);
        var depths = new DeadDepths(inner) { Dead = true };
        var doc = new LinesDocument(5, n => n switch { 0 => "[", 4 => "]", _ => "  1," });
        using var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);

        Assert.Equal(" …", summaries.SuffixOf(0));
        int reads = await SettledReads(depths);
        Assert.True(reads < 10, "reads " + reads);

        depths.Dead = false;
        inner.Append(0);
        inner.Complete();

        Assert.Equal(" … 3 items ]", await FinalSuffix(summaries, 0));
    }

    [Fact]
    public async Task ReadReturnsNothing_AfterDispose_TheWorkerEnds()
    {
        var inner = new MemoryDepthSource(0, 1, 1, 1);
        var depths = new DeadDepths(inner);
        var doc = new LinesDocument(5, n => n switch { 0 => "[", 4 => "]", _ => "  1," });
        var summaries = new FoldSummaries(doc, depths, FoldKind.Closing);
        Assert.Equal(" …", summaries.SuffixOf(0));
        int parked = await SettledReads(depths);   // parked, waiting for the end of the node

        depths.Dead = true;
        inner.Append(1);                           // wakes the worker, but reads now return nothing
        var deadline = DateTime.UtcNow + Timeout;
        while (depths.Reads == parked)
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("The worker did not wake");
            await Task.Delay(10, Ct);
        }
        summaries.Dispose();

        int reads = await SettledReads(depths);
        Assert.True(reads < 10, "reads " + reads);
    }
}
