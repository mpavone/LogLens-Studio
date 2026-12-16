using LogGen;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;

namespace LogLens.Cli.Tests.Tui;

public class ViewerSearchTests
{
    private const int Height = 10;
    private const int Width = 40;

    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly LogDocumentOptions Monitored = new() { PollInterval = TimeSpan.FromMilliseconds(20) };
    private static readonly SearchOptions Plain = new(Regex: false, MatchCase: null, WholeWord: false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>100 lines "line N"; lines 2 and 51 (0-based 1 and 50) also hold "err".</summary>
    private static string TwoErrors() => string.Concat(Enumerable.Range(1, 100)
        .Select(i => i is 2 or 51 ? $"line {i} err\n" : $"line {i}\n"));

    private static async Task<LogDocument> OpenIndexed(string path, LogDocumentOptions? options = null)
    {
        var doc = LogDocument.Open(path, options ?? Manual);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    private static string[] Texts(ViewerModel model) => model.VisibleRows().Select(r => r.Text).ToArray();

    private static long[] RowLines(ViewerModel model) => model.VisibleRows().Select(r => r.Line).ToArray();

    private static async Task ShowsAsync(ViewerModel model, string[] expected)
    {
        await Poll.UntilAsync(() => Texts(model).SequenceEqual(expected),
            "rows " + string.Join(",", expected) + " (shown: " + string.Join(",", Texts(model)) + ")");
    }

    [Fact]
    public async Task MatchesIn_MatchesOnlyAroundTheShownSlice()
    {
        using var f = new TempLog("x\n");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        Assert.Empty(model.MatchesIn("abab", 0, 4));   // no search yet

        await model.SearchAsync("ab", backward: false, Plain, Ct);
        string text = string.Concat(Enumerable.Repeat("ab", 10_000));

        var hits = model.MatchesIn(text, 1000, 1010);

        Assert.Equal([1000, 1002, 1004, 1006, 1008], hits.Select(h => h.MatchStart));
        Assert.Equal([1000], model.MatchesIn(text, 1001, 1002).Select(h => h.MatchStart));   // crosses the left edge
    }

    [Fact]
    public async Task Search_Forward_SelectsTheNextMatchAndScrollsToIt()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.SearchAsync("err", backward: false, Plain, Ct);

        Assert.Equal((1L, 7, 3), model.CurrentMatch);
        Assert.Equal(0, model.TopLine);      // on screen already: the view does not move
        Assert.Null(model.Notice);
        Assert.False(model.IsSearching);

        await model.NextAsync(reverse: false, Ct);

        Assert.Equal((50L, 8, 3), model.CurrentMatch);
        Assert.Equal(50, model.TopLine);     // off screen: scrolled to the top of the view
        await ShowsAsync(model, ["line 51 err", .. Enumerable.Range(52, Height - 1).Select(i => $"line {i}")]);
    }

    [Fact]
    public async Task Search_Backward()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.GoToLineAsync(81, Ct);

        await model.SearchAsync("err", backward: true, Plain, Ct);

        Assert.Equal((50L, 8, 3), model.CurrentMatch);
        Assert.Equal(50, model.TopLine);
        Assert.Null(model.Notice);
    }

    [Fact]
    public async Task Next_And_Reverse()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.GoToLineAsync(81, Ct);
        await model.SearchAsync("err", backward: true, Plain, Ct);
        Assert.Equal(50L, model.CurrentMatch?.Line);

        await model.NextAsync(reverse: false, Ct);     // n: same direction (backward)
        Assert.Equal(1L, model.CurrentMatch?.Line);
        Assert.Equal(1, model.TopLine);

        await model.NextAsync(reverse: true, Ct);      // N: opposite direction (forward)
        Assert.Equal(50L, model.CurrentMatch?.Line);
        Assert.Null(model.Notice);

