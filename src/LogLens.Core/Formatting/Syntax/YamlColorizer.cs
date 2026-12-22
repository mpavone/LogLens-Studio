using System.Text.RegularExpressions;

namespace LogLens.Core.Formatting.Syntax;

/// <summary>
/// Colours YAML: keys, scalars (strings, numbers, <c>true</c>/<c>false</c>/<c>null</c>), punctuation, comments,
/// anchors, aliases and tags. Constructs spanning lines are block scalars (<c>|</c>, <c>&gt;</c>) and quoted scalars
/// continuing on the next line. State: 0 outside; <c>1 + indent</c> inside a block scalar whose parent line has
/// indentation <c>indent</c> (the column of its key, after any <c>- </c> prefixes); −1 / −2 inside a double / single
/// quoted scalar. Plain multi-line scalars are not tracked. Best effort, as the base class documents: the look-back may
/// anchor on a block-scalar content line that looks like <c>key:</c> and holds a marker.
/// </summary>
public sealed partial class YamlColorizer : SyntaxColorizer
{
    private const int InDouble = -1;
    private const int InSingle = -2;

    /// <summary>Creates a colorizer; it keeps no state, so one instance may be shared by any number of threads.</summary>
    public YamlColorizer()
    {
    }

    [GeneratedRegex(@"^(?:[-+]?[0-9]+|0o[0-7]+|0x[0-9a-fA-F]+|[-+]?(?:\.[0-9]+|[0-9]+(?:\.[0-9]*)?)(?:[eE][-+]?[0-9]+)?|[-+]?\.(?:inf|Inf|INF)|\.(?:nan|NaN|NAN))$")]
    private static partial Regex NumberPattern();

    private protected override bool HasMarker(string text) => text.AsSpan().IndexOfAny("|>\"'") >= 0;

    private protected override bool LooksOutside(string text)
    {
        int n = text.Length, i = FirstNonSpace(text);
        if (i == 0 && (IsMarker(text, "---") || IsMarker(text, "..."))) return true;
        while (i < n && text[i] == '-' && (i + 1 == n || text[i + 1] == ' '))
        {
            i++;
            while (i < n && text[i] == ' ') i++;
        }
        if (i >= n) return false;
        if (text[i] == '#') return true;
        int j = i;
        if (text[i] is '"' or '\'')
        {
            j = ScanQuoted(text, i, text[i] == '"', continued: false, out bool closed);
            if (!closed) return false;
            while (j < n && text[j] == ' ') j++;
            return j < n && text[j] == ':' && (j + 1 == n || text[j + 1] == ' ');
        }
        for (; j < n; j++)
        {
            if (text[j] == ':' && (j + 1 == n || text[j + 1] == ' ')) return j > i;
            if (text[j] == '#' && j > i && text[j - 1] == ' ') return false;
        }
        return false;
    }

    private static bool IsMarker(string text, string marker) =>
        text.StartsWith(marker, StringComparison.Ordinal) && (text.Length == 3 || text[3] is ' ' or '\t');

