using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using LogLens.Core.Csv;

namespace LogLens.Gui.Grid;

/// <summary>
/// Drawing: the header row, the row-number column and the visible cells, each text shaped once and kept in a
/// <see cref="ShapedCellCache"/>. Shaping is synchronous, so a frame shapes until its budget is spent and leaves the
/// rest to the next frames (it schedules them itself). Only data the record cache already holds is drawn: the UI
/// thread never reads the document.
/// </summary>
public sealed partial class CsvGridView
{
    /// <summary>Shaping time per frame after which unshaped cells wait for the next frames (the first unshaped cell
    /// is always shaped).</summary>
    private static readonly TimeSpan ShapingBudget = TimeSpan.FromMilliseconds(12);

    private static readonly IBrush MatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x00), 0.35);

    /// <summary>The ⚠ suffix of a marked row number.</summary>
    internal const string WarningMarker = " ⚠";

    internal const string MalformedTip = "Malformed record";

    public override void Render(DrawingContext context)
    {
        var s = EnsureSettings();
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Brush("SystemControlBackgroundAltHighBrush", Brushes.White), bounds);
        var chrome = Brush("SystemControlBackgroundChromeMediumLowBrush", Brushes.LightGray);
        var gridPen = new Pen(Brush("SystemControlForegroundBaseLowBrush", Brushes.LightGray), 1);
        double header = _cellRect.Y, gutter = _cellRect.X;
        context.FillRectangle(chrome, new Rect(0, 0, _cellRect.Right, header));
        context.FillRectangle(chrome, new Rect(0, header, gutter, _cellRect.Height));

        _cells.BeginFrame();
        var rows = Rows;
        var index = Index;
        long rv = rows?.Version ?? 0, iv = index?.Version ?? 0;
        double offset = Viewport.HorizontalOffset;
        int firstColumn = -1, lastColumn = -1;
        if (_layout.Count > 0 && _cellRect.Width > 0)
        {
            firstColumn = _layout.ColumnAt(offset);
            lastColumn = firstColumn;
            while (lastColumn + 1 < _layout.Count && _layout.Left(lastColumn + 1) < offset + _cellRect.Width) lastColumn++;
        }

        var shaping = new Stopwatch();
        int shapedCells = 0;
        bool deferred = false;

        // Shapes (within the budget) or reuses a text; null when it waits for a later frame.
        // A null fixed alignment means it follows from the source: computed by alignmentOf only when shaping.
        ShapedCell? Shape(long row, int column, object source, Func<string> text, double maxWidth, CellStyle style,
            TextAlignment? alignment, Func<TextAlignment>? alignmentOf = null)
        {
            if (_cells.TryGetCurrent(rv, iv, row, column, source, maxWidth, style, alignment) is { } cached) return cached;
            if (shaping.Elapsed >= ShapingBudget)
            {
                deferred = true;
                return null;
            }
            shaping.Start();
            var cell = _cells.Add(rv, iv, row, column, source, text(), maxWidth, style,
                alignment ?? alignmentOf?.Invoke() ?? TextAlignment.Left);
            shaping.Stop();
            shapedCells++;
            return cell;
        }

        // Header row.
        if (firstColumn >= 0)
        {
            using (context.PushClip(new Rect(gutter, 0, _cellRect.Width, header)))
            {
                for (int c = firstColumn; c <= lastColumn; c++)
                {
                    if (HeaderText(c) is not { } h) continue;
                    double x = gutter + _layout.Left(c) - offset;
                    var shaped = Shape(-1, c, h.Text, () => h.Text, _layout.Width(c) - 2 * s.Padding, h.Style, TextAlignment.Left);
                    if (shaped is not null) DrawCellText(context, shaped, new Rect(x, 0, _layout.Width(c), header), s);
                }
            }
        }

        long top = Viewport.TopRow, count = Viewport.RowCount, last = -1;
        int textRows = 0, drawnCells = 0;
        var cache = _records;
        PinScreen();   // the rows drawn below, in the numbering drawn (cheap: no read)
        var highlighter = Highlighter;
        int? highlightColumn = ColumnFilter;
        if (rows is not null && index is not null && cache is not null)
        {
            using (context.PushClip(_cellRect))
                DrawSelection(context, firstColumn, lastColumn, (int)Math.Clamp(count - top, 0, Viewport.RenderedRows), s);
            using (context.PushClip(new Rect(0, header, _cellRect.Right, _cellRect.Height)))
            {
                for (int i = 0; i < Viewport.RenderedRows; i++)
                {
                    long row = top + i;
                    if (row >= count) break;
                    long record = rows.DocumentLine(row);
                    if (record < 0 || record >= index.RecordCount) break;
                    last = row;
                    double y = header + i * s.RowHeight;
                    bool hasRecord = cache.TryGet(row, out var rec);   // a miss is fetched in the background

                    // Row number (data rows from 1, whatever the header setting), marked when ragged or malformed.
                    bool warn = WarningFor(index, record, hasRecord ? rec : null) is not null;
                    string label = DataRowNumber(row).ToString(CultureInfo.InvariantCulture) + (warn ? WarningMarker : "");
                    var number = Shape(row, -1, label, () => label, gutter - 2 * s.Padding,
                        warn ? CellStyle.Warning : CellStyle.RowNumber, TextAlignment.Right);
                    if (number is not null) DrawCellText(context, number, new Rect(0, y, gutter, s.RowHeight), s);

                    if (!hasRecord || firstColumn < 0) continue;
                    textRows++;
                    using (context.PushClip(new Rect(gutter, y, _cellRect.Width, s.RowHeight)))
                    {
                        for (int c = firstColumn; c <= lastColumn; c++)
                        {
                            drawnCells++;
                            if (c >= rec.Cells.Count) continue;
                            var cell = rec.Cells[c];
                            if (cell.Text.Length == 0) continue;
                            var shaped = Shape(row, c, cell, () => CsvColumns.Display(cell.Text), _layout.Width(c) - 2 * s.Padding,
                                CellStyle.Text, null,
                                () => CsvColumns.IsNumber(cell.Text, index.Dialect) ? TextAlignment.Right : TextAlignment.Left);
                            if (shaped is null) continue;
                            var area = new Rect(gutter + _layout.Left(c) - offset, y, _layout.Width(c), s.RowHeight);
                            var matcher = highlightColumn is null || highlightColumn == c ? highlighter : null;
                            if (shaped.HighlightMatcher != matcher)
                            {
                                if (shaping.Elapsed >= ShapingBudget) deferred = true;
                                else
                                {
                                    shaping.Start();
                                    shaped.SetHighlights(matcher);
                                    shaping.Stop();
                                }
                            }
                            if (shaped.HighlightMatcher == matcher && matcher is not null)
                                DrawHighlights(context, shaped, area, s);
                            DrawCellText(context, shaped, area, s);
                        }
                    }
                }
            }
        }

        int drawnRows = last < 0 ? 0 : (int)(last - top + 1);
        DrawGridLines(context, gridPen, firstColumn, lastColumn, drawnRows, s);
        DrawCaretCell(context, drawnRows, s);

        _lastFrame = new GridFrameInfo(last < 0 ? -1 : top, last, firstColumn, lastColumn, drawnCells, textRows, shapedCells);
        FrameRendered?.Invoke(_lastFrame);
        if (deferred) Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Background);
    }

    /// <summary>The header text of <paramref name="column"/>: its name, a letter beyond the names (dim), or a letter
    /// when there are no names, after ▲ or ▼ on the sort column; null outside the columns.</summary>
    private (string Text, CellStyle Style)? HeaderText(int column)
    {
        if ((uint)column >= (uint)_layout.Count) return null;
        var names = HeaderNames;
        var (text, style) = names is null ? (CsvColumns.Name(column), CellStyle.Header)
            : column < names.Count ? (names[column], CellStyle.Header) : (CsvColumns.Name(column), CellStyle.Dim);
        return SortColumn == column ? ((SortDescending ? "▼ " : "▲ ") + text, style) : (text, style);
    }

    /// <summary>Why the row of <paramref name="record"/> is marked: malformed, or a field count other than the
    /// header's (the header names, or the first record's without them). A record with one empty field (an empty line)
    /// is not marked; while its decoded form (<paramref name="rec"/>) is not in, a one-field record is not marked
    /// yet.</summary>
    private string? WarningFor(CsvRecordIndex index, long record, CsvRecord? rec)
    {
        if (index.IsMalformed(record)) return MalformedTip;
        int expected = index.FieldCount(0);   // the header record's fields (its names are cut at MaxColumns)
        int fields = index.FieldCount(record);
        if (fields == expected) return null;
        if (fields == 1 && (rec is null || rec.Cells is [{ Text.Length: 0 }])) return null;
        return string.Format(CultureInfo.InvariantCulture, "{0} fields, header has {1}", fields, expected);
    }

    /// <summary>Draws a shaped text in its cell: padded left and right, centred vertically.</summary>
    private static void DrawCellText(DrawingContext context, ShapedCell cell, Rect area, GridSettings s)
    {
        double y = area.Y + Math.Max(0, (area.Height - cell.Layout.Height) / 2);
        cell.Layout.Draw(context, new Point(area.X + s.Padding, y));
    }

    private static void DrawHighlights(DrawingContext context, ShapedCell cell, Rect area, GridSettings s)
    {
        double y = area.Y + Math.Max(0, (area.Height - cell.Layout.Height) / 2);
        foreach (var r in cell.Highlights)
            context.FillRectangle(MatchBrush, new Rect(area.X + s.Padding + r.X, y + r.Y, r.Width, r.Height));
    }

    /// <summary>Column borders over the header and the drawn rows, row borders under each drawn row, and the edges of
    /// the frozen header row and row-number column.</summary>
    private void DrawGridLines(DrawingContext context, IPen pen, int firstColumn, int lastColumn, int drawnRows, GridSettings s)
    {
        double header = _cellRect.Y, gutter = _cellRect.X;
        double bottom = Math.Min(_cellRect.Bottom, header + drawnRows * s.RowHeight);
        if (firstColumn >= 0)
        {
            using (context.PushClip(new Rect(gutter, 0, _cellRect.Width, _cellRect.Bottom)))
            {
                for (int c = firstColumn; c <= lastColumn; c++)
                {
                    double x = Math.Floor(gutter + _layout.Right(c) - Viewport.HorizontalOffset) - 0.5;
                    context.DrawLine(pen, new Point(x, 0), new Point(x, bottom));
                }
            }
        }
        double right = Math.Min(_cellRect.Right, gutter + _layout.TotalWidth - Viewport.HorizontalOffset);
        for (int i = 1; i <= drawnRows; i++)
        {
            double y = Math.Floor(header + i * s.RowHeight) - 0.5;
            context.DrawLine(pen, new Point(0, y), new Point(Math.Max(gutter, right), y));
        }
        context.DrawLine(pen, new Point(0, header - 0.5), new Point(_cellRect.Right, header - 0.5));
        context.DrawLine(pen, new Point(gutter - 0.5, 0), new Point(gutter - 0.5, _cellRect.Bottom));
    }
}
