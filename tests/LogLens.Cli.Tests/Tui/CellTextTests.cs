using System.Globalization;
using LogLens.Cli.Tui;
using Terminal.Gui.Text;

namespace LogLens.Cli.Tests.Tui;

/// <summary>The ASCII fast path of <see cref="CellText"/> gives the same cells as walking every grapheme.</summary>
public class CellTextTests
{
    /// <summary>The plain walk (the layout before the fast path): every grapheme from column 0.</summary>
    private static List<CellText.Glyph> Reference(string text, int left, int width)
    {
        var glyphs = new List<CellText.Glyph>();
        int right = left + width;
        for (int i = 0, col = 0; i < text.Length && col < right;)
        {
            if (text[i] == '\t')
            {
                int next = (col / CellText.TabWidth + 1) * CellText.TabWidth;
                for (; col < next; col++)
                    if (col >= left && col < right) glyphs.Add(new CellText.Glyph(col - left, " ", i, 1));
                i++;
                continue;
            }
            int length = StringInfo.GetNextTextElementLength(text.AsSpan(i));
            string grapheme = text.Substring(i, length);
            int w = grapheme.GetColumns();
            if (w > 0 && col + w > left)
            {
                if (col >= left && col + w <= right) glyphs.Add(new CellText.Glyph(col - left, grapheme, i, length));
                else
                    for (int c = Math.Max(col, left); c < Math.Min(col + w, right); c++)
                        glyphs.Add(new CellText.Glyph(c - left, " ", i, length));
            }
            col += Math.Max(0, w);
            i += length;
        }
        return glyphs;
    }

    public static TheoryData<string> Texts => new()
    {
        "plain ascii text only",
        "abcdéfgh",           // a combining mark right after the ASCII run joins its last char
        "abc\tdef\tg",              // tab after ASCII
        "abcdef日本語xyz",           // wide characters after ASCII
        "日本語abc",                 // no ASCII run at all
        "ab\u0001cd\u007Fef",       // control chars (shown as symbols)
        "abc😀def",                 // surrogate pair
        "",
    };

    [Theory]
    [MemberData(nameof(Texts))]
    public void Layout_MatchesTheGraphemeWalk_AtEveryLeftColumn(string text)
    {
        var glyphs = new List<CellText.Glyph>();
        string shown = LogLens.Core.Viewing.DisplayText.ForDisplay(text);
        for (int left = 0; left <= text.Length + 2; left++)
            foreach (int width in new[] { 1, 2, 3, 5, 40 })
            {
                CellText.Layout(text, left, width, glyphs);
                Assert.Equal(Reference(shown, left, width), glyphs);
            }
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public void ColumnOf_MatchesTheGraphemeWalk(string text)
    {
        string shown = LogLens.Core.Viewing.DisplayText.ForDisplay(text);
        for (int index = 0; index <= text.Length + 1; index++)
        {
            int expected = 0;
            for (int i = 0; i < shown.Length && i < index;)
            {
                if (shown[i] == '\t')
                {
                    expected = (expected / CellText.TabWidth + 1) * CellText.TabWidth;
                    i++;
                    continue;
                }
                int length = StringInfo.GetNextTextElementLength(shown.AsSpan(i));
                expected += Math.Max(0, shown.Substring(i, length).GetColumns());
                i += length;
            }
            Assert.Equal(expected, CellText.ColumnOf(text, index));
        }
    }

    [Fact]
    public void Layout_FarRightInALongAsciiLine_ShowsTheSlice()
    {
        string text = string.Concat(Enumerable.Range(0, 70_000).Select(i => (char)('a' + i % 26)));
        var glyphs = new List<CellText.Glyph>();

        CellText.Layout(text, 65_436, 80, glyphs);

        Assert.Equal(80, glyphs.Count);
        Assert.Equal(new CellText.Glyph(0, text[65_436].ToString(), 65_436, 1), glyphs[0]);
        Assert.Equal(new CellText.Glyph(79, text[65_515].ToString(), 65_515, 1), glyphs[^1]);
    }
}
