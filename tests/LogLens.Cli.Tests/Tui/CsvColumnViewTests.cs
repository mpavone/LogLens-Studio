using System.Globalization;
using System.Text;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Settings;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;

namespace LogLens.Cli.Tests.Tui;

/// <summary>The CSV / TSV column view of the terminal viewer (<c>P</c> on a CSV or TSV file): the pinned bold header,
/// aligned columns, scrolling by column, go to row, search, follow and the way back to the text. Headless; the settings
/// are passed in.</summary>
[Collection(nameof(InterruptHandler))]
public class CsvColumnViewTests
{
    private static string TempFile(string text, string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>"id,name,city", then <paramref name="rows"/> records "i,name{i},city{i}".</summary>
    private static string People(int rows)
    {
        var sb = new StringBuilder("id,name,city\n");
        for (int i = 1; i <= rows; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},name{i},city{i}\n");
        return sb.ToString();
    }

    /// <summary>A file in a <see cref="ViewerWindow"/> on a headless 80 x <paramref name="height"/> screen, switched to
    /// the column view; disposes everything in order and deletes the file.</summary>
    private sealed class Viewer : IDisposable
    {
        private readonly string _path;

        public LogDocument Doc { get; }
        public ViewerModel Source { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }
        public int StatusRow { get; }

        public Viewer(string path, int height = 10, bool monitor = false, bool toggle = true, int width = 80)
        {
            _path = path;
            StatusRow = height - 1;
            Ui = new TuiHarness(width, height);
            Doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = monitor, PollInterval = TimeSpan.FromMilliseconds(50) });
            Ui.WaitUntil(() => Doc.IsIndexComplete, "the index");
            Source = new ViewerModel(Doc, height - 1, width);
            Window = new ViewerWindow(Source, Ui.App, new FormattedViewSettings());
            Ui.Begin(Window);
            if (toggle) Toggle();
        }

        public CsvColumnModel Columns => Window.Columns!;

        public void Toggle()
        {
            Ui.Key(new Key('P'));
            Ui.WaitUntil(() => Window.Columns is { Index.IsComplete: true }, "the column view, indexed");
            // The layout is fixed from the first screen: wait for it to be drawn before any key moves the view.
            Ui.WaitUntil(() => Ui.Row(0).Trim().Length > 0, "the header row drawn");
        }

        public string Status => Ui.Row(StatusRow);

        public string Row(int row) => Ui.Row(row).TrimEnd();

        public void WaitForRow(int row, Func<string, bool> test, string what) =>
            Ui.WaitUntil(() => test(Row(row)), what);

        public void WaitForRow(int row, string text) => WaitForRow(row, r => r == text, $"row {row} '{text}'");

        public void WaitForStatus(string text) =>
            Ui.WaitUntil(() => Status.Contains(text, StringComparison.Ordinal), $"status '{text}'");

