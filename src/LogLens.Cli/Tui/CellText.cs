using System.Globalization;
using LogLens.Core.Viewing;
using Terminal.Gui.Text;

namespace LogLens.Cli.Tui;

/// <summary>
/// Maps a row's text to terminal cells: control characters as the GUI's symbols (<see cref="DisplayText.ForDisplay"/>,
/// which keeps char indexes), tabs to the next multiple of <see cref="TabWidth"/> columns, grapheme clusters (a base
/// character with its combining marks) in one glyph whose width comes from Terminal.Gui (wide characters take two
/// cells; zero-width clusters take none and are not drawn). Bidi text stays in logical order.
/// </summary>
internal static class CellText
{
    public const int TabWidth = 8;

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
        int right = left + width;
        for (int i = 0, col = 0; i < text.Length && col < right;)
        {
            if (text[i] == '\t')
            {
                int next = (col / TabWidth + 1) * TabWidth;
                for (; col < next; col++)
                    if (col >= left && col < right) glyphs.Add(new Glyph(col - left, " ", i, 1));
                i++;
                continue;
            }
            int length = StringInfo.GetNextTextElementLength(text.AsSpan(i));
            string grapheme = text.Substring(i, length);
            int w = grapheme.GetColumns();
            if (w > 0 && col + w > left)
            {
                if (col >= left && col + w <= right) glyphs.Add(new Glyph(col - left, grapheme, i, length));
                else
                    for (int c = Math.Max(col, left); c < Math.Min(col + w, right); c++)   // cut by an edge
                        glyphs.Add(new Glyph(c - left, " ", i, length));
            }
            col += Math.Max(0, w);
            i += length;
        }
    }

    /// <summary>The text column where char <paramref name="charIndex"/> starts (the text's width when it is past the
    /// end). Reads the text only up to that char.</summary>
    public static int ColumnOf(string text, int charIndex)
    {
        text = DisplayText.ForDisplay(text ?? "");
        int col = 0;
        for (int i = 0; i < text.Length && i < charIndex;)
        {
            if (text[i] == '\t')
            {
                col = (col / TabWidth + 1) * TabWidth;
                i++;
                continue;
            }
            int length = StringInfo.GetNextTextElementLength(text.AsSpan(i));
            col += Math.Max(0, text.Substring(i, length).GetColumns());
            i += length;
        }
        return col;
    }
}
