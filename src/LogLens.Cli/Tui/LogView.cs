using System.Globalization;
using LogLens.Core.Formatting.Syntax;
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
        object? Query, int Width, int Height, ISyntaxColorizer? Colorizer, ColourDepth Depth, IReadOnlySet<long>? Errors)
    {
        public bool SameAs(Shown other) =>
            Left == other.Left && Match == other.Match && LineNumbers == other.LineNumbers
            && Equals(Query, other.Query) && ReferenceEquals(Colorizer, other.Colorizer) && Depth == other.Depth && ReferenceEquals(Errors, other.Errors) && Width == other.Width && Height == other.Height && SameRows(other.Rows);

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

    private ViewerModel _model;
    private readonly List<CellText.Glyph> _glyphs = [];
    private bool[] _marks = [];   // per char of the shown slice: inside a match of the current search
    private Shown? _shown;        // the last draw
    private ISyntaxColorizer? _colorizer;
    private ColourDepth? _depth;
    private SyntaxState? _endState;   // lexer state at the end of the last drawn batch ...
    private long _endLine = -2;       // ... which was line _endLine

    public LogView(ViewerModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        ViewportChanged += (_, _) => _model.Resize(Viewport.Height, Viewport.Width);
    }

    /// <summary>The model drawn (the window swaps it when it shows another view); setting it redraws.</summary>
    public ViewerModel Model
    {
        get => _model;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(_model, value)) return;
            _model = value;
            _shown = null;
            _endState = null;
            _endLine = -2;
            _model.Resize(Viewport.Height, Viewport.Width);
            SetNeedsDraw();
        }
    }

    /// <summary>Colours the rows (the formatted view's syntax); null: uncoloured. Setting it redraws.</summary>
    public ISyntaxColorizer? Colorizer
    {
        get => _colorizer;
        set
        {
            if (ReferenceEquals(_colorizer, value)) return;
            _colorizer = value;
            _endState = null;
            _endLine = -2;
            SetNeedsDraw();
        }
    }

    /// <summary>The colour depth; by default detected from the environment and the driver. Settable for tests.</summary>
    internal ColourDepth Depth
    {
        get => _depth ??= TuiPalette.Detect(App?.Driver);
        set { _depth = value; SetNeedsDraw(); }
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
            Viewport.Width, Viewport.Height, _colorizer, Depth, _model.ErrorLines);

    protected override bool OnDrawingContent(DrawContext? context)
    {
        DrawCount++;
        var rows = _model.VisibleRows();
        var normal = GetAttributeForRole(VisualRole.Normal);
        _shown = Snapshot(rows);
        var match = _shown.Match;
        var errors = _shown.Errors;
        int gutter = GutterWidth(rows), left = _shown.Left;
        int width = Math.Max(0, Viewport.Width - gutter);

        var spans = ColourRows(rows, normal);

        for (int y = 0; y < rows.Count && y < Viewport.Height; y++)
        {
            var row = rows[y];
            SetAttribute(normal);
            bool error = errors is not null && row.Line >= 0 && errors.Contains(row.Line);
            if (gutter > 0)
            {
                string number = row.Line < 0 ? "" : (row.Line + 1).ToString(CultureInfo.InvariantCulture);
                AddStr(0, y, number.PadLeft(gutter - 1)[..(gutter - 1)] + " ");
                if (error)
                {
                    // The separator column: a red '!' (just the '!' on a monochrome terminal).
                    SetAttribute(TuiPalette.For(TokenClass.Error, _shown.Depth, normal) ?? normal);
                    AddStr(gutter - 1, y, "!");
                    SetAttribute(normal);
                }
            }
            // No gutter: an error line is drawn reversed (an empty one as one reversed cell).
            if (error && gutter == 0)
            {
                SetAttribute(new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Reverse));
                AddStr(0, y, " ");
            }

            CellText.Layout(row.Text, left, width, _glyphs);
            if (_glyphs.Count == 0) continue;
            (int Start, int Length)? currentHere = match is { } m && m.Line == row.Line && row.Line >= 0
                ? (m.Start, m.Length) : null;
            int first = _glyphs[0].CharStart, last = _glyphs[^1].CharStart + _glyphs[^1].CharLength;
            MarkMatches(row.Text, first, last);
            foreach (var g in _glyphs)
            {
                Attribute a = spans?[y] is { } sp ? ColourAt(sp, g.CharStart) ?? normal : normal;
                if (error && gutter == 0) a = new Attribute(a.Foreground, a.Background, a.Style ^ TextStyle.Reverse);
                if (currentHere is { } c && Overlaps(g, c.Start, c.Length)) a = new Attribute(a.Foreground, a.Background, a.Style | TextStyle.Reverse);
                else if (IsMarked(g, first)) a = new Attribute(a.Foreground, a.Background, a.Style | TextStyle.Underline);
                SetAttribute(a);
                AddStr(gutter + g.Column, y, g.Text);
            }
        }
        return true;
    }

    /// <summary>The attribute per visible row and span (null: no colouring): the visible rows only, in batches of
    /// consecutive lines through one <see cref="ISyntaxColorizer.ColorizeRange(LogLens.Core.Documents.ITextDocument, long, IReadOnlyList{string}, IReadOnlyList{bool}?, SyntaxState?)"/>
    /// call each; the end state of the last batch seeds the next draw when it starts at the next line.</summary>
    private List<(int Start, int End, Attribute Attr)>?[]? ColourRows(IReadOnlyList<ViewerRow> rows, Attribute normal)
    {
        var colorizer = _colorizer;
        var depth = Depth;
        int count = Math.Min(rows.Count, Viewport.Height);
        if (colorizer is null || depth == ColourDepth.None || count == 0) return null;
        var result = new List<(int, int, Attribute)>?[count];
        var doc = _model.Document;
        int i = 0;
        while (i < count)
        {
            if (rows[i].Line < 0) { i++; continue; }
            int j = i + 1;
            while (j < count && rows[j].Line == rows[j - 1].Line + 1) j++;
            var texts = new string[j - i];
            var cut = new bool[j - i];
            for (int k = i; k < j; k++) { texts[k - i] = rows[k].Text; cut[k - i] = rows[k].Truncated; }
            long firstLine = rows[i].Line;
            var start = firstLine == _endLine + 1 ? _endState : null;
            var range = colorizer.ColorizeRange(doc, firstLine, texts, cut, start);
            for (int k = i; k < j; k++)
            {
                var list = new List<(int, int, Attribute)>();
                foreach (var span in range.Spans[k - i])
                    if (TuiPalette.For(span.Class, depth, normal) is { } a) list.Add((span.Start, span.Start + span.Length, a));
                result[k] = list;
            }
            _endLine = rows[j - 1].Line;
            _endState = range.EndStates[j - i - 1];
            i = j;
        }
        return result;
    }

    private static Attribute? ColourAt(List<(int Start, int End, Attribute Attr)> spans, int charIndex)
    {
        foreach (var s in spans)
            if (charIndex >= s.Start && charIndex < s.End) return s.Attr;
        return null;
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
