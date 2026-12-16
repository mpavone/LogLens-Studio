using System.Globalization;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tui;

/// <summary>
/// The log rows: draws <see cref="ViewerModel.VisibleRows"/> (never blocks; at most the display cap of each line),
/// with the line-number gutter when <see cref="ViewerModel.ShowLineNumbers"/>, from
/// <see cref="ViewerModel.LeftColumn"/> and cut at the right edge. The current match is drawn in reverse video, other
/// matches of the current search underlined. Keeps the model's page size in step with its viewport; the mouse wheel
/// scrolls. Holds no viewing state of its own.
/// </summary>
internal sealed class LogView : View
{
    /// <summary>Lines the mouse wheel scrolls per notch.</summary>
    public const int WheelLines = 3;

    private const int MinGutterDigits = 6;

    private readonly ViewerModel _model;
    private readonly List<CellText.Glyph> _glyphs = [];

    public LogView(ViewerModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        ViewportChanged += (_, _) => _model.Resize(Viewport.Height, Viewport.Width);
    }

    /// <summary>Columns of the text area: the viewport less the gutter.</summary>
    public int TextWidth => Math.Max(0, Viewport.Width - GutterWidth(_model.VisibleRows()));

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var rows = _model.VisibleRows();
        var normal = GetAttributeForRole(VisualRole.Normal);
        var current = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Reverse);
        var other = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Underline);
        var match = _model.CurrentMatch;
        int gutter = GutterWidth(rows), left = _model.LeftColumn;
        int width = Math.Max(0, Viewport.Width - gutter);

        for (int y = 0; y < rows.Count && y < Viewport.Height; y++)
        {
            var row = rows[y];
            SetAttribute(normal);
            if (gutter > 0)
            {
                string number = row.Line < 0 ? "" : (row.Line + 1).ToString(CultureInfo.InvariantCulture);
                AddStr(0, y, number.PadLeft(gutter - 1)[..(gutter - 1)] + " ");
            }

            CellText.Layout(row.Text, left, width, _glyphs);
            if (_glyphs.Count == 0) continue;
            (int Start, int Length)? currentHere = match is { } m && m.Line == row.Line && row.Line >= 0
                ? (m.Start, m.Length) : null;
            var others = _model.MatchesIn(row.Text);
            foreach (var g in _glyphs)
            {
                Attribute a = normal;
                if (currentHere is { } c && Overlaps(g, c.Start, c.Length)) a = current;
                else if (others.Any(h => Overlaps(g, h.MatchStart, h.MatchLength))) a = other;
                SetAttribute(a);
                AddStr(gutter + g.Column, y, g.Text);
            }
        }
        return true;
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown)) _model.ScrollLines(WheelLines);
        else if (mouse.Flags.HasFlag(MouseFlags.WheeledUp)) _model.ScrollLines(-WheelLines);
        else return false;
        return true;
    }

    /// <summary>Gutter width (digits and one space) when line numbers are on, else 0; at least
    /// <see cref="MinGutterDigits"/> digits so it does not change width while scrolling through ordinary files.</summary>
    private int GutterWidth(IReadOnlyList<ViewerRow> rows)
    {
        if (!_model.ShowLineNumbers) return 0;
        long max = rows.Count == 0 ? 0 : rows.Max(r => r.Line + 1);
        int digits = max.ToString(CultureInfo.InvariantCulture).Length;
        return Math.Max(MinGutterDigits, digits) + 1;
    }

    private static bool Overlaps(CellText.Glyph g, int start, int length) =>
        g.CharStart < start + Math.Max(1, length) && start < g.CharStart + g.CharLength;
}
