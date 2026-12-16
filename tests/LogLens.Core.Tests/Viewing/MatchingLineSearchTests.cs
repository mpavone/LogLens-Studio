using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Tests.TestSupport;
using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

public class MatchingLineSearchTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly LogDocumentOptions Follow = new() { MonitorChanges = true, PollInterval = TimeSpan.FromMilliseconds(20) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LogDocument> OpenIndexed(string path, LogDocumentOptions options)
    {
        var doc = LogDocument.Open(path, options);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    private static long[] Lines(FilteredRowSource rows)
    {
        long n = rows.RowCount;
        var lines = new long[n];
        for (long i = 0; i < n; i++) lines[i] = rows.DocumentLine(i);
        return lines;
    }

    [Fact]
    public async Task RunAsync_AppendsEachMatchingLineOnce()
    {
        using var f = new TempLog("err err\nx\nerr\n");
        using var doc = await OpenIndexed(f.Path, Manual);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: false);

        bool capped = await search.RunAsync(null, Ct);

        Assert.False(capped);
        Assert.Equal([0L, 2L], Lines(search.Results));
    }

    [Fact]
    public async Task RunAsync_StopsAtTheCap()
    {
        using var f = new TempLog(string.Concat(Enumerable.Repeat("err\n", 10)));
        using var doc = await OpenIndexed(f.Path, Manual);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: false, maxMatchingLines: 3);

        bool capped = await search.RunAsync(null, Ct);

        Assert.True(capped);
        Assert.Equal(3, search.Results.RowCount);
    }

    [Fact]
    public async Task Live_AppendedLinesThatMatch_AreAdded()
    {
        using var f = new TempLog("err old\nok\n");
        using var doc = await OpenIndexed(f.Path, Follow);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: true);
        await search.RunAsync(null, Ct);
        Assert.Equal([0L], Lines(search.Results));

        f.Append("err new\nok\n");

        await Poll.UntilAsync(() => search.Results.RowCount == 2, "the appended match");
        Assert.Equal([0L, 2L], Lines(search.Results));
    }

    [Fact]
    public async Task Live_LastLineWithoutNewline_IsAddedOnceComplete()
    {
        using var f = new TempLog("ok\n");
        using var doc = await OpenIndexed(f.Path, Follow);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: true);
        await search.RunAsync(null, Ct);

        f.Append("err");
        await Poll.UntilAsync(() => doc.ByteLength == 6, "the partial line");
        await Task.Delay(100, Ct);   // a few polls: still incomplete, must not be added early
        f.Append("\n");
        await Poll.UntilAsync(() => search.Results.RowCount == 1, "the completed line");
        f.Append("ok\n");
        await Poll.UntilAsync(() => doc.LineCount == 3, "the next line");
        await Task.Delay(100, Ct);

        Assert.Equal([1L], Lines(search.Results));
    }

    [Fact]
    public async Task Live_UnterminatedLastLineAtStart_IsNotAddedTwice()
    {
        using var f = new TempLog("ok\nerr");
        using var doc = await OpenIndexed(f.Path, Follow);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: true);
        await search.RunAsync(null, Ct);

        f.Append(" more\nok\n");
        await Poll.UntilAsync(() => doc.LineCount == 3, "the appended lines");
        await Task.Delay(100, Ct);

        Assert.Equal([1L], Lines(search.Results));
    }

    [Fact]
    public async Task Live_Truncation_RaisesReset()
    {
        using var f = new TempLog("err\nerr\nerr\n");
        using var doc = await OpenIndexed(f.Path, Follow);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: true);
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        search.Reset += (_, _) => reset.TrySetResult();
        await search.RunAsync(null, Ct);

        f.Write("x\n");

        await reset.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Live_Truncation_AfterTheCapWasReached_StillRaisesReset()
    {
        using var f = new TempLog("err\n");
        using var doc = await OpenIndexed(f.Path, Follow);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: true, maxMatchingLines: 2);
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        search.Reset += (_, _) => reset.TrySetResult();
        Assert.False(await search.RunAsync(null, Ct));

        f.Append("err\nerr\nerr\n");
        await Poll.UntilAsync(() => doc.LineCount == 4, "the appended lines");
        await Poll.UntilAsync(() => search.Results.RowCount == 2, "the cap");
        await Task.Delay(100, Ct);
        Assert.Equal(2, search.Results.RowCount);

        f.Write("x\n");

        await reset.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task NotLive_IgnoresAppends()
    {
        using var f = new TempLog("err\n");
        using var doc = await OpenIndexed(f.Path, Follow);
        using var search = new MatchingLineSearch(doc, new SearchQuery("err"), live: false);
        await search.RunAsync(null, Ct);

        f.Append("err\n");
        await Poll.UntilAsync(() => doc.LineCount == 2, "the appended line");
        await Task.Delay(100, Ct);

        Assert.Equal([0L], Lines(search.Results));
    }
}
