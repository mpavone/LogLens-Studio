using LogLens.Core.Documents;
using LogLens.Core.Folding;
using LogLens.Core.Text;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Folding;

public class YamlDepthIndexTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Depths(YamlDepthIndex index)
    {
        var into = new byte[index.Count];
        Assert.Equal(into.Length, index.Read(0, into));
        return into;
    }

    private static async Task<byte[]> DepthsOf(string yaml)
    {
        using var f = TempFile.WithText(yaml);
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = YamlDepthIndex.Start(doc);
        await index.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(index.IsComplete);
        return Depths(index);
    }

    [Fact]
    public async Task Yaml_Depths_ByNesting() =>
        Assert.Equal(new byte[] { 0, 1, 1, 0, 1, 2, 1, 0 },
            await DepthsOf("a:\n  b: 1\n  c: 2\nd:\n  - e: 3\n    f: 4\n  - g\nh: 5\n"));

    [Fact]
    public async Task Yaml_IndentlessSequence_BlankAndCommentLines() =>
        Assert.Equal(new byte[] { 0, 1, 1, 1, 1, 0 }, await DepthsOf("key:\n\n# note\n- a\n- b\nnext: 1\n"));

    [Fact]
    public async Task Yaml_TrailingBlankAndCommentLines_AreDepthZero() =>
        Assert.Equal(new byte[] { 0, 1, 0, 0 }, await DepthsOf("a:\n  b: 1\n\n# end\n"));

    [Fact]
    public async Task Yaml_DocumentMarkers_AreDepthZero() =>
        Assert.Equal(new byte[] { 0, 0, 1, 0, 0, 0 }, await DepthsOf("---\na:\n  b: 1\n...\n---\nc: 2\n"));

    [Fact]
    public async Task Yaml_GrowingDocument_ExtendsAndRaisesChanged()
    {
        using var f = TempFile.WithText("a:\n  b: 1\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = YamlDepthIndex.Start(doc);
        await index.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(2, index.Count);

        var grown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Changed += (_, _) => { if (index.Count == 4) grown.TrySetResult(); };
        f.AppendText("c:\n  d: 2\n");
        await doc.CheckForChangesAsync();
        await grown.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(new byte[] { 0, 1, 0, 1 }, Depths(index));
    }

    [Fact]
    public async Task Yaml_Reload_StopsTheScan()
    {
        using var f = TempFile.WithText("a:\n  b: 1\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = YamlDepthIndex.Start(doc);
        await index.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        f.Truncate(0);
        f.AppendText("x:\n  y:\n    z: 1\n");
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);
        await Task.Delay(200, Ct);

        Assert.Equal(2, index.Count);
    }

    /// <summary>Forwards to a document; once armed, <see cref="WaitForIndexAsync"/> waits for <see cref="Release"/>,
    /// which holds the scan of appended lines at a known point.</summary>
    private sealed class GatedDocument(ITextDocument inner) : ITextDocument
    {
        private volatile TaskCompletionSource? _gate;

        public void Arm() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _gate?.TrySetResult();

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
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes) => inner.TryGetLine(line, out text, maxBytes);
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => inner.ReadLineAt(startOffset, maxBytes);
        public long FindNextLineStart(long byteOffset) => inner.FindNextLineStart(byteOffset);
        public long LineAtOffset(long byteOffset) => inner.LineAtOffset(byteOffset);
        public int ReadBytes(long offset, Span<byte> destination) => inner.ReadBytes(offset, destination);
        public async Task WaitForIndexAsync(CancellationToken ct = default)
        {
            if (_gate is { } gate) await gate.Task.WaitAsync(ct);
            await inner.WaitForIndexAsync(ct);
        }
        public event EventHandler<DocumentChangedEventArgs>? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }
    }

    [Fact]
    public async Task Yaml_Append_ClearsIsCompleteUntilTheNewLinesAreCounted()
    {
        using var f = TempFile.WithText("a:\n  b: 1\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        var gated = new GatedDocument(doc);
        using var index = YamlDepthIndex.Start(gated);
        await index.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(index.IsComplete);

        gated.Arm();   // the scan of the appended lines now waits until released
        f.AppendText("c:\n  d: 2\n");
        await doc.CheckForChangesAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (index.IsComplete && DateTime.UtcNow < deadline) await Task.Delay(10, Ct);

        Assert.False(index.IsComplete);
        Assert.Equal(2, index.Count);

        gated.Release();
        while ((index.Count < 4 || !index.IsComplete) && DateTime.UtcNow < deadline) await Task.Delay(10, Ct);
        Assert.Equal(4, index.Count);
        Assert.True(index.IsComplete);
    }
}
