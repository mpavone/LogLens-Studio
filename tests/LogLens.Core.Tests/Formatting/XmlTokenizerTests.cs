using System.Text;
using LogLens.Core.Formatting;

namespace LogLens.Core.Tests.Formatting;

public class XmlTokenizerTests
{
    private sealed record Token(XmlTokenKind Kind, string Raw, long Offset, bool Preserve = false);

    private sealed record Result(List<Token> Tokens, string? Error, long ErrorOffset, string Carry, int Pieces);

    /// <summary>Joins the pieces of each token; pieces of one token must be contiguous.</summary>
    private sealed class Collector : IXmlTokenHandler
    {
        private readonly MemoryStream _raw = new();
        private long _offset;
        private bool _open;

        public List<Token> Tokens { get; } = [];
        public int Pieces { get; private set; }

        public void Piece(in XmlPiece piece, ReadOnlySpan<byte> bytes)
        {
            Pieces++;
            Assert.Equal(!_open, piece.First);
            if (piece.First)
            {
                _offset = piece.Offset;
                _raw.SetLength(0);
                _open = true;
            }
            _raw.Write(bytes);
            if (!piece.Last) return;
            Tokens.Add(new Token(piece.Kind, Encoding.UTF8.GetString(_raw.ToArray()), _offset, piece.Preserve));
            _open = false;
        }
    }

