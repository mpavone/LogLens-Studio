using LogLens.Core.Documents;

namespace LogLens.Core.Formatting.Syntax;

/// <summary>
/// The look-back shared by the colorizers, over any line accessor. A format supplies a one-line lexer with an
/// <c>int</c> state (0 = outside any construct spanning lines), a cheap test for lines that could open or close such a
/// construct (markers) and a test for lines that look like formatter output starting outside one.
/// <para>
/// The state of line L: walking back from L − 1 (at most <see cref="ISyntaxColorizer.MaxBackLines"/> lines), the first
/// line that is an error line (the next line starts outside), a marker line that looks like it starts outside, or
/// line 0 is the anchor; the lines from the anchor to L − 1 are then lexed forward from state 0. Lines without markers
/// cannot open or close a construct, so when the window holds no marker line at all and L − 1 looks like formatter
/// output, L starts outside (the common case of a long document without comments). Otherwise, with no anchor in the
/// window, the line is left uncoloured.
/// </para>
/// </summary>
public abstract class SyntaxColorizer : ISyntaxColorizer
{
    private const string ErrorPrefix = "⚠ ";

    private protected SyntaxColorizer()
    {
    }

    public IReadOnlyList<ColorSpan> Colorize(ITextDocument doc, long line, string text)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return Colorize(i => doc.TryGetLine(i, out LineText t) ? t.Text : null, line, text);
    }

    public IReadOnlyList<ColorSpan> Colorize(IReadOnlyList<string> lines, int index)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, lines.Count);
        return Colorize(i => i >= 0 && i < lines.Count ? lines[(int)i] : null, index, lines[index]);
    }

    /// <summary>Lexes <paramref name="text"/> from <paramref name="state"/>, adding its spans in order to
    /// <paramref name="spans"/> when given; returns the state at the end of the line.</summary>
    private protected abstract int Lex(string text, int state, List<ColorSpan>? spans);

    /// <summary>True when the line could open or close a construct spanning lines.</summary>
    private protected abstract bool HasMarker(string text);

    /// <summary>True when the line looks like formatter output starting outside any construct.</summary>
    private protected abstract bool LooksOutside(string text);

    private protected static int FirstNonSpace(string text)
    {
        int i = 0;
        while (i < text.Length && text[i] is ' ' or '\t') i++;
        return i;
    }

    /// <summary>Adds a non-empty span when spans are collected.</summary>
    private protected static void Add(List<ColorSpan>? spans, int start, int length, TokenClass tokenClass)
    {
        if (length > 0) spans?.Add(new ColorSpan(start, length, tokenClass));
    }

    private static bool IsErrorLine(string text) => text.StartsWith(ErrorPrefix, StringComparison.Ordinal);

    private IReadOnlyList<ColorSpan> Colorize(Func<long, string?> getLine, long line, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return [];
        if (IsErrorLine(text)) return [new ColorSpan(0, text.Length, TokenClass.Error)];
        int? state = StartState(getLine, line);
        if (state is null) return [];
        var spans = new List<ColorSpan>();
        Lex(text, state.Value, spans);
        return spans;
    }

    private int? StartState(Func<long, string?> getLine, long line)
    {
        if (line <= 0) return 0;
        long stop = Math.Max(0, line - ISyntaxColorizer.MaxBackLines);
        var back = new List<string>();   // lines line − 1, line − 2, … down to the anchor
        bool anchored = false, markerSeen = false;
        for (long i = line - 1; i >= stop; i--)
        {
            string? text = getLine(i);
            if (text is null) return null;
            if (IsErrorLine(text)) { anchored = true; break; }   // the copied rest starts outside
            back.Add(text);
            if (HasMarker(text))
            {
                if (LooksOutside(text)) { anchored = true; break; }
                markerSeen = true;
            }
            if (i == 0) { anchored = true; break; }
        }
        if (!anchored)
            return !markerSeen && back.Count > 0 && LooksOutside(back[0]) ? 0 : null;
        int state = 0;
        for (int k = back.Count - 1; k >= 0; k--) state = Lex(back[k], state, null);
        return state;
    }
}
