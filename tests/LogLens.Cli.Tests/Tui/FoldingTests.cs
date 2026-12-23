using System.Text;
using System.Text.RegularExpressions;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Settings;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;

namespace LogLens.Cli.Tests.Tui;

/// <summary>Folding (collapse and expand) in the terminal viewer's formatted views: JSON and JSON Lines over the copy,
/// YAML in place; the markers, the summaries, <c>-</c> <c>+</c> and <c>z</c> then a digit, and how folding goes with
/// search, go to line, the filter, follow and a rebuilt copy. Headless.</summary>
[Collection(nameof(InterruptHandler))]
public class FoldingTests
{
    private static readonly FormattedViewSettings On = new();
    private static readonly FormattedViewSettings Off = new() { Enabled = false };

    private const int Records = 30;

    private static string Record(int i) =>
        $"{{\"id\":{i},\"name\":\"alpha{i}\",\"alias\":\"alpha{i}\",\"tags\":[\"x\",\"y\"]}}\n";

    private static string JsonLinesSource(int count = Records) => string.Concat(Enumerable.Range(1, count).Select(Record));

    private static string TempFile(string text, string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>A file in a <see cref="ViewerWindow"/> on a headless screen, optionally switched to the formatted view.</summary>
    private sealed class Viewer : IDisposable
    {
        public string Path { get; }
        public LogDocument Doc { get; }
        public ViewerModel Source { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }
        public int StatusRow { get; }

        public Viewer(string path, FormattedViewSettings? settings = null, int height = 12, bool monitor = false,
            bool formatted = true, bool lineNumbers = false)
        {
            Path = path;
            StatusRow = height - 1;
            Ui = new TuiHarness(80, height);
            Doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = monitor, PollInterval = TimeSpan.FromMilliseconds(50) });
            Ui.WaitUntil(() => Doc.IsIndexComplete, "the index");
            Source = new ViewerModel(Doc, height - 1, 80);
            Window = new ViewerWindow(Source, Ui.App, settings ?? On);
            Ui.Begin(Window);
            Window.LogView.Depth = ColourDepth.Sixteen;
            if (lineNumbers) Ui.Key(new Key('#'));
            if (!formatted) return;
            Ui.Key(new Key('P'));
            Ui.WaitUntil(() => Window.IsFormatted, "the formatted view");
            if (Window.Formatted?.Session is { } session)
                Ui.WaitUntil(() => session.IsComplete && Window.Current.Document.LineCount > 1, "the formatting");
        }

        public string Status => Ui.Row(StatusRow);

        public RecordMap Map => Window.Formatted!.Records!;

        public void WaitForRow(int row, Func<string, bool> test, string what) =>
            Ui.WaitUntil(() => test(Ui.Row(row)), what);

        public void WaitForRow(int row, string pattern) =>
            Ui.WaitUntil(() => Regex.IsMatch(Ui.Row(row), pattern), $"row {row} matching /{pattern}/");

        public void WaitForStatus(string text) =>
            Ui.WaitUntil(() => Status.Contains(text, StringComparison.Ordinal), $"status '{text}'");

