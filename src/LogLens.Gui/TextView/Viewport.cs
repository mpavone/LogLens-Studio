using LogLens.Core.Viewing;
namespace LogLens.Gui.TextView;

/// <summary>How <see cref="Viewport.ScrollTo"/> positions the requested row.</summary>
public enum ScrollAlign
{
    /// <summary>Requested row becomes the first visible row (clamped at the end).</summary>
    Top,
    /// <summary>Requested row is placed in the middle of the page.</summary>
    Center,
    /// <summary>No movement if the row is fully visible, otherwise the smallest movement that reveals it.</summary>
    MinimalReveal,
}

/// <summary>
/// UI-free scroll math of the text view. Rows are <see cref="long"/> (may exceed 2^31); the scrollbar uses
/// <see cref="double"/> with at most <see cref="MaxScrollSteps"/> steps. Not thread-safe (UI thread only).
/// </summary>
public sealed class Viewport
{
    /// <summary>Upper bound of <see cref="ScrollBarMaximum"/>.</summary>
    public const double MaxScrollSteps = 1e9;

    private long _rowCount;
    private long _topRow;
    private int _visibleRows;
    private int _renderedRows;
    private double _lineHeight;
    private double _width;
    private double _horizontal;
    private double _widest;

    /// <summary>Raised when TopRow, HorizontalOffset, size, row count or WidestLine changed.</summary>
    public event EventHandler? Changed;

    public long RowCount => _rowCount;
    public long TopRow => _topRow;

    /// <summary>Fully visible rows: floor(height / lineHeight).</summary>
    public int VisibleRows => _visibleRows;

    /// <summary>Rows to draw: ceil(height / lineHeight), i.e. including a partially visible last row.</summary>
    public int RenderedRows => _renderedRows;

    public double HorizontalOffset => _horizontal;

    /// <summary>Widest line reported so far (monotonic until <see cref="ResetHorizontalExtent"/>).</summary>
    public double WidestLine => _widest;

    /// <summary>Largest TopRow: the last row is fully visible there. At least one row counts as visible, so a
    /// transient 0-height layout keeps the last row as top (end-follow keeps working).</summary>
    private long MaxTop => Math.Max(0, _rowCount - Math.Max(1, _visibleRows));

    /// <summary>True when the last row is visible (TopRow is at its maximum).</summary>
    public bool IsAtEnd => _topRow >= MaxTop;

    /// <summary>Thumb size of the vertical scrollbar: <see cref="VisibleRows"/> in scrollbar units (scaled like
    /// <see cref="ScrollBarValue"/> when the range exceeds <see cref="MaxScrollSteps"/>).</summary>
    public double ScrollBarViewportSize
    {
        get
        {
            long max = MaxTop;
            if (max <= MaxScrollSteps) return _visibleRows;
            return (double)_visibleRows / max * MaxScrollSteps;
        }
    }

    public double ScrollBarMaximum => Math.Min(MaxTop, MaxScrollSteps);

    public double ScrollBarValue
    {
        get
        {
            long max = MaxTop;
            if (max <= MaxScrollSteps) return _topRow;
            if (_topRow >= max) return MaxScrollSteps;      // exact end
            return Math.Min((double)_topRow / max * MaxScrollSteps, MaxScrollSteps);
        }
    }

    /// <summary>Width is the text area width (gutter excluded); height and lineHeight in device-independent px.</summary>
    public void SetSize(double width, double height, double lineHeight)
    {
        if (!double.IsFinite(width) || width < 0) width = 0;
        if (!double.IsFinite(height) || height < 0) height = 0;
        if (!double.IsFinite(lineHeight) || lineHeight <= 0) lineHeight = 0;

        int visible = 0, rendered = 0;
        if (lineHeight > 0)
        {
            double rows = height / lineHeight;
            visible = (int)Math.Min(Math.Floor(rows), int.MaxValue - 1);
            rendered = (int)Math.Min(Math.Ceiling(rows), int.MaxValue - 1);
        }

        bool changed = width != _width || lineHeight != _lineHeight || visible != _visibleRows || rendered != _renderedRows;
        _width = width;
        _lineHeight = lineHeight;
        _visibleRows = visible;
        _renderedRows = rendered;
        changed |= Reclamp();
        if (changed) OnChanged();
    }

