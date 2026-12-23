using LogLens.Core.Documents;
using LogLens.Core.Folding;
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

    [Fact]
    public async Task Yaml_Append_ClearsIsCompleteUntilTheNewLinesAreCounted()
    {
        using var f = TempFile.WithText("a:\n  b: 1\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        using var index = YamlDepthIndex.Start(doc);
        await index.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(index.IsComplete);

        bool incompleteAtEvent = false;
        doc.Changed += (_, e) => { if (e.Kind == DocumentChangeKind.Appended) incompleteAtEvent = !index.IsComplete; };
        f.AppendText("c:\n  d: 2\n");
        await doc.CheckForChangesAsync();

        Assert.True(incompleteAtEvent || index.Count == 4);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((index.Count < 4 || !index.IsComplete) && DateTime.UtcNow < deadline) await Task.Delay(10, Ct);
        Assert.Equal(4, index.Count);
        Assert.True(index.IsComplete);
    }
}
