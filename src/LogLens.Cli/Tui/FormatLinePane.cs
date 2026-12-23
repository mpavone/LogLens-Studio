using System.Globalization;
using LogLens.Core.Formatting;
using LogLens.Core.Formatting.Syntax;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tui;

/// <summary>
/// The format line pane (<c>J</c>), full screen: a title row <c>Line N — JSON</c> (or <c>XML</c>), then the lines of a
/// <see cref="FormattedPayload"/> coloured as the formatted view (visible lines only, through <see cref="TuiPalette"/>).
/// The window finds the payload on the thread pool and opens the pane with it; while open the pane takes every key
/// (<see cref="HandleKey"/>): the viewer's scroll keys scroll it, <c>q</c> / <c>Esc</c> close it. It holds no state of
/// the log, so closing shows the view as it was.
/// </summary>
internal sealed class FormatLinePane : View
{
    /// <summary>The notice when the line has no JSON or XML payload (as the Studio's panel).</summary>
    public const string NothingFoundNotice = "No JSON or XML found on this line";

    private static readonly JsonColorizer JsonColors = new();
    private static readonly XmlColorizer XmlColors = new();

    private readonly List<CellText.Glyph> _glyphs = [];
    private IReadOnlyList<string> _lines = [];
    private ISyntaxColorizer? _colorizer;
    private string _title = "";
    private int _top, _left;
    private ColourDepth? _depth;

    public FormatLinePane()
    {
        Visible = false;
    }

    public bool IsOpen => Visible;

    /// <summary>The colour depth; by default detected from the environment and the driver (the window passes the log
    /// view's).</summary>
    internal ColourDepth Depth
    {
        get => _depth ??= TuiPalette.Detect(App?.Driver);
        set { _depth = value; SetNeedsDraw(); }
    }

    /// <summary>UI thread: shows <paramref name="payload"/>, found on the line labelled <paramref name="lineLabel"/>
    /// (the number the view shows for it: <see cref="ViewerModel.ListLabel"/>), from its first line.</summary>
    public void Open(string lineLabel, FormattedPayload payload)
    {
        ArgumentNullException.ThrowIfNull(lineLabel);
        ArgumentNullException.ThrowIfNull(payload);
        _lines = payload.Lines;
        _colorizer = payload.Format == DocumentFormat.Xml ? XmlColors : JsonColors;
        _title = string.Create(CultureInfo.InvariantCulture,
            $"Line {lineLabel} — {(payload.Format == DocumentFormat.Xml ? "XML" : "JSON")}");
        _top = _left = 0;
        Visible = true;
        SetNeedsDraw();
    }

    public void Close()
    {
        Visible = false;
        _lines = [];
        SetNeedsDraw();
    }

    /// <summary>A key while open; closes the pane on <c>q</c> / <c>Esc</c>. Keys without a command do nothing.</summary>
    public void HandleKey(Key key)
    {
        int page = PageRows;
        if (key == Key.Esc) Close();
        else if (key == Key.CursorDown || key == Key.Enter) ScrollTo(_top + 1);
        else if (key == Key.CursorUp) ScrollTo(_top - 1);
        else if (key == Key.PageDown || key == Key.Space) ScrollTo(_top + page);
        else if (key == Key.PageUp) ScrollTo(_top - page);
        else if (key == Key.Home) ScrollTo(0);
        else if (key == Key.End) ScrollTo(int.MaxValue);
        else if (key == Key.CursorLeft) ScrollSideways(-1);
        else if (key == Key.CursorRight) ScrollSideways(1);
        else if (key.IsCtrl || key.IsAlt) return;
        else
        {
            switch (key.AsRune.Value)
            {
                case 'j': ScrollTo(_top + 1); break;
                case 'k': ScrollTo(_top - 1); break;
                case 'f': ScrollTo(_top + page); break;
                case 'b': ScrollTo(_top - page); break;
                case 'd': ScrollTo(_top + Math.Max(1, page / 2)); break;
                case 'u': ScrollTo(_top - Math.Max(1, page / 2)); break;
                case 'g': ScrollTo(0); break;
                case 'G': ScrollTo(int.MaxValue); break;
                case 'q': Close(); break;
            }
        }
    }

    /// <summary>Rows for payload lines: the viewport less the title row.</summary>
    private int PageRows => Math.Max(1, Viewport.Height - 1);

    /// <summary>Scrolls so that <paramref name="top"/> is the first line shown, the last page ending at the last line.</summary>
    private void ScrollTo(int top)
    {
        int clamped = Math.Clamp(top, 0, Math.Max(0, _lines.Count - PageRows));
        if (clamped == _top) return;
        _top = clamped;
        SetNeedsDraw();
    }

    private void ScrollSideways(int direction)
    {
        int left = Math.Max(0, _left + direction * Math.Max(1, Viewport.Width / 2));
        if (left == _left) return;
        _left = left;
        SetNeedsDraw();
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        int width = Viewport.Width, height = Viewport.Height;
        var normal = GetAttributeForRole(VisualRole.Normal);
        SetAttribute(normal);
        for (int y = 0; y < height; y++) AddStr(0, y, new string(' ', width));
        if (height == 0) return true;
        DrawText(0, _title, 0, width, null, normal);

        int count = Math.Clamp(_lines.Count - _top, 0, height - 1);
        var depth = Depth;
        var spans = count > 0 && _colorizer is { } colorizer && depth != ColourDepth.None
            ? colorizer.ColorizeRange(_lines, _top, count) : null;
        for (int i = 0; i < count; i++)
            DrawText(i + 1, _lines[_top + i], _left, width, spans?[i], normal, depth);
        return true;
    }

    private void DrawText(int y, string text, int left, int width, IReadOnlyList<ColorSpan>? spans, Attribute normal,
        ColourDepth depth = ColourDepth.None)
    {
        CellText.Layout(text, left, width, _glyphs);
        foreach (var g in _glyphs)
        {
            SetAttribute(spans is null ? normal : ColourAt(spans, g.CharStart, depth, normal));
            AddStr(g.Column, y, g.Text);
        }
    }

    private static Attribute ColourAt(IReadOnlyList<ColorSpan> spans, int charIndex, ColourDepth depth, Attribute normal)
    {
        foreach (var s in spans)
            if (charIndex >= s.Start && charIndex < s.Start + s.Length) return TuiPalette.For(s.Class, depth, normal) ?? normal;
        return normal;
    }
}