    public void SetRowCount(long rowCount)
    {
        if (rowCount < 0) rowCount = 0;
        bool changed = rowCount != _rowCount;
        _rowCount = rowCount;
        changed |= Reclamp();
        if (changed) OnChanged();
    }

    public void ScrollRows(long delta) => SetTop(SaturatingAdd(_topRow, delta));

    public void ScrollPages(int delta)
    {
        long page = Math.Max(1, _visibleRows - 1);      // keep one row of context
        long step;
        try { step = checked(page * delta); }
        catch (OverflowException) { step = delta < 0 ? long.MinValue : long.MaxValue; }
        ScrollRows(step);
    }

    public void ScrollTo(long row, ScrollAlign align)
    {
        if (_rowCount == 0) { SetTop(0); return; }
        row = Math.Clamp(row, 0, _rowCount - 1);
        switch (align)
        {
            case ScrollAlign.Top:
                SetTop(row);
                break;
            case ScrollAlign.Center:
                SetTop(row - Math.Max(0, _visibleRows - 1) / 2);
                break;
            default:
                if (row < _topRow) SetTop(row);
                else if (_visibleRows > 0 && row >= _topRow + _visibleRows) SetTop(row - _visibleRows + 1);
                else if (_visibleRows == 0) SetTop(row);
                break;
        }
    }

    public void ScrollToEnd() => SetTop(MaxTop);

    public void SetHorizontal(double offset)
    {
        if (double.IsNaN(offset)) offset = 0;
        double clamped = Math.Clamp(offset, 0, MaxHorizontal);
        if (clamped == _horizontal) return;
        _horizontal = clamped;
        OnChanged();
    }

    public void ReportLineWidth(double width)
    {
        if (!double.IsFinite(width) || width <= _widest) return;
        _widest = width;
        OnChanged();
    }

    /// <summary>Forgets the widest line and scrolls back to column 0: call when rows were renumbered
    /// (row-source <see cref="IRowSource.Version"/> changed), since widths of other rows no longer apply.</summary>
    public void ResetHorizontalExtent()
    {
        if (_widest == 0 && _horizontal == 0) return;
        _widest = 0;
        _horizontal = 0;
        OnChanged();
    }

    /// <summary>Maps a scrollbar value back to a row; 0 is row 0 and the maximum is the last page.</summary>
    public void SetFromScrollBar(double value)
    {
        long max = MaxTop;
        if (double.IsNaN(value) || value <= 0) { SetTop(0); return; }
        if (max <= MaxScrollSteps) { SetTop(value >= max ? max : (long)Math.Round(value)); return; }
        if (value >= MaxScrollSteps) { SetTop(max); return; }
        SetTop((long)Math.Round(value / MaxScrollSteps * max));
    }

    private double MaxHorizontal => Math.Max(0, _widest - _width);

    private void SetTop(long top)
    {
        top = Math.Clamp(top, 0, MaxTop);
        if (top == _topRow) return;
        _topRow = top;
        OnChanged();
    }

    /// <summary>Re-clamps TopRow and HorizontalOffset after a size/row-count/width change; true if either moved.</summary>
    private bool Reclamp()
    {
        bool moved = false;
        long top = Math.Clamp(_topRow, 0, MaxTop);
        if (top != _topRow) { _topRow = top; moved = true; }
        double h = Math.Clamp(_horizontal, 0, MaxHorizontal);
        if (h != _horizontal) { _horizontal = h; moved = true; }
        return moved;
    }

    private static long SaturatingAdd(long a, long b)
    {
        long r = unchecked(a + b);
        if (((a ^ r) & (b ^ r)) < 0) return b < 0 ? long.MinValue : long.MaxValue;
        return r;
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