    /// <summary>Feeds <paramref name="xml"/> in windows of <paramref name="window"/> bytes, then finishes.</summary>
    private static Result Tokenize(string xml, int window = int.MaxValue)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(xml);
        var collector = new Collector();
        var tokenizer = new XmlTokenizer(collector);
        for (int start = 0; start < bytes.Length; start += window)
        {
            int length = Math.Min(window, bytes.Length - start);
            if (!tokenizer.Feed(bytes.AsSpan(start, length), start, exactOffsets: true))
            {
                long at = tokenizer.ErrorCarry.IsEmpty ? start + tokenizer.ErrorIndex : tokenizer.ErrorOffset;
                return new Result(collector.Tokens, tokenizer.ErrorMessage, at,
                    Encoding.UTF8.GetString(tokenizer.ErrorCarry), collector.Pieces);
            }
        }
        if (!tokenizer.Finish())
        {
            long at = tokenizer.ErrorCarry.IsEmpty ? bytes.Length : tokenizer.ErrorOffset;
            return new Result(collector.Tokens, tokenizer.ErrorMessage, at, Encoding.UTF8.GetString(tokenizer.ErrorCarry),
                collector.Pieces);
        }
        return new Result(collector.Tokens, null, -1, "", collector.Pieces);
    }

    private const string AllKinds =
        "<?xml version=\"1.0\"?>\n<!DOCTYPE r [<!ENTITY x \"a]>b\"><!-- ]> ' --><?p ]>?>]>" +
        "<r a='1' b=\"2>\"><![CDATA[<x>]]]]><?pi d?><!--c--><e />t&amp;\r\n</r >";

    [Fact]
    public void Tokens_AllKinds_RawAndOffsets()
    {
        var result = Tokenize(AllKinds);
        Assert.Null(result.Error);
        Assert.Equal(
        [
            new Token(XmlTokenKind.Declaration, "<?xml version=\"1.0\"?>", 0),
            new Token(XmlTokenKind.Text, "\n", 21),
            new Token(XmlTokenKind.DocType, "<!DOCTYPE r [<!ENTITY x \"a]>b\"><!-- ]> ' --><?p ]>?>]>", 22),
            new Token(XmlTokenKind.StartTag, "<r a='1' b=\"2>\">", 76),
            new Token(XmlTokenKind.CData, "<![CDATA[<x>]]]]>", 92),
            new Token(XmlTokenKind.ProcessingInstruction, "<?pi d?>", 109),
            new Token(XmlTokenKind.Comment, "<!--c-->", 117),
            new Token(XmlTokenKind.EmptyTag, "<e />", 125),
            new Token(XmlTokenKind.Text, "t&amp;\r\n", 130),
            new Token(XmlTokenKind.EndTag, "</r >", 138),
        ], result.Tokens);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(9)]
    public void TokensSplitAcrossWindows_AreTheSame(int window)
    {
        var whole = Tokenize(AllKinds);
        var split = Tokenize(AllKinds, window);
        Assert.Null(split.Error);
        Assert.Equal(whole.Tokens, split.Tokens);
        Assert.True(split.Pieces > whole.Pieces);
    }

    [Fact]
    public void PiNamedLikeTheDeclaration_IsAProcessingInstruction()
    {
        var result = Tokenize("<?xml-stylesheet href='a'?><a/>");
        Assert.Equal(XmlTokenKind.ProcessingInstruction, result.Tokens[0].Kind);
    }

    [Theory]
    [InlineData("<a xml:space=\"preserve\">", true)]
    [InlineData("<a xml:space='preserve' b='1'>", true)]
    [InlineData("<a xml:space=\"default\">", false)]
    [InlineData("<a xml:spaces=\"preserve\">", false)]
    [InlineData("<a space=\"preserve\">", false)]
    [InlineData("<a xml:space=\"preserved\">", false)]
    public void XmlSpacePreserve_IsFlaggedOnTheStartTag(string tag, bool preserve)
    {
        var result = Tokenize(tag + "</a>", window: 3);
        Assert.Null(result.Error);
        Assert.Equal(preserve, result.Tokens[0].Preserve);
    }

    [Fact]
    public void TopLevel_AcceptsASequenceOfDocuments()
    {
        var result = Tokenize("<?xml version=\"1.0\"?>\n<a/>\n<!--x-->\n<?xml version=\"1.0\"?><!DOCTYPE b><b>t</b>\n");
        Assert.Null(result.Error);
        Assert.Equal(2, result.Tokens.Count(t => t.Kind == XmlTokenKind.Declaration));
    }

    [Fact]
    public void EntitiesAndCharacterReferences_AreLeftAsWritten()
    {
        var result = Tokenize("<a x='&lt;&#x41;'>&x;&#65;</a>");
        Assert.Equal("<a x='&lt;&#x41;'>", result.Tokens[0].Raw);
        Assert.Equal("&x;&#65;", result.Tokens[1].Raw);
    }

    [Theory]
    [InlineData("<a><b></a>", 6, "expected </b>, found </a>")]
    [InlineData("<a></a>x", 7, "text outside the root element")]
    [InlineData(" t<a/>", 1, "text outside the root element")]
    [InlineData("<a x>", 4, "unexpected '>', expected '='")]
    [InlineData("<a x=1>", 5, "unexpected '1', expected a quoted value")]
    [InlineData("<a x=\"1\"y=\"2\">", 8, "unexpected 'y', expected whitespace, '/' or '>'")]
    [InlineData("<a \"x\">", 3, "unexpected '\"', expected an attribute name, '/' or '>'")]
    [InlineData("< a>", 0, "unexpected ' ' after '<'")]
    [InlineData("<1>", 0, "unexpected '1' after '<'")]
    [InlineData("<!x>", 0, "unexpected 'x' after '<!'")]
    [InlineData("<a><![CDAT x", 3, "unexpected ' ' after '<!'")]
    [InlineData("</a>", 0, "unexpected </a>")]
    [InlineData("<a></ a>", 3, "unexpected ' ' after '</'")]
    [InlineData("<a/ >", 3, "unexpected ' ', expected '>'")]
    [InlineData("<a></a x>", 7, "unexpected 'x', expected '>'")]
    [InlineData("<a><!DOCTYPE x></a>", 3, "DOCTYPE inside an element")]
    [InlineData("<![CDATA[x]]>", 0, "CDATA outside the root element")]
    [InlineData("<a><![CDATA[x", 13, "unexpected end of input in a CDATA section")]
    [InlineData("<!--x", 5, "unexpected end of input in a comment")]
    [InlineData("<?pi x", 6, "unexpected end of input in a processing instruction")]
    [InlineData("<!DOCTYPE x [", 13, "unexpected end of input in the DOCTYPE")]
    [InlineData("<a x='1", 7, "unexpected end of input in an attribute value")]
    [InlineData("<a x", 4, "unexpected end of input in a tag")]
    [InlineData("<a></a", 3, "unexpected end of input in a tag")]
    [InlineData("<a><", 3, "unexpected end of input in a tag")]
    [InlineData("<a><b>x</b>", 11, "unexpected end of input, <a> not closed")]
    [InlineData("", 0, "unexpected end of input, expected an element")]
    [InlineData("<!--c-->\n", 9, "unexpected end of input, expected an element")]
    public void Errors_ReportWhereAndWhat(string xml, long offset, string message)
    {
        var result = Tokenize(xml);
        Assert.Equal(message, result.Error);
        Assert.Equal(offset, result.ErrorOffset);
    }

    [Fact]
    public void Error_InAnEndTagSplitAcrossWindows_CarriesTheHeldBytes()
    {
        var result = Tokenize("<abc><b></abc>", window: 11);
        Assert.Equal("expected </b>, found </abc>", result.Error);
        Assert.Equal(8, result.ErrorOffset);
        Assert.Equal("</a", result.Carry);
    }

    [Fact]
    public void BytesBeforeAnError_AreAllHandedOut()
    {
        var result = Tokenize("<a><b x='1' y></b></a>", window: 4);
        Assert.Equal("unexpected '>', expected '='", result.Error);
        Assert.Equal(["<a>"], result.Tokens.Select(t => t.Raw));   // "<b x='1' y" went out as an unfinished token
    }

    [Fact]
    public void LongNames_AreComparedInFull()
    {
        string a = new string('n', 100) + "a", b = new string('n', 100) + "b";
        Assert.Null(Tokenize($"<{a}></{a}>").Error);
        var result = Tokenize($"<{a}></{b}>");
        Assert.StartsWith("expected </" + new string('n', 32) + "…>, found </", result.Error);
    }

    [Fact]
    public void Name_LongerThanTheLimit_IsAnError()
    {
        var result = Tokenize("<" + new string('n', XmlTokenizer.MaxNameBytes + 1) + "/>");
        Assert.Equal("name longer than 4,096 bytes", result.Error);
        Assert.Equal(1 + XmlTokenizer.MaxNameBytes, result.ErrorOffset);
    }

    [Fact]
    public void HugeTokens_AreHandedOutInPieces()
    {
        string text = new('t', 10_000);
        var result = Tokenize($"<a v='{text}'><!--{text}-->{text}<![CDATA[{text}]]></a>", window: 1000);
        Assert.Null(result.Error);
        Assert.True(result.Pieces > 40);
        Assert.Equal($"<a v='{text}'>", result.Tokens[0].Raw);
        Assert.Equal(text, result.Tokens[2].Raw);
    }

    [Fact]
    public void InMarkup_TellsWhetherTheInputStopsInsideMarkup()
    {
        var tokenizer = new XmlTokenizer(new Collector());
        Assert.True(tokenizer.Feed("<a><b x='"u8, 0, true));
        Assert.True(tokenizer.InMarkup);
        Assert.True(tokenizer.Feed("1'>text"u8, 9, true));
        Assert.False(tokenizer.InMarkup);
    }

    [Fact]
    public void DocTypeSystemLiteral_MayHoldAGreaterThan()
    {
        var result = Tokenize("<!DOCTYPE x SYSTEM \"a>b\"><x/>");
        Assert.Null(result.Error);
        Assert.Equal(["<!DOCTYPE x SYSTEM \"a>b\">", "<x/>"], result.Tokens.Select(t => t.Raw));
    }

    [Fact]
    public void RootSeen_TellsWhetherAnElementWasRead()
    {
        var tokenizer = new XmlTokenizer(new Collector());
        Assert.True(tokenizer.Feed("<?xml version='1.0'?><!--c-->"u8, 0, true));
        Assert.False(tokenizer.RootSeen);
        Assert.True(tokenizer.Feed("<a>"u8, 29, true));
        Assert.True(tokenizer.RootSeen);
    }
}
