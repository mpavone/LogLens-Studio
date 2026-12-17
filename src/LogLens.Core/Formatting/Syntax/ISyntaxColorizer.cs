using LogLens.Core.Documents;

namespace LogLens.Core.Formatting.Syntax;

/// <summary>
/// Colours one line of formatter output at a time. The returned spans do not overlap, are sorted by start and lie
/// within the given text. A line inside a construct spanning lines (a JSON block comment; an XML comment, CDATA
/// section, processing instruction, DOCTYPE or tag) takes its state from the nearest earlier line known to start
/// outside any such construct, at most <see cref="MaxBackLines"/> lines back; when none is found the line gets no spans
/// (shown uncoloured rather than wrongly coloured). An error line (starting with <c>⚠ </c>) is one
/// <see cref="TokenClass.Error"/> span. Implementations are stateless and thread-safe.
/// </summary>
public interface ISyntaxColorizer
{
    /// <summary>The most lines looked back for the state of a construct spanning lines.</summary>
    const int MaxBackLines = 1000;

    /// <summary>The spans of <paramref name="text"/>, the visible text of <paramref name="line"/> of
    /// <paramref name="doc"/>; earlier lines are read from <paramref name="doc"/>.</summary>
    IReadOnlyList<ColorSpan> Colorize(ITextDocument doc, long line, string text);

    /// <summary>The spans of <c>lines[index]</c>, e.g. the lines of a formatted payload.</summary>
    IReadOnlyList<ColorSpan> Colorize(IReadOnlyList<string> lines, int index);

    /// <summary>The spans of consecutive lines: <c>texts[k]</c> is the visible text of line
    /// <c><paramref name="firstLine"/> + k</c> of <paramref name="doc"/>. Looks back once, for the first line, then
    /// lexes forward through all of them: colour a viewport with one call.</summary>
    IReadOnlyList<IReadOnlyList<ColorSpan>> ColorizeRange(ITextDocument doc, long firstLine, IReadOnlyList<string> texts);

    /// <summary>Like <see cref="ColorizeRange(ITextDocument, long, IReadOnlyList{string})"/>, for lines as displayed:
    /// <c>truncated[k]</c> (null: none) marks a text cut at the display cap, after which the state is unknown (the
    /// following lines stay uncoloured until one anchors, rather than coloured wrongly; the look-back treats cut lines
    /// the same way). <paramref name="startState"/>, when known, is the end state of line
    /// <c><paramref name="firstLine"/> − 1</c> from an earlier call: no look-back then. Returns the spans and the end
    /// state of each line.</summary>
    SyntaxRange ColorizeRange(ITextDocument doc, long firstLine, IReadOnlyList<string> texts, IReadOnlyList<bool>? truncated,
        SyntaxState? startState);

    /// <summary>The spans of <c>lines[first]</c> … <c>lines[first + count − 1]</c>, with one look-back.</summary>
    IReadOnlyList<IReadOnlyList<ColorSpan>> ColorizeRange(IReadOnlyList<string> lines, int first, int count);
}
