using System.Diagnostics;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Text;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting.Syntax;

public class ColorizerTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };
    private static readonly JsonColorizer Json = new();
    private static readonly XmlColorizer Xml = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The spans of line <paramref name="index"/> as (text, class), after checking the span contract.</summary>
    private static List<(string Text, TokenClass Class)> Spans(ISyntaxColorizer colorizer, string[] lines, int index)
    {
        var spans = colorizer.Colorize(lines, index);
        AssertWellFormed(spans, lines[index]);
        return spans.Select(s => (lines[index].Substring(s.Start, s.Length), s.Class)).ToList();
    }

    private static void AssertWellFormed(IReadOnlyList<ColorSpan> spans, string text)
    {
        int end = 0;
        foreach (var span in spans)
        {
            Assert.True(span.Length > 0, "empty span");
            Assert.True(span.Start >= end, "spans overlap or are unsorted");
            end = span.Start + span.Length;
            Assert.True(end <= text.Length, "span beyond the text");
        }
    }

    [Fact]
    public void JsonColorizer_Classes()
    {
        string[] lines = ["{", "  \"id\": 5,", "  \"s\": \"x\",", "  \"l\": [", "  true", "  null, -1.5e3", "  ]", "}"];

        Assert.Equal([("\"id\"", TokenClass.Key), (":", TokenClass.Punctuation), ("5", TokenClass.Number),
            (",", TokenClass.Punctuation)], Spans(Json, lines, 1));
        Assert.Contains(("\"s\"", TokenClass.Key), Spans(Json, lines, 2));
        Assert.Contains(("\"x\"", TokenClass.String), Spans(Json, lines, 2));
        Assert.Equal([("\"l\"", TokenClass.Key), (":", TokenClass.Punctuation), ("[", TokenClass.Punctuation)],
            Spans(Json, lines, 3));
        Assert.Equal([("true", TokenClass.Literal)], Spans(Json, lines, 4));
        Assert.Equal([("null", TokenClass.Literal), (",", TokenClass.Punctuation), ("-1.5e3", TokenClass.Number)],
            Spans(Json, lines, 5));
        Assert.Equal([("}", TokenClass.Punctuation)], Spans(Json, lines, 7));
    }

    [Fact]
    public void JsonColorizer_StringWithEscapesAndColon_IsOneToken()
    {
        string[] lines = ["  \"a\\\"b:\": \"c\\\\\" // note"];

        Assert.Equal([("\"a\\\"b:\"", TokenClass.Key), (":", TokenClass.Punctuation), ("\"c\\\\\"", TokenClass.String),
            ("// note", TokenClass.Comment)], Spans(Json, lines, 0));
    }

    [Fact]
    public void XmlColorizer_Classes()
    {
        string[] lines = ["<r>", "  <b a=\"1\" c='2'>t</b>", "  <e/>", "</r>"];

        var b = Spans(Xml, lines, 1);
        Assert.Equal([("<", TokenClass.Punctuation), ("b", TokenClass.ElementName), ("a", TokenClass.AttributeName),
            ("=", TokenClass.Punctuation), ("\"1\"", TokenClass.AttributeValue), ("c", TokenClass.AttributeName),
            ("=", TokenClass.Punctuation), ("'2'", TokenClass.AttributeValue), (">", TokenClass.Punctuation),
            ("</", TokenClass.Punctuation), ("b", TokenClass.ElementName), (">", TokenClass.Punctuation)], b);
        Assert.Equal([("<", TokenClass.Punctuation), ("e", TokenClass.ElementName), ("/>", TokenClass.Punctuation)],
            Spans(Xml, lines, 2));
    }

    [Fact]
    public void XmlColorizer_CommentCdataPiDoctype()
    {
        string[] lines = ["<?xml version=\"1.0\"?>", "<!DOCTYPE r>", "<r>", "  <!-- c -->", "  <![CDATA[<x>]]>", "</r>"];

        Assert.Equal(("<?", TokenClass.Punctuation), Spans(Xml, lines, 0)[0]);
        Assert.Equal(("xml", TokenClass.ElementName), Spans(Xml, lines, 0)[1]);
        Assert.Equal(("?>", TokenClass.Punctuation), Spans(Xml, lines, 0)[^1]);
        Assert.Contains(("DOCTYPE", TokenClass.ElementName), Spans(Xml, lines, 1));
        Assert.Equal([("<!-- c -->", TokenClass.Comment)], Spans(Xml, lines, 3));
        Assert.Equal([("<![CDATA[<x>]]>", TokenClass.String)], Spans(Xml, lines, 4));
    }

    [Fact]
    public void Colorizer_MultiLineComment_FromState()
    {
        string[] json = ["[", "  1, /* a", "   \"b\": true", "   c */ ", "  2", "]"];
        Assert.Equal([("   \"b\": true", TokenClass.Comment)], Spans(Json, json, 2));
        Assert.Equal([("   c */", TokenClass.Comment)], Spans(Json, json, 3));
        Assert.Equal([("2", TokenClass.Number)], Spans(Json, json, 4));

        string[] xml = ["<r>", "  <!-- old:", "<b>x</b>", "-->", "  <c/>", "</r>"];
        Assert.Equal([("<b>x</b>", TokenClass.Comment)], Spans(Xml, xml, 2));
        Assert.Equal([("-->", TokenClass.Comment)], Spans(Xml, xml, 3));
        Assert.Contains(("c", TokenClass.ElementName), Spans(Xml, xml, 4));
    }

    [Fact]
    public void XmlColorizer_MultiLineTagAndValue_FromState()
    {
        string[] lines = ["<r>", "  <a b=\"1", "two\"", "   c='3'>t</a>", "</r>"];

        Assert.Equal([("two\"", TokenClass.AttributeValue)], Spans(Xml, lines, 2));
        Assert.Equal([("c", TokenClass.AttributeName), ("=", TokenClass.Punctuation), ("'3'", TokenClass.AttributeValue),
            (">", TokenClass.Punctuation), ("</", TokenClass.Punctuation), ("a", TokenClass.ElementName),
            (">", TokenClass.Punctuation)], Spans(Xml, lines, 3));
    }

    [Fact]
    public void Colorizer_BeyondMaxBackLines_Uncoloured()
    {
        string[] json = ["[", "  1, /* long"];
        json = [.. json, .. Enumerable.Repeat("   comment text", ISyntaxColorizer.MaxBackLines + 10), "*/", "]"];
        Assert.Equal([("   comment text", TokenClass.Comment)], Spans(Json, json, ISyntaxColorizer.MaxBackLines));
        Assert.Empty(Json.Colorize(json, ISyntaxColorizer.MaxBackLines + 5));

        string[] xml = ["<r>", "<!--"];
        xml = [.. xml, .. Enumerable.Repeat("comment text", ISyntaxColorizer.MaxBackLines + 10), "-->", "</r>"];
        Assert.Equal([("comment text", TokenClass.Comment)], Spans(Xml, xml, ISyntaxColorizer.MaxBackLines));
        Assert.Empty(Xml.Colorize(xml, ISyntaxColorizer.MaxBackLines + 5));
    }

    [Fact]
    public void Colorizer_LongDocumentWithoutConstructs_IsColoured()
    {
        string[] json = ["[", .. Enumerable.Repeat("  1,", 3 * ISyntaxColorizer.MaxBackLines), "]"];
        Assert.Equal([("1", TokenClass.Number), (",", TokenClass.Punctuation)], Spans(Json, json, json.Length - 2));

        string[] xml = ["<r>", .. Enumerable.Repeat("  <a>1</a>", 3 * ISyntaxColorizer.MaxBackLines), "</r>"];
        Assert.Contains(("a", TokenClass.ElementName), Spans(Xml, xml, xml.Length - 2));
    }

    [Fact]
    public void ErrorLine_IsErrorSpan()
    {
        string error = new FormatError(0, 3, "unexpected '}'").ToLineText("JSON");
        string[] lines = ["{", error, "}}} raw \"x\": 1"];

        Assert.Equal([(error, TokenClass.Error)], Spans(Json, lines, 1));
        Assert.Equal([(error, TokenClass.Error)], Spans(Xml, lines, 1));
        Spans(Json, lines, 2);   // raw text after an error: best effort, well-formed spans
        Spans(Xml, lines, 2);
    }

    [Theory]
    [InlineData("\"unterminated")]
    [InlineData("<a b=\"")]
    [InlineData("<!-- x")]
    [InlineData("<![CDATA[")]
    [InlineData("<")]
    [InlineData("</")]
    [InlineData("/")]
    [InlineData("&amp; <? ")]
    [InlineData("]]> --> ?> */ \\")]
    public void Colorizers_ArbitraryText_NeverThrow(string text)
    {
        string[] lines = [text, text, "x"];
        for (int i = 0; i < lines.Length; i++)
        {
            Spans(Json, lines, i);
            Spans(Xml, lines, i);
        }
    }

    [Fact]
    public async Task Colorize_Document_MatchesLines()
    {
        string[] lines = ["[", "  1, /* a", "   b */", "  \"s\"", "]"];
        using var file = TempFile.WithText(string.Join("\n", lines) + "\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        await doc.WaitForIndexAsync(Ct);

        for (int i = 0; i < lines.Length; i++)
            Assert.Equal(Json.Colorize(lines, i), Json.Colorize(doc, i, lines[i]));
        Assert.Equal([new ColorSpan(0, 7, TokenClass.Comment)], Json.Colorize(doc, 2, lines[2]));
    }

    [Fact]
    public void ColorizeRange_MatchesSingleLines()
    {
        string[] lines = ["<r>", "  <!-- a", "<b>x</b>", "-->", "  <a b=\"1", "two\"", "   c='3'>t</a>",
            new FormatError(0, 1, "bad").ToLineText("XML"), "raw <x>", "</r>"];

        var range = Xml.ColorizeRange(lines, 1, lines.Length - 1);
        Assert.Equal(lines.Length - 1, range.Count);
        for (int k = 0; k < range.Count; k++) Assert.Equal(Xml.Colorize(lines, k + 1), range[k]);
    }

    [Fact]
    public void ColorizeRange_UnknownStart_ColoursFromTheFirstAnchor()
    {
        string[] lines = ["<r>", "<!--", .. Enumerable.Repeat("text", ISyntaxColorizer.MaxBackLines + 10), "-->",
            "  <?pi x?>", "  <a/>", "</r>"];
        int first = lines.Length - 5;

        var range = Xml.ColorizeRange(lines, first, 5);
        Assert.Empty(range[0]);                                     // inside the comment, beyond the look-back
        Assert.Empty(range[1]);                                     // "-->" does not look like an anchor
        Assert.Contains(new ColorSpan(4, 2, TokenClass.ElementName), range[2]);   // "  <?pi x?>" anchors
        Assert.Contains(new ColorSpan(3, 1, TokenClass.ElementName), range[3]);
        for (int k = 0; k < range.Count; k++) Assert.Equal(Xml.Colorize(lines, first + k), range[k]);
    }

    [Fact]
    public void XmlColorizer_FalseAnchorInsideCdata_IsBestEffort()
    {
        // Documented limit: a continuation line of a multi-line CDATA (or comment) holding XML that starts with '<'
        // and contains a marker ("<?", "<!", "]]>") looks like formatter output starting outside, so lines from it on
        // are coloured as markup until the construct ends.
        string[] lines = ["<r>", "  <![CDATA[", "inner text", "<?xml version=\"1.0\"?>", "<inner/>", "]]>", "</r>"];

        Assert.Equal([("inner text", TokenClass.String)], Spans(Xml, lines, 2));
        Assert.Contains(("inner", TokenClass.ElementName), Spans(Xml, lines, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColorizeRange_Viewport_WithinBudget(bool xml)
    {
        string body = xml ? "  <item id=\"1\">value</item>" : "  {\"id\": 1, \"v\": \"x\"},";
        string[] lines = [xml ? "<r>" : "[", .. Enumerable.Repeat(body, 5000), xml ? "</r>" : "]"];
        using var file = TempFile.WithText(string.Join("\n", lines) + "\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        ISyntaxColorizer colorizer = xml ? Xml : Json;
        string[] viewport = lines[3000..3060];
        colorizer.ColorizeRange(doc, 2000, viewport);   // warm up (code and the document's block cache)

        var watch = Stopwatch.StartNew();
        var spans = colorizer.ColorizeRange(doc, 3000, viewport);
        watch.Stop();

        Assert.All(spans, s => Assert.NotEmpty(s));
        Assert.True(watch.Elapsed.TotalMilliseconds <= TimeBudget.Ms(5), $"{watch.Elapsed.TotalMilliseconds:F1} ms");
    }

    [Fact]
    public async Task ColorizeRange_TruncatedLine_StateAfterItUnknown()
    {
        // The comment's --> lies past the display cut: after the cut line the state is unknown, so the next line is
        // left uncoloured rather than coloured as comment (spec: uncoloured rather than wrongly coloured).
        string comment = "<!-- " + new string('x', 70_000) + " -->";
        using var file = TempFile.WithText("<r>\n" + comment + "\n<a>\n</r>\n");
        using var doc = LogDocument.Open(file.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        string cut = doc.GetLine(1).Text;
        Assert.True(doc.GetLine(1).IsTruncated);

        var range = Xml.ColorizeRange(doc, 0, ["<r>", cut, "<a>"], [false, true, false], null);

        Assert.Contains(range.Spans[1], s => s.Class == TokenClass.Comment);
        Assert.Null(range.EndStates[1]);
        Assert.Empty(range.Spans[2]);
        // The look-back stops at the cut line too.
        Assert.DoesNotContain(Xml.Colorize(doc, 2, "<a>"), s => s.Class == TokenClass.Comment);
    }

    [Fact]
    public void ColorizeRange_StartState_SkipsTheLookBack()
    {
        string[] lines = ["[", "  1, /* a", "   b */", "  \"s\"", "]"];
        var doc = new CountingLines(lines);
        var first = Json.ColorizeRange(doc, 0, lines[..2], null, null);
        Assert.NotNull(first.EndStates[1]);
        int reads = doc.Reads;

        var rest = Json.ColorizeRange(doc, 2, lines[2..], null, first.EndStates[1]);

        Assert.Equal(reads, doc.Reads);   // no look-back
        Assert.Equal([new ColorSpan(0, 7, TokenClass.Comment)], rest.Spans[0]);
        Assert.Equal(Json.ColorizeRange(lines, 2, 3), rest.Spans);
    }

    /// <summary>Lines in memory; counts line reads.</summary>
    private sealed class CountingLines(string[] lines) : ITextDocument
    {
        public int Reads;
        public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new System.Text.UTF8Encoding(false), 0);
        public long ByteLength => lines.Length * 100L;
        public long LineCount => lines.Length;
        public long IndexedBytes => ByteLength;
        public bool IsIndexComplete => true;
        public LineEnding DominantLineEnding => LineEnding.Lf;
        public long LfCount => LineCount;
        public long CrLfCount => 0;
        public (long Line, long Bytes) LongestLine => (0, 100);
        public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
            TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));
        public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
        {
            Interlocked.Increment(ref Reads);
            if (line < 0 || line >= lines.Length) { text = default; return false; }
            text = new LineText(line, line * 100, line * 100 + lines[line].Length, (line + 1) * 100, lines[line], false);
            return true;
        }
        public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => GetLine(startOffset / 100, maxBytes);
        public long FindNextLineStart(long byteOffset) => byteOffset;
        public long LineAtOffset(long byteOffset) => byteOffset / 100;
        public int ReadBytes(long offset, Span<byte> destination) => 0;
        public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
    }
}
