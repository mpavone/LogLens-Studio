using LogLens.Gui.TextView;

namespace LogLens.Gui.Grid;

/// <summary>
/// Column widths of the grid in device-independent px, with their running left edges, so the column at an x offset
/// is a binary search (a file can have thousands of columns). A column is either automatic (its width follows the
/// estimate) or sized by the user (a drag or a fit), which later estimates leave alone. UI thread only.
/// </summary>
internal sealed class GridLayout
{
    private double[] _widths = [];
    private bool[] _user = [];
    private double[] _lefts = [0];
    private int _count;

    /// <summary>Raised when the column count or a width changed.</summary>
    public event EventHandler? Changed;

    public int Count => _count;

    /// <summary>Width of all columns together.</summary>
    public double TotalWidth => _lefts[_count];

    public double Left(int column) => _lefts[column];

    public double Right(int column) => _lefts[column + 1];

    public double Width(int column) => _widths[column];

    public bool IsUserSized(int column) => _user[column];

    /// <summary>The column containing <paramref name="x"/> (clamped to the first and last); -1 without columns.</summary>
    public int ColumnAt(double x)
    {
        if (_count == 0) return -1;
        int lo = 0, hi = _count - 1;   // last column whose left edge is <= x
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (_lefts[mid] <= x) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Sets the column count; columns added get <paramref name="width"/>(column) and are automatic, columns
    /// beyond <paramref name="count"/> are dropped.</summary>
    public void SetCount(int count, Func<int, double> width)
    {
        count = Math.Max(0, count);
        if (count == _count) return;
        if (count > _widths.Length)
        {
            int capacity = Math.Max(count, _widths.Length * 2);
            Array.Resize(ref _widths, capacity);
            Array.Resize(ref _user, capacity);
            Array.Resize(ref _lefts, capacity + 1);
        }
        for (int c = _count; c < count; c++)
        {
            _widths[c] = Sanitize(width(c));
            _user[c] = false;
        }
        int from = Math.Min(_count, count);
        _count = count;
        Recompute(from);
        OnChanged();
    }

    /// <summary>Sets a column sized by the user: later automatic widths do not change it.</summary>
    public void SetUserWidth(int column, double width)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)column, (uint)_count, nameof(column));
        width = Sanitize(width);
        _user[column] = true;
        if (_widths[column] == width) return;
        _widths[column] = width;
        Recompute(column);
        OnChanged();
    }

    /// <summary>Sets every automatic column to <paramref name="width"/>(column); with <paramref name="includeUser"/>
    /// the user-sized ones too, which become automatic again.</summary>
    public void SetAutoWidths(Func<int, double> width, bool includeUser = false)
    {
        int first = -1;
        for (int c = 0; c < _count; c++)
        {
            if (_user[c] && !includeUser) continue;
            _user[c] = false;
            double w = Sanitize(width(c));
            if (_widths[c] == w) continue;
            _widths[c] = w;
            if (first < 0) first = c;
        }
        if (first < 0) return;
        Recompute(first);
        OnChanged();
    }

    public void Clear()
    {
        if (_count == 0) return;
        _count = 0;
        _lefts[0] = 0;
        OnChanged();
    }

    private static double Sanitize(double width) => double.IsFinite(width) && width > 1 ? width : 1;

    private void Recompute(int from)
    {
        for (int c = from; c < _count; c++) _lefts[c + 1] = _lefts[c] + _widths[c];
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Scroll state of the CSV grid (UI thread only): the vertical position in rows (the text view's
/// <see cref="TextView.Viewport"/> math: <see cref="long"/> rows, a scrollbar of at most
/// <see cref="TextView.Viewport.MaxScrollSteps"/> steps) and the horizontal offset in px over the column widths.
/// </summary>
public sealed class GridViewport
{
    private readonly TextView.Viewport _rows = new();
    private readonly GridLayout _columns;
    private double _width;
    private double _horizontal;
    private bool _sizing, _rowsChangedWhileSizing;

    internal GridViewport(GridLayout columns)
    {
        _columns = columns;
        _rows.Changed += (_, _) =>
        {
            if (_sizing) _rowsChangedWhileSizing = true;
            else OnChanged();
        };
        _columns.Changed += (_, _) =>
        {
            Reclamp();
            OnChanged();
        };
    }

    /// <summary>Raised when the rows, the horizontal offset, the size or the columns changed.</summary>
    public event EventHandler? Changed;

    public long RowCount => _rows.RowCount;
    public long TopRow => _rows.TopRow;

    /// <summary>Fully visible rows.</summary>
    public int VisibleRows => _rows.VisibleRows;

    /// <summary>Rows to draw, a partially visible last row included.</summary>
    public int RenderedRows => _rows.RenderedRows;

    public bool IsAtEnd => _rows.IsAtEnd;

    /// <summary>Horizontal scroll offset in px from the left edge of the first column.</summary>
    public double HorizontalOffset => _horizontal;

    /// <summary>The first (possibly partly) visible column; 0 without columns.</summary>
    public int LeftColumn => Math.Max(0, _columns.ColumnAt(_horizontal));

    /// <summary>Width of the cell area (the row-number column excluded).</summary>
    public double Width => _width;

    /// <summary>Width of all columns.</summary>
    public double ContentWidth => _columns.TotalWidth;

    internal double ScrollBarViewportSize => _rows.ScrollBarViewportSize;
    internal double ScrollBarMaximum => _rows.ScrollBarMaximum;
    internal double ScrollBarValue => _rows.ScrollBarValue;
    internal double MaxHorizontal => Math.Max(0, _columns.TotalWidth - _width);

    /// <summary>Size of the cell area (header row and row-number column excluded) and the row height.</summary>
    public void SetSize(double width, double height, double rowHeight)
    {
        if (!double.IsFinite(width) || width < 0) width = 0;
        bool changed = width != _width;
        _width = width;
        changed |= Reclamp();
        _sizing = true;
        _rowsChangedWhileSizing = false;
        try
        {
            _rows.SetSize(width, height, rowHeight);
        }
        finally
        {
            _sizing = false;
        }
        if (changed || _rowsChangedWhileSizing) OnChanged();   // one event for the whole resize
    }

    public void SetRowCount(long rowCount) => _rows.SetRowCount(rowCount);

    public void ScrollRows(long delta) => _rows.ScrollRows(delta);

    public void ScrollPages(int delta) => _rows.ScrollPages(delta);

    public void ScrollToRow(long row, ScrollAlign align) => _rows.ScrollTo(row, align);

    public void ScrollToEnd() => _rows.ScrollToEnd();

    /// <summary>Maps a vertical scrollbar value back to a row.</summary>
    public void SetFromScrollBar(double value) => _rows.SetFromScrollBar(value);

    public void SetHorizontal(double offset)
    {
        if (double.IsNaN(offset)) offset = 0;
        double clamped = Math.Clamp(offset, 0, MaxHorizontal);
        if (clamped == _horizontal) return;
        _horizontal = clamped;
        OnChanged();
    }

    /// <summary>The smallest horizontal move that shows <paramref name="column"/> whole (its left edge when it is
    /// wider than the cell area).</summary>
    public void ScrollToColumn(int column)
    {
        if ((uint)column >= (uint)_columns.Count) return;
        double left = _columns.Left(column), right = _columns.Right(column);
        if (left < _horizontal) SetHorizontal(left);
        else if (right > _horizontal + _width) SetHorizontal(Math.Min(left, right - _width));
    }

    private bool Reclamp()
    {
        double h = Math.Clamp(_horizontal, 0, MaxHorizontal);
        if (h == _horizontal) return false;
        _horizontal = h;
        return true;
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
