using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class FolderSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<FileSearchResult>> Collect(FolderSearch search, IReadOnlyList<string> files, SearchQuery query,
        IProgress<FolderSearchProgress>? progress = null)
    {
        var results = new List<FileSearchResult>();
        await foreach (var r in search.SearchAsync(files, query, progress, Ct)) results.Add(r);
        return results;
    }

    [Fact]
    public async Task Search_ReturnsMatchingLinesPerFile_InFileOrder_OneEntryPerLine()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "ok\nerror one error two\nok\n");
        var b = dir.Write("b.log", "nothing here\n");
        var c = dir.Write("c.log", "x\ny\nERROR three\nerror four\n");

        var results = await Collect(new FolderSearch(), [a, b, c], new SearchQuery("error", MatchCase: false));

        Assert.Equal([a, c], results.Select(r => r.Path));
        Assert.Equal([new FileMatch(1, 0, 5, "error one error two")], results[0].Matches);
        Assert.Equal([1, 3], results.Select(r => r.FileNumber));
        Assert.Equal([new FileMatch(2, 0, 5, "ERROR three"), new FileMatch(3, 0, 5, "error four")], results[1].Matches);
        Assert.All(results, r => Assert.Null(r.Skipped));
    }

    [Fact]
    public async Task Search_Regex()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "took 12 ms\ntook 4500 ms\n");

        var results = await Collect(new FolderSearch(), [a], new SearchQuery(@"\d{4} ms", SearchMode.Regex));

        Assert.Equal([new FileMatch(1, 5, 7, "took 4500 ms")], Assert.Single(results).Matches);
    }

    [Fact]
    public async Task Search_SkipsBinaryAndUnreadableFiles_WithAReason()
    {
        using var dir = new TempFolder();
        var bin = dir.WriteBytes("x.bin", [(byte)'e', (byte)'r', 0, (byte)'r']);
        string missing = Path.Combine(dir.Path, "gone.log");
        var ok = dir.Write("ok.log", "error\n");

        var results = await Collect(new FolderSearch(), [bin, missing, ok], new SearchQuery("error"));

        Assert.Equal([bin, missing, ok], results.Select(r => r.Path));
        Assert.Equal(FolderSearch.BinarySkipReason, results[0].Skipped);
        Assert.NotNull(results[1].Skipped);
        Assert.Empty(results[1].Matches);
        Assert.Null(results[2].Skipped);
    }

    [Fact]
    public async Task Search_StopsAtTheCap_AndMarksTheLastResult()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "hit\nhit\n");
        var b = dir.Write("b.log", "hit\nhit\nhit\n");
        var c = dir.Write("c.log", "hit\n");

        var results = await Collect(new FolderSearch(maxMatches: 3), [a, b, c], new SearchQuery("hit"));

        Assert.Equal([2, 1], results.Select(r => r.Matches.Count));
        Assert.Equal([1, 2], results.Select(r => r.FileNumber));
        Assert.False(results[0].Capped);
        Assert.True(results[1].Capped);
    }

    [Fact]
    public async Task Search_ReportsProgressPerFile()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "x\n");
        var b = dir.Write("b.log", "y\n");
        var seen = new List<FolderSearchProgress>();

        await Collect(new FolderSearch(), [a, b], new SearchQuery("x"), new SyncProgress<FolderSearchProgress>(seen.Add));

        Assert.Equal([new FolderSearchProgress(1, 2, a), new FolderSearchProgress(2, 2, b)], seen.Where(p => p.Fraction == 0));
        Assert.Contains(seen, p => p.Path == a && p.Fraction == 1.0);
    }

    [Fact]
    public async Task Search_InvalidRegex_ThrowsBeforeAnyFile()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "x\n");
        var search = new FolderSearch();

        await Assert.ThrowsAsync<InvalidSearchPatternException>(() => Collect(search, [a], new SearchQuery("(", SearchMode.Regex)));
    }

    [Fact]
    public async Task Search_LeavesFilesUnlocked()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "error\n");

        await Collect(new FolderSearch(), [a], new SearchQuery("error"));

        File.Delete(a);   // nothing holds the file after the search
        Assert.False(File.Exists(a));
    }

    [Fact]
    public async Task Search_ManyMatchesInAFile_ComeInBatches()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", string.Concat(Enumerable.Range(0, 2500).Select(i => $"hit {i}\n")));

        var results = await Collect(new FolderSearch(batchSize: 1000), [a], new SearchQuery("hit"));

        Assert.Equal([1000, 1000, 500], results.Select(r => r.Matches.Count));
        Assert.All(results, r => Assert.Equal(1, r.FileNumber));
        Assert.Equal(2499, results[2].Matches[^1].Line);
    }

    [Fact]
    public async Task Search_KeepsAPreviewAroundTheMatch_NotTheWholeLine()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", new string('x', 5000) + " needle " + new string('y', 5000) + "\n");

        var m = Assert.Single(Assert.Single(await Collect(new FolderSearch(), [a], new SearchQuery("needle"))).Matches);

        Assert.True(m.Preview.Length <= FolderSearch.MaxPreviewChars, $"preview of {m.Preview.Length} chars");
        Assert.Contains("needle", m.Preview);
        Assert.Equal((5001, 6), (m.MatchStart, m.MatchLength));
    }

    [Fact]
    public async Task Search_MatchBeyondTheDisplayCap_PointsAtTheCut()
    {
        using var dir = new TempFolder();
        var a = dir.Write("a.log", "0123456789abcdef needle\n");

        var m = Assert.Single(Assert.Single(await Collect(new FolderSearch(maxLineBytes: 10), [a], new SearchQuery("needle"))).Matches);

        Assert.Equal((10, 0), (m.MatchStart, m.MatchLength));
    }

    [Fact]
    public async Task Search_RegexTimeoutInOneFile_SkipsThatFileOnly()
    {
        using var dir = new TempFolder();
        var slow = dir.Write("a.log", new string('a', 40) + "!\n");
        var ok = dir.Write("b.log", "ab\n");
        var query = new SearchQuery("(a|aa)+b", SearchMode.Regex) { RegexTimeout = TimeSpan.FromMilliseconds(1) };

        var results = await Collect(new FolderSearch(), [slow, ok], query);

        Assert.Equal([slow, ok], results.Select(r => r.Path));
        Assert.Contains("timed out", results[0].Skipped);
        Assert.Single(results[1].Matches);
    }

    [Fact]
    public void Validate_InvalidRegex_Throws() =>
        Assert.Throws<InvalidSearchPatternException>(() => FolderSearch.Validate(new SearchQuery("(", SearchMode.Regex)));

    [Fact]
    public void BinaryCheck_NulInSample_IsBinary_Utf16IsNot()
    {
        using var bin = TempFile.WithBytes([1, 2, 0, 3]);
        using var text = TempFile.WithText("plain\n");
        using var utf16 = TempFile.WithText("wide\n", new System.Text.UnicodeEncoding(false, true));
        using var d1 = LogDocument.Open(bin.Path, new LogDocumentOptions { MonitorChanges = false });
        using var d2 = LogDocument.Open(text.Path, new LogDocumentOptions { MonitorChanges = false });
        using var d3 = LogDocument.Open(utf16.Path, new LogDocumentOptions { MonitorChanges = false });

        Assert.True(BinaryCheck.LooksBinary(d1));
        Assert.False(BinaryCheck.LooksBinary(d2));
        Assert.False(BinaryCheck.LooksBinary(d3));
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; would post to the thread pool).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
