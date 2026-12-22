using LogLens.Core.Formatting.Syntax;

namespace LogLens.Core.Tests.Formatting.Syntax;

public class YamlColorizerTests
{
    private static readonly YamlColorizer Yaml = new();

    /// <summary>The spans of line <paramref name="index"/> as (text, class), after checking the span contract.</summary>
    private static List<(string Text, TokenClass Class)> Spans(string[] lines, int index)
    {
        var spans = Yaml.ColorizeRange(lines, 0, lines.Length)[index];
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
    public void Mapping_KeyColonValue()
    {
        Assert.Equal([("name", TokenClass.Key), (":", TokenClass.Punctuation), ("Anna", TokenClass.String)],
            Spans(["name: Anna"], 0));
    }

    [Fact]
    public void Scalars_NumberLiteralString()
    {
        string[] lines = ["a: 12", "b: -1.5e3", "c: 0x1F", "d: .inf", "e: true", "f: null", "g: ~", "h: 12abc",
            "i: TRUE", "j: -.Inf", "k: .nan", "l: 0o17"];
        string[] values = ["12", "-1.5e3", "0x1F", ".inf", "true", "null", "~", "12abc", "TRUE", "-.Inf", ".nan", "0o17"];
        TokenClass[] expected = [TokenClass.Number, TokenClass.Number, TokenClass.Number, TokenClass.Number,
            TokenClass.Literal, TokenClass.Literal, TokenClass.Literal, TokenClass.String, TokenClass.Literal,
            TokenClass.Number, TokenClass.Number, TokenClass.Number];
        for (int i = 0; i < lines.Length; i++)
            Assert.Equal([(lines[i][..1], TokenClass.Key), (":", TokenClass.Punctuation), (values[i], expected[i])],
                Spans(lines, i));
    }

    [Fact]
    public void QuotedScalars_AndEscapes()
    {
        Assert.Equal([("a", TokenClass.Key), (":", TokenClass.Punctuation), ("\"x \\\" # y\"", TokenClass.String)],
            Spans(["a: \"x \\\" # y\""], 0));
        Assert.Equal([("b", TokenClass.Key), (":", TokenClass.Punctuation), ("'it''s'", TokenClass.String)],
            Spans(["b: 'it''s'"], 0));
        Assert.Equal([("\"q k\"", TokenClass.Key), (":", TokenClass.Punctuation), ("v", TokenClass.String)],
            Spans(["\"q k\": v"], 0));
    }

    [Fact]
    public void Comment_OnlyAfterSpace()
    {
        Assert.Equal([("a", TokenClass.Key), (":", TokenClass.Punctuation), ("b", TokenClass.String),
            ("# c", TokenClass.Comment)], Spans(["a: b # c"], 0));
        Assert.Equal([("a", TokenClass.Key), (":", TokenClass.Punctuation), ("b#c", TokenClass.String)],
            Spans(["a: b#c"], 0));
        Assert.Equal([("# full", TokenClass.Comment)], Spans(["# full"], 0));
    }

    [Fact]
    public void Sequence_AndFlow()
    {
        Assert.Equal([("-", TokenClass.Punctuation), ("x", TokenClass.String)], Spans(["- x"], 0));
        Assert.Equal([("-", TokenClass.Punctuation), ("[", TokenClass.Punctuation), ("1", TokenClass.Number),
            (",", TokenClass.Punctuation), ("two", TokenClass.String), (",", TokenClass.Punctuation),
            ("{", TokenClass.Punctuation), ("k", TokenClass.Key), (":", TokenClass.Punctuation),
            ("v", TokenClass.String), ("}", TokenClass.Punctuation), ("]", TokenClass.Punctuation)],
            Spans(["- [1, two, {k: v}]"], 0));
    }

    [Fact]
    public void AnchorsAliasesTags()
    {
        Assert.Equal([("base", TokenClass.Key), (":", TokenClass.Punctuation), ("&b", TokenClass.ElementName),
            ("{", TokenClass.Punctuation), ("x", TokenClass.Key), (":", TokenClass.Punctuation),
            ("1", TokenClass.Number), ("}", TokenClass.Punctuation)], Spans(["base: &b {x: 1}"], 0));
        Assert.Equal([("use", TokenClass.Key), (":", TokenClass.Punctuation), ("*b", TokenClass.ElementName)],
            Spans(["use: *b"], 0));
        Assert.Equal([("t", TokenClass.Key), (":", TokenClass.Punctuation), ("!!str", TokenClass.ElementName),
            ("12", TokenClass.String)], Spans(["t: !!str 12"], 0));
        Assert.Equal([("u", TokenClass.Key), (":", TokenClass.Punctuation), ("!custom", TokenClass.ElementName),
            ("x", TokenClass.String)], Spans(["u: !custom x"], 0));
    }

    [Fact]
    public void DocumentMarkers_AndDirectives()
    {
        string[] lines = ["%YAML 1.2", "---", "...", "--- # c"];
        Assert.Equal([("%YAML 1.2", TokenClass.Punctuation)], Spans(lines, 0));
        Assert.Equal([("---", TokenClass.Punctuation)], Spans(lines, 1));
        Assert.Equal([("...", TokenClass.Punctuation)], Spans(lines, 2));
        Assert.Equal([("---", TokenClass.Punctuation), ("# c", TokenClass.Comment)], Spans(lines, 3));
    }

    [Fact]
    public void BlockScalar_ContentLooksLikeYaml_IsString()
    {
        string[] lines = ["script: |", "  a: b", "  - x", "  # not a comment", "", "  end", "next: 1"];
        Assert.Equal([("script", TokenClass.Key), (":", TokenClass.Punctuation), ("|", TokenClass.Punctuation)],
            Spans(lines, 0));
        Assert.Equal([("a: b", TokenClass.String)], Spans(lines, 1));
        Assert.Equal([("- x", TokenClass.String)], Spans(lines, 2));
        Assert.Equal([("# not a comment", TokenClass.String)], Spans(lines, 3));
        Assert.Empty(Spans(lines, 4));
        Assert.Equal([("end", TokenClass.String)], Spans(lines, 5));
        Assert.Equal([("next", TokenClass.Key), (":", TokenClass.Punctuation), ("1", TokenClass.Number)],
            Spans(lines, 6));
    }

    [Fact]
    public void BlockScalar_FoldedWithIndicators()
    {
        string[] lines = ["k: >-2", "    text", "k2: v"];
        Assert.Equal([("k", TokenClass.Key), (":", TokenClass.Punctuation), (">-2", TokenClass.Punctuation)],
            Spans(lines, 0));
        Assert.Equal([("text", TokenClass.String)], Spans(lines, 1));
        Assert.Equal(TokenClass.Key, Spans(lines, 2)[0].Class);
    }

    [Fact]
    public void BlockScalar_ParentIndentIsTheKeyColumn()
    {
        string[] lines = ["- run: |", "    x", "  shell: bash", "- - k: |", "      y", "    j: 1"];
        Assert.Equal([("x", TokenClass.String)], Spans(lines, 1));
        Assert.Equal([("shell", TokenClass.Key), (":", TokenClass.Punctuation), ("bash", TokenClass.String)],
            Spans(lines, 2));
        Assert.Equal([("y", TokenClass.String)], Spans(lines, 4));
        Assert.Equal([("j", TokenClass.Key), (":", TokenClass.Punctuation), ("1", TokenClass.Number)], Spans(lines, 5));
    }

    [Fact]
    public void ExplicitKey_VerbatimTag_AndSingleQuotedMultiLine()
    {
        Assert.Equal([("?", TokenClass.Punctuation), ("long key", TokenClass.Key)], Spans(["? long key"], 0));
        Assert.Equal([("a", TokenClass.Key), (":", TokenClass.Punctuation),
            ("!<tag:yaml.org,2002:str>", TokenClass.ElementName), ("12", TokenClass.String)],
            Spans(["a: !<tag:yaml.org,2002:str> 12"], 0));
        string[] lines = ["a: 'one", "  two'", "b: 1"];
        Assert.Equal([("a", TokenClass.Key), (":", TokenClass.Punctuation), ("'one", TokenClass.String)],
            Spans(lines, 0));
        Assert.Equal([("two'", TokenClass.String)], Spans(lines, 1));
        Assert.Equal(TokenClass.Key, Spans(lines, 2)[0].Class);
    }

    [Fact]
    public void BlockHeader_WithTrailingComment()
    {
        string[] lines = ["k: | # c", "  text", "n: 1"];
        Assert.Equal([("k", TokenClass.Key), (":", TokenClass.Punctuation), ("|", TokenClass.Punctuation),
            ("# c", TokenClass.Comment)], Spans(lines, 0));
        Assert.Equal([("text", TokenClass.String)], Spans(lines, 1));
        Assert.Equal(TokenClass.Key, Spans(lines, 2)[0].Class);
    }

    [Fact]
    public void MultiLineDoubleQuoted_ContinuesAsString()
    {
        string[] lines = ["a: \"one", "  two\"", "b: 1"];
        Assert.Equal([("two\"", TokenClass.String)], Spans(lines, 1));
        Assert.Equal([("b", TokenClass.Key), (":", TokenClass.Punctuation), ("1", TokenClass.Number)], Spans(lines, 2));
    }

    [Fact]
    public void LookBack_FromMiddleOfBlockScalar()
    {
        var doc = new List<string> { "k: |" };
        for (int i = 0; i < 50; i++) doc.Add("  x: y");
        doc.Add("z: 1");

        var middle = Yaml.ColorizeRange(doc, 30, 1)[0];
        Assert.Equal([new ColorSpan(2, 4, TokenClass.String)], middle);
        var last = Yaml.ColorizeRange(doc, 51, 1)[0];
        Assert.Equal(TokenClass.Key, last[0].Class);
    }

    [Fact]
    public void LookBack_BeyondLimit_LeavesLineUncoloured()
    {
        var doc = new List<string> { "k: |" };
        for (int i = 0; i < 1200; i++) doc.Add("  say \"hi\" there");

        Assert.Empty(Yaml.ColorizeRange(doc, 1100, 1)[0]);
    }

    [Fact]
    public void ErrorPrefixLine_IsOneErrorSpan()
    {
        var spans = Yaml.ColorizeRange(["⚠ x"], 0, 1)[0];
        Assert.Equal([new ColorSpan(0, 3, TokenClass.Error)], spans);
    }

    [Fact]
    public void Spans_AreSortedNonOverlappingAndInside()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "Formatting", "Data", "yaml");
        var files = Directory.GetFiles(dir, "*.yaml");
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            string[] lines = File.ReadAllLines(file);
            var all = Yaml.ColorizeRange(lines, 0, lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                AssertWellFormed(all[i], lines[i]);
                AssertWellFormed(Yaml.ColorizeRange(lines, i, 1)[0], lines[i]);
            }
        }
    }
}
