namespace LogLens.Core.Formatting.Syntax;

/// <summary>
/// Colours the JSON formatter's output: keys, strings, numbers, <c>true</c>/<c>false</c>/<c>null</c>, punctuation and
/// comments. The only construct spanning lines is a block comment; its continuation lines keep the source text.
/// Text that is not formatter output (the raw rest after an error line) is coloured best effort.
/// </summary>
public sealed class JsonColorizer : SyntaxColorizer
{
    private const int Outside = 0;
    private const int InComment = 1;

    private protected override bool HasMarker(string text) =>
        text.Contains("/*", StringComparison.Ordinal) || text.Contains("*/", StringComparison.Ordinal);

    private protected override bool LooksOutside(string text)
    {
        int i = FirstNonSpace(text);
        return i < text.Length && (text[i] is '{' or '}' or '[' or ']' or '"' or '-' or '/' or 't' or 'f' or 'n'
            || char.IsAsciiDigit(text[i]));
    }

    private protected override int Lex(string text, int state, List<ColorSpan>? spans)
    {
        int i = 0, n = text.Length;
        if (state == InComment)
        {
            int close = text.IndexOf("*/", StringComparison.Ordinal);
            if (close < 0)
            {
                Add(spans, 0, n, TokenClass.Comment);
                return InComment;
            }
            i = close + 2;
            Add(spans, 0, i, TokenClass.Comment);
        }
        while (i < n)
        {
            char c = text[i];
            if (c == '"')
            {
                int end = StringEnd(text, i);
                int next = end;
                while (next < n && text[next] is ' ' or '\t') next++;
                Add(spans, i, end - i, next < n && text[next] == ':' ? TokenClass.Key : TokenClass.String);
                i = end;
            }
            else if (c is '{' or '}' or '[' or ']' or ':' or ',')
            {
                Add(spans, i, 1, TokenClass.Punctuation);
                i++;
            }
            else if (c == '/' && i + 1 < n && text[i + 1] == '/')
            {
                Add(spans, i, n - i, TokenClass.Comment);
                return Outside;
            }
            else if (c == '/' && i + 1 < n && text[i + 1] == '*')
            {
                int close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    Add(spans, i, n - i, TokenClass.Comment);
                    return InComment;
                }
                Add(spans, i, close + 2 - i, TokenClass.Comment);
                i = close + 2;
            }
            else if (c == '-' || char.IsAsciiDigit(c))
            {
                int end = i + 1;
                while (end < n && (char.IsAsciiDigit(text[end]) || text[end] is '.' or 'e' or 'E' or '+' or '-')) end++;
                Add(spans, i, end - i, TokenClass.Number);
                i = end;
            }
            else if (char.IsAsciiLetter(c))
            {
                int end = i + 1;
                while (end < n && char.IsAsciiLetterOrDigit(text[end])) end++;
                if (text.AsSpan(i, end - i) is "true" or "false" or "null") Add(spans, i, end - i, TokenClass.Literal);
                i = end;
            }
            else
            {
                i++;
            }
        }
        return Outside;
    }

    /// <summary>The index just past the string starting at <paramref name="start"/> (its closing quote), or the line
    /// end when it does not close on this line.</summary>
    private static int StringEnd(string text, int start)
    {
        for (int i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == '"') return i + 1;
        }
        return text.Length;
    }
}
