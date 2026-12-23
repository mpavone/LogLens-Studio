using System.Diagnostics;
using System.Text;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Settings;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;

namespace LogLens.Cli.Tests.Tui;

/// <summary>The format line pane of the terminal viewer (<c>J</c>): the JSON or XML payload of the top line (or of the
/// current match line) formatted and coloured in a full-screen pane. Headless; the settings are passed in.</summary>
public class FormatLinePaneTests
{
    private const string NothingFound = "No JSON or XML found on this line";

    private static readonly FormattedViewSettings On = new();
    private static readonly FormattedViewSettings Off = new() { Enabled = false };

    private static string TempFile(string text, string extension = ".log")
    {
        string path = Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>A file shown in a <see cref="ViewerWindow"/> on a headless screen (16 colours).</summary>
    private sealed class Viewer : IDisposable
    {
        public string Path { get; }
        public LogDocument Doc { get; }
        public ViewerModel Source { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }
        public int StatusRow { get; }

        public Viewer(string path, FormattedViewSettings? settings = null, int width = 80, int height = 10)
        {
            Path = path;
            StatusRow = height - 1;
            Ui = new TuiHarness(width, height);
            Doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
            Ui.WaitUntil(() => Doc.IsIndexComplete, "the index");
            Source = new ViewerModel(Doc, height - 1, width);
            Window = new ViewerWindow(Source, Ui.App, settings ?? On);
            Ui.Begin(Window);
            Window.LogView.Depth = ColourDepth.Sixteen;
        }

        public string Status => Ui.Row(StatusRow);

        public void WaitForRow(int row, Func<string, bool> test, string what) =>
            Ui.WaitUntil(() => test(Ui.Row(row)), what);

        public void WaitForRowText(int row, string text) =>
            WaitForRow(row, r => r.TrimEnd() == text, $"row {row} '{text}'");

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
            Ui.Dispose();
            Source.Dispose();
            Doc.Dispose();
            FormattingSession.DiscardKeptCopy(Path);
            try { File.Delete(Path); } catch (IOException) { }
        }
    }

    [Fact]
    public void J_JsonPayload_FormattedAndColoured()
    {
        using var v = new Viewer(TempFile("2026-12-23 INFO request {\"user\":\"bob\",\"n\":42} done\nsecond line\n"));
        v.WaitForRow(0, r => r.StartsWith("2026-12-23 INFO", StringComparison.Ordinal), "the first line");

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 1 — JSON");
        Assert.True(v.Window.FormatLine.IsOpen);
        v.WaitForRowText(1, "{");
        v.WaitForRowText(2, "  \"user\": \"bob\",");
        v.WaitForRowText(3, "  \"n\": 42");
        v.WaitForRowText(4, "}");
        Assert.Equal(new Color(ColorName16.Cyan), v.Ui.At(2, 3).Foreground);     // the key "user"
        Assert.Equal(new Color(ColorName16.Green), v.Ui.At(2, 11).Foreground);   // the string "bob"
        Assert.Equal(new Color(ColorName16.Magenta), v.Ui.At(3, 7).Foreground);  // the number
    }

    [Fact]
    public void J_XmlPayload()
    {
        using var v = new Viewer(TempFile("event <a x=\"1\"><b>t</b></a> end\n"));
        v.WaitForRow(0, r => r.StartsWith("event", StringComparison.Ordinal), "the line");

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 1 — XML");
        v.WaitForRowText(1, "<a x=\"1\">");
        v.WaitForRowText(2, "  <b>t</b>");
        v.WaitForRowText(3, "</a>");
        Assert.Equal(new Color(ColorName16.BrightBlue), v.Ui.At(1, 1).Foreground);   // the element name
    }

    [Fact]
    public void J_NoPayload_Notice()
    {
        using var v = new Viewer(TempFile("just text [pool-1] here\nmore\n"));
        v.WaitForRow(0, r => r.StartsWith("just text", StringComparison.Ordinal), "the line");

        v.Ui.Key(new Key('J'));

        v.WaitForStatus(NothingFound);
        Assert.False(v.Window.FormatLine.IsOpen);
        Assert.StartsWith("just text", v.Ui.Row(0), StringComparison.Ordinal);
    }

