namespace LogLens.Core.Formatting.Syntax;

/// <summary>
/// Colours the XML formatter's output: punctuation (<c>&lt;</c>, <c>&lt;/</c>, <c>&gt;</c>, <c>/&gt;</c>,
/// <c>=</c>, <c>&lt;?</c>, <c>?&gt;</c>, <c>&lt;!</c>), element names (also a PI target and <c>DOCTYPE</c>), attribute
/// names and values, comments, and CDATA sections as strings; text content stays uncoloured. Constructs spanning
/// lines: comments, CDATA, processing instructions, the DOCTYPE and tags (attributes as written, values with line
/// breaks). Text that is not formatter output (the raw rest after an error line) is coloured best effort.
/// </summary>
public sealed class XmlColorizer : SyntaxColorizer
{
    private const int Content = 0;
    private const int Comment = 1;
    private const int CData = 2;
    private const int Pi = 3;
    private const int Doctype = 4;
    private const int Subset = 5;           // the DOCTYPE's internal subset, [ … ]
    private const int Tag = 6;
    private const int DoubleQuoted = 7;     // an attribute value in a tag
    private const int SingleQuoted = 8;

    /// <summary>Lexer-free: a construct opener or closer, a tag left open (no <c>&gt;</c> after the last
    /// <c>&lt;</c>) or an odd number of either quote (a value left open or closed here).</summary>
    private protected override bool HasMarker(string text)
    {
        if (text.Contains("<!", StringComparison.Ordinal) || text.Contains("<?", StringComparison.Ordinal)
            || text.Contains("-->", StringComparison.Ordinal) || text.Contains("]]>", StringComparison.Ordinal)
            || text.Contains("?>", StringComparison.Ordinal))
            return true;
        int lt = text.LastIndexOf('<');
        if (lt >= 0 && text.IndexOf('>', lt) < 0) return true;
        ReadOnlySpan<char> span = text;
        return (span.Count('"') & 1) != 0 || (span.Count('\'') & 1) != 0;
    }

    private protected override bool LooksOutside(string text)
    {
        int i = FirstNonSpace(text);
        return i < text.Length && text[i] == '<';
    }

    private protected override int Lex(string text, int state, List<ColorSpan>? spans)
    {
        int i = 0, n = text.Length;
        while (i < n)
        {
            switch (state)
            {
                case Comment:
                    i = Closed(text, i, "-->", TokenClass.Comment, spans, ref state);
                    break;
                case CData:
                    i = Closed(text, i, "]]>", TokenClass.String, spans, ref state);
                    break;
                case DoubleQuoted or SingleQuoted:
                    i = QuotedEnd(text, i, state == DoubleQuoted ? '"' : '\'', TokenClass.AttributeValue, spans,
                        out bool closed);
                    if (closed) state = Tag;
                    break;
                case Tag or Pi:
                    i = InTag(text, i, spans, ref state);
                    break;
                case Doctype or Subset:
                    i = InDoctype(text, i, spans, ref state);
                    break;
                default:
                    i = InContent(text, i, spans, ref state);
                    break;
            }
        }
        return state;
    }

    private static int InContent(string text, int i, List<ColorSpan>? spans, ref int state)
    {
        int lt = text.IndexOf('<', i);
        if (lt < 0) return text.Length;
        ReadOnlySpan<char> rest = text.AsSpan(lt);
        if (rest.StartsWith("<!--"))
        {
            state = Comment;
            return Closed(text, lt, "-->", TokenClass.Comment, spans, ref state, skip: 4);
        }
        if (rest.StartsWith("<![CDATA["))
        {
            state = CData;
            return Closed(text, lt, "]]>", TokenClass.String, spans, ref state, skip: 9);
        }
        if (rest.StartsWith("<?") || rest.StartsWith("<!") || rest.StartsWith("</"))
        {
            Add(spans, lt, 2, TokenClass.Punctuation);
            state = rest[1] == '?' ? Pi : rest[1] == '!' ? Doctype : Tag;
            return Name(text, lt + 2, TokenClass.ElementName, spans);
        }
        if (rest.Length > 1 && IsNameStart(rest[1]))
        {
            Add(spans, lt, 1, TokenClass.Punctuation);
            state = Tag;
            return Name(text, lt + 1, TokenClass.ElementName, spans);
        }
        return lt + 1;   // a lone '<': not formatter output
    }

