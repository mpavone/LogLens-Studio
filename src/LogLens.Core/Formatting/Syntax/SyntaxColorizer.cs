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
/// window, the line is left uncoloured. <see cref="ColorizeRange(ITextDocument, long, IReadOnlyList{string})"/> looks back
/// once for its first line and lexes forward through the rest.
/// </para>
/// <para>
/// Best effort, by design: a line inside a construct that looks like formatter output and holds a marker is taken as
/// an anchor, e.g. a continuation line of a multi-line XML comment or CDATA section holding XML that starts with
/// <c>&lt;</c> and contains <c>&lt;?</c>, <c>&lt;!</c> or <c>]]&gt;</c>, or a JSON block-comment line starting like a
/// value and containing <c>/*</c>; lines from it on are coloured as markup until the construct ends.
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
        ArgumentNullException.ThrowIfNull(text);
        return ColorizeRange(doc, line, [text])[0];
    }

    public IReadOnlyList<ColorSpan> Colorize(IReadOnlyList<string> lines, int index) => ColorizeRange(lines, index, 1)[0];

    public IReadOnlyList<IReadOnlyList<ColorSpan>> ColorizeRange(ITextDocument doc, long firstLine,
        IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(texts);
        return ColorizeRange(DocLine(doc), firstLine, texts, null, null).Spans;
    }

    public SyntaxRange ColorizeRange(ITextDocument doc, long firstLine, IReadOnlyList<string> texts,
        IReadOnlyList<bool>? truncated, SyntaxState? startState)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(texts);
        if (truncated is not null) ArgumentOutOfRangeException.ThrowIfNotEqual(truncated.Count, texts.Count, nameof(truncated));
        return ColorizeRange(DocLine(doc), firstLine, texts, truncated, startState);
    }

    /// <summary>Reads line <c>i</c> of <paramref name="doc"/> as displayed (at most <see cref="LineText.DefaultMaxBytes"/>,
    /// the display cap): its text and whether it was cut; null text when it cannot be read.</summary>
    private static Func<long, (string? Text, bool Truncated)> DocLine(ITextDocument doc) =>
        i => doc.TryGetLine(i, out LineText t) ? (t.Text, t.IsTruncated) : (null, false);

    public IReadOnlyList<IReadOnlyList<ColorSpan>> ColorizeRange(IReadOnlyList<string> lines, int first, int count)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, lines.Count - first);
        var texts = new string[count];
        for (int k = 0; k < count; k++) texts[k] = lines[first + k];
        return ColorizeRange(i => (i >= 0 && i < lines.Count ? lines[(int)i] : null, false), first, texts, null, null).Spans;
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

    /// <summary>Colours <paramref name="texts"/> from <paramref name="startState"/>, or else the state looked back for
    /// <paramref name="firstLine"/>. While the state is unknown, lines stay uncoloured until one anchors (an error line,
    /// or a marker line that looks outside). The state after a truncated line (<paramref name="truncated"/>) is
    /// unknown: its end was not lexed.</summary>
    private SyntaxRange ColorizeRange(Func<long, (string? Text, bool Truncated)> getLine, long firstLine,
        IReadOnlyList<string> texts, IReadOnlyList<bool>? truncated, SyntaxState? startState)
    {
        var result = new List<IReadOnlyList<ColorSpan>>(texts.Count);
        var ends = new List<SyntaxState?>(texts.Count);
        int? state = startState is { } known ? known.Value : StartState(getLine, firstLine);
        for (int k = 0; k < texts.Count; k++)
        {
            string text = texts[k];
            ArgumentNullException.ThrowIfNull(text, nameof(texts));
            if (IsErrorLine(text))
            {
                result.Add([new ColorSpan(0, text.Length, TokenClass.Error)]);
                state = 0;
            }
            else
            {
                if (state is null && HasMarker(text) && LooksOutside(text)) state = 0;
                if (state is null)
                {
                    result.Add([]);
                }
                else
                {
                    var spans = new List<ColorSpan>();
                    state = Lex(text, state.Value, spans);
                    result.Add(spans);
                }
                if (truncated is not null && truncated[k]) state = null;
            }
            ends.Add(state is { } end ? new SyntaxState(end) : null);
        }
        return new SyntaxRange(result, ends);
    }

    private int? StartState(Func<long, (string? Text, bool Truncated)> getLine, long line)
    {
        if (line <= 0) return 0;
        long stop = Math.Max(0, line - ISyntaxColorizer.MaxBackLines);
        var back = new List<string>();   // lines line − 1, line − 2, … down to the anchor
        bool anchored = false, markerSeen = false;
        for (long i = line - 1; i >= stop; i--)
        {
            var (text, cut) = getLine(i);
            if (text is null) return null;
            if (IsErrorLine(text)) { anchored = true; break; }   // the copied rest starts outside
            if (cut) break;   // its end was not read: the state after it is unknown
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
