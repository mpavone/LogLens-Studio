using System.Globalization;
using LogLens.Core.Viewing;
using Terminal.Gui.Text;

namespace LogLens.Cli.Tui;

/// <summary>
/// Maps a row's text to terminal cells: control characters as the GUI's symbols (<see cref="DisplayText.ForDisplay"/>,
/// which keeps char indexes), tabs to the next multiple of <see cref="TabWidth"/> columns, grapheme clusters (a base
/// character with its combining marks) in one glyph whose width comes from Terminal.Gui (wide characters take two
/// cells; zero-width clusters take none and are not drawn). Bidi text stays in logical order.
/// <para><b>Cost.</b> Printable ASCII (U+0020..U+007E) takes one column per char, so the leading run of it is skipped
/// by index instead of walked: scrolled far to the right in a long ASCII line, a layout costs the visible slice, not
/// the columns to its left. ASCII chars are drawn from a shared table (no allocation per cell).</para>
/// </summary>
internal static class CellText
{
    public const int TabWidth = 8;

    private static readonly string[] s_ascii =
        Enumerable.Range(0, 0x7F).Select(c => ((char)c).ToString()).ToArray();

    /// <summary>What to draw at screen column <paramref name="Column"/> (relative to the first shown column): one
    /// grapheme, or a space for a tab cell or for the visible part of a wide character cut by an edge. It comes from
    /// the chars <c>[CharStart, CharStart + CharLength)</c> of the text.</summary>
    public readonly record struct Glyph(int Column, string Text, int CharStart, int CharLength);

    /// <summary>Fills <paramref name="glyphs"/> with what shows of <paramref name="text"/> in text columns
    /// <c>[left, left + width)</c>. Stops reading the text at the right edge.</summary>
    public static void Layout(string text, int left, int width, List<Glyph> glyphs)
    {
        ArgumentNullException.ThrowIfNull(glyphs);
        glyphs.Clear();
        if (width <= 0) return;
        text = DisplayText.ForDisplay(text ?? "");
        left = Math.Max(0, left);
        int right = left + width;
        int asciiRun = AsciiRun(text);
        for (int i = SkipStart(asciiRun, left), col = i; i < text.Length && col < right;)
        {
            int length = Step(text, i, col, asciiRun, out int w);
            if (text[i] == '\t')
            {
                for (int c = Math.Max(col, left); c < Math.Min(col + w, right); c++) glyphs.Add(new Glyph(c - left, " ", i, 1));
            }
            else if (w > 0 && col + w > left)
            {
                if (col >= left && col + w <= right)
                    glyphs.Add(new Glyph(col - left, length == 1 && text[i] < 0x7F ? s_ascii[text[i]] : text.Substring(i, length), i, length));
                else
                    for (int c = Math.Max(col, left); c < Math.Min(col + w, right); c++)   // cut by an edge
                        glyphs.Add(new Glyph(c - left, " ", i, length));
            }
            col += w;
            i += length;
        }
    }

    /// <summary>The text column where char <paramref name="charIndex"/> starts (the text's width when it is past the
    /// end). Reads the text only up to that char.</summary>
    public static int ColumnOf(string text, int charIndex)
    {
        text = DisplayText.ForDisplay(text ?? "");
        int asciiRun = AsciiRun(text);
        int i = SkipStart(asciiRun, Math.Max(0, charIndex)), col = i;
        while (i < text.Length && i < charIndex)
        {
            i += Step(text, i, col, asciiRun, out int w);
            col += w;
        }
        return col;
    }

    /// <summary>Chars at the start of <paramref name="text"/> that are printable ASCII.</summary>
    private static int AsciiRun(string text)
    {
        int other = text.AsSpan().IndexOfAnyExceptInRange(' ', '~');
        return other < 0 ? text.Length : other;
    }

    /// <summary>Where a walk towards column (or char) <paramref name="target"/> may start: in the ASCII run char index
    /// = column. The run's last char is walked, since a combining mark after it joins its grapheme.</summary>
    private static int SkipStart(int asciiRun, int target) => Math.Max(0, Math.Min(target, asciiRun - 1));

    /// <summary>One step at char <paramref name="i"/> (column <paramref name="col"/>): a tab or one grapheme. Returns
    /// its char length; <paramref name="width"/> is the columns it takes (a tab: to the next stop).</summary>
    private static int Step(string text, int i, int col, int asciiRun, out int width)
    {
        if (i + 1 < asciiRun)   // the next char is printable ASCII too: no mark joins this one
        {
            width = 1;
            return 1;
        }
        if (text[i] == '\t')
        {
            width = (col / TabWidth + 1) * TabWidth - col;
            return 1;
        }
        int length = StringInfo.GetNextTextElementLength(text.AsSpan(i));
        width = Math.Max(0, text.Substring(i, length).GetColumns());
        return length;
    }
}
