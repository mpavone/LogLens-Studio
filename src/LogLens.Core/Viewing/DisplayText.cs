using LogLens.Core.Formatting.Syntax;

namespace LogLens.Core.Viewing;

/// <summary>One row as the text view shows it. <see cref="Text"/> is the display text (see
/// <see cref="DisplayText.ForDisplay"/>), cut to the display cap when <see cref="Truncated"/>;
/// <see cref="FullByteLength"/> is the byte length of the whole line content (terminator excluded).
/// <see cref="Colors"/> are its syntax colours (char indices into <see cref="Text"/>) when the line was fetched with a
/// colorizer, null otherwise; compared by reference, so a line fetched again with other colours is another line.</summary>
public readonly record struct DisplayLine(long Row, long DocumentLine, string Text, bool Truncated, long FullByteLength,
    IReadOnlyList<ColorSpan>? Colors = null);

/// <summary>Display mapping of decoded line text (spec §7.10).</summary>
public static class DisplayText
{
    /// <summary>Suffix drawn (dim) after a truncated line; <c>{0}</c> is <see cref="DisplayLine.FullByteLength"/>.</summary>
    public const string TruncationFormat = " … [line truncated: {0} bytes]";

    /// <summary>Makes control characters visible: C0 except TAB → U+2400 + code (NUL → ␀), DEL → ␡;
    /// everything else unchanged. Each char maps to one char, so indexes into the result match indexes into
    /// <paramref name="text"/>. Returns <paramref name="text"/> itself when nothing needs mapping.</summary>
    public static string ForDisplay(string text)
    {
        int first = IndexOfControl(text);
        if (first < 0) return text;
        return string.Create(text.Length, (text, first), static (span, state) =>
        {
            var (s, start) = state;
            s.AsSpan().CopyTo(span);
            for (int i = start; i < span.Length; i++)
            {
                char c = span[i];
                if (c < 0x20 && c != '\t') span[i] = (char)(0x2400 + c);
                else if (c == '\u007F') span[i] = '␡';
            }
        });
    }

    private static int IndexOfControl(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((c < 0x20 && c != '\t') || c == '\u007F') return i;
        }
        return -1;
    }
}
