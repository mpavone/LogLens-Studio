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

    /// <summary>A 200 MB JSON array on one line, shared by the tests that stop a running formatter.</summary>
    private static readonly Lazy<string> Big = new(() =>
    {
        string path = Path.Combine(TestCacheDirectory.Path, "..", "loglens-fvt-big-" + Environment.ProcessId + ".json");
        path = Path.GetFullPath(path);
        var chunk = new StringBuilder();
        for (int i = 0; i < 1000; i++) chunk.Append("{\"id\":").Append(i).Append(",\"name\":\"item ").Append(i).Append("\",\"ok\":true},");
        byte[] bytes = Encoding.UTF8.GetBytes(chunk.ToString());
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.WriteByte((byte)'[');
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
        Assert.False(File.Exists(copy));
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
        Assert.False(File.Exists(copy));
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
        Assert.False(File.Exists(copy));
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
        Assert.False(File.Exists(copy));
    });

    [Fact]
    public void SourceReload_JsonMarkedStale_F5Rebuilds() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("r.json", "{\"a\":1}\n");
        var (main, source) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        await WaitForCopyAsync(formatted);
        Assert.False(main.ReformatCommand.CanExecute(null));

        File.WriteAllText(path, "[2]\n");   // shorter: a reload
        await Poll.UntilAsync(() => formatted.Status.Formatting == "Source changed — reformat (F5)" && source.Document.ByteLength == 4,
            "the stale notice");
        Assert.True(main.ReformatCommand.CanExecute(null));
        await main.ReformatCommand.ExecuteAsync(null);

        var rebuilt = main.SelectedTab!;
        Assert.NotSame(formatted, rebuilt);
        Assert.Same(source, rebuilt.FormattedFrom);
        Assert.True(formatted.IsDisposed);
        await WaitForCopyAsync(rebuilt);
        Assert.Equal(["[", "  2", "]"], Lines(rebuilt));
        Assert.Null(rebuilt.Status.Formatting);
        await main.CloseAllAsync();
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
        Assert.False(File.Exists(copy));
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
