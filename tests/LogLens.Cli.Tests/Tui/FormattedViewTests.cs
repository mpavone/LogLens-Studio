using System.Diagnostics;
using System.Text;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Settings;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;

namespace LogLens.Cli.Tests.Tui;

/// <summary>The formatted view of the terminal viewer (<c>P</c>, <c>-P</c>, <c>E</c>, <c>r</c>): JSON and XML over a
/// formatted copy, YAML in place. Headless; the settings are passed in (never the developer's own config).</summary>
[Collection(nameof(InterruptHandler))]   // Pretty_* run TuiViewer.Run, which sets InterruptHandler.Suspended
public class FormattedViewTests
{
    private static readonly FormattedViewSettings On = new();
    private static readonly FormattedViewSettings Off = new() { Enabled = false };

    private static string TempPath(string extension) =>
        Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + extension);

    private static string TempFile(string text, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>10,000 lines: <c>{"items":[</c>, 9,998 objects one per line (object N on line N, 0-based), <c>]}</c>.</summary>
    private static string JsonLines10k()
    {
        var sb = new StringBuilder("{\"items\":[\n");
        for (int i = 1; i <= 9998; i++)
            sb.Append("{\"id\":").Append(i).Append(",\"a\":{\"b\":{\"c\":{\"d\":").Append(i).Append("}}}}")
              .Append(i < 9998 ? ",\n" : "\n");
        sb.Append("]}\n");
        return sb.ToString();
    }

    /// <summary>A file shown in a <see cref="ViewerWindow"/> on a headless screen; disposes everything in order and
    /// deletes the file and any copy kept for reuse.</summary>
    private sealed class Viewer : IDisposable
    {
        public string Path { get; }
        public LogDocument Doc { get; }
        public ViewerModel Source { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }
        public int StatusRow { get; }

        public Viewer(string path, FormattedViewSettings? settings = null, int width = 80, int height = 10,
            bool monitor = false)
        {
            Path = path;
            StatusRow = height - 1;
            Ui = new TuiHarness(width, height);
            Doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = monitor, PollInterval = TimeSpan.FromMilliseconds(50) });
            Ui.WaitUntil(() => Doc.IsIndexComplete, "the index");
            Source = new ViewerModel(Doc, height - 1, width);
            Window = new ViewerWindow(Source, Ui.App, settings ?? On);
            Ui.Begin(Window);
            Window.LogView.Depth = ColourDepth.Sixteen;
        }

        public string Status => Ui.Row(StatusRow);

        public void WaitForRow(int row, Func<string, bool> test, string what) =>
            Ui.WaitUntil(() => test(Ui.Row(row)), what);

        public void WaitForStatus(string text) =>
            Ui.WaitUntil(() => Status.Contains(text, StringComparison.Ordinal), $"status '{text}'");

        public void GoToLine(long oneBased)
        {
            Ui.Type(":" + oneBased);
            Ui.Key(Key.Enter);
            Ui.WaitUntil(() => Window.Current.TopLine == oneBased - 1, $"line {oneBased} on top");
        }

        public void Dispose()
        {
            Ui.Dispose();   // the window first: it disposes the formatted view
            Source.Dispose();
            Doc.Dispose();
            FormattingSession.DiscardKeptCopy(Path);
            try { File.Delete(Path); } catch (IOException) { }
        }
    }

    [Fact]
    public void Toggle_Json_FormattedAndColoured_KeepsPlace()
    {
        using var v = new Viewer(TempFile(JsonLines10k(), ".json"));
        v.GoToLine(5001);
        v.WaitForRow(0, r => r.StartsWith("{\"id\":5000,", StringComparison.Ordinal), "object 5000 on top");

        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the formatted view");
        v.WaitForRow(1, r => r.StartsWith("        \"id\": 5000,", StringComparison.Ordinal), "object 5000's id below the top");
        Assert.Equal("▾     {", v.Ui.Row(0).TrimEnd());   // after the fold marker column
        Assert.NotSame(v.Source, v.Window.Current);
        Assert.IsType<JsonColorizer>(v.Window.LogView.Colorizer);
        Assert.Equal(new Color(ColorName16.Cyan), v.Ui.At(1, 9).Foreground);   // the key "id"
        Assert.Equal(new Color(ColorName16.Magenta), v.Ui.At(1, 14).Foreground);   // the number
        Assert.Contains(System.IO.Path.GetFileName(v.Path), v.Status);   // the source's name, not the copy's

        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the source view");
        Assert.Same(v.Source, v.Window.Current);
        v.WaitForRow(0, r => r.StartsWith("{\"id\":5000,", StringComparison.Ordinal), "object 5000 on top again");
        Assert.Equal(5000, v.Source.TopLine);
        Assert.Null(v.Window.LogView.Colorizer);   // the plain view stays uncoloured
    }

    [Fact]
    public void Toggle_Xml()
    {
        var sb = new StringBuilder("<r>\n");
        for (int i = 1; i <= 2000; i++) sb.Append("<i id=\"").Append(i).Append("\"><a><b>x</b></a></i>\n");
        sb.Append("</r>\n");
        using var v = new Viewer(TempFile(sb.ToString(), ".xml"));
        v.GoToLine(1001);   // <i id="1000">

        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the formatted view");
        v.WaitForRow(0, r => r.StartsWith("▾   <i id=\"1000\">", StringComparison.Ordinal), "element 1000 on top");
        v.WaitForRow(1, r => r.StartsWith("▾     <a>", StringComparison.Ordinal), "its child below");
        Assert.IsType<XmlColorizer>(v.Window.LogView.Colorizer);

        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the source view");
        v.WaitForRow(0, r => r.StartsWith("<i id=\"1000\">", StringComparison.Ordinal), "element 1000 on top again");
        Assert.Equal(1000, v.Source.TopLine);
    }

    [Fact]
    public void Yaml_InPlace_ColoursAndErrors()
    {
        // Errors on lines 2 and 5 (0-based); see YamlValidationTests.
        using var v = new Viewer(TempFile("a: 1\nb: [1, 2\nc: 3\nd: 4\n---\ne: : :\nf: 6\ng: 7\nh: 8\ni: 9\n", ".yaml"), height: 5);

        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the YAML view");
        Assert.Same(v.Source, v.Window.Current);   // in place: the same model
        Assert.IsType<YamlColorizer>(v.Window.LogView.Colorizer);
        v.WaitForStatus("YAML errors (2)");
        Assert.Equal([2L, 5L], v.Source.ErrorLines!.Order());
        Assert.Equal(new Color(ColorName16.Cyan), v.Ui.At(0, 2).Foreground);   // the key "a", after the fold marker column

        v.Ui.Key(new Key('E'));
        v.Ui.WaitUntil(() => v.Source.TopLine == 2, "the first error line on top");
        v.Ui.Key(new Key('E'));
        v.Ui.WaitUntil(() => v.Source.TopLine == 5, "the second error line on top");
        v.Ui.Key(new Key('E'));
        v.Ui.WaitUntil(() => v.Source.TopLine == 2, "wrapped to the first error line");
        // Line numbers off: an error line is drawn reversed.
        Assert.True(v.Ui.At(0, 2).Style.HasFlag(TextStyle.Reverse));
        Assert.False(v.Ui.At(1, 2).Style.HasFlag(TextStyle.Reverse));
        // Line numbers on: a red '!' in the line-number column.
        v.Ui.Key(new Key('#'));
        v.Ui.WaitUntil(() => v.Ui.Row(0).Contains('!', StringComparison.Ordinal), "the error mark");
        int bang = v.Ui.Row(0).IndexOf('!', StringComparison.Ordinal);
        Assert.Equal(new Color(ColorName16.Red), v.Ui.At(0, bang).Foreground);
        Assert.DoesNotContain("!", v.Ui.Row(1), StringComparison.Ordinal);

        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the plain view");
        Assert.Null(v.Window.LogView.Colorizer);
        Assert.Null(v.Source.ErrorLines);
        Assert.DoesNotContain("YAML", v.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void E_WithoutErrors_ShowsNotice()
    {
        using var v = new Viewer(TempFile("{\"a\": [1, 2, 3]}\n", ".json"));
        v.Ui.Key(new Key('P'));
        v.WaitForRow(0, r => r.TrimEnd() == "▾ {", "the formatted view");

        v.Ui.Key(new Key('E'));

        v.WaitForStatus(ViewerModel.NoFormatErrorsNotice);
    }

    [Fact]
    public void Json_FormatErrors_StatusMarksAndE()
    {
        // Detected from its first 64 KiB (valid); the error comes after.
        string json = "{\"pad\": [" + string.Concat(Enumerable.Repeat("1, ", 30_000)) + "1],\n\"b\": }\n";
        using var v = new Viewer(TempFile(json, ".json"));
        v.Ui.Key(new Key('P'));

        v.WaitForStatus("Format errors (1)");
        v.Ui.WaitUntil(() => v.Window.Current.ErrorLines is { Count: 1 }, "the error line marked");
        long errorLine = v.Window.Current.ErrorLines!.Single();

        v.Ui.Key(new Key('E'));

        // On top, unless it is on the last page.
        long ExpectedTop() => Math.Min(errorLine, v.Window.Current.Document.LineCount - v.StatusRow);
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == ExpectedTop()
            && v.Ui.Row((int)(errorLine - ExpectedTop())).StartsWith("  ⚠ ", StringComparison.Ordinal), "the error line on top");
    }

    [Fact]
    public void E_SwitchedBackWhileSearching_DoesNothingAfterIt()
    {
        string json = "{\"pad\": [" + string.Concat(Enumerable.Repeat("1, ", 30_000)) + "1],\n\"b\": }\n";
        using var v = new Viewer(TempFile(json, ".json"));
        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.Current.ErrorLines is { Count: 1 }, "the error line marked");
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        v.Window.AfterErrorFind = () =>
        {
            found.TrySetResult();
            return release.Task;
        };
        v.Ui.Key(new Key('E'));
        v.Ui.WaitUntil(() => found.Task.IsCompleted, "E's search done");

        v.Ui.Key(new Key('P'));   // back to the source before E goes to the line
        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the source view");
        var screen = v.Ui.Screen();
        release.TrySetResult();   // E continues: on the UI thread, and the view it was for is gone

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 300) v.Ui.Pump();
        Assert.Null(v.Window.LastErrorView);
        Assert.Same(v.Source, v.Window.Current);
        Assert.Null(v.Source.Notice);
        Assert.Equal(0, v.Source.TopLine);
        Assert.Equal(screen, v.Ui.Screen());
    }

    /// <summary>Presses <c>E</c> and waits for the notice naming <paramref name="notice"/>.</summary>
    private static void PressE(Viewer v, string notice)
    {
        v.Ui.Key(new Key('E'));
        v.Ui.WaitUntil(() => v.Window.Current.Notice?.StartsWith(notice, StringComparison.Ordinal) == true, notice);
    }

    [Fact]
    public void E_JsonLines_VisitsEachErrorOnTheLastPage_ThenWraps()
    {
        // Bad lines after the first 64 KiB (detected as JSON Lines): one early, two within the last screen.
        static string Record(int i) => $"{{\"i\": {i}, \"pad\": \"{new string('x', 50)}\"}}\n";
        string text = string.Concat(Enumerable.Range(0, 1200).Select(Record)) + "{bad 1\n"
            + string.Concat(Enumerable.Range(0, 30).Select(Record)) + "{bad 2\n" + Record(1) + "{bad 3\n";
        using var v = new Viewer(TempFile(text, ".jsonl"), height: 14);
        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.Current.ErrorLines is { Count: 3 }, "three error lines");
        long[] errors = [.. v.Window.Current.ErrorLines!.Order()];
        Assert.True(errors[2] - errors[1] < 13 && v.Window.Current.Document.LineCount - errors[1] <= 13,
            $"errors {string.Join(", ", errors)} of {v.Window.Current.Document.LineCount} lines: the last two must share the last page");
        string At(long line) => string.Format(System.Globalization.CultureInfo.InvariantCulture, ViewerModel.FormatErrorAtFormat, line + 1);

        PressE(v, At(errors[0]));
        Assert.Equal(errors[0], v.Window.Current.TopLine);
        PressE(v, At(errors[1]));
        PressE(v, At(errors[2]));   // the top did not move (last page): still the next one
        PressE(v, At(errors[0]));   // wrapped
        Assert.Equal(errors[0], v.Window.Current.TopLine);
    }

    [Fact]
    public void E_Yaml_VisitsEachErrorOnTheLastPage_ThenWraps()
    {
        // Errors on lines 1, 23 and 25 (0-based) of 26; the last screen (4 rows) is lines 22-25.
        string text = "a: 1\nb: : :\n" + string.Concat(Enumerable.Range(0, 20).Select(i => $"k{i}: {i}\n"))
            + "---\ne: : :\n---\nf: : :\n";
        using var v = new Viewer(TempFile(text, ".yaml"), height: 5);
        v.Ui.Key(new Key('P'));
        v.WaitForStatus("YAML errors (3)");

        PressE(v, "YAML error at line 2,");
        Assert.Equal(1, v.Source.TopLine);
        PressE(v, "YAML error at line 24,");
        Assert.Equal(22, v.Source.TopLine);   // the last page
        PressE(v, "YAML error at line 26,");
        PressE(v, "YAML error at line 2,");   // wrapped
        Assert.Equal(1, v.Source.TopLine);
    }

    [Fact]
    public void Pretty_OpensFormatted()
    {
        string path = TempFile("{\"a\":1,\"b\":[true,null]}\n", ".json");
        try
        {
            var (exit, rows) = RunPretty(path, On, until: rows => rows[1].StartsWith("    \"a\": 1,", StringComparison.Ordinal));
            Assert.Equal(0, exit);
            Assert.Equal("▾ {", rows[0].TrimEnd());
        }
        finally
        {
            FormattingSession.DiscardKeptCopy(path);
            File.Delete(path);
        }
    }

    [Fact]
    public void Pretty_Csv_OpensColumns()
    {
        string path = TempFile("id,name,city\n1,ann,rome\n2,bob,oslo\n", ".csv");
        try
        {
            var (exit, rows) = RunPretty(path, On, until: rows => rows[0].Contains("│name", StringComparison.Ordinal)
                && rows[2].StartsWith("2", StringComparison.Ordinal));
            Assert.Equal(0, exit);
            Assert.DoesNotContain("id,name", rows[0], StringComparison.Ordinal);   // columns, not the text
            Assert.Matches(@"^1\s*│ann\s*│rome", rows[1]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Pretty_OnText_OpensPlainWithNotice()
    {
        string path = TempFile("just a log line\nanother one\n", ".log");
        try
        {
            // The notice can be drawn before the first lines arrive: wait for both.
            var (exit, rows) = RunPretty(path, On, until: rows => rows[^1].Contains(ViewerModel.NoFormatNotice, StringComparison.Ordinal)
                && rows[0].StartsWith("just a log line", StringComparison.Ordinal));
            Assert.Equal(0, exit);
            Assert.StartsWith("just a log line", rows[0], StringComparison.Ordinal);

            (exit, rows) = RunPretty(path, Off, until: rows => rows[^1].Contains(ViewerModel.FormattedOffNotice, StringComparison.Ordinal));
            Assert.Equal(0, exit);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>`view -P`: runs <see cref="TuiViewer.Run"/> on a headless screen until <paramref name="until"/> holds for
    /// the drawn rows (or the wait times out), then quits; returns the exit code and the last rows seen.</summary>
    private static (int Exit, string[] Rows) RunPretty(string path, FormattedViewSettings settings, Func<string[], bool> until)
    {
        using var ui = new TuiHarness(60, 6);
        string[] rows = [];
        var clock = Stopwatch.StartNew();
        ui.App.AddTimeout(TimeSpan.FromMilliseconds(10), () =>
        {
            ui.App.LayoutAndDraw(true);
            rows = Enumerable.Range(0, ui.Height).Select(ui.Row).ToArray();
            if (!until(rows) && clock.Elapsed < TuiHarness.WaitTimeout) return true;   // again
            ui.App.InjectKey(Key.Q);
            return false;
        });
        var console = new CliConsole(new StringWriter(), new StringWriter(), new StringReader(""),
            IsOutputRedirected: false, IsInputRedirected: false);
        int exit = TuiViewer.Run(console, new LogDocumentOptions { MonitorChanges = false }, path, lineNumbers: false, ui.App,
            settings, pretty: true);
        Assert.True(until(rows), "Not shown. Screen:\n" + string.Join("\n", rows));
        return (exit, rows);
    }

    [Fact]
    public void FeatureOff_PShowsNotice_HelpHidesKeys()
    {
        string json = "{\"a\": 1}\n";
        using (var on = new Viewer(TempFile(json, ".json"), On, height: 30))
        {
            on.Ui.Key(new Key('h'));
            Assert.Contains("formatted view", on.Ui.Screen(), StringComparison.Ordinal);
            Assert.Contains("next format error", on.Ui.Screen(), StringComparison.Ordinal);
        }

        using var v = new Viewer(TempFile(json, ".json"), Off, height: 30);
        v.WaitForRow(0, r => r.StartsWith("{\"a\": 1}", StringComparison.Ordinal), "the rows");

        v.Ui.Key(new Key('P'));

        v.WaitForStatus(ViewerModel.FormattedOffNotice);
        Assert.False(v.Window.IsFormatted);
        Assert.Same(v.Source, v.Window.Current);
        v.Ui.Key(new Key('h'));
        Assert.Contains("Keys", v.Ui.Screen(), StringComparison.Ordinal);
        Assert.DoesNotContain("formatted view", v.Ui.Screen(), StringComparison.Ordinal);
        Assert.DoesNotContain("format error", v.Ui.Screen(), StringComparison.Ordinal);
    }

    [Fact]
    public void Text_PShowsNoFormatDetected()
    {
        using var v = new Viewer(TempFile("plain text\nmore text\n", ".log"));
        v.WaitForRow(0, r => r.StartsWith("plain text", StringComparison.Ordinal), "the rows");

        v.Ui.Key(new Key('P'));

        v.WaitForStatus(ViewerModel.NoFormatNotice);
        Assert.False(v.Window.IsFormatted);
        Assert.Same(v.Source, v.Window.Current);
    }

    [Fact]
    public void SourceChanged_JsonShowsReformat_rRebuilds()
    {
        string path = TempFile(JsonLines10k(), ".json");
        using var v = new Viewer(path, monitor: true);
        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.Formatted?.Session is { IsComplete: true }, "formatting complete");
        v.GoToLine(3001);
        string top = v.Ui.Row(0);
        var first = v.Window.Formatted!.Session!;

        File.AppendAllText(path, "  \n");   // still valid JSON

        v.WaitForStatus(ViewerModel.SourceChangedNotice);

        v.Ui.Key(new Key('r'));

        v.Ui.WaitUntil(() => v.Window.Formatted?.Session is { IsComplete: true } s && !ReferenceEquals(s, first),
            "a new formatting");
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 3000, "the same place");
        v.WaitForRow(0, r => r == top, "the same top row");
        v.Ui.WaitUntil(() => !v.Status.Contains(ViewerModel.SourceChangedNotice, StringComparison.Ordinal), "no stale notice");
        Assert.True(v.Window.IsFormatted);
    }

    [Fact]
    public void SearchAndFilterTextKeptPerView()
    {
        var sb = new StringBuilder("[\n");
        for (int i = 1; i <= 200; i++) sb.Append("{\"id\":").Append(i).Append(",\"name\":\"n").Append(i).Append("\"}").Append(i < 200 ? ",\n" : "\n");
        sb.Append("]\n");
        using var v = new Viewer(TempFile(sb.ToString(), ".json"));
        v.Ui.Type("&\"id\":7");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Source.IsFiltered && !v.Source.IsSearching, "the source filter");

        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the formatted view");
        var formatted = v.Window.Current;
        Assert.False(formatted.IsFiltered);
        Assert.Null(formatted.CurrentQuery);
        v.Ui.Type("&name");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => formatted.IsFiltered && !formatted.IsSearching, "the formatted filter");
        v.Ui.Type("/n12");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => formatted.CurrentQuery?.Pattern == "n12", "the formatted search");

        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the source view");
        Assert.True(v.Source.IsFiltered);
        Assert.Equal("\"id\":7", v.Source.CurrentQuery?.Pattern);

        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the formatted view again");
        Assert.Equal("n12", v.Window.Current.CurrentQuery?.Pattern);
        v.Ui.WaitUntil(() => v.Window.Current.IsFiltered, "the formatted filter again");
    }

    [Fact]
    public async Task Toggle_TwiceWhileFormatting_ReturnsToSource()
    {
        string path = TempPath(".json");
        WriteBigJson(path, 60L << 20);
        using var v = new Viewer(path);

        // Twice before the first toggle has even shown the formatted view.
        var a = v.Window.ToggleFormattedAsync();
        var b = v.Window.ToggleFormattedAsync();
        v.Ui.WaitUntil(() => a.IsCompleted && b.IsCompleted, "both toggles");
        Assert.True(a.IsCompletedSuccessfully && b.IsCompletedSuccessfully);
        Assert.False(v.Window.IsFormatted);
        Assert.Same(v.Source, v.Window.Current);

        // Twice while formatting runs.
        var on = v.Window.ToggleFormattedAsync();
        v.Ui.WaitUntil(() => v.Window.IsFormatted && on.IsCompleted, "the formatted view");
        var session = v.Window.Formatted!.Session!;
        string copy = session.Copy.Path;
        bool completeBefore = session.IsComplete;
        var off = v.Window.ToggleFormattedAsync();
        v.Ui.WaitUntil(() => off.IsCompleted, "back to the source");

        Assert.True(on.IsCompletedSuccessfully && off.IsCompletedSuccessfully);
        Assert.False(v.Window.IsFormatted);
        Assert.Same(v.Source, v.Window.Current);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        if (!completeBefore)
            v.Ui.WaitUntil(() => session.IsComplete || !File.Exists(copy), "the abandoned copy deleted");
        v.WaitForRow(0, r => r.StartsWith("{\"items\":[", StringComparison.Ordinal), "the source rows");
    }

    [Fact]
    public void FirstFormattedScreen_WithinBudget()
    {
        string path = TempPath(".json");
        WriteBigJson(path, 200L << 20);
        using var v = new Viewer(path, height: 30);
        v.WaitForRow(0, r => r.StartsWith("{\"items\":[", StringComparison.Ordinal), "the source rows");

        var clock = Stopwatch.StartNew();
        v.Ui.App.InjectKey(new Key('P'));
        while (!(v.Window.IsFormatted && v.Ui.Row(0).TrimEnd() == "▾ {" && v.Ui.Row(28).Trim().Length > 0))
        {
            v.Ui.Pump();
            if (clock.Elapsed > TuiHarness.WaitTimeout) Assert.Fail("No formatted screen. Screen:\n" + v.Ui.Screen());
            Thread.Sleep(1);
        }
        long ms = clock.ElapsedMilliseconds;

        TestContext.Current.TestOutputHelper?.WriteLine($"first formatted screen of 200 MB JSON: {ms} ms");
        Assert.Equal("▾ {", v.Ui.Row(0).TrimEnd());
        Assert.True(ms < TimeBudget.Ms(200), $"first formatted screen after {ms} ms (bound {TimeBudget.Ms(200)} ms)");
    }

    /// <summary>About <paramref name="bytes"/> of JSON: <c>{"items":[</c>, one object per line, <c>]}</c>.</summary>
    private static void WriteBigJson(string path, long bytes)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
        w.Write("{\"items\":[\n");
        long written = 0;
        for (long i = 1; written < bytes; i++)
        {
            string line = $"{{\"id\":{i},\"name\":\"item {i}\",\"tags\":[\"a\",\"b\"],\"nested\":{{\"x\":{i},\"y\":\"text text text\"}}}},\n";
            w.Write(line);
            written += line.Length;
        }
        w.Write("{\"id\":0}\n]}\n");
    }
}
