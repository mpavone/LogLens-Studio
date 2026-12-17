using System.Text;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using Terminal.Gui.Input;

namespace LogLens.Cli.Tests.Tui;

public class FindAllListTests
{
    private sealed class Screen : IDisposable
    {
        public TempLog File { get; }
        public LogDocument Doc { get; }
        public ViewerModel Model { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }

        public Screen(string text, int width, int height)
        {
            File = new TempLog(text);
            Ui = new TuiHarness(width, height);
            Doc = LogDocument.Open(File.Path, new LogDocumentOptions { MonitorChanges = false });
            Ui.WaitUntil(() => Doc.IsIndexComplete, "the index");
            Model = new ViewerModel(Doc, height - 1, width);
            Window = new ViewerWindow(Model, Ui.App);
            Ui.Begin(Window);
        }

        /// <summary>Searches "err" and opens the list.</summary>
        public void OpenList()
        {
            Ui.Key(new Key('/'));
            Ui.Type("err");
            Ui.Key(Key.Enter);
            Ui.WaitUntil(() => Model.CurrentMatch is not null, "the first match");
            Ui.Key(new Key('L'));
        }

        public void Dispose()
        {
            Ui.Dispose();
            Model.Dispose();
            Doc.Dispose();
            File.Dispose();
        }
    }

    private static string Errors(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(i => $"err {i}\n"));

    [Fact]
    public void Wheel_ScrollsTheListThreeRows()
    {
        using var s = new Screen(Errors(30), 40, 6);   // 5 list rows
        s.OpenList();
        s.Ui.WaitUntil(() => s.Ui.Row(0).StartsWith("1: err 1", StringComparison.Ordinal), "the list");

        s.Ui.Mouse(MouseFlags.WheeledDown, 1, 1);

        s.Ui.WaitUntil(() => s.Ui.Row(0).StartsWith("4: err 4", StringComparison.Ordinal), "the list scrolled");
        s.Ui.Mouse(MouseFlags.WheeledUp, 1, 1);
        Assert.StartsWith("1: err 1", s.Ui.Row(0));
    }

    [Fact]
    public void Keys_MoveAndClose()
    {
        using var s = new Screen(Errors(30), 40, 6);
        s.OpenList();
        s.Ui.WaitUntil(() => s.Ui.Row(0).StartsWith("1: err 1", StringComparison.Ordinal), "the list");

        s.Ui.Key(new Key('G'));
        s.Ui.WaitUntil(() => s.Ui.Row(4).StartsWith("30: err 30", StringComparison.Ordinal), "the last row");
        s.Ui.Key(new Key('g'));
        Assert.StartsWith("1: err 1", s.Ui.Row(0));
        s.Ui.Key(new Key('q'));

        Assert.StartsWith("err 1 ", s.Ui.Row(0));   // closed: the log view again (q did not quit the viewer)
        Assert.DoesNotContain("lines", s.Ui.Row(5));
    }

    [Fact]
    public void LongLine_PreviewIsBoundedAroundTheHit()
    {
        string line = new string('x', 5000) + " err here " + new string('y', 5000) + "\n";
        using var s = new Screen("a\n" + line + "b\n", 60, 5);
        s.OpenList();

        s.Ui.WaitUntil(() => s.Ui.Row(0).Contains("err here", StringComparison.Ordinal), "the preview");
        Assert.StartsWith("2: …", s.Ui.Row(0));
        Assert.Contains("…", s.Ui.Row(0).TrimEnd());
        Assert.True(s.Ui.Row(0).TrimEnd().Length <= 60);
    }
}
