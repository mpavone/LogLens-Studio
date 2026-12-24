using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using LogLens.Core.Csv;

namespace LogLens.Gui.Grid;

/// <summary>
/// Keyboard and pointer input. Keys move the caret cell as in a spreadsheet: arrows by one cell, PgUp/PgDn by a page,
/// Home/End to the first/last column of the row, Ctrl+Home/End to the first/last cell, Tab/Shift+Tab to the
/// next/previous cell wrapping across rows; Shift extends the selection (Tab never does). Ctrl+A selects every row and
/// column, Ctrl+C copies, Ctrl+Shift+C copies with a row of the column names first, Escape cancels a running copy. A
/// click selects a cell, Shift+click or a drag a range; a right-click on a cell outside the selection selects that cell
/// before the context menu opens; a press on a header border resizes the column, a double-click fits it. A cut cell (wider than its column, or cut at
/// the display limit) gets its full text as tooltip, read on the thread pool; a marked row number gets its warning.
/// </summary>
public sealed partial class CsvGridView
{
    private bool _dragging;
    private GridPosition? _tipCell;                // the cell whose tooltip is shown or being read
    private CancellationTokenSource? _tipCts;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (HandleKey(e)) e.Handled = true;
    }

    /// <summary>Navigation, select all, copy; true when handled.</summary>
    private bool HandleKey(KeyEventArgs e)
    {
        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        if (hotkeys?.SelectAll.Any(g => g.Matches(e)) ?? (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control))
        {
            SelectAll();
            return true;
        }
        if ((hotkeys?.Copy.Any(g => g.Matches(e)) ?? (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control))
            || (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Control))
        {
            CopyInBackground();
            return true;
        }
        if (e.Key == Key.C && e.KeyModifiers == ((hotkeys?.CommandModifiers ?? KeyModifiers.Control) | KeyModifiers.Shift))
        {
            CopyInBackground(withHeader: true);
            return true;
        }
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && IsCopying)
        {
            CancelCopy();
            return true;
        }
        if (Viewport.RowCount == 0 || ColumnTotal == 0) return false;

        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var mods = e.KeyModifiers & ~KeyModifiers.Shift;
        var commandMods = hotkeys?.CommandModifiers ?? KeyModifiers.Control;
        var caret = Selection.Caret;
        long lastRow = Viewport.RowCount - 1;
        int lastColumn = ColumnTotal - 1;
        int page = Math.Max(1, Viewport.VisibleRows);
        GridPosition target;
        switch (e.Key)
        {
            case Key.Left when mods == KeyModifiers.None: target = caret with { Column = caret.Column - 1 }; break;
            case Key.Right when mods == KeyModifiers.None: target = caret with { Column = caret.Column + 1 }; break;
            case Key.Up when mods == KeyModifiers.None: target = caret with { Row = caret.Row - 1 }; break;
            case Key.Down when mods == KeyModifiers.None: target = caret with { Row = caret.Row + 1 }; break;
            case Key.PageUp when mods == KeyModifiers.None:
                target = caret with { Row = caret.Row - page };
                Viewport.ScrollPages(-1);
                break;
            case Key.PageDown when mods == KeyModifiers.None:
                target = caret with { Row = caret.Row + page };
                Viewport.ScrollPages(1);
                break;
            case Key.Home when mods == commandMods: target = new GridPosition(0, 0); break;
            case Key.End when mods == commandMods: target = new GridPosition(lastRow, lastColumn); break;
            case Key.Home when mods == KeyModifiers.None: target = caret with { Column = 0 }; break;
            case Key.End when mods == KeyModifiers.None: target = caret with { Column = lastColumn }; break;
            case Key.Tab when mods == KeyModifiers.None:
                target = shift ? Previous(caret, lastColumn) : Next(caret, lastRow, lastColumn);
                shift = false;
                break;
            default:
                return false;
        }
        MoveCaret(Clamp(target), shift);
        return true;
    }

    /// <summary>The next cell to the right, or the first of the next row; the last cell stays.</summary>
    private static GridPosition Next(GridPosition p, long lastRow, int lastColumn)
    {
        if (p.Column < lastColumn) return p with { Column = p.Column + 1 };
        return p.Row < lastRow ? new GridPosition(p.Row + 1, 0) : p;
    }

    /// <summary>The previous cell to the left, or the last of the previous row; the first cell stays.</summary>
    private static GridPosition Previous(GridPosition p, int lastColumn)
    {
        if (p.Column > 0) return p with { Column = Math.Min(p.Column - 1, lastColumn) };
        return p.Row > 0 ? new GridPosition(p.Row - 1, lastColumn) : p;
    }

    private void MoveCaret(GridPosition p, bool extend)
    {
        Selection.MoveTo(p, extend);
        RevealCaret();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetCurrentPoint(this);
        var p = point.Position;
        if (point.Properties.IsRightButtonPressed)
        {
            // As in a spreadsheet: the context menu acts on the selection, or on the clicked cell outside it.
            if (_cellRect.Contains(p) && CellAt(p) is { } clicked && !Selection.Contains(clicked)) MoveCaret(clicked, extend: false);
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (BorderAt(p) is { } column)
        {
            if (e.ClickCount >= 2)
            {
                FitColumn(column);
            }
            else
            {
                _resizeColumn = column;
                _dragStartX = p.X;
                _dragStartWidth = _layout.Width(column);
                e.Pointer.Capture(this);
            }
            e.Handled = true;
            return;
        }
        if (HeaderColumnAt(p) is { } headerColumn)
        {
            if (e.ClickCount == 1) HeaderClicked?.Invoke(this, headerColumn);   // a double-click is one click
            e.Handled = true;
            return;
        }
        if (!_cellRect.Contains(p) || CellAt(p) is not { } cell) return;
        MoveCaret(cell, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        _dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_resizeColumn >= 0 && _resizeColumn < _layout.Count && _settings is { } s)
        {
            double width = Math.Clamp(_dragStartWidth + p.X - _dragStartX, s.WidthOfChars(1), s.WidthOfChars(DragMaxChars));
            _layout.SetUserWidth(_resizeColumn, width);
            e.Handled = true;
            return;
        }
        if (_dragging)
        {
            // Above or below the cell area the drag scrolls a row towards the pointer; the caret cell is revealed.
            if (p.Y < _cellRect.Y) Viewport.ScrollRows(-1);
            else if (p.Y > _cellRect.Bottom) Viewport.ScrollRows(1);
            if (CellAt(p) is { } cell) MoveCaret(cell, extend: true);
            e.Handled = true;
            return;
        }
        var cursor = BorderAt(p) is not null ? s_resizeCursor ??= new Cursor(StandardCursorType.SizeWestEast) : null;
        if (!ReferenceEquals(Cursor, cursor)) Cursor = cursor;
        UpdateToolTip(p);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_resizeColumn < 0 && !_dragging) return;
        _resizeColumn = -1;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _resizeColumn = -1;
        _dragging = false;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ClearCellTip();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        double dx = e.Delta.X, dy = e.Delta.Y;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && dx == 0) (dx, dy) = (dy, 0);
        if (dy != 0)
        {
            _wheelRemainder -= dy * WheelRows;    // positive delta = towards the start
            long rows = (long)Math.Truncate(_wheelRemainder);
            _wheelRemainder -= rows;
            if (rows != 0) Viewport.ScrollRows(rows);
        }
        if (dx != 0) Viewport.SetHorizontal(Viewport.HorizontalOffset - dx * WheelRows * CharWidth);
        e.Handled = true;
    }

    /// <summary>The cell under <paramref name="p"/>, rows and columns clamped to the grid (a drag beyond the edges
    /// selects up to the last cell there); null without rows or columns.</summary>
    private GridPosition? CellAt(Point p)
    {
        if (Viewport.RowCount == 0 || _layout.Count == 0 || _settings is not { } s) return null;
        long row = Viewport.TopRow + (long)Math.Floor((p.Y - _cellRect.Y) / s.RowHeight);
        int column = _layout.ColumnAt(Math.Max(0, p.X - _cellRect.X + Viewport.HorizontalOffset));
        return Clamp(new GridPosition(row, column));
    }

    /// <summary>The column whose header is under <paramref name="p"/>, if any.</summary>
    private int? HeaderColumnAt(Point p)
    {
        if (_layout.Count == 0 || p.Y < 0 || p.Y >= _cellRect.Y || p.X < _cellRect.X || p.X > _cellRect.Right) return null;
        double x = p.X - _cellRect.X + Viewport.HorizontalOffset;
        if (x >= _layout.Right(_layout.Count - 1)) return null;   // past the last column
        return _layout.ColumnAt(x);
    }

    /// <summary>The column whose right border is under <paramref name="p"/> in the header row, if any.</summary>
    private int? BorderAt(Point p)
    {
        if (_layout.Count == 0 || p.Y < 0 || p.Y >= _cellRect.Y || p.X < _cellRect.X || p.X > _cellRect.Right) return null;
        double x = p.X - _cellRect.X + Viewport.HorizontalOffset;
        int column = _layout.ColumnAt(x);
        if (Math.Abs(_layout.Right(column) - x) <= BorderGrip) return column;
        if (column > 0 && Math.Abs(x - _layout.Left(column)) <= BorderGrip) return column - 1;
        return null;
    }

    private string? RowNumberWarningAt(Point p)
    {
        if (p.X >= _cellRect.X || p.Y < _cellRect.Y || p.Y >= _cellRect.Bottom || _settings is not { } s) return null;
        long row = Viewport.TopRow + (long)((p.Y - _cellRect.Y) / s.RowHeight);
        return row < Viewport.RowCount ? RowWarning(row) : null;
    }

    /// <summary>The tooltip for the pointer at <paramref name="p"/>: a marked row number's warning, or the full text
    /// of a cut cell once it is read (on the thread pool; the latest cell wins).</summary>
    private void UpdateToolTip(Point p)
    {
        if (p.X < _cellRect.X)
        {
            ClearCellTip();
            ToolTip.SetTip(this, RowNumberWarningAt(p));
            return;
        }
        GridPosition? cell = _cellRect.Contains(p) && CellAt(p) is { } c && c.Row < Viewport.RowCount ? c : null;
        if (cell is not null && cell == _tipCell) return;
        ClearCellTip();
        ToolTip.SetTip(this, null);
        if (cell is not { } target || !IsCut(target) || CellSource(target) is not { } source) return;
        _tipCell = target;
        var cts = _tipCts = new CancellationTokenSource();
        _ = ReadTipAsync(target, source, cts);
    }

    private async Task ReadTipAsync(GridPosition cell, GridCellSource source, CancellationTokenSource cts)
    {
        string? text;
        try
        {
            text = await Task.Run(source.ReadText, cts.Token);
        }
        catch (Exception)
        {
            text = null;   // cancelled, or the document or index changed under the read: no tooltip
        }
        if (cts.IsCancellationRequested || _tipCts != cts || _tipCell != cell) return;
        ToolTip.SetTip(this, text);
    }

    /// <summary>The drawn text of <paramref name="cell"/> was cut: wider than its column, or cut at the display
    /// limit.</summary>
    private bool IsCut(GridPosition cell) =>
        DrawnCell(cell.Row, cell.Column) is { Source: CsvCell source } shaped && (shaped.Collapsed || source.Truncated);

    private void ClearCellTip()
    {
        _tipCts?.Cancel();
        _tipCts = null;
        if (_tipCell is null) return;
        _tipCell = null;
        ToolTip.SetTip(this, null);
    }
}
