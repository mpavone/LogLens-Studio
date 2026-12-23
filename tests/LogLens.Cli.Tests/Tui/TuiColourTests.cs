using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Formatting.Syntax;
using Terminal.Gui.Drawing;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tests.Tui;

public class TuiColourTests
{
    // Row 1: `  "name": "abc",`   key at cols 2-7, string at cols 10-14.
    private const string Json = "{\n  \"name\": \"abc\",\n  \"n\": 12\n}\n";

    private sealed class Viewer : IDisposable
    {
        private readonly TempLog _file;
        private readonly LogDocument _doc;
        public ViewerModel Model { get; }
        public ViewerWindow Window { get; }
        public TuiHarness Ui { get; }

        public Viewer(string text, ColourDepth depth, ISyntaxColorizer? colorizer = null, bool none = false)
        {
            _file = new TempLog(text);
            Ui = new TuiHarness(60, 8);
            _doc = LogDocument.Open(_file.Path, new LogDocumentOptions { MonitorChanges = false });
            Ui.WaitUntil(() => _doc.IsIndexComplete, "the index");
            Model = new ViewerModel(_doc, 7, 60);
            Window = new ViewerWindow(Model, Ui.App);
            Ui.Begin(Window);
            Window.LogView.Depth = depth;
            if (!none) Window.LogView.Colorizer = colorizer ?? new JsonColorizer();
            Ui.WaitUntil(() => Ui.Row(1).TrimStart().Length > 0 && Ui.Row(1)[0] == ' ' && Ui.Row(3).Trim().Length > 0, "the rows");
            Ui.Pump();
        }

        public Attribute Normal => Ui.At(0, 30);

        public void Dispose()
        {
            Ui.Dispose();
            Model.Dispose();
            _doc.Dispose();
            _file.Dispose();
        }
    }

    [Fact]
    public void Json_KeysAndStringsColoured_16()
    {
        using var v = new Viewer(Json, ColourDepth.Sixteen);

        Assert.Equal(new Color(ColorName16.Cyan), v.Ui.At(1, 3).Foreground);
        Assert.Equal(new Color(ColorName16.Green), v.Ui.At(1, 11).Foreground);
        Assert.Equal(new Color(ColorName16.Magenta), v.Ui.At(2, 8).Foreground);
        Assert.Equal(v.Normal.Foreground, v.Ui.At(1, 8).Foreground);   // the colon: punctuation keeps the default
        Assert.Equal(v.Normal.Background, v.Ui.At(1, 3).Background);
    }

    [Fact]
    public void Depth256_UsesIndexedColours()
    {
        using var v = new Viewer(Json, ColourDepth.TwoFiftySix);

        Assert.Equal(TuiPalette.XTerm(153), v.Ui.At(1, 3).Foreground);   // key: #afd7ff
        Assert.Equal(TuiPalette.XTerm(174), v.Ui.At(1, 11).Foreground);  // string: #d78787
        Assert.Equal(new Color(0xaf, 0xd7, 0xff), v.Ui.At(1, 3).Foreground);
        Assert.Equal(TuiPalette.XTerm(248), v.Ui.At(1, 8).Foreground);   // punctuation: grey
    }

    [Fact]
    public void NoColor_DrawsWithoutColours()
    {
        var depth = TuiPalette.Detect("1", "xterm-256color", "truecolor", null, true);
        Assert.Equal(ColourDepth.None, depth);
        using var v = new Viewer(Json, depth);

        for (int row = 0; row < 4; row++)
            for (int col = 0; col < 20; col++)
                Assert.Equal(v.Normal, v.Ui.At(row, col));
    }

    [Theory]
    [InlineData(null, "xterm", null, null, false, "Sixteen")]
    [InlineData(null, "xterm-256color", null, null, false, "Sixteen")]
    [InlineData(null, "xterm-256color", "", null, false, "Sixteen")]
    [InlineData(null, "xterm-256color", "truecolor", null, false, "TwoFiftySix")]
    [InlineData(null, "xterm-256color", "24bit", null, false, "TwoFiftySix")]
    [InlineData(null, "xterm", null, null, true, "TwoFiftySix")]
    [InlineData(null, "xterm", null, ColorCapabilityLevel.Colors256, false, "Sixteen")]
    [InlineData("1", "xterm-256color", "truecolor", null, true, "None")]
    [InlineData(null, "xterm", null, ColorCapabilityLevel.NoColor, false, "None")]
    public void Detect_FromEnvironmentAndDriver(string? noColor, string? term, string? colorTerm,
        ColorCapabilityLevel? level, bool trueColor, string expected) =>
        Assert.Equal(expected, TuiPalette.Detect(noColor, term, colorTerm, level, trueColor).ToString());

    private static string LongComment()
    {
        var sb = new System.Text.StringBuilder("<root>\n  <!--\n");
        for (int i = 0; i < 30; i++) sb.Append("  comment ").Append(i).Append('\n');
        return sb.Append("  -->\n  <a/>\n</root>\n").ToString();
    }

    private static readonly Color CommentColour = new(ColorName16.DarkGray);

    [Fact]
    public void Scroll_IntoMultiLineComment_TopRowStillComment()
    {
        using var v = new Viewer(LongComment(), ColourDepth.Sixteen, new XmlColorizer());
        v.Model.ScrollLines(10);   // not a page: the top row (line 10) is inside the comment, far from its start
        v.Ui.WaitUntil(() => v.Ui.Row(0).Contains("comment 8", StringComparison.Ordinal), "scrolled");
        v.Ui.Pump();
        Assert.Equal(CommentColour, v.Ui.At(0, 4).Foreground);
        Assert.Equal(CommentColour, v.Ui.At(3, 4).Foreground);
    }

    [Fact]
    public void PageDown_InsideMultiLineComment_StaysComment()
    {
        using var v = new Viewer(LongComment(), ColourDepth.Sixteen, new XmlColorizer());
        v.Ui.Key(Key.PageDown);   // contiguous with the previous draw: the end state is carried
        v.Ui.WaitUntil(() => v.Ui.Row(0).Contains("comment 5", StringComparison.Ordinal), "paged");
        v.Ui.Pump();
        Assert.Equal(CommentColour, v.Ui.At(0, 4).Foreground);
        Assert.Equal(CommentColour, v.Ui.At(5, 4).Foreground);
    }

    [Fact]
    public void Matches_StayVisibleOverColours()
    {
        using var v = new Viewer(Json, ColourDepth.Sixteen);

        v.Ui.Key(new Key('/'));
        v.Ui.Type("name");
        v.Ui.Key(Key.Enter);
        v.Ui.WaitUntil(() => v.Model.CurrentMatch is not null && v.Ui.At(1, 3).Style.HasFlag(TextStyle.Reverse), "reverse video");

        var a = v.Ui.At(1, 3);
        Assert.True(a.Style.HasFlag(TextStyle.Reverse));
        Assert.Equal(new Color(ColorName16.Cyan), a.Foreground);   // still the key colour, under the reverse
        Assert.False(v.Ui.At(1, 11).Style.HasFlag(TextStyle.Reverse));
    }

    [Fact]
    public void PlainView_Uncoloured()
    {
        using var v = new Viewer(Json, ColourDepth.TwoFiftySix, none: true);

        for (int row = 0; row < 4; row++)
            for (int col = 0; col < 20; col++)
                Assert.Equal(v.Normal, v.Ui.At(row, col));
    }
}
