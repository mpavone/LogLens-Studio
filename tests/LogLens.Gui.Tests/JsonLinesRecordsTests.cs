using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>The JSON Lines formatted view works per record (Task 10): gutter, status, go to line, filter, find all and
/// bookmarks use the records and their source line numbers.</summary>
public sealed class JsonLinesRecordsTests : IDisposable
{
    /// <summary>Formatted: record k (0-based) at lines 4k .. 4k + 2, then a blank separator (none after the last).</summary>
    private const string ThreeRecords = "{\"level\":\"info\"}\n{\"level\":\"error\"}\n{\"level\":\"info\"}\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-jlr-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<(MainWindowViewModel Main, DocumentViewModel Formatted)> OpenFormattedAsync(string content,
        FakeDialogs? dialogs = null, string name = "r.jsonl")
    {
        var main = new MainWindowViewModel { Settings = new(), Dialogs = dialogs };
        var tab = await main.OpenFileAsync(NewFile(name, content), ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, await ToggleOnAsync(main));
    }

    private static async Task<DocumentViewModel> ToggleOnAsync(MainWindowViewModel main)
    {
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var formatted = main.SelectedTab!;
        Assert.NotNull(formatted.Session);
        await WaitForCopyAsync(formatted);
        return formatted;
    }

    /// <summary>Waits until the first pass ended and the copy document shows all of it (a JSON Lines session goes on
    /// following its source: its completion does not end).</summary>
    private static async Task WaitForCopyAsync(DocumentViewModel formatted)
    {
        var session = formatted.Session!;
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        string path = formatted.Document.Path;
        long lines = session.Records is { Count: > 0 } records ? records.RangeOf(records.Count - 1) is var (first, count) ? first + count : 0 : 0;
        await Poll.UntilAsync(() => formatted.Document.ByteLength == new FileInfo(path).Length && formatted.Document.IsIndexComplete
                                    && formatted.Document.LineCount >= lines, "the copy document");
        await formatted.Document.WaitForIndexAsync(Ct);
        Dispatcher.UIThread.RunJobs();   // the session's last change is posted to the UI thread
    }

    private static long[] ShownLines(DocumentViewModel tab) =>
        Enumerable.Range(0, (int)tab.Rows.RowCount).Select(r => tab.Rows.DocumentLine(r)).ToArray();

    private static async Task FindAllAsync(DocumentViewModel tab, string pattern)
    {
        tab.Search.Pattern = pattern;
        await tab.RunFindAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void Gutter_ShowsSourceLineNumbers() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(ThreeRecords);
        Assert.Same(formatted.Session!.Records, formatted.LineLabels);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().First(v => v.IsEffectivelyVisible);
        Assert.Same(formatted.LineLabels, view.LineLabels);

        string? Gutter(long row) => view.ShapedLines.TryGet(view.Rows!.Version, row, out var line) ? line.GutterText : "<none>";
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Gutter(0) == "<none>" || Gutter(4) == "<none>")
        {
            Assert.True(DateTime.UtcNow < deadline, "rows shaped");
            HeadlessApp.Capture(window);
            await Task.Delay(5, Ct);
        }

        Assert.Equal("1", Gutter(0));
        Assert.Equal("", Gutter(1));
        Assert.Equal("", Gutter(3));
        Assert.Equal("2", Gutter(4));
        Assert.Equal("3", Gutter(8));
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Status_ShowsRecordOfTheTopLine() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(ThreeRecords);
        formatted.ReportViewport(0, 0);
        Assert.Equal("record 1 / 3", formatted.Status.Record);

        formatted.ReportViewport(5, 0);   // inside record 2
        Assert.Equal("record 2 / 3", formatted.Status.Record);
        await main.CloseAllAsync();
    });

    [Fact]
    public void PlainJson_HasNoLabels_NorRecordStatus() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync("{\"a\":1,\"b\":2}\n", name: "p.json");
        Assert.Null(formatted.LineLabels);
        formatted.ReportViewport(1, 0);
        Assert.Null(formatted.Status.Record);
        Assert.Null(formatted.FormattedFrom!.LineLabels);
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToLine_UsesSourceLines() => HeadlessApp.RunAsync(async () =>
    {
        var dialogs = new FakeDialogs { LineAnswer = 3 };
        var (main, formatted) = await OpenFormattedAsync(ThreeRecords, dialogs);

        await main.GoToLineCommand.ExecuteAsync(null);

        Assert.Equal((3L, false), dialogs.LineQuestions.Single());   // source lines
        Assert.Equal(new TextPosition(8, 0), formatted.SelectionCaret);   // the third record's first line
        Assert.Equal(8, formatted.Rows.DocumentLine(formatted.SelectionCaret.Row));
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToLine_BlankSourceLine_IsNotARecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync("{\"a\":1}\n\n{\"a\":2}\n");
        formatted.ReportSelection(new TextPosition(1, 0), new TextPosition(1, 0));

        Assert.False(await formatted.GoToLine(2));
        Assert.Equal("Line 2 is not a record", formatted.Status.Navigation);
        Assert.Equal(new TextPosition(1, 0), formatted.SelectionCaret);   // nothing moved

        Assert.True(await formatted.GoToLine(3));
        Assert.Null(formatted.Status.Navigation);
        Assert.Equal(4, formatted.SelectionCaret.Row);
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToLine_BlankLastSourceLine_AfterFormatting_IsNotARecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync("{\"a\":1}\n{\"a\":2}\n   \n");

        Assert.False(await formatted.GoToLine(3));
        Assert.Equal("Line 3 is not a record", formatted.Status.Navigation);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Gutter_WidthSeededFromTheLastRecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(string.Concat(Enumerable.Range(0, 1_200).Select(i => $"{{\"i\":{i}}}\n")));
        var window = new MainWindow { DataContext = main };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().First(v => v.IsEffectivelyVisible);

        Assert.Equal("1,200", formatted.LineLabels!.LastLabel);
        Assert.Equal(5, view.GutterChars);   // before any row with that label was drawn
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Filter_ShowsWholeRecords() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(ThreeRecords);
        await FindAllAsync(formatted, "error");

        formatted.FilterEnabled = true;

        Assert.True(formatted.FilterEnabled);
        Assert.Equal([4L, 5, 6, 7], ShownLines(formatted));
        Assert.Equal("  \"level\": \"error\"", formatted.Document.GetLine(5).Text);

        formatted.FilterEnabled = false;
        Assert.Equal(11, formatted.Rows.RowCount);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindAll_OneItemPerRecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(
            "{\"level\":\"info\"}\n{\"level\":\"error\",\"msg\":\"error x\"}\n{\"level\":\"error\"}\n");
        await FindAllAsync(formatted, "error");

        var items = formatted.FindAll.Items;
        Assert.Equal(2, items.Count);
        Assert.Equal("3 matching lines in 2 records", formatted.FindAll.Summary);
        Assert.Equal("2", items[0].Label);
        Assert.Equal(5, items[0].DocumentLine);   // the first matching line of the record
        Assert.Equal("3", items[1].Label);
        Assert.Equal(10, items[1].DocumentLine);
        _ = items[0].Preview;
        await Poll.UntilAsync(() => items[0].Preview is not null, "the preview");
        Assert.Equal("  \"level\": \"error\",", items[0].Preview);

        await formatted.FindAll.ActivateAsync(items[0]);
        Assert.Equal(5, formatted.SelectionCaret.Row);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindAll_PlainView_KeepsLineItems() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel { Settings = new() };
        var tab = await main.OpenFileAsync(NewFile("t.log", "error one\nok\nerror two\n"), ct: Ct);
        await tab!.Document.WaitForIndexAsync(Ct);
        await FindAllAsync(tab, "error");

        Assert.Equal(["1", "3"], tab.FindAll.Items.Select(i => i.Label));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Bookmark_SurvivesToggle() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(ThreeRecords);
        formatted.ReportSelection(new TextPosition(5, 0), new TextPosition(5, 0));   // inside record 2
        formatted.ToggleBookmark();
        Assert.Equal([4L], formatted.Bookmarks);

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Empty(main.SelectedTab!.Bookmarks);   // per view
        var again = await ToggleOnAsync(main);

        Assert.Equal([4L], again.Bookmarks);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Bookmarks_NextAndPrevious_MoveBetweenRecords() => HeadlessApp.RunAsync(async () =>
    {
        var (main, formatted) = await OpenFormattedAsync(ThreeRecords);
        formatted.ReportSelection(new TextPosition(1, 0), new TextPosition(1, 0));
        formatted.ToggleBookmark();
        formatted.ReportSelection(new TextPosition(9, 0), new TextPosition(9, 0));
        formatted.ToggleBookmark();
        Assert.Equal([0L, 8], formatted.Bookmarks);

        formatted.ReportSelection(new TextPosition(10, 0), new TextPosition(10, 0));   // inside record 3
        formatted.PreviousBookmark();
        Assert.Equal(0, formatted.SelectionCaret.Row);
        formatted.NextBookmark();
        Assert.Equal(8, formatted.SelectionCaret.Row);

        formatted.ReportSelection(new TextPosition(2, 0), new TextPosition(2, 0));   // record 1 again: off
        formatted.ToggleBookmark();
        Assert.Equal([8L], formatted.Bookmarks);
        await main.CloseAllAsync();
    });

    /// <summary>Formatting a million records: one at a time with the timing tests (<see cref="SerialCollection"/>), so
    /// this work does not starve a timing budget. The tests share one source file.</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Heavy
    {
        private const int Records = 1_000_000;

        /// <summary>A million records <c>{"i":n}</c>, deleted when the run ends.</summary>
        private static readonly Lazy<string> Big = new(() =>
        {
            string path = Path.GetFullPath(Path.Combine(TestCacheDirectory.Path, "..", "loglens-jlr-big-" + Environment.ProcessId + ".jsonl"));
            File.WriteAllText(path, string.Concat(Enumerable.Range(0, Records).Select(i => $"{{\"i\":{i}}}\n")));
            AppDomain.CurrentDomain.ProcessExit += (_, _) => File.Delete(path);
            return path;
        });

        /// <summary>The big file's formatted tab, right after the toggle (its last record not formatted yet).</summary>
        private static async Task<(MainWindowViewModel Main, DocumentViewModel Formatted)> ToggleOnBigAsync()
        {
            string path = await Task.Run(() => Big.Value, Ct);
            var main = new MainWindowViewModel { Settings = new() };
            var tab = await main.OpenFileAsync(path, ct: Ct);
            await tab!.FormatReady;
            await tab.Document.WaitForIndexAsync(Ct);
            await main.ToggleFormattedViewCommand.ExecuteAsync(null);
            var formatted = main.SelectedTab!;
            Assert.True(formatted.Session!.Records!.FirstLineOfSourceLine(Records - 1) < 0, "the last record is formatted already");
            return (main, formatted);
        }

        [Fact]
        public void GoToLine_WaitsForTheFormatter() => HeadlessApp.RunAsync(async () =>
        {
            var (main, formatted) = await ToggleOnBigAsync();
            var records = formatted.Session!.Records!;

            var go = formatted.GoToLine(Records);   // the last record: not formatted yet

            Assert.False(go.IsCompleted);
            Assert.Equal(DocumentViewModel.WaitingForFormattingNotice, formatted.Status.Navigation);
            Assert.True(await go);
            Assert.Null(formatted.Status.Navigation);
            long first = records.FirstLineOfSourceLine(Records - 1);
            Assert.Equal(4L * (Records - 1), first);   // {, member, }, blank per record
            Assert.Equal(first, formatted.Rows.DocumentLine(formatted.SelectionCaret.Row));
            Assert.Equal("{", formatted.Document.GetLine(first).Text);
            await main.CloseAllAsync();
        });

        [Fact]
        public void GoToLine_WaitCancelledByScrolling() => HeadlessApp.RunAsync(async () =>
        {
            var (main, formatted) = await ToggleOnBigAsync();

            var go = formatted.GoToLine(Records);
            formatted.OnUserScrolled();

            Assert.False(await go);
            Assert.Null(formatted.Status.Navigation);
            await main.CloseAllAsync();
        });
    }
}
