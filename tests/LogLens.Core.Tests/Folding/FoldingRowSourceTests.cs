using LogLens.Core.Folding;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Folding;

/// <summary>Runs <see cref="FoldingRowSourceTests"/> alone: its large tests measure process-wide memory, so they must
/// not run beside other tests.</summary>
[CollectionDefinition(nameof(FoldingRowSourceTests), DisableParallelization = true)]
public sealed class FoldingRowSourceMemoryCollection;

/// <summary>The rows of a folded view: collapsed nodes and levels over per-line depths, growth, state changes, and
/// bounded memory on a 50-million-line depth file.</summary>
[Collection(nameof(FoldingRowSourceTests))]
public sealed class FoldingRowSourceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long[] Rows(FoldingRowSource rows) =>
        Enumerable.Range(0, (int)rows.RowCount).Select(i => rows.DocumentLine(i)).ToArray();

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public void NoFolds_IdentityRows()
    {
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 1, 0), FoldKind.Closing, FoldState.None);

        Assert.Equal(4, rows.RowCount);
        for (int i = 0; i < 4; i++) Assert.Equal(i, rows.DocumentLine(i));
        Assert.Equal(-1, rows.DocumentLine(4));
        Assert.Equal(-1, rows.DocumentLine(-1));
        Assert.Equal(2, rows.RowOfLine(2));
        Assert.Equal(-1, rows.RowOfLine(4));
        Assert.True(rows.Version < 0);
    }

    [Fact]
    public void CollapseNode_Closing_HidesInnerAndClosingLines()
    {
        // {  "a": [  1  2  ],  "b": 2  }
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 2, 2, 1, 1, 0), FoldKind.Closing,
            FoldState.None.Toggle(1));

        Assert.Equal([0, 1, 5, 6], Rows(rows));
        Assert.Equal(FoldMarker.Collapsed, rows.MarkerOf(1));
        Assert.Equal(FoldMarker.Expanded, rows.MarkerOf(0));
        Assert.Equal(FoldMarker.None, rows.MarkerOf(2));
        Assert.Equal(FoldMarker.None, rows.MarkerOf(6));   // the last line: no next depth
        Assert.Equal(4, rows.LastLineOfRow(1));
        Assert.Equal(0, rows.LastLineOfRow(0));
        Assert.Equal(5, rows.LastLineOfRow(2));
        Assert.Equal(2, rows.RowOfLine(3));
        Assert.Equal(1, rows.RowOfLine(1));
        Assert.True(rows.IsHidden(2));
        Assert.True(rows.IsHidden(4));
        Assert.False(rows.IsHidden(1));
        Assert.False(rows.IsHidden(5));
        Assert.False(rows.IsHidden(99));
    }

    [Fact]
    public void CollapseNode_Indented_KeepsTheNextSibling()
    {
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 1, 0), FoldKind.Indented,
            FoldState.None.Toggle(0));

        Assert.Equal([0, 3], Rows(rows));
        Assert.Equal(2, rows.LastLineOfRow(0));
        Assert.Equal(FoldMarker.Collapsed, rows.MarkerOf(0));
    }

    [Fact]
    public void NestedCollapsed_InsideCollapsed_StaysHidden()
    {
        // {  "a": [  1  2  ]  }
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 2, 2, 1, 0), FoldKind.Closing,
            FoldState.None.Toggle(1));
        Assert.Equal([0, 1, 5], Rows(rows));

        rows.SetState(rows.State.Toggle(0));
        Assert.Equal([0], Rows(rows));
        Assert.Equal(5, rows.LastLineOfRow(0));
        Assert.True(rows.IsHidden(1));

        rows.SetState(rows.State.Toggle(0));
        Assert.Equal([0, 1, 5], Rows(rows));
        Assert.Equal(FoldMarker.Collapsed, rows.MarkerOf(1));
    }

    [Fact]
    public void EmptyAndSingleLineNodes_AreNotOpeners()
    {
        // {}  {}  then  {  "a": 1  }
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 0, 0, 1, 0), FoldKind.Closing,
            FoldState.None.Toggle(0));

        Assert.Equal(FoldMarker.None, rows.MarkerOf(0));
        Assert.Equal(FoldMarker.None, rows.MarkerOf(1));
        Assert.Equal(FoldMarker.Expanded, rows.MarkerOf(2));
        Assert.Equal([0, 1, 2, 3, 4], Rows(rows));
        Assert.Equal(0, rows.LastLineOfRow(0));
    }

    [Fact]
    public void Level1_ShowsDepth0Only()
    {
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 2, 1, 0), FoldKind.Closing,
            FoldState.None.WithLevel(0));
        Assert.Equal([0], Rows(rows));
        Assert.Equal(FoldMarker.Collapsed, rows.MarkerOf(0));

        rows.SetState(rows.State.Toggle(0));
        Assert.Equal([0, 1, 4], Rows(rows));
        Assert.Equal(FoldMarker.Expanded, rows.MarkerOf(0));
        Assert.Equal(FoldMarker.Collapsed, rows.MarkerOf(1));
        Assert.Equal(3, rows.LastLineOfRow(1));
    }

    [Fact]
    public void JsonLines_Level0_HidesSeparators()
    {
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 0, 0, 0, 1, 0), FoldKind.Closing,
            FoldState.None.WithLevel(0), l => l == 3);

        Assert.Equal([0, 4], Rows(rows));
        Assert.Equal(2, rows.LastLineOfRow(0));   // the record's closing line, not its separator
        Assert.True(rows.IsHidden(3));
        Assert.Equal(1, rows.RowOfLine(3));
    }

    [Fact]
    public async Task Grows_WithTheDepths_KeepsVersion()
    {
        // {  "a": [  1  2   ... still being written
        var depths = new MemoryDepthSource(0, 1, 2, 2);
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.Toggle(1));
        int changed = 0;
        rows.Changed += (_, _) => Interlocked.Increment(ref changed);
        long version = rows.Version;
        Assert.Equal([0, 1], Rows(rows));
        Assert.Equal(3, rows.LastLineOfRow(1));   // the end is not known yet: the last line hidden so far

        depths.Append(1, 1, 0);   // ],  "b": 2  }
        await WaitUntil(() => rows.RowCount == 4, "the appended rows");

        Assert.Equal([0, 1, 5, 6], Rows(rows));
        Assert.Equal(version, rows.Version);
        await WaitUntil(() => Volatile.Read(ref changed) > 0, "Changed");
        Assert.Equal(4, rows.LastLineOfRow(1));
    }

    [Fact]
    public async Task ConcurrentReaders_WhileGrowing_SeeOnlyFinalRows()
    {
        // Level 1 over 0, (1,2,2,1)...: row 0 is line 0, row k is line 1 + 4(k - 1).
        var depths = new MemoryDepthSource(0);
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.WithLevel(1));
        long version = rows.Version;
        const int Groups = 200_000;
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            var random = new Random(7);
            long seen = 0;
            while (!stop.IsCancellationRequested)
            {
                long count = rows.RowCount;
                Assert.True(count >= seen, "the row count went down");
                seen = count;
                if (count == 0) continue;
                long row = random.NextInt64(count);
                Assert.Equal(row == 0 ? 0 : 1 + 4 * (row - 1), rows.DocumentLine(row));
            }
        }, Ct);

        try
        {
            var batch = new byte[4 * 1000];
            for (int i = 0; i < batch.Length; i++) batch[i] = (byte)(i % 4 is 0 or 3 ? 1 : 2);
            for (int i = 0; i < Groups / 1000; i++) depths.Append(batch);
            await WaitUntil(() => rows.RowCount == Groups + 1 || reader.IsCompleted, "the appended rows");
        }
        finally
        {
            await stop.CancelAsync();
        }
        await reader;
        Assert.Equal(Groups + 1, rows.RowCount);

        Assert.Equal(version, rows.Version);
    }

    [Fact]
    public void SetState_NewVersion_RowsRemapped()
    {
        using var rows = new FoldingRowSource(new MemoryDepthSource(0, 1, 2, 2, 1, 1, 0), FoldKind.Closing,
            FoldState.None);
        int changed = 0;
        rows.Changed += (_, _) => Interlocked.Increment(ref changed);
        long v0 = rows.Version;
        Assert.Equal([0, 1, 2, 3, 4, 5, 6], Rows(rows));

        var collapsed = rows.State.Toggle(1);
        rows.SetState(collapsed);
        long v1 = rows.Version;
        Assert.NotEqual(v0, v1);
        Assert.True(v1 < 0);
        Assert.Same(collapsed, rows.State);
        Assert.Equal([0, 1, 5, 6], Rows(rows));
        Assert.Equal(2, rows.RowOfLine(5));
        Assert.True(Volatile.Read(ref changed) > 0);

        rows.SetState(FoldState.None);
        Assert.NotEqual(v1, rows.Version);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6], Rows(rows));
        Assert.Equal(5, rows.RowOfLine(5));
    }

    [Fact]
    public void FoldState_IsCollapsed_LevelXorToggled()
    {
        Assert.True(FoldState.None.IsEmpty);
        var level = FoldState.None.WithLevel(1);
        Assert.False(level.IsEmpty);
        Assert.False(level.IsCollapsed(5, 0));
        Assert.True(level.IsCollapsed(5, 1));
        var toggled = level.Toggle(5);
        Assert.False(toggled.IsCollapsed(5, 1));
        Assert.True(toggled.IsCollapsed(5, 0));
        Assert.True(toggled.Toggle(5).Toggled.IsEmpty);
        Assert.Empty(toggled.WithLevel(2).Toggled);
        Assert.True(toggled.WithLevel(null).IsEmpty);
    }

    // ---- 50,000,002 lines: 0, then (1,2,2,1) x 12,500,000, then 0 ----

    private const long BigLines = 50_000_002;
    private const int ChunkBytes = 4 * 1024 * 1024;

    private static byte BigDepthAt(long line) =>
        line == 0 || line == BigLines - 1 ? (byte)0 : (byte)((line - 1) % 4 is 0 or 3 ? 1 : 2);

    /// <summary>The file content in order: [0], whole pattern chunks, the partial one, [0].</summary>
    private static IEnumerable<ReadOnlyMemory<byte>> BigChunks(byte[] pattern)
    {
        yield return new byte[] { 0 };
        long left = BigLines - 2;
        while (left > 0)
        {
            int n = (int)Math.Min(left, pattern.Length);
            yield return pattern.AsMemory(0, n);
            left -= n;
        }
        yield return new byte[] { 0 };
    }

    private static byte[] Pattern()
    {
        var pattern = new byte[ChunkBytes];
        for (int i = 0; i < pattern.Length; i++) pattern[i] = (byte)(i % 4 is 0 or 3 ? 1 : 2);
        return pattern;
    }

    private static void Append(TempFile file, ReadOnlyMemory<byte> bytes)
    {
        using var fs = new FileStream(file.Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1);
        fs.Write(bytes.Span);
    }

    [Fact]
    public async Task CollapseRoot_WhileWriting_OneRow_BoundedMemory()
    {
        using var file = TempFile.WithBytes([]);
        var pattern = Pattern();
        using var chunks = BigChunks(pattern).GetEnumerator();
        chunks.MoveNext(); Append(file, chunks.Current);
        chunks.MoveNext(); Append(file, chunks.Current);
        bool ended = false;
        using var depths = new DepthFileSource(file.Path, () => Volatile.Read(ref ended));
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None);

        rows.SetState(rows.State.Toggle(0));
        Assert.Equal(1, rows.RowCount);
        Assert.Equal(0, rows.DocumentLine(0));
        long before = GC.GetTotalMemory(true);

        while (chunks.MoveNext())
        {
            Append(file, chunks.Current);
            depths.Refresh();
            Assert.Equal(1, rows.RowCount);
        }
        Volatile.Write(ref ended, true);
        depths.Refresh();
        await WaitUntil(() => { Assert.Equal(1, rows.RowCount); return rows.ScanProgress >= 1; }, "the scan");

        Assert.True(depths.IsComplete);
        Assert.Equal(BigLines, depths.Count);
        Assert.Equal(1, rows.RowCount);
        Assert.Equal(BigLines - 1, rows.LastLineOfRow(0));
        Assert.Equal(-1, rows.RowOfLine(1));
        Assert.True(rows.IsHidden(BigLines - 1));
        long growth = GC.GetTotalMemory(true) - before;
        Assert.True(growth < 16L * 1024 * 1024, $"memory grew by {growth:N0} bytes");
    }

    [Fact]
    public async Task Level_OnLargeFile_BoundedMemory_RandomAccess()
    {
        using var file = TempFile.WithBytes([]);
        var pattern = Pattern();
        foreach (var chunk in BigChunks(pattern)) Append(file, chunk);
        using var depths = new DepthFileSource(file.Path, () => true);
        Assert.True(depths.IsComplete);

        // Reference by a direct scan: at level 1, a line shows when it and the line before are at depth <= 1.
        long[] wanted = [0, 6_000_000, 12_500_001];
        var expected = new long[wanted.Length];
        long row = 0;
        int next = 0;
        for (long line = 0; line < BigLines && next < wanted.Length; line++)
        {
            bool shown = BigDepthAt(line) <= 1 && (line == 0 || BigDepthAt(line - 1) <= 1);
            if (!shown) continue;
            if (row == wanted[next]) expected[next++] = line;
            row++;
        }
        Assert.Equal(wanted.Length, next);

        long before = GC.GetTotalMemory(true);
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None.WithLevel(1));
        await WaitUntil(() => rows.ScanProgress >= 1, "the scan");

        Assert.Equal(12_500_002, rows.RowCount);
        for (int i = 0; i < wanted.Length; i++)
        {
            Assert.Equal(expected[i], rows.DocumentLine(wanted[i]));
            Assert.Equal(wanted[i], rows.RowOfLine(expected[i]));
        }
        Assert.Equal(-1, rows.DocumentLine(12_500_002));
        Assert.Equal(expected[1] + 3, rows.LastLineOfRow(wanted[1]));
        Assert.True(rows.IsHidden(expected[1] + 1));
        long growth = GC.GetTotalMemory(true) - before;
        Assert.True(growth < 16L * 1024 * 1024, $"memory grew by {growth:N0} bytes");
    }

    /// <summary>Depths whose next read throws once when <see cref="ThrowNext"/> is set (a replaced .depth file).</summary>
    private sealed class ThrowingOnceDepths(MemoryDepthSource inner) : IDepthSource
    {
        private int _throwNext, _thrown;
        public bool ThrowNext { set => Volatile.Write(ref _throwNext, value ? 1 : 0); }
        public bool Thrown => Volatile.Read(ref _thrown) == 1;
        public long Count => inner.Count;
        public bool IsComplete => inner.IsComplete;
        public event EventHandler? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }

        public int Read(long firstLine, Span<byte> into)
        {
            if (Interlocked.Exchange(ref _throwNext, 0) == 1)
            {
                Volatile.Write(ref _thrown, 1);
                throw new IOException("replaced");
            }
            return inner.Read(firstLine, into);
        }
    }

    [Fact]
    public async Task FailingRead_InTheBackgroundScan_LaterGrowthIsStillPickedUp()
    {
        var inner = new MemoryDepthSource(0, 0, 0);
        var depths = new ThrowingOnceDepths(inner);
        using var rows = new FoldingRowSource(depths, FoldKind.Closing, FoldState.None);
        Assert.Equal(3, rows.RowCount);

        depths.ThrowNext = true;
        inner.Append(0);
        await WaitUntil(() => depths.Thrown, "the failing read");

        inner.Append(0, 0);
        await WaitUntil(() => rows.RowCount == 6, "the rows after the failure");
    }
}
