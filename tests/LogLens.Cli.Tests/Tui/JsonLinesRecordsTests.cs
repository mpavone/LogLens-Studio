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

        public LogDocument SourceDocument => _doc;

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
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*1 ▾ \{\s*$"), "source line 1 on the first row");
        v.WaitForRow(1, r => Regex.IsMatch(r, @"^\s*│ +""id"": 1,\s*$"), "a marker on the continuation row");
        // The next record's first row shows its source line.
        long next = v.Map.RangeOf(1).First;
        v.Ui.Key(new Key('j'));
        v.Ui.WaitUntil(() => v.Window.Current.TopLine == 1, "scrolled one row");
        Assert.True(next > 1);
        v.Ui.WaitUntil(() => Enumerable.Range(0, 10).Any(r => Regex.IsMatch(v.Ui.Row(r), @"^\s*2 ▾ \{\s*$")), "source line 2 on a record's first row");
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
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*12 ▾ \{\s*$"), "label 12 on the first row");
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

    /// <summary>Waits until the session swapped in a new copy (from <paramref name="oldCopy"/>) and the view shows a
    /// model over it.</summary>
    private static void WaitForRebuild(Viewer v, LogDocument oldCopy)
    {
        v.Ui.WaitUntil(() => !ReferenceEquals(oldCopy, v.Window.Formatted!.Session!.Copy), "the session's new copy");
        v.Ui.WaitUntil(() => ReferenceEquals(v.Window.Current.Document, v.Window.Formatted!.Session!.Copy)
            && ReferenceEquals(v.Window.Formatted.Shown, v.Window.Current), "the view over the new copy");
    }

    [Fact]
    public void Follow_SourceTruncated_ShowsTheNewCopy_StillFollowing()
    {
        string path = TempFile(Source());
        using var v = new Viewer(path, monitor: true);
        v.Ui.WaitUntil(() => v.Map.Count == Records, "all records");
        v.Ui.Key(new Key('F'));
        v.WaitForStatus("FOLLOW");
        var oldCopy = v.Window.Formatted!.Session!.Copy;

        File.WriteAllText(path, "{\"id\":777,\"name\":\"zz\"}\n");   // copytruncate: shorter, new content

        WaitForRebuild(v, oldCopy);
        v.Ui.WaitUntil(() => v.Ui.Screen().Contains("\"id\": 777", StringComparison.Ordinal), "record 777 shown");
        v.WaitForStatus("record 1 / 1");
        Assert.Contains("FOLLOW", v.Status);
        Assert.True(v.Window.Current.Follow);

        // Still live: an appended record shows at the end.
        File.AppendAllText(path, "{\"id\":778,\"name\":\"zz\"}\n");
        v.Ui.WaitUntil(() => v.Ui.Screen().Contains("\"id\": 778", StringComparison.Ordinal), "record 778 shown");
        v.WaitForStatus("/ 2");
    }

    [Fact]
    public void Follow_SourceRotated_ShowsTheNewCopy_StillFollowing()
    {
        string path = TempFile(Source());
        string next = path + ".new";
        try
        {
            using var v = new Viewer(path, monitor: true);
            v.Ui.WaitUntil(() => v.Map.Count == Records, "all records");
            v.Ui.Key(new Key('F'));
            v.WaitForStatus("FOLLOW");
            Assert.True(v.SourceDocument.Follow);   // so the rotation is followed, not taken as a deletion
            var oldCopy = v.Window.Formatted!.Session!.Copy;

            File.WriteAllText(next, "{\"id\":888,\"name\":\"zz\"}\n");
            File.Move(next, path, overwrite: true);   // rotation: a new file under the name

            WaitForRebuild(v, oldCopy);
            // The new file's record, not the old file formatted again.
            v.Ui.WaitUntil(() => v.Ui.Screen().Contains("\"id\": 888", StringComparison.Ordinal), "record 888 shown");
            v.WaitForStatus("record 1 / 1");
            Assert.True(v.Window.Current.Follow);
            Assert.Contains("FOLLOW", v.Status);
            Assert.DoesNotContain("\"id\": 30,", v.Ui.Screen(), StringComparison.Ordinal);   // not the old copy's end

            // Still live on the new file: an appended record shows at the end.
            File.AppendAllText(path, "{\"id\":889,\"name\":\"zz\"}\n");
            v.Ui.WaitUntil(() => v.Ui.Screen().Contains("\"id\": 889", StringComparison.Ordinal), "record 889 shown");
            v.WaitForStatus("/ 2");

            v.Ui.Key(new Key('j'));   // any key stops following: the source stops following too
            v.Ui.WaitUntil(() => !v.Window.Current.Follow, "follow off");
            Assert.False(v.SourceDocument.Follow);
        }
        finally
        {
            File.Delete(next);
        }
    }

    [Fact]
    public void SourceReplaced_KeepsPlaceAndSearch_ErrorMarksOfTheNewCopy()
    {
        // Detected from its first 64 KiB (valid); a bad line after it, marked before the replace.
        static string Padded(int i, string tag) => $"{{\"i\": {i}, \"tag\": \"{tag}\", \"pad\": \"{new string('x', 50)}\"}}\n";
        string before = string.Concat(Enumerable.Range(0, 1200).Select(i => Padded(i, "old"))) + "{bad old\n";
        string after = string.Concat(Enumerable.Range(0, 5).Select(i => Padded(i, "new"))) + "{bad new\n"
            + string.Concat(Enumerable.Range(6, 1300).Select(i => Padded(i, "new")));
        string path = TempFile(before);
        using var v = new Viewer(path, monitor: true);
        v.Ui.WaitUntil(() => v.Window.Formatted!.Session!.IsComplete && v.Window.Current.ErrorLines is { Count: 1 }, "the old error marked");
        v.Ui.Type("/tag");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Window.Current.CurrentMatch is not null, "a match");
        v.Ui.Type(":11");
        v.Ui.Key(Key.Enter);
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*11 ▾ \{\s*$"), "source line 11 on top");
        var oldCopy = v.Window.Formatted!.Session!.Copy;

        File.WriteAllText(path, after);   // rewritten in place: longer, other content

        WaitForRebuild(v, oldCopy);
        v.WaitForRow(0, r => Regex.IsMatch(r, @"^\s*11 ▾ \{\s*$"), "source line 11 still on top");
        v.Ui.WaitUntil(() => v.Ui.Screen().Contains("\"new\"", StringComparison.Ordinal), "the new content");
        Assert.False(v.Window.Current.Follow);
        Assert.Equal("tag", v.Window.Current.CaptureSearchState().Query?.Pattern);
        v.Ui.WaitUntil(() => v.Window.Formatted!.Session!.IsComplete && v.Window.Current.ErrorLines is { Count: 1 }, "the new error marked");
        long error = v.Window.Current.ErrorLines!.Single();
        Assert.StartsWith("⚠ ", v.Window.Current.Document.GetLine(error).Text, StringComparison.Ordinal);
        Assert.True(error < v.Map.FirstLineOfSourceLine(6), $"error line {error}: the new copy's, after source line 5");
    }

    private static (LogDocument Doc, ViewerModel Model, RecordMap Map, string Path) ModelWithRecords(bool[] ended)
    {
        string path = TempFile(string.Concat(Enumerable.Range(0, 100).Select(i => $"line {i}\n")));
        var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        var map = new RecordMap();
        for (int r = 0; r < 3; r++) map.Add(r, r * 10);   // source lines 0..2 at formatted lines 0, 10, 20
        map.UpdateLinesWritten(30);
        var model = new ViewerModel(doc, 5, 80) { Records = map, FormattingEnded = () => ended[0] };
        return (doc, model, map, path);
    }

    [Fact]
    public async Task GoToLine_BeforeFormattingReachesIt_WaitsThenGoesToTheRecord()
    {
        var ct = TestContext.Current.CancellationToken;
        var ended = new[] { false };
        var (doc, model, map, path) = ModelWithRecords(ended);
        try
        {
            await doc.WaitForIndexAsync(ct);
            var go = model.GoToLineAsync(6, ct);   // source line 5: not formatted yet
            await Task.Delay(100, ct);
            Assert.False(go.IsCompleted);
            Assert.Contains(ViewerModel.WaitingForFormattingNotice, model.StatusText, StringComparison.Ordinal);
            Assert.Equal(0, model.TopLine);

            map.Add(3, 30);
            map.Add(5, 50);
            map.UpdateLinesWritten(60);
            await go.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(3000)), ct);

            Assert.Equal(50, model.TopLine);
            Assert.DoesNotContain(ViewerModel.WaitingForFormattingNotice, model.StatusText, StringComparison.Ordinal);
        }
        finally
        {
            model.Dispose();
            doc.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GoToLine_WaitingForFormatting_ScrollCancelsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (doc, model, map, path) = ModelWithRecords([false]);
        try
        {
            await doc.WaitForIndexAsync(ct);
            var go = model.GoToLineAsync(6, ct);
            await Task.Delay(100, ct);
            Assert.Contains(ViewerModel.WaitingForFormattingNotice, model.StatusText, StringComparison.Ordinal);

            model.ScrollLines(1);
            await go.WaitAsync(TimeSpan.FromMilliseconds(TimeBudget.Ms(3000)), ct);
            map.Add(5, 50);   // arrives later: must not move the view
            map.UpdateLinesWritten(60);
            await Task.Delay(150, ct);

            Assert.Equal(1, model.TopLine);
            Assert.DoesNotContain(ViewerModel.WaitingForFormattingNotice, model.StatusText, StringComparison.Ordinal);
        }
        finally
        {
            model.Dispose();
            doc.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GoToLine_AfterFormattingEnded_PastTheEnd_GoesToLastRecord_BlankLineSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var (doc, model, map, path) = ModelWithRecords([true]);
        try
        {
            await doc.WaitForIndexAsync(ct);
            await model.GoToLineAsync(90, ct);
            Assert.Equal(20, model.TopLine);   // the last record's first line
            map.Add(4, 40);                    // source line 3 is no record
            map.UpdateLinesWritten(50);
            await model.GoToLineAsync(4, ct);
            Assert.Contains("Line 4 is not a record", model.StatusText, StringComparison.Ordinal);
        }
        finally
        {
            model.Dispose();
            doc.Dispose();
            File.Delete(path);
        }
    }
}
