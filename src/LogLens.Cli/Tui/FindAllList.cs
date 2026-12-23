using System.Globalization;
using LogLens.Core.Search;
using LogLens.Core.Viewing;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace LogLens.Cli.Tui;

internal enum ListResult
{
    None,
    Close,
    Go,     // Enter: <see cref="FindAllList.SelectedLine"/> is to be shown
}

/// <summary>
/// The find-all list: full screen, one row per matching line as <c>N: preview</c> (the preview is a bounded window
/// of the line around the first match, <see cref="LinePreview.Window"/>), a footer with the count. It reads the
/// model's <see cref="ViewerModel.FindAllResults"/> and grows while the search runs: <see cref="Refresh"/> (UI
/// thread, called on every model change) re-reads that source, so a result set superseded by a reload or a new
/// search is dropped. Lines are read lazily, only for the rows on screen, by a <see cref="VisibleLineCache"/> over
/// the source (background reads; the UI thread never blocks). The mouse wheel scrolls <see cref="WheelRows"/> rows.
/// Holds no viewing state of the log itself.
/// </summary>
internal sealed class FindAllList : View
{
    public const int WheelRows = 3;

    /// <summary>Chars of the line searched for the first match when choosing the preview window.</summary>
    private const int HitSearchChars = 8192;

    private ViewerModel _model;
    private readonly IApplication _app;
    private readonly List<CellText.Glyph> _glyphs = [];
    private FilteredRowSource? _source;
    private VisibleLineCache? _cache;
    private long _top, _selected;
    private int _redrawQueued;
    private bool _disposed;

