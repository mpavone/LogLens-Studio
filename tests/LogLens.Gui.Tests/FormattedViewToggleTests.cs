using LogLens.Core.Settings;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Formatting;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>The formatted view toggle (Task 9): switching, position mapping, copies, status, errors and saving.</summary>
public sealed class FormattedViewToggleTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-fvt-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A 200 MB JSON array, one object per line, shared by the tests that stop a running formatter.</summary>
    private static readonly Lazy<string> Big = new(() =>
    {
        string path = Path.Combine(TestCacheDirectory.Path, "..", "loglens-fvt-big-" + Environment.ProcessId + ".json");
        path = Path.GetFullPath(path);
        var chunk = new StringBuilder();
        for (int i = 0; i < 1000; i++) chunk.Append("{\"id\":").Append(i).Append(",\"name\":\"item ").Append(i).Append("\",\"ok\":true},\n");
        byte[] bytes = Encoding.UTF8.GetBytes(chunk.ToString());
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.Write("[\n"u8);
            while (stream.Length < 200L * 1024 * 1024) stream.Write(bytes);
            stream.Write("{}]\n"u8);
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => File.Delete(path);
        return path;
    });

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<(MainWindowViewModel Main, DocumentViewModel Source)> OpenAsync(string path, AppSettings? settings = null,
        FakePrompt? prompt = null, FakeDialogs? dialogs = null)
    {
        var main = new MainWindowViewModel { Settings = settings ?? new AppSettings(), Prompt = prompt, Dialogs = dialogs };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, tab);
    }

    private static async Task<DocumentViewModel> ToggleOnAsync(MainWindowViewModel main)
    {
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var formatted = main.SelectedTab!;
        Assert.NotNull(formatted.Session);
        return formatted;
    }

    /// <summary>Waits until formatting ended and the copy document shows all of the copy.</summary>
    private static async Task WaitForCopyAsync(DocumentViewModel formatted)
    {
        await formatted.Session!.Completion;
        string path = formatted.Document.Path;
        await Poll.UntilAsync(() => formatted.Document.ByteLength == new FileInfo(path).Length && formatted.Document.IsIndexComplete,
            "the copy document");
        await formatted.Document.WaitForIndexAsync(Ct);
        Dispatcher.UIThread.RunJobs();   // the session's last change is posted to the UI thread
    }

    private static string[] Lines(DocumentViewModel tab) =>
        Enumerable.Range(0, (int)tab.Document.LineCount).Select(i => tab.Document.GetLine(i).Text).ToArray();

    /// <summary>The copy and its .depth and .offsets files are gone.</summary>
    private static void AssertDeleted(string copy)
    {
        foreach (string file in new[] { copy, copy + ".depth", copy + ".offsets" }) Assert.False(File.Exists(file), file);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Toggle_On_ShowsFormatted_TitleSuffix() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);

        Assert.Equal("x.json · formatted", formatted.Title);
        Assert.Equal(source.Path, formatted.Path);
        Assert.Same(source, formatted.FormattedFrom);
        Assert.True(formatted.IsFormatted);
        Assert.False(source.IsFormatted);
        Assert.Equal([formatted], main.Tabs);
        await WaitForCopyAsync(formatted);
        Assert.Equal(["{", "  \"a\": 1", "}"], Lines(formatted));
        Assert.Equal("JSON", formatted.Status.FormatLabel);
        Assert.Null(formatted.Status.Formatting);
        Assert.False(source.IsDisposed);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_KeepsPosition() => HeadlessApp.RunAsync(async () =>
    {
        // Line 0 "[", line k + 1 = record k; formatted: line 0 "[", record k = lines 1 + 4k .. 4 + 4k.
        var text = new StringBuilder("[\n");
        for (int k = 0; k < 10_000; k++) text.Append("{\"id\":").Append(k).Append(",\"name\":\"r").Append(k).Append("\"}").Append(k < 9_999 ? ",\n" : "\n");
        text.Append("]\n");
        var (main, source) = await OpenAsync(NewFile("big.json", text.ToString()));
        source.ReportViewport(5_001, 0);   // record 5,000 on top

        var formatted = await ToggleOnAsync(main);
        await Poll.UntilAsync(() => formatted.TopRow == 1 + 4 * 5_000, "the formatted top at record 5,000");
        Assert.Equal("  {", formatted.Document.GetLine(formatted.TopRow).Text);
        Assert.Equal("    \"id\": 5000,", formatted.Document.GetLine(formatted.TopRow + 1).Text);

        await WaitForCopyAsync(formatted);
        formatted.ReportViewport(1 + 4 * 7_000 + 2, 0);   // the "name" line of record 7,000
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Same(source, main.SelectedTab);
        Assert.Equal(7_001, source.TopRow);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_Utf16Source_KeepsTheTopNearTheTop() => HeadlessApp.RunAsync(async () =>
    {
        // Transcoded: every formatted line of a window maps to the window's start, so the toggle lands at the window's
        // first line, never past the place.
        var text = new StringBuilder("[\n");
        for (int k = 0; k < 3_000; k++) text.Append("{\"id\":").Append(k).Append(",\"name\":\"r").Append(k).Append("\"}").Append(k < 2_999 ? ",\n" : "\n");
        text.Append("]\n");
        string path = Path.Combine(_dir, "u16.json");
        File.WriteAllText(path, text.ToString(), Encoding.Unicode);
        var (main, source) = await OpenAsync(path);
        Assert.Equal(DocumentFormat.Json, source.Format!.Format);

        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        await Poll.UntilAsync(() => formatted.Document.LineCount > 12_000, "the copy lines");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, formatted.TopRow);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Equal(0, source.TopRow);

        source.ReportViewport(1_000, 0);
        formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        Dispatcher.UIThread.RunJobs();
        Assert.True(formatted.TopRow <= 4 * 1_000 - 3, $"formatted top {formatted.TopRow}");   // UTF-8 gives 4 * line - 3
        long top = formatted.TopRow;
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(source.TopRow <= 1_000, $"source top {source.TopRow}");
        formatted = await ToggleOnAsync(main);   // the round trip lands where it was
        await WaitForCopyAsync(formatted);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(top, formatted.TopRow);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_IndentedSource_KeepsTheLine() => HeadlessApp.RunAsync(async () =>
    {
        // Line k + 1 = "  {\"a\":k}," (indented); formatted: line 0 "[", record k = lines 1 + 3k .. 3 + 3k.
        var text = new StringBuilder("[\n");
        for (int k = 0; k < 1_000; k++) text.Append("  {\"a\":").Append(k).Append('}').Append(k < 999 ? ",\n" : "\n");
        text.Append("]\n");
        var (main, source) = await OpenAsync(NewFile("ind.json", text.ToString()));
        source.ReportViewport(1, 0);   // record 0

        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        await Poll.UntilAsync(() => formatted.TopRow == 1, $"the formatted top at record 0 (top {formatted.TopRow})");
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);

        source.ReportViewport(501, 0);   // record 500
        formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        await Poll.UntilAsync(() => formatted.TopRow == 1 + 3 * 500, $"the formatted top at record 500 (top {formatted.TopRow})");
        Assert.Equal("  {", formatted.Document.GetLine(formatted.TopRow).Text);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_Off_RestoresSource() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);

        Assert.Equal([source], main.Tabs);
        Assert.Same(source, main.SelectedTab);
        Assert.True(formatted.IsDisposed);
        Assert.False(source.IsDisposed);
        Assert.Equal("x.json", source.Title);
        Assert.Equal("{\"a\":1}", source.Document.GetLine(0).Text);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_OffOn_ReusesCopy() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var first = await ToggleOnAsync(main);
        await WaitForCopyAsync(first);
        string copy = first.Session!.Copy.Path;
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(File.Exists(copy));

        var second = await ToggleOnAsync(main);
        Assert.True(second.Session!.IsComplete);
        Assert.Equal(copy, second.Session.Copy.Path);
        await main.CloseTabCommand.ExecuteAsync(null);
        AssertDeleted(copy);
    });

    [Fact]
    public void CloseTab_AfterToggleOff_DeletesTheKeptCopy() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        string copy = formatted.Session!.Copy.Path;
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(File.Exists(copy));   // kept while the tab is open

        await main.CloseTabCommand.ExecuteAsync(source);
        Assert.Empty(main.Tabs);
        AssertDeleted(copy);
    });

    [Fact]
    public void FeatureTurnedOff_DeletesTheCopies() => HeadlessApp.RunAsync(async () =>
    {
        string other = NewFile("y.json", "[1]\n");
        var (main, _) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);   // shown when the feature goes off
        await WaitForCopyAsync(formatted);
        string shown = formatted.Session!.Copy.Path;
        var second = await main.OpenFileAsync(other, ct: Ct);
        await second!.FormatReady;
        var kept = await ToggleOnAsync(main);   // toggled off before: kept
        await WaitForCopyAsync(kept);
        string keptCopy = kept.Session!.Copy.Path;
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(File.Exists(keptCopy));

        await main.ToggleFormattedViewEnabledCommand.ExecuteAsync(null);
        AssertDeleted(shown);
        AssertDeleted(keptCopy);
        await main.CloseAllAsync();
    });

    [Fact]
    public void CloseTab_DeletesCopy() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        string copy = formatted.Session!.Copy.Path;

        await main.CloseTabCommand.ExecuteAsync(null);
        Assert.Empty(main.Tabs);
        Assert.True(formatted.IsDisposed);
        Assert.True(source.IsDisposed);
        AssertDeleted(copy);
        Assert.False(File.Exists(copy + ".offsets"));
    });

    [Fact]
    public void JsonWithComments_Label() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("c.json", "{\n  // a note\n  \"a\": 1\n}\n"));
        Assert.Equal(DocumentFormat.Json, source.Format!.Format);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        await Poll.UntilAsync(() => formatted.Status.FormatLabel == "JSON (with comments)", "the comments label");
        Assert.Equal("JSON", source.Status.FormatLabel);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Toggle_DuringFormatting_Cancels() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(Big.Value);
        var formatted = await ToggleOnAsync(main);
        string copy = formatted.Session!.Copy.Path;
        var started = Stopwatch.StartNew();
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);

        Assert.True(started.ElapsedMilliseconds < 5_000, $"{started.ElapsedMilliseconds} ms");
        Assert.Equal([source], main.Tabs);
        Assert.False(source.IsDisposed);
        Assert.True(formatted.IsDisposed);
        AssertDeleted(copy);
        await main.CloseAllAsync();
    });

    [Fact]
    public void CloseTab_WhileFormatting_DeletesCopy() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(Big.Value);
        var formatted = await ToggleOnAsync(main);
        string copy = formatted.Session!.Copy.Path;
        Assert.False(formatted.Session.IsComplete);

        await main.CloseTabCommand.ExecuteAsync(null);
        Assert.Empty(main.Tabs);
        Assert.True(source.IsDisposed);
        Assert.True(formatted.IsDisposed);
        AssertDeleted(copy);
    });

    [Fact]
    public void SourceReload_Json_Reformats_AndDeletesTheOldCopy() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("r.json", "{\"a\":1}\n");
        var (main, source) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        string copy = formatted.Session!.Copy.Path;

        File.WriteAllText(path, "[2]\n");   // shorter: a reload
        await Poll.UntilAsync(() => !ReferenceEquals(main.SelectedTab, formatted), "the automatic reformat");
        var rebuilt = main.SelectedTab!;
        Assert.Same(source, rebuilt.FormattedFrom);
        Assert.Equal([rebuilt], main.Tabs);
        await Poll.UntilAsync(() => formatted.IsDisposed && !File.Exists(copy), "the old copy deleted");
        AssertDeleted(copy);
        await WaitForCopyAsync(rebuilt);
        Assert.Equal(["[", "  2", "]"], Lines(rebuilt));
        Assert.Null(rebuilt.Status.Formatting);
        await main.CloseAllAsync();
    });

    [Fact]
    public void SourceAppended_Json_MarkedStale_F5Rebuilds() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("r.json", "{\"a\":1}\n");
        var (main, source) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        Assert.False(main.ReformatCommand.CanExecute(null));
        string copy = formatted.Session!.Copy.Path;

        File.AppendAllText(path, "\n\n");   // grown: stale, not formatted again by itself
        await Poll.UntilAsync(() => formatted.Status.Formatting == "Source changed — reformat (F5)", "the stale notice");
        Assert.Same(formatted, main.SelectedTab);
        Assert.True(main.ReformatCommand.CanExecute(null));
        await main.ReformatCommand.ExecuteAsync(null);

        var rebuilt = main.SelectedTab!;
        Assert.NotSame(formatted, rebuilt);
        Assert.Same(source, rebuilt.FormattedFrom);
        Assert.True(formatted.IsDisposed);
        AssertDeleted(copy);
        await WaitForCopyAsync(rebuilt);
        Assert.Equal(["{", "  \"a\": 1", "}"], Lines(rebuilt));
        Assert.Null(rebuilt.Status.Formatting);
        await main.CloseAllAsync();
    });

    [Fact]
    public void ToggleOff_BeforeTheLineIsReached_KeepsTheSourceLine() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(Big.Value);
        long line = source.Document.LineCount - 10;
        source.ReportViewport(line, 0);
        var formatted = await ToggleOnAsync(main);
        Assert.Equal(0, formatted.TopRow);   // the formatter has not reached it

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Same(source, main.SelectedTab);
        Assert.Equal(line, source.TopRow);
        await main.CloseAllAsync();
    });

    [Fact]
    public void JsonLines_ToggleOff_MapsThroughTheRecords() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("m.jsonl", string.Concat(Enumerable.Range(0, 100).Select(i => $"{{\"index\":{i}}}\n")));
        var (main, source) = await OpenAsync(path);
        source.ReportViewport(40, 0);
        var formatted = await ToggleOnAsync(main);
        await Poll.UntilAsync(() => formatted.TopRow == 4 * 40, "the formatted top at record 40");
        formatted.ReportViewport(4 * 30 + 1, 0);   // inside record 30

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Equal(30, source.TopRow);
        await main.CloseAllAsync();
    });

    [Fact]
    public void SearchFilterBookmarks_KeptPerView() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("k.json", "{\"a\":1,\"b\":{\"a\":2}}\n"));
        source.Search.Pattern = "b";
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        Assert.Equal("", formatted.Search.Pattern);
        formatted.Search.Pattern = "\"a\"";
        await formatted.RunFindAllCommand.ExecuteAsync(null);
        formatted.FilterEnabled = true;
        formatted.ReportSelection(new TextView.TextPosition(1, 0), new TextView.TextPosition(1, 0));   // row 1 = line 3
        formatted.ToggleBookmark();
        Assert.Equal([3L], formatted.Bookmarks);

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Equal("b", source.Search.Pattern);
        Assert.Empty(source.Bookmarks);

        var again = await ToggleOnAsync(main);   // the copy is reused: same lines, the bookmarks come back
        await again.ViewStateRestored;
        Assert.Equal("\"a\"", again.Search.Pattern);
        Assert.True(again.FilterEnabled);
        Assert.Equal(2, again.Rows.RowCount);
        Assert.Equal([3L], again.Bookmarks);
        await main.CloseAllAsync();
    });

    [Fact]
    public void SaveFormattedAs_RefusesTheSourceAndTheCopy() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("s.json", "{\"a\":1}\n");
        var prompt = new FakePrompt();
        var dialogs = new FakeDialogs { ExportTarget = path };
        var (main, _) = await OpenAsync(path, prompt: prompt, dialogs: dialogs);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        string copy = formatted.Session!.Copy.Path;
        string copyText = ReadShared(copy);

        await main.SaveFormattedAsCommand.ExecuteAsync(null);
        dialogs.ExportTarget = copy;
        await main.SaveFormattedAsCommand.ExecuteAsync(null);

        Assert.Equal("{\"a\":1}\n", File.ReadAllText(path));
        Assert.Equal(copyText, ReadShared(copy));
        Assert.Equal(2, prompt.Messages.Count(m => m.Message == ExportService.SameFileMessage));
        await main.CloseAllAsync();
    });

    [Fact]
    public void CloseTab_DuringJsonLinesRebuild_DeletesEveryCopy() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("c.jsonl", string.Concat(Enumerable.Range(0, 100).Select(i => $"{{\"index\":{i}}}\n")));
        var (main, source) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        var session = formatted.Session!;
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        string oldCopy = formatted.Document.Path;

        File.WriteAllText(path, "{\"j\":1}\n");   // shorter: a reset, the session swaps copies
        await Poll.UntilAsync(() => !ReferenceEquals(session.Copy, formatted.Document), "the swap");
        string newCopy = session.Copy.Path;
        await main.CloseTabCommand.ExecuteAsync(main.Tabs[0]);   // the rebuild may still be queued
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(main.Tabs);
        Assert.True(source.IsDisposed);
        await Poll.UntilAsync(() => !File.Exists(oldCopy) && !File.Exists(newCopy), "the copies deleted");
        AssertDeleted(oldCopy);
        AssertDeleted(newCopy);
    });

    [Fact]
    public void InsufficientSpace_ShowsMessage() => HeadlessApp.RunAsync(async () =>
    {
        var prompt = new FakePrompt();
        var settings = new AppSettings { FormattedView = new FormattedViewSettings { MaxTempGiB = 1e-9 } };   // about 1 byte
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"), settings, prompt);

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var (title, message) = Assert.Single(prompt.Messages);
        Assert.Equal("Formatted view", title);
        Assert.StartsWith("Formatted view needs about", message);
        Assert.Equal([source], main.Tabs);
        Assert.Same(source, main.SelectedTab);
        Assert.False(source.IsFormatted);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Search_FindAll_Filter_Work_OnFormatted() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("s.json", "{\"a\":1,\"b\":{\"a\":2}}\n"));
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        Assert.Equal(["{", "  \"a\": 1,", "  \"b\": {", "    \"a\": 2", "  }", "}"], Lines(formatted));

        formatted.Search.Pattern = "\"a\"";
        await formatted.Search.FindNextAsync();
        Assert.Equal(1, formatted.SelectionCaret.Row);

        await formatted.RunFindAllCommand.ExecuteAsync(null);
        Assert.Equal(2, formatted.FindAll.MatchingLines);
        formatted.FilterEnabled = true;
        Assert.Equal(2, formatted.Rows.RowCount);
        Assert.Equal(1, formatted.Rows.DocumentLine(0));
        Assert.Equal(3, formatted.Rows.DocumentLine(1));
        await main.CloseAllAsync();
    });

    [Fact]
    public void NextFormatError_JumpsToErrorLine() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("e.json", "{\"a\":[1,2,3],\"b\":}\n"));
        main.ViewAsCommand.Execute(DocumentFormat.Json);   // invalid JSON is not detected as JSON
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        await Poll.UntilAsync(() => formatted.Status.Formatting == "Formatted with errors (1)", "the error count");
        int errorLine = Array.FindIndex(Lines(formatted), l => l.StartsWith("⚠ ", StringComparison.Ordinal));
        Assert.True(errorLine > 0);
        Assert.True(main.NextFormatErrorCommand.CanExecute(null));

        await main.NextFormatErrorCommand.ExecuteAsync(null);
        Assert.Equal(errorLine, formatted.SelectionCaret.Row);
        await main.NextFormatErrorCommand.ExecuteAsync(null);   // wraps around to the only error
        Assert.Equal(errorLine, formatted.SelectionCaret.Row);
        await main.CloseAllAsync();
    });

    [Fact]
    public void ManyErrors_StatusShowsTheExactCount() => HeadlessApp.RunAsync(async () =>
    {
        // JSON Lines writes one error per bad line: the session keeps the first 1,000, the status shows the count.
        string path = NewFile("e.jsonl", string.Concat(Enumerable.Range(0, 3000).Select(i => i % 2 == 0 ? $"{{\"i\":{i}}}\n" : "{bad\n")));
        var (main, _) = await OpenAsync(path);
        main.ViewAsCommand.Execute(DocumentFormat.JsonLines);   // so many bad lines are not detected as JSON Lines
        var formatted = await ToggleOnAsync(main);
        await Poll.UntilAsync(() => formatted.Session!.IsComplete, "the first pass");
        Dispatcher.UIThread.RunJobs();
        await Poll.UntilAsync(() => formatted.Status.Formatting == "Formatted with errors (1,500)", "the error count");
        Assert.Equal(1_000, formatted.Session!.Errors.Count);
        await main.CloseAllAsync();
    });

    [Fact]
    public void SaveFormattedAs_WritesCopy() => HeadlessApp.RunAsync(async () =>
    {
        string target = Path.Combine(_dir, "saved.json");
        var dialogs = new FakeDialogs { ExportTarget = target };
        var (main, _) = await OpenAsync(NewFile("s.json", "{\"a\":[1,2]}\n"), dialogs: dialogs);
        Assert.False(main.SaveFormattedAsCommand.CanExecute(null));
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        Assert.True(main.SaveFormattedAsCommand.CanExecute(null));

        await main.SaveFormattedAsCommand.ExecuteAsync(null);
        Assert.Equal(("s.formatted.json", _dir), dialogs.ExportQuestions.Single());
        Assert.Equal(ReadShared(formatted.Session!.Copy.Path), File.ReadAllText(target));
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ]\n}\n", File.ReadAllText(target));
        await main.CloseAllAsync();
    });

    [Fact]
    public void SaveFormattedAs_OntoALinkToTheSource_LeavesTheSourceIntact() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("s.json", "{\"a\":1}\n");
        string link = Path.Combine(_dir, "link.json");
        File.CreateSymbolicLink(link, path);
        var dialogs = new FakeDialogs { ExportTarget = link };
        var (main, _) = await OpenAsync(path, dialogs: dialogs);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);

        await main.SaveFormattedAsCommand.ExecuteAsync(null);
        Assert.Equal("{\"a\":1}\n", File.ReadAllText(path));
        Assert.Equal("{\n  \"a\": 1\n}\n", File.ReadAllText(link));   // the link was replaced by the saved file
        Assert.Null(new FileInfo(link).LinkTarget);
        await main.CloseAllAsync();
    });

    [Fact]
    public void SaveFormattedAs_Failing_LeavesTheExistingTargetIntact() => HeadlessApp.RunAsync(async () =>
    {
        string target = NewFile("existing.json", "keep me");
        var prompt = new FakePrompt();
        var dialogs = new FakeDialogs { ExportTarget = target };
        var (main, _) = await OpenAsync(NewFile("s.json", "{\"a\":[1,2]}\n"), prompt: prompt, dialogs: dialogs);
        main.WrapSaveStream = s => new FullDiskStream(s, 4);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);

        await main.SaveFormattedAsCommand.ExecuteAsync(null);
        Assert.Equal("keep me", File.ReadAllText(target));
        Assert.Contains(prompt.Messages, m => m.Message == $"Cannot save {target}: {FullDiskStream.Message}");
        Assert.Equal(["existing.json", "s.json"], Directory.GetFiles(_dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        await main.CloseAllAsync();
    });

    [Fact]
    public void FeatureTurnedOff_SwitchesBack() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);

        await main.ToggleFormattedViewEnabledCommand.ExecuteAsync(null);
        Assert.Equal([source], main.Tabs);
        Assert.Same(source, main.SelectedTab);
        Assert.True(formatted.IsDisposed);
        Assert.Null(source.Format);
        Assert.False(main.HasFormattedViews);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Shutdown_DeletesCopies() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        string copy = formatted.Session!.Copy.Path;

        await main.CloseFormattedViewsAsync();
        AssertDeleted(copy);
        Assert.Same(formatted.FormattedFrom, Assert.Single(main.Tabs));
        await main.CloseAllAsync();
    });

    [Fact]
    public void JsonLines_SourceReset_RebuildsAtTheRecord() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("l.jsonl", string.Concat(Enumerable.Range(0, 100).Select(i => $"{{\"index\":{i}}}\n")));
        var (main, source) = await OpenAsync(path);
        Assert.Equal(DocumentFormat.JsonLines, source.Format!.Format);
        var formatted = await ToggleOnAsync(main);
        await Poll.UntilAsync(() => formatted.Session!.IsComplete && formatted.CopyRecords!.Count == 100, "the first pass");
        await Poll.UntilAsync(() => formatted.Document.LineCount >= 300, "the copy lines");
        formatted.ReportViewport(formatted.CopyRecords!.FirstLineOfSourceLine(50) + 1, 0);   // inside record 50

        File.WriteAllText(path, string.Concat(Enumerable.Range(0, 60).Select(i => $"{{\"j\":{i}}}\n")));   // shorter: a reset
        await Poll.UntilAsync(() => !ReferenceEquals(main.SelectedTab, formatted), "the rebuilt tab");
        var rebuilt = main.SelectedTab!;
        Assert.Equal([rebuilt], main.Tabs);
        Assert.Same(source, rebuilt.FormattedFrom);
        Assert.Same(formatted.Session, rebuilt.Session);
        Assert.True(formatted.IsDisposed);
        await Poll.UntilAsync(() => rebuilt.TopRow == 200, "the top at record 50");   // 4 lines a record: {, member, }, blank
        Assert.Equal("{", rebuilt.Document.GetLine(200).Text);
        Assert.Equal("  \"j\": 50", rebuilt.Document.GetLine(201).Text);
        await main.CloseAllAsync();
    });

    [Fact]
    public void JsonLines_Follow_SourceRotated_FormatsTheNewFile_StillFollowing() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("r.jsonl", string.Concat(Enumerable.Range(0, 30).Select(i => $"{{\"old\":{i}}}\n")));
        string rotated = path + ".1";
        var (main, source) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        await Poll.UntilAsync(() => formatted.Session!.IsComplete && formatted.CopyRecords!.Count == 30, "the first pass");
        formatted.Follow = true;
        Assert.True(source.Document.Follow);   // so the rotation is followed, not taken as a deletion

        File.Move(path, rotated);
        File.WriteAllText(path, "{\"new\":1}\n");   // logrotate: a new file under the name
        await source.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => !ReferenceEquals(main.SelectedTab, formatted), "the rebuilt tab");
        var rebuilt = main.SelectedTab!;
        await Poll.UntilAsync(() => rebuilt.CopyRecords is { Count: 1 } && rebuilt.Document.LineCount >= 3, "the new file's record");
        Assert.Equal("  \"new\": 1", rebuilt.Document.GetLine(1).Text);
        Assert.True(rebuilt.Follow);

        // Still live on the new file.
        File.AppendAllText(path, "{\"new\":2}\n");
        await source.Document.CheckForChangesAsync();
        await Poll.UntilAsync(() => rebuilt.CopyRecords is { Count: 2 }, "the appended record");

        rebuilt.Follow = false;   // the source goes back to its own choice
        Assert.False(source.Document.Follow);
        await main.CloseAllAsync();
        File.Delete(rotated);
    });

    [Fact]
    public void JsonLines_ToggleOff_WhileFollowing_SourceKeepsItsOwnFollow() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("f.jsonl", string.Concat(Enumerable.Range(0, 10).Select(i => $"{{\"i\":{i}}}\n")));
        var (main, source) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        formatted.Follow = true;
        Assert.True(source.Document.Follow);

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.Same(source, main.SelectedTab);
        Assert.False(source.Follow);
        await main.CloseAllAsync();
    });

    // Carried over from Task 8.

    [Fact]
    public void TabClosedDuringDetection_NoWarning() => HeadlessApp.RunAsync(async () =>
    {
        using var listener = new WarningListener();
        Trace.Listeners.Add(listener);
        try
        {
            string path = NewFile("d.json", "{\"a\":1}\n");
            var main = new MainWindowViewModel();
            var tab = await main.OpenFileAsync(path, ct: Ct);
            var detecting = tab!.FormatReady;
            await main.CloseTabCommand.ExecuteAsync(tab);
            await detecting;
            Assert.True(tab.IsDisposed);
            Assert.DoesNotContain(listener.Messages, m => m.Contains(path, StringComparison.Ordinal));
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    });

    [Fact]
    public void ViewAs_DuringDetection_OverrideWins() => HeadlessApp.RunAsync(async () =>
    {
        var main = new MainWindowViewModel();
        var tab = await main.OpenFileAsync(NewFile("v.json", "{\"a\":1}\n"), ct: Ct);
        var detecting = tab!.FormatReady;
        main.ViewAsCommand.Execute(DocumentFormat.Csv);
        await detecting;
        await tab.FormatReady;   // View As CSV detects its dialect
        Assert.Equal(DocumentFormat.Csv, tab.Format!.Format);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Reload_Redetects() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("data", "just some words that are long enough\nmore words\n");
        var (main, tab) = await OpenAsync(path);
        Assert.Equal(DocumentFormat.Text, tab.Format!.Format);
        File.WriteAllText(path, "{\"a\":1}\n");   // shorter: a reload
        await Poll.UntilAsync(() => tab.Format?.Format == DocumentFormat.Json, "the new detection");
        await main.CloseAllAsync();
    });

    [Fact]
    public void StatusLabelClick_TogglesView() => HeadlessApp.RunAsync(async () =>
    {
        var (main, source) = await OpenAsync(NewFile("x.json", "{\"a\":1}\n"));
        var window = new MainWindow { DataContext = main };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var label = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "JSON" && b.IsEffectivelyVisible);
        var center = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), window)!.Value;

        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        await Poll.UntilAsync(() => main.SelectedTab is { IsFormatted: true }, "the formatted view");
        Assert.Same(source, main.SelectedTab!.FormattedFrom);
        window.Close();
        await main.CloseAllAsync();
    });

    private sealed class WarningListener : TraceListener
    {
        public List<string> Messages { get; } = [];

        public override void Write(string? message)
        {
            lock (Messages) Messages.Add(message ?? "");
        }

        public override void WriteLine(string? message) => Write(message);
    }
}