    private protected override int Lex(string text, int state, List<ColorSpan>? spans)
    {
        int n = text.Length, i = FirstNonSpace(text);
        if (state >= 1)
        {
            if (i == n) return state;   // a blank line stays in the block scalar
            if (i > state - 1)
            {
                Add(spans, i, n - i, TokenClass.String);
                return state;
            }
            state = 0;
        }
        else if (state < 0)
        {
            bool double_ = state == InDouble;
            int end = ScanQuoted(text, i, double_, continued: true, out bool closes);
            Add(spans, i, end - i, TokenClass.String);
            if (!closes) return state;
            i = end;
        }
        if (state == 0 && text.Length > 0 && text[0] == '%')
        {
            Add(spans, 0, n, TokenClass.Punctuation);
            return 0;
        }
        if (state == 0 && i == 0 && (IsMarker(text, "---") || IsMarker(text, "...")))
        {
            Add(spans, 0, 3, TokenClass.Punctuation);
            i = 3;
        }

        int indent = FirstNonSpace(text), flow = 0, result = 0, quotedEnd = -1;
        bool nodeStart = true, noKey = false, explicitKey = false, tagged = false;
        while (i < n)
        {
            char c = text[i];
            if (c is ' ' or '\t') { i++; continue; }
            if (c == '#' && (i == 0 || text[i - 1] is ' ' or '\t'))
            {
                Add(spans, i, n - i, TokenClass.Comment);
                break;
            }
            bool boundary = i + 1 == n || text[i + 1] is ' ' or '\t';
            if (c == '-' && boundary && flow == 0)
            {
                Add(spans, i++, 1, TokenClass.Punctuation);
                nodeStart = true; noKey = false;
            }
            else if (c == '?' && boundary && flow == 0)
            {
                Add(spans, i++, 1, TokenClass.Punctuation);
                nodeStart = true; noKey = false; explicitKey = true;
            }
            else if (c == ':' && (boundary || flow > 0 && (quotedEnd == i || text[i + 1] is ',' or '[' or ']' or '{' or '}')))
            {
                Add(spans, i++, 1, TokenClass.Punctuation);
                nodeStart = true; tagged = false;
                if (flow == 0) noKey = true;
            }
            else if (c is '[' or '{')
            {
                Add(spans, i++, 1, TokenClass.Punctuation);
                flow++; nodeStart = true; tagged = false;
            }
            else if (c is ']' or '}')
            {
                Add(spans, i++, 1, TokenClass.Punctuation);
                if (flow > 0) flow--;
                nodeStart = false;
            }
            else if (c == ',' && flow > 0)
            {
                Add(spans, i++, 1, TokenClass.Punctuation);
                nodeStart = true; tagged = false;
            }
            else if (c is '&' or '*')
            {
                int end = i + 1;
                while (end < n && text[end] is not (' ' or '\t' or ',' or '[' or ']' or '{' or '}')) end++;
                Add(spans, i, end - i, TokenClass.ElementName);
                i = end;
            }
            else if (c == '!')
            {
                int end = i + 1;
                if (end < n && text[end] == '<')
                {
                    int close = text.IndexOf('>', end);
                    end = close < 0 ? n : close + 1;
                }
                else
                {
                    while (end < n && text[end] is not (' ' or '\t')) end++;
                }
                Add(spans, i, end - i, TokenClass.ElementName);
                i = end;
                tagged = true;
            }
            else if (c is '|' or '>' && nodeStart && flow == 0 && BlockHeaderEnd(text, i) is int header and > 0)
            {
                Add(spans, i, header - i, TokenClass.Punctuation);
                i = header;
                result = 1 + indent;
            }
            else if (c is '"' or '\'')
            {
                bool double_ = c == '"';
                int end = ScanQuoted(text, i, double_, continued: false, out bool closed);
                int k = end;
                while (k < n && text[k] is ' ' or '\t') k++;
                bool isKey = closed && !(noKey && flow == 0) && k < n && text[k] == ':'
                    && (k + 1 == n || text[k + 1] is ' ' or '\t' || flow > 0);
                Add(spans, i, end - i, isKey ? TokenClass.Key : TokenClass.String);
                if (isKey && flow == 0) indent = i;
                if (!closed) { result = double_ ? InDouble : InSingle; i = n; break; }
                i = end; quotedEnd = end;
                nodeStart = false; tagged = false; explicitKey = false;
            }
            else
            {
                int end = i + 1;
                while (end < n)
                {
                    char d = text[end];
                    if (d == ':' && (end + 1 == n || text[end + 1] is ' ' or '\t'
                        || flow > 0 && text[end + 1] is ',' or '[' or ']' or '{' or '}')) break;
                    if (d == '#' && text[end - 1] is ' ' or '\t') break;
                    if (flow > 0 && d is ',' or '[' or ']' or '{' or '}') break;
                    end++;
                }
                int stop = end;
                while (stop > i && text[stop - 1] is ' ' or '\t') stop--;
                bool colon = end < n && text[end] == ':';
                TokenClass cls;
                if (explicitKey || colon && !(noKey && flow == 0)) cls = TokenClass.Key;
                else cls = tagged ? TokenClass.String : ClassifyScalar(text.AsSpan(i, stop - i));
                Add(spans, i, stop - i, cls);
                if (cls == TokenClass.Key && flow == 0 && !explicitKey) indent = i;
                i = end;
                nodeStart = false; tagged = false; explicitKey = false;
            }
        }
        return result;
    }

    /// <summary>The end of a block scalar header (<c>|</c> or <c>&gt;</c>, chomping and indentation indicators) that
    /// is followed by the end of the line or whitespace; 0 when it is not one.</summary>
    private static int BlockHeaderEnd(string text, int i)
    {
        int j = i + 1;
        while (j < text.Length && text[j] is '+' or '-' or (>= '0' and <= '9')) j++;
        return j == text.Length || text[j] is ' ' or '\t' ? j : 0;
    }

    private static TokenClass ClassifyScalar(ReadOnlySpan<char> s)
    {
        if (s is "true" or "True" or "TRUE" or "false" or "False" or "FALSE" or "null" or "Null" or "NULL" or "~")
            return TokenClass.Literal;
        return NumberPattern().IsMatch(s) ? TokenClass.Number : TokenClass.String;
    }

    /// <summary>The index just past the quoted scalar starting at <paramref name="start"/> (its closing quote), or the
    /// line end when it does not close. With <paramref name="continued"/> the scalar began on an earlier line, so
    /// scanning starts at <paramref name="start"/> itself.</summary>
    private static int ScanQuoted(string text, int start, bool double_, bool continued, out bool closed)
    {
        int n = text.Length;
        closed = true;
        for (int j = continued ? start : start + 1; j < n; j++)
        {
            char c = text[j];
            if (double_)
            {
                if (c == '\\') j++;
                else if (c == '"') return j + 1;
            }
            else if (c == '\'')
            {
                if (j + 1 < n && text[j + 1] == '\'') j++;
                else return j + 1;
            }
        }
        closed = false;
        return n;
    }
}