        public void Dispose()
        {
            Ui.Dispose();
            Source.Dispose();
            Doc.Dispose();
            FormattingSession.DiscardKeptCopy(Path);
            try { File.Delete(Path); } catch (IOException) { }
        }
    }

    // {"a":[1,2,3],"b":1} formatted: {  /  "a": [  /  1,  2,  3  /  ],  /  "b": 1  /  }
    private const string SmallJson = "{\"a\":[1,2,3],\"b\":1}\n";

    [Fact]
    public void Collapse_TopNode_ShowsMarkerAndSummary()
    {
        using var v = new Viewer(TempFile(SmallJson, ".json"), height: 4);
        v.WaitForRow(0, @"^▾ \{\s*$");
        v.WaitForRow(1, @"^▾   ""a"": \[\s*$");
        v.WaitForRow(2, @"^      1,\s*$");   // no marker: two blank cells
        v.Ui.Key(new Key('j'));
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 1, "\"a\": [ on top");

        v.Ui.Key(new Key('-'));

        v.WaitForRow(0, r => r.StartsWith("▸   \"a\": [", StringComparison.Ordinal)
            && r.TrimEnd().EndsWith("… 3 items ],", StringComparison.Ordinal), "the collapsed node with its summary");
        v.WaitForRow(1, @"^    ""b"": 1\s*$");
        Assert.Equal(1, v.Window.Current.TopLine);
        // The summary is dimmed, the line's own text is not.
        int dots = v.Ui.Row(0).IndexOf('…', StringComparison.Ordinal);
        Assert.True(v.Ui.At(0, dots).Style.HasFlag(TextStyle.Faint));
        Assert.False(v.Ui.At(0, 4).Style.HasFlag(TextStyle.Faint));
    }

    [Fact]
    public void Plus_Expands()
    {
        using var v = new Viewer(TempFile(SmallJson, ".json"), height: 4);
        v.Ui.Key(new Key('j'));
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 1, "\"a\": [ on top");
        v.Ui.Key(new Key('-'));
        v.WaitForRow(0, @"^▸   ""a"": \[");

        v.Ui.Key(new Key('+'));

        v.WaitForRow(0, @"^▾   ""a"": \[\s*$");
        v.WaitForRow(1, @"^      1,\s*$");
        Assert.Equal(1, v.Window.Current.TopLine);
    }

    [Fact]
    public void Minus_InsideANode_CollapsesItsOpener()
    {
        using var v = new Viewer(TempFile(SmallJson, ".json"), height: 4);
        v.Ui.Type("3g");   // line 3: "1," inside the array
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 2, "line 3 on top");

        v.Ui.Key(new Key('-'));

        v.WaitForRow(0, r => r.StartsWith("▸   \"a\": [", StringComparison.Ordinal), "the array collapsed, its opener on top");
        Assert.Equal(1, v.Window.Current.TopLine);
    }

    [Fact]
    public void Z1_JsonLines_OneLinePerRecord()
    {
        using var v = new Viewer(TempFile(JsonLinesSource(), ".jsonl"), lineNumbers: true);
        v.WaitForStatus("record 1 / 30");

        v.Ui.Type("z1");

        for (int i = 0; i < 11; i++) v.WaitForRow(i, $@"^\s*{i + 1} ▸ \{{ …");
        v.WaitForStatus("record 1 / 30");
        v.Ui.Key(new Key('j'));
        v.WaitForStatus("record 2 / 30");
        v.WaitForRow(0, @"^\s*2 ▸ \{ …");
    }

    [Fact]
    public void Z0_ExpandsAll()
    {
        using var v = new Viewer(TempFile(JsonLinesSource(), ".jsonl"), lineNumbers: true);
        v.Ui.Type("z1");
        v.WaitForRow(1, @"^\s*2 ▸ \{");
        v.Ui.Key(new Key('j'));
        v.WaitForStatus("record 2 / 30");

        v.Ui.Type("z0");

        v.WaitForRow(0, @"^\s*2 ▾ \{\s*$");
        v.WaitForRow(1, @"^\s*│ +""id"": 2,\s*$");
        Assert.Equal(v.Map.RangeOf(1).First, v.Window.Current.TopLine);
    }

    [Fact]
    public void Z_ThenAnotherKey_Cancels_AndRunsThatKey()
    {
        using var v = new Viewer(TempFile(JsonLinesSource(), ".jsonl"), lineNumbers: true);

        v.Ui.Type("zj");

        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 1, "j scrolled one line");
        v.WaitForRow(0, @"^\s*│ +""id"": 1,\s*$");   // nothing collapsed
        v.Ui.Type("2");   // a count again, not a level
        v.Ui.Key(new Key('g'));
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == v.Map.RangeOf(1).First, "record 2 on top");
        v.WaitForRow(1, @"^\s*│ +""id"": 2,\s*$");
    }

    [Fact]
    public void Search_IntoCollapsedNode_Expands()
    {
        using var v = new Viewer(TempFile(JsonLinesSource(), ".jsonl"), lineNumbers: true);
        v.Ui.Type("z1");
        v.WaitForRow(7, @"^\s*8 ▸ \{");

        v.Ui.Type("/\"alpha7\"");
        v.Ui.Key(Key.Enter);

        long name = v.Map.RangeOf(6).First + 2;
        v.Ui.WaitUntil(() => v.Window.Current.CurrentMatch?.Line == name, "the match in record 7");
        v.Ui.WaitUntil(() => v.Ui.Screen().Contains("\"name\": \"alpha7\"", StringComparison.Ordinal), "the match line shown");
        // Only the match's ancestors are expanded: record 7, not its other nodes nor the other records.
        v.WaitForRow(6, @"^\s*7 ▾ \{\s*$");
        v.WaitForRow(5, @"^\s*6 ▸ \{ …");
        v.WaitForRow(8, @"^\s*│ +""name"": ""alpha7"",\s*$");
        v.WaitForRow(10, @"^\s*│ ▸   ""tags"": \[ … 2 items \]\s*$");
    }

    [Fact]
    public void GoToLine_IntoCollapsedNode_Expands()
    {
        using var v = new Viewer(TempFile(SmallJson, ".json"), height: 4);
        v.Ui.Type("z2");   // level 1: the array collapsed
        v.WaitForRow(1, @"^▸   ""a"": \[");

        v.Ui.Type("4g");   // line 4: "2," inside the array

        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 3, "line 4 on top");
        v.WaitForRow(0, @"^      2,\s*$");
        v.Ui.Key(new Key('g'));
        v.WaitForRow(1, @"^▾   ""a"": \[\s*$");
    }

    [Fact]
    public void Filter_ThenOff_RestoresFolding()
    {
        using var v = new Viewer(TempFile(JsonLinesSource(), ".jsonl"), lineNumbers: true);
        v.Ui.Type("z1");
        v.WaitForRow(6, @"^\s*7 ▸ \{");

        v.Ui.Type("&\"alias\": \"alpha7\"");
        v.Ui.Key(Key.Enter);

        // The filter shows its rows, whole records, without folding.
        v.WaitForRow(0, @"^\s*7 \{\s*$");
        v.WaitForRow(1, @"^\s*│ +""id"": 7,\s*$");
        v.Ui.WaitUntil(() => !v.Window.Current.IsSearching && v.Window.Current.IsFiltered, "the filter's first run");
        v.Ui.Key(new Key('-'));
        v.WaitForStatus(ViewerModel.FoldingWhileFilteredNotice);

        v.Ui.Key(new Key('&'));
        v.Ui.Key(Key.Enter);   // empty: leaves the filter

        v.WaitForRow(0, @"^\s*7 ▸ \{ …");
        v.WaitForRow(1, @"^\s*8 ▸ \{ …");
    }

    [Fact]
    public void JsonLines_Level1_Follow_NewRecordsCollapsed()
    {
        string path = TempFile(JsonLinesSource(), ".jsonl");
        using var v = new Viewer(path, monitor: true, lineNumbers: true);
        v.Ui.Type("z1");
        v.WaitForRow(1, @"^\s*2 ▸ \{");
        v.Ui.Key(new Key('F'));
        v.WaitForStatus("FOLLOW");
        v.WaitForRow(v.StatusRow - 1, @"^\s*30 ▸ \{");

        File.AppendAllText(path, Record(31) + Record(32));

        v.WaitForRow(v.StatusRow - 1, @"^\s*32 ▸ \{ …");
        v.WaitForRow(v.StatusRow - 2, @"^\s*31 ▸ \{ …");
        v.WaitForRow(v.StatusRow - 3, @"^\s*30 ▸ \{ …");
        v.WaitForStatus("/ 32");
        Assert.Contains("FOLLOW", v.Status);
    }

    [Fact]
    public void Yaml_Collapse()
    {
        using var v = new Viewer(TempFile("a:\n  b: 1\n  c: 2\nd: 3\n", ".yaml"));
        Assert.Same(v.Source, v.Window.Current);
        v.WaitForRow(0, @"^▾ a:\s*$");
        v.WaitForRow(1, @"^    b: 1\s*$");

        v.Ui.Key(new Key('-'));

        v.WaitForRow(0, r => r.StartsWith("▸ a:", StringComparison.Ordinal)
            && r.TrimEnd().EndsWith("… (2 lines)", StringComparison.Ordinal), "a: collapsed with its summary");
        v.WaitForRow(1, @"^  d: 3\s*$");

        v.Ui.Key(new Key('P'));   // back to the plain view: no folding there

        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the plain view");
        v.WaitForRow(0, @"^a:\s*$");
        v.WaitForRow(1, @"^  b: 1\s*$");
        Assert.Null(v.Source.Depths);
    }

    [Fact]
    public void Yaml_Reloaded_ResetsFolding()
    {
        string path = TempFile("a:\n  b: 1\n  c: 2\nd: 3\n", ".yaml");
        using var v = new Viewer(path, monitor: true);
        v.WaitForRow(0, @"^▾ a:\s*$");
        v.Ui.Key(new Key('-'));
        v.WaitForRow(0, @"^▸ a:");

        File.WriteAllText(path, "x:\n  y: 1\nz: 2\n");   // shorter: reloaded

        v.WaitForRow(0, @"^▾ x:\s*$");
        v.WaitForRow(1, @"^    y: 1\s*$");
        Assert.Null(v.Source.Folding);
        v.Ui.Key(new Key('-'));   // the new content folds
        v.WaitForRow(0, r => r.StartsWith("▸ x:", StringComparison.Ordinal)
            && r.TrimEnd().EndsWith("… (1 line)", StringComparison.Ordinal), "x: collapsed");
    }

    [Fact]
    public void CopyReplaced_ResetsFolding()
    {
        string path = TempFile(JsonLinesSource(), ".jsonl");
        using var v = new Viewer(path, monitor: true, lineNumbers: true);
        v.Ui.Type("z1");
        v.WaitForRow(1, @"^\s*2 ▸ \{");
        var oldCopy = v.Window.Formatted!.Session!.Copy;

        File.WriteAllText(path, "{\"id\":777,\"name\":\"zz\"}\n");   // copytruncate: a new copy

        v.Ui.WaitUntil(() => !ReferenceEquals(oldCopy, v.Window.Formatted!.Session!.Copy)
            && ReferenceEquals(v.Window.Current.Document, v.Window.Formatted!.Session!.Copy), "the view over the new copy");
        v.WaitForRow(0, @"^\s*1 ▾ \{\s*$");
        v.WaitForRow(1, @"^\s*│ +""id"": 777,\s*$");
    }

    [Fact]
    public void Help_ListsFoldKeys()
    {
        using var v = new Viewer(TempFile(SmallJson, ".json"), height: 32, formatted: false);

        v.Ui.Key(new Key('h'));

        string screen = v.Ui.Screen();
        Assert.Contains("-  +        Collapse / expand the node at the top (formatted view)", screen, StringComparison.Ordinal);
        Assert.Contains("z 1-9  z 0  Collapse to level / expand all", screen, StringComparison.Ordinal);
        v.Ui.Key(new Key('x'));

        using var off = new Viewer(TempFile(SmallJson, ".json"), Off, height: 32, formatted: false);
        off.Ui.Key(new Key('h'));
        Assert.DoesNotContain("Collapse", off.Ui.Screen(), StringComparison.Ordinal);
    }

    [Fact]
    public void FeatureOff_KeysIgnored()
    {
        using var v = new Viewer(TempFile("{\"a\":[1,2,3]}\n{\"b\":[4]}\n", ".json"), Off, formatted: false);
        v.WaitForRow(0, @"^\{""a"":\[1,2,3\]\}\s*$");

        v.Ui.Key(new Key('-'));
        v.Ui.Key(new Key('+'));
        v.Ui.Type("z1");
        v.Ui.Key(new Key('g'));   // "1 g": the count still works after z was ignored

        Assert.Null(v.Window.Current.Depths);
        v.WaitForRow(0, @"^\{""a"":\[1,2,3\]\}\s*$");
        v.WaitForRow(1, @"^\{""b"":\[4\]\}\s*$");
        Assert.DoesNotContain("▸", v.Ui.Screen(), StringComparison.Ordinal);
        Assert.DoesNotContain("▾", v.Ui.Screen(), StringComparison.Ordinal);
        Assert.Equal(0, v.Window.Current.TopLine);
    }
}