    [Fact]
    public void J_FeatureOff_Notice()
    {
        using var v = new Viewer(TempFile("x {\"a\":1}\n"), Off);
        v.WaitForRow(0, r => r.StartsWith("x {", StringComparison.Ordinal), "the line");

        v.Ui.Key(new Key('J'));

        v.WaitForStatus(ViewerModel.FormattedOffNotice);
        Assert.False(v.Window.FormatLine.IsOpen);
        Assert.StartsWith("x {", v.Ui.Row(0), StringComparison.Ordinal);

        v.Ui.Key(new Key('h'));
        v.WaitForRow(0, r => r.StartsWith("LogLens viewer", StringComparison.Ordinal), "the help");
        Assert.DoesNotContain(Enumerable.Range(0, v.Ui.Height), r => v.Ui.Row(r).StartsWith("  J ", StringComparison.Ordinal));
    }

    [Fact]
    public void Help_ListsJ_WhenOn()
    {
        using var v = new Viewer(TempFile("x\n"));
        v.Ui.Resize(100, 40);

        v.Ui.Key(new Key('h'));

        v.WaitForRow(0, r => r.StartsWith("LogLens viewer", StringComparison.Ordinal), "the help");
        Assert.Contains(Enumerable.Range(0, v.Ui.Height), r => v.Ui.Row(r).StartsWith("  J ", StringComparison.Ordinal));
    }