        public void Dispose()
        {
            Ui.Dispose();   // the window first: it disposes the column view
            Source.Dispose();
            Doc.Dispose();
            try { File.Delete(_path); } catch (IOException) { }
        }
    }

    [Fact]
    public void Toggle_Csv_HeaderPinnedAndAligned()
    {
        using var v = new Viewer(TempFile(People(100), ".csv"));

        Assert.True(v.Window.IsFormatted);
        // Widths from the header and the first screen (data rows 1-8), at least 4: id 4, name 5, city 5.
        v.WaitForRow(0, "id  │name │city");
        v.WaitForRow(1, "1   │name1│city1");
        v.WaitForRow(8, "8   │name8│city8");
        Assert.True(v.Ui.At(0, 0).Style.HasFlag(TextStyle.Bold));   // the header is bold
        Assert.False(v.Ui.At(1, 0).Style.HasFlag(TextStyle.Bold));
        v.WaitForStatus("row 1 / 100");
        Assert.DoesNotContain("Indexing", v.Status, StringComparison.Ordinal);

        v.Ui.Key(new Key('j'));
        v.Ui.Key(Key.PageDown);   // 8 data rows a page

        v.WaitForRow(1, "10  │name…│city…");   // cut at the first screen's widths
        Assert.Equal("id  │name │city", v.Row(0));   // pinned
        v.WaitForStatus("row 10 / 100");
        Assert.Equal(9, v.Columns.TopRow);

        v.Ui.Key(new Key('&'));   // the CSV filter is a Studio grid feature
        v.WaitForStatus(CsvColumnModel.FilterNotice);
        Assert.Equal("id  │name │city", v.Row(0));
    }

    [Fact]
    public void NoHeader_LetterNames()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 30; i++) sb.Append(CultureInfo.InvariantCulture, $"{10 + i},{20 + i},{30 + i}\n");
        using var v = new Viewer(TempFile(sb.ToString(), ".csv"));

        v.WaitForRow(0, "A   │B   │C");
        v.WaitForRow(1, "10  │20  │30");   // the first record is data
        v.WaitForStatus("row 1 / 30");
        Assert.True(v.Ui.At(0, 0).Style.HasFlag(TextStyle.Bold));
    }

    [Fact]
    public void ColumnView_QuotedLineBreaksAndWideCells()
    {
        string wide = new('w', 100);
        string csv = "id,note,tail\n1,\"line one\nline two\",x\n2," + wide + ",y\n3,short,z\n";
        using var v = new Viewer(TempFile(csv, ".csv"));

        string lineBreak = CsvColumns.Display("\n");
        // A record over two source lines is one row; its line break shows as one glyph. Widths: note capped at 40.
        v.WaitForRow(1, "1   │line one" + lineBreak + "line two" + new string(' ', 23) + "│x");
        v.WaitForRow(2, "2   │" + new string('w', 39) + "…│y");   // cut, not wrapped
        v.WaitForRow(3, "3   │short" + new string(' ', 35) + "│z");
        Assert.Equal("", v.Row(4));
        v.WaitForStatus("row 1 / 3");
    }

    [Fact]
    public void ScrollByColumn()
    {
        // Column 0 is numeric: the first record is taken for the header.
        var sb = new StringBuilder(string.Join(',', Enumerable.Range(0, 20).Select(c => $"col{c}")) + "\n");
        for (int r = 1; r <= 20; r++)
            sb.Append(string.Join(',', Enumerable.Range(0, 20).Select(c => c == 0 ? $"{r:0000000000}" : $"value{r:00}x{c:00}"))).Append('\n');
        using var v = new Viewer(TempFile(sb.ToString(), ".csv"));
        v.WaitForRow(0, r => r.StartsWith("col0      │col1      │", StringComparison.Ordinal), "column 0 first");

        v.Ui.Key(Key.CursorRight);

        v.WaitForRow(0, r => r.StartsWith("col1      │col2      │", StringComparison.Ordinal), "column 1 first");
        v.WaitForRow(1, r => r.StartsWith("value01x01│value01x02│", StringComparison.Ordinal), "its cells");
        Assert.Equal(1, v.Columns.LeftColumn);

        v.Ui.Key(Key.CursorRight);
        v.Ui.Key(Key.CursorLeft);
        v.Ui.Key(Key.CursorLeft);
        v.Ui.Key(Key.CursorLeft);   // stays at the first column

        v.WaitForRow(0, r => r.StartsWith("col0      │", StringComparison.Ordinal), "column 0 first again");
        Assert.Equal(0, v.Columns.LeftColumn);
    }

    [Fact]
    public void GoToRow()
    {
        using var v = new Viewer(TempFile(People(1000), ".csv"));
        v.WaitForRow(1, r => r.StartsWith("1   │", StringComparison.Ordinal), "row 1");

        v.Ui.Type(":500");
        v.Ui.Key(Key.Enter);

        v.WaitForRow(1, r => r.StartsWith("500 │", StringComparison.Ordinal), "row 500 on top");
        v.WaitForStatus("row 500 / 1,000");
        Assert.Equal("id  │name │city", v.Row(0));

        v.Ui.Type("42g");

        v.WaitForRow(1, r => r.StartsWith("42  │", StringComparison.Ordinal), "row 42 on top");
        v.WaitForStatus("row 42 / 1,000");
    }

    [Fact]
    public void Search_MovesToCell()
    {
        var sb = new StringBuilder(string.Join(',', Enumerable.Range(0, 20).Select(c => $"col{c}")) + "\n");
        for (int r = 1; r <= 200; r++)
            sb.Append(string.Join(',', Enumerable.Range(0, 20).Select(c =>
                    c == 0 ? $"{r:00000000000}" : r == 150 && c == 15 ? "a-needle!" : $"value{r:000}x{c:00}")))
              .Append('\n');
        using var v = new Viewer(TempFile(sb.ToString(), ".csv"));
        v.WaitForRow(1, r => r.StartsWith("00000000001│value001x01│", StringComparison.Ordinal), "row 1");

        v.Ui.Type("/needle");
        v.Ui.Key(Key.Enter);

        v.WaitForStatus("row 150 / 200");
        v.Ui.WaitUntil(() => v.Row(0).Contains("col15", StringComparison.Ordinal), "column 15 shown");
        v.WaitForRow(1, r => r.Contains("a-needle!", StringComparison.Ordinal), "row 150's cells drawn");   // read in the background
        string row = v.Row(1);
        int at = row.IndexOf("a-needle!", StringComparison.Ordinal);
        Assert.True(at >= 0, row);
        Assert.True(v.Ui.At(1, at).Style.HasFlag(TextStyle.Reverse));   // the matching cell
        Assert.False(v.Ui.At(1, 0).Style.HasFlag(TextStyle.Reverse));
        Assert.Equal(v.Row(0).IndexOf("col15", StringComparison.Ordinal), at);   // under its header

        v.Ui.Key(new Key('g'));   // away, then n finds it again
        v.WaitForStatus("row 1 / 200");
        v.Ui.Key(new Key('n'));
        v.WaitForStatus("row 150 / 200");
    }

    [Fact]
    public void Follow_AppendsRecords()
    {
        string path = TempFile(People(20), ".csv");
        using var v = new Viewer(path, monitor: true);
        v.WaitForStatus("row 1 / 20");

        v.Ui.Key(new Key('F'));

        v.WaitForStatus("FOLLOW");
        v.WaitForRow(8, r => r.StartsWith("20  │", StringComparison.Ordinal), "the last record at the bottom");

        File.AppendAllText(path, "21,name21,city21\n22,name22,city22\n");

        v.WaitForRow(8, r => r.StartsWith("22  │", StringComparison.Ordinal), "the appended records");
        v.WaitForRow(7, r => r.StartsWith("21  │", StringComparison.Ordinal), "record 21 above");
        v.WaitForStatus("/ 22");
        Assert.Contains("FOLLOW", v.Status);

        v.Ui.Key(new Key('k'));   // any key stops following

        v.Ui.WaitUntil(() => !v.Status.Contains("FOLLOW", StringComparison.Ordinal), "follow off");
        Assert.True(v.Window.IsFormatted);
    }

    [Fact]
    public async Task Follow_SearchMatch_StopsTheDocumentFollowingToo()
    {
        string path = TempFile(People(20), ".csv");
        using var v = new Viewer(path, monitor: true);
        v.WaitForStatus("row 1 / 20");
        v.Ui.Key(new Key('F'));
        v.WaitForStatus("FOLLOW");
        Assert.True(v.Doc.Follow);

        await v.Columns.SearchAsync("name3", backward: false, new SearchOptions(), TestContext.Current.CancellationToken);

        Assert.False(v.Columns.Follow);
        Assert.False(v.Doc.Follow);   // as the Follow setter: the document stops following as well
    }

    [Fact]
    public void Follow_HoldsBackAPartialRecord()
    {
        string path = TempFile(People(20), ".csv");
        using var v = new Viewer(path, monitor: true);
        v.Ui.Key(new Key('F'));
        v.WaitForRow(8, r => r.StartsWith("20  │", StringComparison.Ordinal), "the last record at the bottom");

        File.AppendAllText(path, "21,name21,ci");   // no line break yet
        long length = new FileInfo(path).Length;
        v.Ui.WaitUntil(() => v.Columns.Index is { IsComplete: true } index && index.IndexedBytes == length
            && index.RecordCount == 22, "the partial record indexed");
        v.Ui.Pump();

        Assert.StartsWith("20  │", v.Row(8), StringComparison.Ordinal);   // not shown while it may still change
        v.WaitForStatus("row 13 / 20");

        File.AppendAllText(path, "ty21\n");

        v.WaitForRow(8, r => r == "21  │name…│city…", "the completed record");
        v.WaitForStatus("/ 21");
    }

    [Fact]
    public void LastLineWithoutLineBreak_Shown()
    {
        using var v = new Viewer(TempFile("id,name\n1,alpha\n2,beta", ".csv"));

        v.WaitForRow(2, "2   │beta");   // a static file's last record needs no line break
        v.WaitForStatus("row 1 / 2");
    }

    [Fact]
    public void Back_MapsTopRowToSourceLine()
    {
        // Each record spans two source lines: record r (1-based data row) starts at source line 2r - 1 (0-based).
        var sb = new StringBuilder("id,text\n");
        for (int i = 1; i <= 100; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},\"first {i}\nsecond {i}\"\n");
        using var v = new Viewer(TempFile(sb.ToString(), ".csv"), toggle: false);
        v.Ui.Type(":24");   // source line 23 (0-based): the second line of record 12
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Source.TopLine == 23, "source line 24 on top");

        v.Toggle();

        v.WaitForRow(1, r => r.StartsWith("12  │first 12", StringComparison.Ordinal), "record 12 on top");
        v.WaitForStatus("row 12 / 100");

        v.Ui.Type(":30");
        v.Ui.Key(Key.Enter);
        v.WaitForStatus("row 30 / 100");
        v.Ui.Key(new Key('P'));

        v.Ui.WaitUntil(() => !v.Window.IsFormatted, "the text view");
        v.Ui.WaitUntil(() => v.Source.TopLine == 59, "record 30's first line on top");
        v.WaitForRow(0, "30,\"first 30");
        Assert.Null(v.Window.Columns);
    }

    [Fact]
    public void Tsv()
    {
        using var v = new Viewer(TempFile("id\tname\tnote\n1\talpha\ta,b\n2\tbeta\tc\n", ".tsv"));

        v.WaitForRow(0, "id  │name │note");
        v.WaitForRow(1, "1   │alpha│a,b");   // a comma is text in TSV
        v.WaitForRow(2, "2   │beta │c");
        v.WaitForStatus("row 1 / 2");
    }
}
