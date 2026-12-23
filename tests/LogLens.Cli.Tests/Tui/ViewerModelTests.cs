using System.Diagnostics;
using LogGen;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;

namespace LogLens.Cli.Tests.Tui;

public class ViewerModelTests
{
    private const int Height = 10;
    private const int Width = 40;

    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly LogDocumentOptions Monitored = new() { PollInterval = TimeSpan.FromMilliseconds(20) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Numbered(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(i => $"line {i}\n"));

    private static string[] Lines(int first, int count) =>
        Enumerable.Range(first, count).Select(i => $"line {i}").ToArray();

    private static async Task<LogDocument> OpenIndexed(string path, LogDocumentOptions? options = null)
    {
        var doc = LogDocument.Open(path, options ?? Manual);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    private static string[] Texts(ViewerModel model) => model.VisibleRows().Select(r => r.Text).ToArray();

    /// <summary>Rows load in the background: waits until the visible texts are <paramref name="expected"/>.</summary>
    private static async Task ShowsAsync(ViewerModel model, string[] expected)
    {
        await Poll.UntilAsync(() => Texts(model).SequenceEqual(expected),
            "rows " + string.Join(",", expected) + " (shown: " + string.Join(",", Texts(model)) + ")");
    }

    [Fact]
    public async Task Open_ShowsTheFirstRows()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await ShowsAsync(model, Lines(1, Height));
        Assert.Equal(0, model.TopLine);
        Assert.False(model.IsEndMode);
        Assert.Equal([0L, 1, 2, 3, 4, 5, 6, 7, 8, 9], model.VisibleRows().Select(r => r.Line));
        Assert.Contains(Path.GetFileName(f.Path), model.StatusText);
        Assert.Contains("line 1 / 100", model.StatusText);
    }

    [Fact]
    public async Task VisibleRows_BeforeTheLinesArrive_ReturnsEmptyRowsAtOnce()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        var rows = model.VisibleRows();   // nothing fetched yet: never waits for the read

        Assert.Equal(Height, rows.Count);
        Assert.All(rows, r => Assert.False(r.Truncated));
    }

    [Fact]
    public async Task ScrollLines_ClampsAtStartAndEnd()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.ScrollLines(-5);
        Assert.Equal(0, model.TopLine);

        model.ScrollLines(3);
        Assert.Equal(3, model.TopLine);
        await ShowsAsync(model, Lines(4, Height));

        model.ScrollLines(1000);
        Assert.Equal(90, model.TopLine);
        await ShowsAsync(model, Lines(91, Height));