    [Fact]
    public void J_UsesCurrentMatchLine()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= 40; i++) sb.Append("line ").Append(i).Append(i == 5 ? " needle" : "").Append(" {\"id\":").Append(i).Append("}\n");
        using var v = new Viewer(TempFile(sb.ToString()));
        v.WaitForRow(0, r => r.StartsWith("line 1 ", StringComparison.Ordinal), "the first line");
        v.Ui.Type("/needle");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Source.CurrentMatch is { Line: 4 }, "the match on line 5");
        Assert.Equal(0, v.Source.TopLine);   // on screen: the view did not move

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 5 — JSON");
        v.WaitForRowText(2, "  \"id\": 5");

        v.Ui.Key(new Key('q'));
        v.WaitForRow(0, r => r.StartsWith("line 1 ", StringComparison.Ordinal), "the log again");
        v.GoToLine(20);   // the match line is off screen now: the top line's payload
        v.WaitForRow(0, r => r.StartsWith("line 20 ", StringComparison.Ordinal), "line 20 on top");

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 20 — JSON");
        v.WaitForRowText(2, "  \"id\": 20");
    }

    [Fact]
    public void J_LongLine_ReadsWholeLine()
    {
        string line = new string('x', 2 * 1024 * 1024) + " {\"tail\":true}";
        using var v = new Viewer(TempFile(line + "\nnext\n"));
        v.WaitForRow(0, r => r.StartsWith("xxxx", StringComparison.Ordinal), "the long line");
        Assert.True(v.Source.VisibleRows()[0].Truncated);   // the row shows only the display cap of the line

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 1 — JSON");
        v.WaitForRowText(1, "{");
        v.WaitForRowText(2, "  \"tail\": true");
        v.WaitForRowText(3, "}");
    }

    [Fact]
    public void J_FormattedView_UsesTheShownLine()
    {
        string items = string.Concat(Enumerable.Range(1, 20).Select(i => "<i>{\"a\":" + i + "}</i>"));
        using var v = new Viewer(TempFile("<r>" + items + "</r>\n", ".xml"));   // one source line
        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the formatted view");
        v.WaitForRowText(0, "▾ <r>");   // the fold marker column first
        v.Ui.Key(Key.CursorDown);
        v.WaitForRow(0, r => r.StartsWith("    <i>", StringComparison.Ordinal), "the formatted line 2 on top");

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 2 — XML");   // the formatted copy's line 2: the source has one line
        v.WaitForRowText(1, "<i>{\"a\":1}</i>");
        v.Ui.Key(new Key('G'));
        Assert.Equal(1, v.Window.Current.TopLine);   // the pane took the key: the view under it did not move

        v.Ui.Key(Key.Esc);

        v.WaitForRow(0, r => r.StartsWith("    <i>", StringComparison.Ordinal), "the formatted view again");
        Assert.True(v.Window.IsFormatted);
    }

    [Fact]
    public void J_JsonLinesFormattedView_TitleShowsTheSourceLine()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= 10; i++) sb.Append("{\"id\":").Append(i).Append(",\"msg\":\"<a>").Append(i).Append("</a>\"}\n");
        using var v = new Viewer(TempFile(sb.ToString(), ".jsonl"));
        v.Ui.Key(new Key('P'));
        v.Ui.WaitUntil(() => v.Window.IsFormatted, "the formatted view");
        v.WaitForRowText(0, "▾ {");   // the fold marker column first
        v.Ui.Type("/<a>3<");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Window.Current.CurrentMatch is { } m && m.Line > 2, "the match in record 3");
        long copyLine = v.Window.Current.CurrentMatch!.Value.Line;
        v.Ui.WaitUntil(() => Enumerable.Range(0, v.StatusRow).Any(r => v.Ui.Row(r).Contains("<a>3</a>", StringComparison.Ordinal)),
            "the match line on screen");

        v.Ui.Key(new Key('J'));

        v.WaitForRowText(0, "Line 3 — XML");   // the record's source line, as the gutter: not the copy's line
        Assert.NotEqual(3, copyLine + 1);
        v.WaitForRowText(1, "<a>3</a>");
    }

    [Fact]
    public void Pane_ScrollAndClose()
    {
        var payload = new StringBuilder("{");
        for (int i = 1; i <= 30; i++) payload.Append(i > 1 ? "," : "").Append("\"k").Append(i).Append("\":").Append(i);
        payload.Append('}');
        var sb = new StringBuilder();
        for (int i = 1; i <= 20; i++) sb.Append("line ").Append(i).Append(i == 3 ? " " + payload : "").Append('\n');
        using var v = new Viewer(TempFile(sb.ToString()));   // 10 rows: title + 9 payload lines
        v.GoToLine(3);
        v.WaitForRow(0, r => r.StartsWith("line 3 {", StringComparison.Ordinal), "line 3 on top");

        v.Ui.Key(new Key('J'));
        v.WaitForRowText(0, "Line 3 — JSON");
        v.WaitForRowText(1, "{");

        v.Ui.Key(new Key('j'));
        v.WaitForRowText(1, "  \"k1\": 1,");
        v.Ui.Key(Key.CursorDown);
        v.WaitForRowText(1, "  \"k2\": 2,");
        v.Ui.Key(Key.CursorUp);
        v.WaitForRowText(1, "  \"k1\": 1,");
        v.Ui.Key(new Key('k'));
        v.WaitForRowText(1, "{");
        v.Ui.Key(new Key('f'));   // a page: the 9 payload rows
        v.WaitForRowText(1, "  \"k9\": 9,");
        v.Ui.Key(new Key('b'));
        v.WaitForRowText(1, "{");
        v.Ui.Key(new Key('G'));   // the end: the last line at the bottom
        v.WaitForRowText(9, "}");
        v.WaitForRowText(1, "  \"k23\": 23,");
        v.Ui.Key(new Key('g'));
        v.WaitForRowText(1, "{");
        Assert.Equal(0, v.Ui.Row(0).IndexOf("Line 3 — JSON", StringComparison.Ordinal));   // the title stays

        v.Ui.Key(new Key('q'));

        v.WaitForRow(0, r => r.StartsWith("line 3 {", StringComparison.Ordinal), "the log at the same place");
        Assert.False(v.Window.FormatLine.IsOpen);
        Assert.Equal(2, v.Source.TopLine);   // the pane's keys did not scroll the log

        v.Ui.Key(new Key('J'));
        v.WaitForRowText(0, "Line 3 — JSON");
        v.Ui.Key(Key.Esc);   // Esc closes the pane, it does not quit
        v.WaitForRow(0, r => r.StartsWith("line 3 {", StringComparison.Ordinal), "the log again");
        Assert.False(v.Window.FormatLine.IsOpen);
        Assert.False(v.Window.StopRequested);
    }

    [Fact]
    public void J_1MBPayload_WithinBudget()
    {
        var sb = new StringBuilder("2026-12-23 INFO payload {\"items\":[");
        for (int i = 0; sb.Length < 1_000_000; i++)
            sb.Append(i == 0 ? "" : ",").Append("{\"id\":").Append(i).Append(",\"name\":\"item ").Append(i).Append("\",\"ok\":true}");
        sb.Append("]} end\n");
        using var v = new Viewer(TempFile(sb.ToString()));
        v.WaitForRow(0, r => r.StartsWith("2026-12-23 INFO", StringComparison.Ordinal), "the line");
        // Warm-up (JIT), then the measured run.
        v.Ui.Key(new Key('J'));
        v.WaitForRowText(0, "Line 1 — JSON");
        v.Ui.Key(new Key('q'));
        v.WaitForRow(0, r => r.StartsWith("2026-12-23 INFO", StringComparison.Ordinal), "the log again");

        var clock = Stopwatch.StartNew();
        v.Ui.Key(new Key('J'));
        v.WaitForRowText(2, "  \"items\": [");
        clock.Stop();

        Assert.Equal("Line 1 — JSON", v.Ui.Row(0).TrimEnd());
        Assert.True(clock.ElapsedMilliseconds <= TimeBudget.Ms(100), $"{clock.ElapsedMilliseconds} ms");
    }
}
