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

    /// <summary>What a draw showed: when the model still gives the same, the view need not be drawn again.</summary>
    private sealed record Shown(IReadOnlyList<ViewerRow> Rows, int Left, (long Line, int Start, int Length)? Match, bool LineNumbers,
        object? Query, int Width, int Height)
    {
        public bool SameAs(Shown other) =>
            Left == other.Left && Match == other.Match && LineNumbers == other.LineNumbers
            && Equals(Query, other.Query) && Width == other.Width && Height == other.Height && SameRows(other.Rows);

        private bool SameRows(IReadOnlyList<ViewerRow> rows)
        {
            if (rows.Count != Rows.Count) return false;
            for (int i = 0; i < rows.Count; i++)
            {
                ViewerRow a = Rows[i], b = rows[i];
                // A cached line keeps its string: comparing by reference first makes this cheap.
                if (a.Line != b.Line || a.Truncated != b.Truncated
                    || !(ReferenceEquals(a.Text, b.Text) || string.Equals(a.Text, b.Text, StringComparison.Ordinal)))
                    return false;
            }
            return true;
        }
    }

    private readonly ViewerModel _model;
    private readonly List<CellText.Glyph> _glyphs = [];
    private bool[] _marks = [];   // per char of the shown slice: inside a match of the current search
    private Shown? _shown;        // the last draw

    public LogView(ViewerModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        ViewportChanged += (_, _) => _model.Resize(Viewport.Height, Viewport.Width);
    }

    /// <summary>Columns of the text area: the viewport less the gutter.</summary>
    public int TextWidth => Math.Max(0, Viewport.Width - GutterWidth(_model.VisibleRows()));

    /// <summary>Draws so far (test seam: a status-only change must not redraw the rows).</summary>
    internal int DrawCount { get; private set; }

    /// <summary>The model now shows something else than the last draw (rows, their texts, scroll, current match,
    /// search, line numbers or size): the view must be drawn again. UI thread.</summary>
    public bool IsStale() => _shown is not { } shown || !shown.SameAs(Snapshot(_model.VisibleRows()));

    private Shown Snapshot(IReadOnlyList<ViewerRow> rows) =>
        new(rows, _model.LeftColumn, _model.CurrentMatch, _model.ShowLineNumbers, _model.CurrentQuery,
            Viewport.Width, Viewport.Height);

    protected override bool OnDrawingContent(DrawContext? context)
    {
        DrawCount++;
        var rows = _model.VisibleRows();
        var normal = GetAttributeForRole(VisualRole.Normal);
        var current = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Reverse);
        var other = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Underline);
        _shown = Snapshot(rows);
        var match = _shown.Match;
        int gutter = GutterWidth(rows), left = _shown.Left;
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
            int first = _glyphs[0].CharStart, last = _glyphs[^1].CharStart + _glyphs[^1].CharLength;
            MarkMatches(row.Text, first, last);
            foreach (var g in _glyphs)
            {
                Attribute a = normal;
                if (currentHere is { } c && Overlaps(g, c.Start, c.Length)) a = current;
                else if (IsMarked(g, first)) a = other;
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

    /// <summary>Marks the chars <c>[first, last)</c> of <paramref name="text"/> covered by a match of the current
    /// search (the model matches only around that slice).</summary>
    private void MarkMatches(string text, int first, int last)
    {
        int n = Math.Max(0, last - first);
        if (_marks.Length < n) _marks = new bool[n];
        Array.Clear(_marks, 0, n);
        foreach (var h in _model.MatchesIn(text, first, last))
        {
            int s = Math.Max(first, h.MatchStart), e = Math.Min(last, h.MatchStart + Math.Max(1, h.MatchLength));
            for (int i = s; i < e; i++) _marks[i - first] = true;
        }
    }

    private bool IsMarked(CellText.Glyph g, int first)
    {
        for (int i = g.CharStart; i < g.CharStart + g.CharLength; i++)
            if (_marks[i - first]) return true;
        return false;
    }

    private static bool Overlaps(CellText.Glyph g, int start, int length) =>
        g.CharStart < start + Math.Max(1, length) && start < g.CharStart + g.CharLength;
}