        await model.NextAsync(reverse: false, Ct);     // the last search's direction is still backward
        Assert.Equal(1L, model.CurrentMatch?.Line);
    }

    [Fact]
    public async Task Next_WithoutASearch_Notice()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.NextAsync(reverse: false, Ct);

        Assert.Equal(ViewerModel.NoSearchNotice, model.Notice);
        Assert.Null(model.CurrentMatch);
    }

    [Fact]
    public async Task Search_Wraps_WithNotice()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.GoToLineAsync(61, Ct);
        await model.SearchAsync("err", backward: false, Plain, Ct);   // nothing below: wraps to the top
        Assert.Equal(1L, model.CurrentMatch?.Line);
        Assert.Equal(ViewerModel.WrappedBottomNotice, model.Notice);
        Assert.Equal(1, model.TopLine);

        await model.SearchAsync("err", backward: true, Plain, Ct);    // nothing above: wraps to the bottom
        Assert.Equal(50L, model.CurrentMatch?.Line);
        Assert.Equal(ViewerModel.WrappedTopNotice, model.Notice);
        Assert.Contains(ViewerModel.WrappedTopNotice, model.StatusText);

        model.ScrollLines(1);                                            // the next command clears the notice
        Assert.Null(model.Notice);
    }

    [Fact]
    public async Task Search_NotFound_Notice()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.GoToLineAsync(31, Ct);

        await model.SearchAsync("nowhere", backward: false, Plain, Ct);

        Assert.Equal(ViewerModel.NotFoundNotice, model.Notice);
        Assert.Null(model.CurrentMatch);
        Assert.Equal(30, model.TopLine);
    }

    [Fact]
    public async Task SmartCase()
    {
        using var f = new TempLog("ERROR here\n");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.SearchAsync("error", backward: false, Plain, Ct);   // all lower case: any case
        Assert.Equal((0L, 0, 5), model.CurrentMatch);

        await model.SearchAsync("Error", backward: false, Plain, Ct);   // an upper-case letter: exact case
        Assert.Null(model.CurrentMatch);
        Assert.Equal(ViewerModel.NotFoundNotice, model.Notice);

        await model.SearchAsync("Error", backward: false, Plain with { MatchCase = false }, Ct);
        Assert.Equal((0L, 0, 5), model.CurrentMatch);
    }

    [Fact]
    public async Task Search_InvalidRegex_NoticeWithTheMessage()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.SearchAsync("(err", backward: false, Plain with { Regex = true }, Ct);

        Assert.NotNull(model.Notice);
        Assert.StartsWith("Invalid regular expression", model.Notice);
        Assert.Contains("(err", model.Notice);   // the regex parser's message names the pattern
        Assert.False(model.IsSearching);
        Assert.Null(model.CurrentMatch);
    }

    [Fact]
    public async Task Search_InFilter_MovesOnlyAmongFilteredRows()
    {
        using var f = new TempLog("id 1 err\nid 2\nid 3 err\nid 4\n");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SetFilterAsync("err", Plain);

        await model.SearchAsync("id", backward: false, Plain, Ct);
        Assert.Equal(0L, model.CurrentMatch?.Line);
        await model.NextAsync(reverse: false, Ct);
        Assert.Equal(2L, model.CurrentMatch?.Line);      // line 1 holds "id" but is not in the filter
        await model.NextAsync(reverse: false, Ct);
        Assert.Equal(0L, model.CurrentMatch?.Line);
        Assert.Equal(ViewerModel.WrappedBottomNotice, model.Notice);
        await model.NextAsync(reverse: true, Ct);         // backward also skips the hidden line 3
        Assert.Equal(2L, model.CurrentMatch?.Line);
        Assert.Equal(ViewerModel.WrappedTopNotice, model.Notice);
    }

    /// <summary>Review fix: in the filtered view a search walks the filtered rows; it never runs the engine over the
    /// lines the filter hides (one engine pass per hidden hit made a term common on hidden lines take minutes).</summary>
    [Fact]
    public async Task Search_InFilter_WalksTheRows_NotTheHiddenLines()
    {
        // 20,000 lines: every second one ERROR (shown), the others INFO (hidden); one shown line also holds INFO.
        using var f = new TempLog(string.Concat(Enumerable.Range(0, 20_000)
            .Select(i => i % 2 == 0 ? (i == 10_000 ? $"ERROR {i} INFO\n" : $"ERROR {i}\n") : $"INFO {i}\n")));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SetFilterAsync("ERROR", Plain);
        Assert.Equal(10_000, model.FindAllResults?.RowCount);

        await model.SearchAsync("INFO", backward: true, Plain, Ct);        // nothing above the top: wraps to the bottom
        Assert.Equal(10_000L, model.CurrentMatch?.Line);
        Assert.Equal(ViewerModel.WrappedTopNotice, model.Notice);
        await model.NextAsync(reverse: false, Ct);                           // the only shown INFO: wraps onto itself
        Assert.Equal(10_000L, model.CurrentMatch?.Line);
        await model.SearchAsync("INFO 1", backward: false, Plain, Ct);     // only on hidden lines
        Assert.Equal(ViewerModel.NotFoundNotice, model.Notice);

        Assert.Equal(0, model.EngineSearches);
    }

    [Fact]
    public async Task Filter_ShowsOnlyMatchingLines_StatusCount()
    {
        using var f = new TempLog("a\nerr 1\nb\nerr 2\nc\n");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.SetFilterAsync("err", Plain);

        Assert.True(model.IsFiltered);
        await ShowsAsync(model, ["err 1", "err 2"]);
        Assert.Equal([1L, 3], RowLines(model));
        Assert.Contains("filter: err (2 lines)", model.StatusText);
        Assert.False(model.IsSearching);

        await model.NextAsync(reverse: false, Ct);        // the filter's text is the current search
        Assert.Equal(1L, model.CurrentMatch?.Line);

        await model.SetFilterAsync("", Plain);             // empty text leaves the filter

        Assert.False(model.IsFiltered);
        await ShowsAsync(model, ["a", "err 1", "b", "err 2", "c"]);
        Assert.DoesNotContain("filter:", model.StatusText);
    }

    [Fact]
    public async Task Filter_InvalidRegex_NoticeAndNoFilter()
    {
        using var f = new TempLog("a\nerr 1\n");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.SetFilterAsync("[err", Plain with { Regex = true });

        Assert.False(model.IsFiltered);
        Assert.StartsWith("Invalid regular expression", model.Notice);
        await ShowsAsync(model, ["a", "err 1"]);
    }

    [Fact]
    public async Task Filter_GoToLine_NearestFilteredRowAtOrAfter()
    {
        // "err" on every fifth line (0, 5, 10, …, 195): 40 filtered rows.
        using var f = new TempLog(string.Concat(Enumerable.Range(0, 200).Select(i => i % 5 == 0 ? $"{i} err\n" : $"{i}\n")));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SetFilterAsync("err", Plain);

        await model.GoToLineAsync(12, Ct);   // line 11 is hidden: the next filtered line is 15
        Assert.Equal(15, model.TopLine);
        await ShowsAsync(model, Enumerable.Range(3, Height).Select(r => $"{r * 5} err").ToArray());

        await model.GoToLineAsync(199, Ct);  // after the last filtered line: the last page
        Assert.Equal(150, model.TopLine);
    }

    /// <summary>Handoff note 2: end mode shows unfiltered bytes, so with a filter the end is the last filtered row,
    /// also while the index is incomplete (when the document rows would use end mode).</summary>
    [Fact]
    public async Task Filter_GoToEndAndFollow_WhileIndexing_StayInRowMode()
    {
        using var f = new TempLog(string.Concat(Enumerable.Range(0, 200).Select(i => i % 5 == 0 ? $"{i} err\n" : $"{i}\n")));
        using var doc = LogDocument.Open(f.Path, Manual, startIndexing: false);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SetFilterAsync("err", Plain);   // the held-back index has no lines yet: no rows

        Assert.False(doc.IsIndexComplete, "premise: the index is incomplete");
        model.GoToEnd();
        Assert.False(model.IsEndMode);
        model.Follow = true;
        Assert.False(model.IsEndMode);
        Assert.Empty(model.VisibleRows());

        await model.SetFilterAsync(null, Plain);    // control: following at the end, the document rows do use end mode
        Assert.True(model.IsEndMode, "premise: without the filter the end is shown in end mode");

        doc.StartIndexing();
        await doc.WaitForIndexAsync(Ct);
        await model.SetFilterAsync("err", Plain);

        Assert.False(model.IsEndMode);
        Assert.Equal(150, model.TopLine);   // following at the end: the last page of filtered rows
        await ShowsAsync(model, Enumerable.Range(30, Height).Select(r => $"{r * 5} err").ToArray());
    }

    [Fact]
    public async Task Filter_Follow_AddsNewMatchingLines_AndStaysAtTheEnd()
    {
        static string Lines(int from, int to) =>
            string.Concat(Enumerable.Range(from, to - from + 1).Select(i => i % 2 == 0 ? $"err {i}\n" : $"ok {i}\n"));
        static string[] Errs(int from, int count) => Enumerable.Range(0, count).Select(k => $"err {from + 2 * k}").ToArray();

        using var f = new TempLog(Lines(1, 100));
        using var doc = await OpenIndexed(f.Path, Monitored);
        using var model = new ViewerModel(doc, Height, Width);

        model.Follow = true;
        await model.SetFilterAsync("err", Plain);
        await ShowsAsync(model, Errs(82, Height));
        Assert.Contains("filter: err (50 lines)", model.StatusText);

        f.Append(Lines(101, 120));

        await ShowsAsync(model, Errs(102, Height));
        Assert.Contains("filter: err (60 lines)", model.StatusText);
        Assert.Equal(101, model.TopLine);   // err 102 is line 101
        Assert.True(model.Follow);
    }

    /// <summary>RF 2: with a filter in follow, a rotation or truncation re-runs the filter on the new content; the rows
    /// never keep line numbers of the old file.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Filter_Rotation_ReRuns(bool rotate)
    {
        using var f = new TempLog("err a1\nx\nerr a2\nerr a3\nx\nx\nx\nx\nx\nx\n");
        string moved = f.Path + ".1";
        try
        {
            using var doc = await OpenIndexed(f.Path);
            using var model = new ViewerModel(doc, Height, Width);
            model.Follow = true;   // the document follows the rotated name only in follow
            await model.SetFilterAsync("err", Plain);
            await ShowsAsync(model, ["err a1", "err a2", "err a3"]);
            long generation = doc.Generation;

            if (rotate) File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "x\nerr b1\ny\ny\nerr b2\n");   // shorter: a truncation when not rotated
            await doc.CheckForChangesAsync();

            await ShowsAsync(model, ["err b1", "err b2"]);
            // Premises: the document really switched content, in the way this case is about.
            Assert.NotEqual(generation, doc.Generation);
            Assert.Equal(rotate ? ViewerModel.RotatedNotice : ViewerModel.ReloadedNotice, model.Notice);
            Assert.Equal([1L, 4], RowLines(model));
            Assert.All(model.VisibleRows(), r => Assert.Equal(doc.GetLine(r.Line).Text, r.Text));
            Assert.True(model.IsFiltered);
            Assert.Contains("filter: err (2 lines)", model.StatusText);

            // The re-run filter is live again: new matching lines of the new file are added.
            f.Append("err b3\n");
            await doc.CheckForChangesAsync();
            await ShowsAsync(model, ["err b1", "err b2", "err b3"]);
            Assert.Equal([1L, 4, 5], RowLines(model));
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task Filter_Capped_SaysSoInTheStatus()
    {
        using var f = new TempLog("err 1\nerr 2\nerr 3\n");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width) { MaxMatchingLines = 2 };

        await model.SetFilterAsync("err", Plain);

        await ShowsAsync(model, ["err 1", "err 2"]);
        Assert.Contains("filter: err (2 lines, capped)", model.StatusText);
    }

    [Fact]
    public async Task FindAll_ListsTheCurrentSearch()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SearchAsync("err", backward: false, Plain, Ct);

        var rows = await model.FindAllAsync(Ct);

        Assert.Same(rows, model.FindAllResults);
        Assert.Equal(2, rows.RowCount);
        Assert.Equal([1L, 50], [rows.DocumentLine(0), rows.DocumentLine(1)]);
        Assert.False(model.IsFiltered);
        Assert.False(model.IsSearching);
        await ShowsAsync(model, Enumerable.Range(1, Height).Select(i => i == 2 ? "line 2 err" : $"line {i}").ToArray());
    }

    [Fact]
    public async Task FindAll_WithoutASearch_Notice()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        var rows = await model.FindAllAsync(Ct);

        Assert.Equal(0, rows.RowCount);
        Assert.Null(model.FindAllResults);
        Assert.Equal(ViewerModel.NoSearchNotice, model.Notice);
    }

    [Fact]
    public async Task FindAll_WhileFiltered_ListsTheFilter()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SetFilterAsync("err", Plain);
        await model.SearchAsync("line", backward: false, Plain, Ct);   // another current search: the list is the filter's

        var rows = await model.FindAllAsync(Ct);

        Assert.Same(rows, model.FindAllResults);
        Assert.Equal(2, rows.RowCount);
        Assert.Equal([1L, 50], [rows.DocumentLine(0), rows.DocumentLine(1)]);
        await ShowsAsync(model, ["line 2 err", "line 51 err"]);
    }

    /// <summary>RF 4: cancelling a running search stops it and leaves the viewer open and usable.</summary>
    [Fact]
    public async Task CancelSearch_StopsWithoutClosing()
    {
        const long Seed = 43;
        const string Slow = "[qx][0-9][zy]{3}#";
        string path = DataDirectory.NewFilePath("viewer-search");
        try
        {
            LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = 200L << 20, Seed = Seed }, path);
            using var doc = await OpenIndexed(path);
            using var model = new ViewerModel(doc, Height, Width);
            string firstLine = doc.GetLine(0).Text;

            // A regex with no literal decodes and matches every line: seconds on 200 MB, and it matches nothing.
            var regex = new SearchOptions(Regex: true, MatchCase: true, WholeWord: false);
            var search = model.SearchAsync(Slow, backward: false, regex, Ct);
            Assert.True(model.IsSearching, "premise: the search is running");
            Assert.False(search.IsCompleted, "premise: the search had not finished when cancelled");
            Assert.Contains("searching", model.StatusText);

            model.CancelSearch();

            Assert.False(model.IsSearching);
            Assert.True(model.Notice is null or ViewerModel.SearchCancelledNotice, $"notice: {model.Notice}");
            await search.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.False(model.IsSearching);
            Assert.Null(model.CurrentMatch);
            Assert.True(model.Notice is null or ViewerModel.SearchCancelledNotice, $"notice: {model.Notice}");

            // Still usable: another search and scrolling work.
            await model.SearchAsync(firstLine[..Math.Min(20, firstLine.Length)], backward: false,
                new SearchOptions(false, true, false), Ct);
            Assert.Equal(0L, model.CurrentMatch?.Line);
            model.ScrollLines(5);
            Assert.Equal(5, model.TopLine);

            // A filter whose first run is cancelled is left.
            var filter = model.SetFilterAsync(Slow, regex);
            Assert.True(model.IsFiltered);
            Assert.True(model.IsSearching, "premise: the filter's search is running");
            Assert.False(filter.IsCompleted, "premise: the filter's first run had not finished when cancelled");
            model.CancelSearch();
            Assert.False(model.IsSearching);
            Assert.False(model.IsFiltered);
            Assert.Equal(ViewerModel.SearchCancelledNotice, model.Notice);
            await filter.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.False(model.IsFiltered);
            Assert.Equal(5, model.TopLine);   // back at the line it was on

            // A find all (of the filter's text, now the current search) is stopped too.
            var all = model.FindAllAsync(Ct);
            Assert.True(model.IsSearching, "premise: the find all is running");
            Assert.False(all.IsCompleted, "premise: the find all had not finished when cancelled");
            model.CancelSearch();
            Assert.False(model.IsSearching);
            Assert.Equal(0, (await all.WaitAsync(TimeSpan.FromSeconds(10), Ct)).RowCount);

            // Disposing the model stops whatever runs.
            filter = model.SetFilterAsync(Slow, regex);
            var next = model.NextAsync(reverse: false, Ct);
            Assert.False(filter.IsCompleted || next.IsCompleted, "premise: still running at dispose");
            model.Dispose();
            await filter.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await next.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.False(model.IsSearching);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancelSearch_Idle_ChangesNothing()
    {
        using var f = new TempLog(TwoErrors());
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        await model.SetFilterAsync("err", Plain);

        model.CancelSearch();

        Assert.True(model.IsFiltered);
        Assert.Null(model.Notice);
    }
}
