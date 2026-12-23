using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Settings;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;

namespace LogLens.Cli.Tests.Tui;

/// <summary>JSON Lines records in the terminal viewer's formatted view: gutter labels, <c>record N / M</c>, go to source
/// line, the record filter, find all per record and follow. Headless.</summary>
[Collection(nameof(InterruptHandler))]
public class JsonLinesRecordsTests
{
    private const int Records = 30;

    private static string Record(int i) =>
        $"{{\"id\":{i},\"name\":\"alpha{i}\",\"alias\":\"alpha{i}\",\"tags\":[\"x\",\"y\"]}}\n";

    private static string Source(int count = Records) =>
        string.Concat(Enumerable.Range(1, count).Select(Record));

    private sealed class Viewer : IDisposable
    {
        private readonly string _path;
        private readonly LogDocument _doc;
        private readonly ViewerModel _source;

        public TuiHarness Ui { get; }
        public ViewerWindow Window { get; }
        public int StatusRow { get; }

        public Viewer(string path, int height = 12, bool monitor = false)
        {
            _path = path;
            StatusRow = height - 1;
            Ui = new TuiHarness(80, height);
            _doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = monitor, PollInterval = TimeSpan.FromMilliseconds(50) });
            Ui.WaitUntil(() => _doc.IsIndexComplete, "the index");
            _source = new ViewerModel(_doc, height - 1, 80);
            Window = new ViewerWindow(_source, Ui.App, new FormattedViewSettings());
            Ui.Begin(Window);
            Window.LogView.Depth = ColourDepth.Sixteen;
            Ui.Key(new Key('P'));
            Ui.WaitUntil(() => Window.IsFormatted && Window.Formatted?.Records is { Count: > 0 }, "the formatted view");
            Ui.Key(new Key('#'));   // line numbers
            WaitForStatus("record 1 / ");
        }

        public string Status => Ui.Row(StatusRow);

        public RecordMap Map => Window.Formatted!.Records!;

        public void WaitForStatus(string text) =>
            Ui.WaitUntil(() => Status.Contains(text, StringComparison.Ordinal), $"status '{text}'");

        public void WaitForRow(int row, Func<string, bool> test, string what) =>
            Ui.WaitUntil(() => test(Ui.Row(row)), what);

        public void Dispose()
        {
            Ui.Dispose();
            _source.Dispose();
            _doc.Dispose();
            FormattingSession.DiscardKeptCopy(_path);
            try { File.Delete(_path); } catch (IOException) { }
        }
    }

    private static string TempFile(string text)
    {
        string path = Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void Gutter_SourceLineOnFirstRow_MarkerOnContinuation()
    {
        using var v = new Viewer(TempFile(Source()));
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*1 \{\s*$"), "source line 1 on the first row");
        v.WaitForRow(1, r => Regex.IsMatch(r, @"^\s*│ +""id"": 1,\s*$"), "a marker on the continuation row");
        // The next record's first row shows its source line.
        long next = v.Map.RangeOf(1).First;
        v.Ui.Key(new Key('j'));
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 1, "scrolled one row");
        Assert.True(next > 1);
        v.Ui.WaitUntil(() => Enumerable.Range(0, 10).Any(r => Regex.IsMatch(v.Ui.Row(r), @"^\s*2 \{\s*$")), "source line 2 on a record's first row");
    }

    [Fact]
    public void Status_RecordNOfM()
    {
        using var v = new Viewer(TempFile(Source()));
        v.WaitForStatus("record 1 / 30");
        Assert.DoesNotContain("line 1 /", v.Status);
        v.Ui.Type(":7");
        v.Ui.Key(Key.Enter);
        v.WaitForStatus("record 7 / 30");
    }

    [Fact]
    public void GoToLine_GoesToSourceLine()
    {
        using var v = new Viewer(TempFile(Source()));
        v.Ui.WaitUntil(() => v.Map.Count == Records && v.Window.Formatted!.Session!.IsComplete, "all records formatted");
        v.Ui.Type(":12");
        v.Ui.Key(Key.Enter);
        long expected = v.Map.FirstLineOfSourceLine(11);
        Assert.True(expected > 11);   // formatted lines, not source lines
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == expected, "source line 12's record on top");
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*12 \{\s*$"), "label 12 on the first row");
    }

    [Fact]
    public void Filter_KeepsWholeRecords()
    {
        using var v = new Viewer(TempFile(Source()));
        v.Ui.WaitUntil(() => v.Map.Count == Records, "all records");
        v.Ui.Type("&\"alias\": \"alpha7\"");
        v.Ui.Key(Key.Enter);
        var (first, lines) = v.Map.RangeOf(6);
        // Only that line matches, yet the whole record is shown: its braces, its other keys, its tags.
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*7 \{\s*$"), "record 7 on top");
        v.WaitForRow(1, r => Regex.IsMatch(r, @"^\s*│ +""id"": 7,\s*$"), "its id");
        v.WaitForRow((int)lines - 2, r => Regex.IsMatch(r, @"^\s*│ +\}\s*$"), "its closing brace");   // the last line is the blank separator
        v.Ui.WaitUntil(() => !v.Window.Current.IsSearching && v.Window.Current.IsFiltered, "the filter's first run");
        Assert.Equal(first, v.Window.Current.TopLine);
        Assert.True(string.IsNullOrWhiteSpace(v.Ui.Row((int)lines)), "no other record");
        v.WaitForStatus(string.Create(CultureInfo.InvariantCulture, $"({lines} lines"));
    }

    [Fact]
    public void FindAll_OneEntryPerRecord()
    {
        using var v = new Viewer(TempFile(Source()), height: 14);
        v.Ui.WaitUntil(() => v.Map.Count == Records, "all records");
        v.Ui.Type("/alpha");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Window.Current.CurrentMatch is not null, "a match");
        v.Ui.Key(new Key('L'));
        // Two matching lines per record, 30 records: 30 entries, labelled with the source line.
        v.Ui.WaitUntil(() => v.Ui.Row(13).Contains("Find all: 30 lines", StringComparison.Ordinal)
            && !v.Ui.Row(13).Contains("searching", StringComparison.Ordinal), "30 entries");
        Assert.StartsWith("1: ", v.Ui.Row(0), StringComparison.Ordinal);
        v.Ui.WaitUntil(() => v.Ui.Row(0).Contains("\"name\": \"alpha1\"", StringComparison.Ordinal), "the first matching line as preview");
        Assert.StartsWith("2: ", v.Ui.Row(1), StringComparison.Ordinal);
        v.Ui.Key(new Key('j'));
        v.Ui.Key(Key.Enter);
        // Enter goes to the entry's line (record 2's first matching line, the name), not to a source line.
        long name = v.Map.FirstLineOfSourceLine(1) + 2;
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == name, "record 2's name line on top");
    }

    [Fact]
    public void Follow_AppendedRecordsAppear()
    {
        string path = TempFile(Source());
        using var v = new Viewer(path, monitor: true);
        v.Ui.WaitUntil(() => v.Map.Count == Records, "all records");
        v.Ui.Key(new Key('F'));
        v.WaitForStatus("FOLLOW");

        File.AppendAllText(path, Record(31) + Record(32));

        string text = "";
        v.Ui.WaitUntil(() =>
        {
            text = v.Ui.Screen();
            return text.Contains("\"id\": 32,", StringComparison.Ordinal) && Regex.IsMatch(v.Ui.Row(v.StatusRow - 1), @"^\s*│ +\}\s*$");
        }, "record 32 on the last rows");
        Assert.True(v.Map.Count == 32, $"{v.Map.Count} records");
        v.WaitForStatus("/ 32");
        Assert.Contains("FOLLOW", v.Status);
    }
}
