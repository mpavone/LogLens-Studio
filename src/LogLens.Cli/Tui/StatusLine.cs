using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tui;

/// <summary>The bottom line: <see cref="ViewerModel.StatusTextFor"/> the view's width in reverse video (a narrow screen
/// keeps the notice and the modes and shortens the file name).</summary>
internal sealed class StatusLine : View
{
    private readonly List<CellText.Glyph> _glyphs = [];
    private ViewerModel _model;

    public StatusLine(ViewerModel model) => _model = model ?? throw new ArgumentNullException(nameof(model));

    /// <summary>The model whose status is drawn (the window swaps it when it shows another view).</summary>
    public ViewerModel Model
    {
        get => _model;
        set
        {
            _model = value ?? throw new ArgumentNullException(nameof(value));
            SetNeedsDraw();
        }
    }

    /// <summary>The text for a width when another view than <see cref="Model"/>'s is shown (the CSV column view);
    /// null: the model's.</summary>
    public Func<int, string>? TextFor { get; set; }

    /// <summary>Draws so far (test seam: progress alone redraws at a limited rate).</summary>
    internal int DrawCount { get; private set; }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        DrawCount++;
        var normal = GetAttributeForRole(VisualRole.Normal);
        SetAttribute(new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Reverse));
        int width = Viewport.Width;
        AddStr(0, 0, new string(' ', Math.Max(0, width)));
        CellText.Layout(TextFor?.Invoke(width) ?? _model.StatusTextFor(width), 0, width, _glyphs);
        foreach (var g in _glyphs) AddStr(g.Column, 0, g.Text);
        return true;
    }
}