    /// <summary>Inside a tag or processing instruction: attribute names, <c>=</c>, quoted values, the closer.</summary>
    private static int InTag(string text, int i, List<ColorSpan>? spans, ref int state)
    {
        char c = text[i];
        if (state == Pi && c == '?' && At(text, i + 1, '>') || state == Tag && c == '/' && At(text, i + 1, '>'))
        {
            Add(spans, i, 2, TokenClass.Punctuation);
            state = Content;
            return i + 2;
        }
        if (state == Tag && c == '>')
        {
            Add(spans, i, 1, TokenClass.Punctuation);
            state = Content;
            return i + 1;
        }
        if (c == '=')
        {
            Add(spans, i, 1, TokenClass.Punctuation);
            return i + 1;
        }
        if (c is '"' or '\'')
        {
            int end = QuotedEnd(text, i + 1, c, TokenClass.AttributeValue, spans, out bool closed, from: i);
            if (!closed && state == Tag) state = c == '"' ? DoubleQuoted : SingleQuoted;
            return end;
        }
        if (IsNameStart(c)) return Name(text, i, TokenClass.AttributeName, spans);
        return i + 1;
    }

    /// <summary>Inside the DOCTYPE: quoted literals as strings, the internal subset skipped, the closing <c>&gt;</c>.</summary>
    private static int InDoctype(string text, int i, List<ColorSpan>? spans, ref int state)
    {
        char c = text[i];
        if (c is '"' or '\'') return QuotedEnd(text, i + 1, c, TokenClass.String, spans, out _, from: i);
        if (state == Doctype && c == '[') state = Subset;
        else if (state == Subset && c == ']') state = Doctype;
        else if (state == Doctype && c == '>')
        {
            Add(spans, i, 1, TokenClass.Punctuation);
            state = Content;
        }
        return i + 1;
    }

    /// <summary>A construct closed by <paramref name="closer"/>: one span from <paramref name="start"/> to just past
    /// the closer (state back to content) or to the line end.</summary>
    private static int Closed(string text, int start, string closer, TokenClass tokenClass, List<ColorSpan>? spans,
        ref int state, int skip = 0)
    {
        int close = text.IndexOf(closer, start + skip, StringComparison.Ordinal);
        int end = close < 0 ? text.Length : close + closer.Length;
        Add(spans, start, end - start, tokenClass);
        if (close >= 0) state = Content;
        return end;
    }

    /// <summary>A quoted run from <paramref name="from"/> (default <paramref name="i"/>) up to and including the
    /// closing <paramref name="quote"/> searched from <paramref name="i"/>, or to the line end.</summary>
    private static int QuotedEnd(string text, int i, char quote, TokenClass tokenClass, List<ColorSpan>? spans,
        out bool closed, int from = -1)
    {
        int close = text.IndexOf(quote, i);
        closed = close >= 0;
        int end = closed ? close + 1 : text.Length;
        int start = from < 0 ? i : from;
        Add(spans, start, end - start, tokenClass);
        return end;
    }

    private static int Name(string text, int i, TokenClass tokenClass, List<ColorSpan>? spans)
    {
        int end = i;
        while (end < text.Length && IsNameChar(text[end])) end++;
        Add(spans, i, end - i, tokenClass);
        return end;
    }

    private static bool At(string text, int i, char c) => i < text.Length && text[i] == c;

    private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c is '_' or ':' || c > 0x7F;

    private static bool IsNameChar(char c) => IsNameStart(c) || char.IsAsciiDigit(c) || c is '-' or '.';
}