        model.ScrollLines(-1);
        Assert.Equal(89, model.TopLine);
    }

    [Fact]
    public async Task ScrollPages_HalfAndFull()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.ScrollPages(1);
        Assert.Equal(10, model.TopLine);
        model.ScrollPages(0.5);
        Assert.Equal(15, model.TopLine);
        model.ScrollPages(-0.5);
        Assert.Equal(10, model.TopLine);
        model.ScrollPages(-1);
        Assert.Equal(0, model.TopLine);
        model.ScrollPages(-1);
        Assert.Equal(0, model.TopLine);
        await ShowsAsync(model, Lines(1, Height));
    }

    [Fact]
    public async Task ScrollColumns_NeverBelowZero()
    {
        using var f = new TempLog(Numbered(5));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.ScrollColumns(20);
        Assert.Equal(20, model.LeftColumn);
        model.ScrollColumns(-50);
        Assert.Equal(0, model.LeftColumn);
    }

    [Fact]
    public async Task GoToLine_OneBased_PutsTheLineOnTop()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.GoToLineAsync(42, Ct);

        Assert.Equal(41, model.TopLine);
        await ShowsAsync(model, Lines(42, Height));
        Assert.Contains("line 42 / 100", model.StatusText);
    }

    [Fact]
    public async Task GoToLine_BeyondTheEnd_ShowsTheLastPage()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        await model.GoToLineAsync(5000, Ct);

        Assert.Equal(90, model.TopLine);
        await ShowsAsync(model, Lines(91, Height));
        Assert.Contains("(100%)", model.StatusText);
    }

    [Fact]
    public async Task GoToEnd_IndexComplete_LastPageInRowMode()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.GoToEnd();

        Assert.False(model.IsEndMode);
        Assert.Equal(90, model.TopLine);
        await ShowsAsync(model, Lines(91, Height));

        model.GoToStart();
        Assert.Equal(0, model.TopLine);
    }

    /// <summary>RF 1: a file still being indexed shows its real last lines at once, then switches to
    /// line-numbered rows without moving on screen.</summary>
    [Fact]
    public async Task GoToEnd_WhileIndexing_ShowsTheLastLinesAtOnce()
    {
        const long Seed = 41;
        string path = DataDirectory.NewFilePath("viewer-model");
        try
        {
            LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = 200L << 20, Seed = Seed }, path);
            string lastLine = LogGenerator.EndMarker(Seed);
            // Small scan buffer: the index runs for seconds, so it is still going when GoToEnd runs.
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false, ScanBufferSize = 4096 });
            using var model = new ViewerModel(doc, Height, Width);

            var watch = Stopwatch.StartNew();
            model.GoToEnd();

            // Premise: GoToEnd chose end mode, which it does only while the index is incomplete.
            Assert.True(model.IsEndMode, "premise: the index must still be running when GoToEnd runs");
            IReadOnlyList<ViewerRow> rows;
            while (true)
            {
                rows = model.VisibleRows();
                if (rows.Count == Height && rows[^1].Text == lastLine) break;
                Assert.True(watch.ElapsedMilliseconds < TimeBudget.Ms(200),
                    $"last line not shown after {watch.ElapsedMilliseconds} ms (bound {TimeBudget.Ms(200)} ms; last row: '{(rows.Count > 0 ? rows[^1].Text : "")}')");
                Thread.Sleep(1);
            }
            long shownAfter = watch.ElapsedMilliseconds;
            // Premise: those rows came from bytes, not from the index. A machine whose disk and CPU index 200 MB faster
            // than the end page is read (seen on GitHub's Windows runners) cannot show this; skip rather than fail.
            if (!model.IsEndMode || doc.IndexedBytes >= doc.ByteLength)
                Assert.Skip($"premise not met: the index finished within {shownAfter} ms, before the end rows were checked");
            Assert.Equal(-1, rows[^1].Line);
            Assert.Equal(-1, model.TopLine);
            Assert.Contains("line ? / ?", model.StatusText);
            Assert.Contains("indexing", model.StatusText);
            TestContext.Current.TestOutputHelper?.WriteLine($"last line shown after {shownAfter} ms");

            // Leaving end mode always raises Changed afterwards; subscribed before the index can complete.
            var rowMode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.Changed += (_, _) =>
            {
                if (!model.IsEndMode) rowMode.TrySetResult();
            };
            await doc.WaitForIndexAsync(Ct);
            await rowMode.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.False(model.IsEndMode);

            rows = model.VisibleRows();
            Assert.Equal(lastLine, rows[^1].Text);
            Assert.Equal(doc.LineCount - 1, rows[^1].Line);
            Assert.Equal(doc.LineCount - Height, model.TopLine);
            Assert.Equal(rows.Select(r => r.Text), RowTexts(doc, doc.LineCount - Height, Height));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string[] RowTexts(LogDocument doc, long first, int count) =>
        Enumerable.Range(0, count).Select(i => doc.GetLine(first + i).Text).ToArray();

    /// <summary>Opened with indexing held back (Core test seam): the index deterministically has not reached
    /// anything until the test calls <see cref="LogDocument.StartIndexing"/>.</summary>
    private static LogDocument OpenUnindexed(string path) => LogDocument.Open(path, Manual, startIndexing: false);

    [Fact]
    public async Task EndMode_ScrollUp_ReadsPreviousLines()
    {
        const int Count = 1000;
        using var f = new TempLog(Numbered(Count));
        using var doc = OpenUnindexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.GoToEnd();
        Assert.True(model.IsEndMode);
        await ShowsAsync(model, Lines(Count - Height + 1, Height));
        Assert.All(model.VisibleRows(), r => Assert.Equal(-1, r.Line));
        Assert.Contains("line ? / ?", model.StatusText);
        Assert.Contains("(100%)", model.StatusText);

        model.ScrollLines(-3);
        await ShowsAsync(model, Lines(Count - Height - 2, Height));
        model.ScrollPages(-1);
        await ShowsAsync(model, Lines(Count - 2 * Height - 2, Height));
        model.ScrollPages(0.5);
        await ShowsAsync(model, Lines(Count - 2 * Height + 3, Height));
        model.ScrollLines(1000);   // clamps at the last page
        await ShowsAsync(model, Lines(Count - Height + 1, Height));
        model.ScrollLines(-5000);  // clamps at the first line
        await ShowsAsync(model, Lines(1, Height));
        model.ScrollLines(20);
        await ShowsAsync(model, Lines(21, Height));
        Assert.True(model.IsEndMode);

        // The index arrives: row mode with the same top line and the same rows on screen, also at the moment of
        // the switch (before the line cache has loaded them).
        IReadOnlyList<ViewerRow>? atSwitch = null;
        model.Changed += (_, _) =>
        {
            if (Volatile.Read(ref atSwitch) is null && !model.IsEndMode)
                Interlocked.CompareExchange(ref atSwitch, model.VisibleRows(), null);
        };
        doc.StartIndexing();
        await Poll.UntilAsync(() => Volatile.Read(ref atSwitch) is not null, "row mode once indexed");
        Assert.Equal(Lines(21, Height), atSwitch!.Select(r => r.Text));
        Assert.Equal(20, model.TopLine);
        Assert.Equal(Lines(21, Height), Texts(model));
        Assert.Equal(Enumerable.Range(20, Height).Select(i => (long)i), model.VisibleRows().Select(r => r.Line));
    }

    [Fact]
    public async Task EndMode_Resize_KeepsTheLastLineAtTheBottom()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = OpenUnindexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.GoToEnd();
        await ShowsAsync(model, Lines(91, Height));
        model.Resize(4, Width);
        await ShowsAsync(model, Lines(97, 4));
        Assert.True(model.IsEndMode);
    }

    [Fact]
    public async Task GoToEnd_ReadFails_ShowsANotice()
    {
        // A failed end-of-file read (an I/O error) must not leave a blank screen without a word.
        string path = DataDirectory.NewFilePath("viewer-model");
        try
        {
            LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = 20L << 20, Seed = 3 }, path);
            using var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false, ScanBufferSize = 4096 });
            using var model = new ViewerModel(doc, Height, Width)
            {
                BeforeEndPageRead = () => throw new IOException("disk on fire"),
            };
            doc.Dispose();   // stops the index before the end: GoToEnd takes end mode, deterministically
            Assert.False(doc.IsIndexComplete, "premise: the index stopped before the end");

            model.GoToEnd();

            Assert.True(model.IsEndMode);
            await Poll.UntilAsync(() => model.Notice == ViewerModel.ReadFailedNotice + "disk on fire", "the read failure notice");
            Assert.Contains(ViewerModel.ReadFailedNotice + "disk on fire", model.StatusText);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Follow_AtTheEnd_StaysAtTheEnd()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path, Monitored);
        using var model = new ViewerModel(doc, Height, Width);

        model.Follow = true;
        Assert.True(doc.Follow);
        await ShowsAsync(model, Lines(91, Height));
        Assert.Contains("FOLLOW", model.StatusText);

        f.Append(string.Concat(Enumerable.Range(101, 20).Select(i => $"line {i}\n")));

        await ShowsAsync(model, Lines(111, Height));
        Assert.Equal(110, model.TopLine);

        model.Follow = false;
        Assert.False(doc.Follow);
        Assert.DoesNotContain("FOLLOW", model.StatusText);
    }

    [Fact]
    public async Task Follow_ScrolledUp_DoesNotMove()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path, Monitored);
        using var model = new ViewerModel(doc, Height, Width);

        model.Follow = true;
        model.ScrollLines(-5);
        Assert.Equal(85, model.TopLine);

        f.Append(string.Concat(Enumerable.Range(101, 20).Select(i => $"line {i}\n")));
        await Poll.UntilAsync(() => doc.LineCount == 120, "appended lines indexed");

        Assert.Equal(85, model.TopLine);
        await ShowsAsync(model, Lines(86, Height));

        model.ScrollLines(1000);   // back at the end: sticks again
        f.Append("line 121\n");
        await ShowsAsync(model, Lines(112, Height));
    }

    [Fact]
    public async Task Status_DeletedFile_SaysSo()
    {
        var f = new TempLog(Numbered(10));
        using var doc = await OpenIndexed(f.Path, Monitored);
        using var model = new ViewerModel(doc, Height, Width);

        f.Dispose();

        await Poll.UntilAsync(() => model.StatusText.Contains("file deleted"), "deleted state in the status");
    }

    [Fact]
    public async Task Open_BinaryFile_NoticeInStatus()
    {
        using var f = new TempLog([(byte)'a', 0, (byte)'b', (byte)'\n']);
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        Assert.Equal("Binary file", model.Notice);
        Assert.Contains("Binary file", model.StatusText);
        await ShowsAsync(model, ["a␀b"]);   // control characters are made visible
    }

    [Fact]
    public async Task GoToLine_BeyondTheIndex_WaitsAndShowsProgress()
    {
        using var f = new TempLog(Numbered(1000));
        using var doc = OpenUnindexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        var go = model.GoToLineAsync(500, Ct);
        Assert.False(go.IsCompleted);
        Assert.Contains("Waiting for indexing… 0%", model.StatusText);

        doc.StartIndexing();
        await go.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(499, model.TopLine);
        Assert.DoesNotContain("Waiting for indexing", model.StatusText);
        await ShowsAsync(model, Lines(500, Height));
    }

    [Fact]
    public async Task GoToLine_Cancelled_StopsWaiting()
    {
        using var f = new TempLog(Numbered(1000));
        using var doc = OpenUnindexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        using var cts = new CancellationTokenSource();

        var go = model.GoToLineAsync(500, cts.Token);
        Assert.False(go.IsCompleted);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => go);
        Assert.DoesNotContain("Waiting for indexing", model.StatusText);

        doc.StartIndexing();
        await doc.WaitForIndexAsync(Ct);
        Assert.Equal(0, model.TopLine);
    }

    [Fact]
    public async Task GoToLine_SupersededByAnotherCommand_DoesNotMoveLater()
    {
        using var f = new TempLog(Numbered(1000));
        using var doc = OpenUnindexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        var go = model.GoToLineAsync(500, Ct);
        model.GoToEnd();
        doc.StartIndexing();
        await go.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await doc.WaitForIndexAsync(Ct);

        await Poll.UntilAsync(() => !model.IsEndMode, "row mode once indexed");
        Assert.Equal(990, model.TopLine);
    }

    /// <summary>RF 5: tiny terminals never throw.</summary>
    [Fact]
    public async Task Resize_Tiny_DoesNotThrow()
    {
        using var f = new TempLog(Numbered(100));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.Resize(1, 10);
        Exercise(model);
        await ShowsAsync(model, ["line 100"]);
        Assert.Single(model.VisibleRows());

        model.Resize(0, 0);
        Exercise(model);
        Assert.Empty(model.VisibleRows());
        Assert.NotEmpty(model.StatusText);

        model.Resize(Height, Width);
        model.GoToStart();
        await ShowsAsync(model, Lines(1, Height));

        static void Exercise(ViewerModel m)
        {
            m.ScrollLines(1);
            m.ScrollPages(1);
            m.ScrollPages(-0.5);
            m.ScrollColumns(-5);
            m.GoToStart();
            m.GoToEnd();
            _ = m.VisibleRows();
            _ = m.StatusText;
        }
    }

    [Fact]
    public async Task EmptyFile_NoRowsNoException()
    {
        using var f = new TempLog("");
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);

        model.ScrollPages(1);
        model.GoToEnd();
        await model.GoToLineAsync(10, Ct);

        Assert.Empty(model.VisibleRows());
        Assert.NotEmpty(model.StatusText);
    }

    [Fact]
    public async Task Status_DetachedReadMode()
    {
        using var f = new TempLog(Numbered(3));
        using var doc = await OpenIndexed(f.Path, Manual with { LockMode = Core.IO.LockMode.Detached });
        using var model = new ViewerModel(doc, Height, Width);

        Assert.Contains("[Detached]", model.StatusText);
    }

    [Fact]
    public async Task ShowLineNumbers_TogglesAndRaisesChanged()
    {
        using var f = new TempLog(Numbered(3));
        using var doc = await OpenIndexed(f.Path);
        using var model = new ViewerModel(doc, Height, Width);
        int changes = 0;
        model.Changed += (_, _) => Interlocked.Increment(ref changes);

        model.ShowLineNumbers = true;

        Assert.True(model.ShowLineNumbers);
        Assert.True(Volatile.Read(ref changes) > 0);
    }
}