    public FindAllList(ViewerModel model, IApplication app)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _app = app ?? throw new ArgumentNullException(nameof(app));
        Visible = false;
    }

    public bool IsOpen => Visible;

    /// <summary>The model whose find-all results are listed (the window swaps it when it shows another view, with the
    /// list closed).</summary>
    public ViewerModel Model
    {
        get => _model;
        set => _model = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>0-based document line of the selected row; -1 when the list is empty.</summary>
    public long SelectedLine => _source is { } s ? s.DocumentLine(_selected) : -1;

    public void Open()
    {
        _selected = _top = 0;
        Visible = true;
        Refresh();
    }

    public void Close()
    {
        Visible = false;
        Detach();
        SetNeedsDraw();
    }

    /// <summary>UI thread: picks up the model's current result set and redraws.</summary>
    public void Refresh()
    {
        if (!Visible || _disposed) return;
        Volatile.Write(ref _redrawQueued, 0);
        var current = _model.FindAllResults;
        if (!ReferenceEquals(current, _source))
        {
            Detach();
            _selected = _top = 0;
            if (current is not null)
            {
                _source = current;
                _source.Changed += OnBackgroundChange;
                _cache = new VisibleLineCache(_model.Document, current);
                _cache.LinesArrived += OnBackgroundChange;
            }
        }
        SetNeedsDraw();
    }

    private void Detach()
    {
        if (_source is not null) _source.Changed -= OnBackgroundChange;
        if (_cache is not null)
        {
            _cache.LinesArrived -= OnBackgroundChange;
            _cache.Dispose();
        }
        _source = null;
        _cache = null;
    }

    private void OnBackgroundChange(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _redrawQueued, 1) == 1) return;
        try
        {
            _app.Invoke(Refresh);
        }
        catch (Exception ex) when (ex is NotInitializedException or ObjectDisposedException or InvalidOperationException)
        {
            Volatile.Write(ref _redrawQueued, 0);
        }
    }

    private int PageRows => Math.Max(1, Viewport.Height - 1);

    private long Count => _source?.RowCount ?? 0;

    /// <summary>Applies a key while open; every key is consumed by the caller.</summary>
    public ListResult HandleKey(Key key)
    {
        var rune = key.AsRune;
        if (key == Key.Esc || (!key.IsCtrl && !key.IsAlt && rune.Value == 'q')) return ListResult.Close;
        if (key == Key.Enter) return Count > 0 ? ListResult.Go : ListResult.None;
        if (key == Key.CursorDown || (!key.IsCtrl && rune.Value == 'j')) Move(1);
        else if (key == Key.CursorUp || (!key.IsCtrl && rune.Value == 'k')) Move(-1);
        else if (key == Key.PageDown || key == Key.Space || (!key.IsCtrl && rune.Value == 'f')) Move(PageRows);
        else if (key == Key.PageUp || (!key.IsCtrl && rune.Value == 'b')) Move(-PageRows);
        else if (key == Key.Home || (!key.IsCtrl && rune.Value == 'g')) Move(long.MinValue);
        else if (key == Key.End || (!key.IsCtrl && rune.Value == 'G')) Move(long.MaxValue);
        return ListResult.None;
    }

    private void Move(long delta)
    {
        long count = Count;
        _selected = count == 0 ? 0
            : delta == long.MinValue ? 0
            : delta == long.MaxValue ? count - 1
            : Math.Clamp(_selected + delta, 0, count - 1);
        SetNeedsDraw();
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        int delta;
        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown)) delta = WheelRows;
        else if (mouse.Flags.HasFlag(MouseFlags.WheeledUp)) delta = -WheelRows;
        else return false;
        long max = Math.Max(0, Count - PageRows);
        _top = Math.Clamp(_top + delta, 0, max);
        _selected = Math.Clamp(_selected, _top, Math.Min(Math.Max(0, Count - 1), _top + PageRows - 1));
        SetNeedsDraw();
        return true;
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var normal = GetAttributeForRole(VisualRole.Normal);
        var selected = new Attribute(normal.Foreground, normal.Background, normal.Style | TextStyle.Reverse);
        int width = Viewport.Width, height = Viewport.Height;
        SetAttribute(normal);
        for (int y = 0; y < height; y++) AddStr(0, y, new string(' ', width));
        if (height == 0 || width == 0) return true;

        long count = Count;
        int rows = PageRows;
        if (_selected < _top) _top = _selected;
        else if (_selected >= _top + rows) _top = _selected - rows + 1;
        _top = Math.Clamp(_top, 0, Math.Max(0, count - rows));

        if (_source is { } source && _cache is { } cache && count > 0)
        {
            cache.Prefetch(_top, rows);
            for (int y = 0; y < rows && _top + y < count; y++)
            {
                long row = _top + y;
                string prefix = (source.DocumentLine(row) + 1).ToString(CultureInfo.InvariantCulture) + ": ";
                string text = cache.TryGet(row, out var line) ? Preview(line.Text, Math.Max(3, width - prefix.Length)) : "";
                SetAttribute(row == _selected ? selected : normal);
                CellText.Layout(prefix + text, 0, width, _glyphs);
                foreach (var g in _glyphs) AddStr(g.Column, y, g.Text);
            }
        }

        SetAttribute(normal);
        string footer = Footer(count);
        CellText.Layout(footer, 0, width, _glyphs);
        foreach (var g in _glyphs) AddStr(g.Column, height - 1, g.Text);
        return true;
    }

    private string Preview(string text, int maxChars)
    {
        var hits = _model.MatchesIn(text, 0, Math.Min(text.Length, HitSearchChars));
        return hits.Count > 0
            ? LinePreview.Window(text, hits[0].MatchStart, hits[0].MatchLength, maxChars)
            : LinePreview.Window(text, 0, 0, maxChars);
    }

    private string Footer(long count)
    {
        string lines = string.Create(CultureInfo.InvariantCulture, $"{count:N0} lines");
        string state = _model.IsSearching ? " (searching…)" : "";
        string notice = _model.Notice is { Length: > 0 } n ? "  " + n : "";
        return $"Find all: {lines}{state}  Enter: go  q: close{notice}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Detach();
        }
        base.Dispose(disposing);
    }
}
