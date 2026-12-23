using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tui;

/// <summary>
/// The CSV / TSV column view: the header row pinned at the top in bold (header names, or A, B, C… without a header),
/// then one row per record (<see cref="CsvColumnModel.VisibleRows"/>), the columns from
/// <see cref="CsvColumnModel.LeftColumn"/> separated by <c>│</c>, each cell padded to its column's width or cut with
/// <c>…</c>; the cell of the current match is drawn in reverse video. Attributes only (bold, reverse), so it reads the
/// same on a monochrome terminal. Keeps the model's size in step with its viewport; the mouse wheel scrolls. Holds no
/// viewing state of its own.
/// </summary>
internal sealed class CsvColumnView : View
{
    public const string Separator = "│";
    private const char Ellipsis = '…';

    private readonly List<CellText.Glyph> _glyphs = [];
    private CsvColumnModel? _model;
    private (long Version, int Width, int Height)? _shown;   // what the last draw showed

    public CsvColumnView()
    {
        Visible = false;
        ViewportChanged += (_, _) => _model?.Resize(Viewport.Height, Viewport.Width);
    }

    /// <summary>The model drawn; null while the column view is not shown.</summary>
    public CsvColumnModel? Model
    {
        get => _model;
        set
        {
            if (ReferenceEquals(_model, value)) return;
            _model = value;
            _shown = null;
            _model?.Resize(Viewport.Height, Viewport.Width);
            SetNeedsDraw();
        }
    }

    /// <summary>The model shows something else than the last draw. UI thread.</summary>
    public bool IsStale() => _model is { } m && _shown != (m.DrawVersion, Viewport.Width, Viewport.Height);

    protected override bool OnDrawingContent(DrawContext? context)
    {
        if (_model is not { } model) return true;
        long version = model.DrawVersion;   // before reading: a change while drawing draws again
        var rows = model.VisibleRows();
        _shown = (version, Viewport.Width, Viewport.Height);
        if (!model.WidthsReady) return true;   // the layout is not known yet: no row drawn in a provisional one
        var normal = GetAttributeForRole(VisualRole.Normal);
        var bold = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Bold);
        var reverse = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Reverse);
        int left = model.LeftColumn, columns = model.ColumnCount;
        var match = model.CurrentMatch;

        DrawRow(0, model, left, columns, model.ColumnName, _ => bold, bold);
        for (int y = 1; y < Viewport.Height && y - 1 < rows.Count; y++)
        {
            var row = rows[y - 1];
            if (row.Cells is not { } cells) continue;   // not read yet
            int matchColumn = match is { } m && m.Record == row.Record ? m.Column : -1;
            DrawRow(y, model, left, columns, c => c < cells.Count ? cells[c] : "",
                c => c == matchColumn ? reverse : normal, normal);
        }
        return true;
    }

    /// <summary>Draws one row: cells from column <paramref name="left"/>, separated by <see cref="Separator"/>, until
    /// the right edge.</summary>
    private void DrawRow(int y, CsvColumnModel model, int left, int columns, Func<int, string> text,
        Func<int, Attribute> cellAttribute, Attribute separator)
    {
        int width = Viewport.Width;
        for (int c = left, x = 0; c < columns && x < width; c++)
        {
            if (c > left)
            {
                SetAttribute(separator);
                AddStr(x, y, Separator);
                if (++x >= width) break;
            }
            int w = Math.Min(model.WidthOf(c), width - x);
            SetAttribute(cellAttribute(c));
            AddStr(x, y, new string(' ', w));
            DrawCell(text(c), x, y, model.WidthOf(c), w);
            x += model.WidthOf(c);
        }
    }

    /// <summary>Draws <paramref name="text"/> in a column <paramref name="width"/> wide at (<paramref name="x"/>,
    /// <paramref name="y"/>), cut with an ellipsis when longer; only <paramref name="visible"/> columns of it show.</summary>
    private void DrawCell(string text, int x, int y, int width, int visible)
    {
        bool cut = CellText.ColumnOf(text, text.Length) > width;
        int room = cut ? width - 1 : width;
        CellText.Layout(text, 0, Math.Min(room, visible), _glyphs);
        foreach (var g in _glyphs) AddStr(x + g.Column, y, g.Text);
        if (cut && room < visible) AddStr(x + room, y, Ellipsis.ToString());
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (_model is not { } model) return false;
        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown)) model.ScrollRows(LogView.WheelLines);
        else if (mouse.Flags.HasFlag(MouseFlags.WheeledUp)) model.ScrollRows(-LogView.WheelLines);
        else return false;
        return true;
    }
}
