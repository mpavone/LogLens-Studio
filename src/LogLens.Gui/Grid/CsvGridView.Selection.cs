using System.Buffers;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Viewing;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Grid;

/// <summary>Where the full text of a grid cell is read from (on the thread pool), with what the details bar names it:
/// the 1-based data row number and the column's header name (its letter without one).</summary>
internal readonly record struct GridCellSource(ITextDocument Document, CsvRecordIndex Index, long Record, int Column,
    long RowNumber, string ColumnName)
{
    /// <summary>Full text shown for one cell (details bar, tooltip): <see cref="CsvRecordReader.ReadCell"/>'s 64 KiB.</summary>
    public const int MaxChars = 65536;

    /// <summary>Reads the cell's full text, up to <see cref="MaxChars"/> (thread pool only: reads the document).</summary>
    public string ReadText() => CsvRecordReader.ReadCell(Document, Index, Record, Column, MaxChars);
}

/// <summary>
/// Cell selection and copy: a rectangle from <see cref="CellSelection.Anchor"/> to <see cref="CellSelection.Caret"/>
/// (rows of the row source), drawn as a filled range with the caret cell outlined. Copy writes the range as TSV (cells
/// joined with tab, rows with CRLF, a cell with a tab, CR, LF or quote quoted with its quotes doubled, as Excel
/// pastes it), built on the thread pool from full cells; the header record is never part of it (the row source has no
/// row for it), but a copy "with header" starts with a row of the selected columns' names (<see cref="ColumnName"/>). Over <see cref="MaxCopyChars"/> the copy is refused and <see cref="CopyTooLarge"/> raised.
/// </summary>
public sealed partial class CsvGridView
{
    /// <summary>A record longer than this is not decoded for a copy (refused as too large): its decoded text alone
    /// could not be held. Records over 16 MiB are malformed and end at the next line break, so this is rare.</summary>
    internal const int MaxCopyRecordBytes = 256 * 1024 * 1024;

    /// <summary>Bytes a copied record may have beyond 4 bytes per char still allowed (delimiters, quotes, line
    /// breaks): a longer record would decode far more than the copy could hold.</summary>
    internal const int CopyRecordSlackBytes = 1 << 20;

    /// <summary>Chars that make a TSV cell quoted.</summary>
    private static readonly SearchValues<char> TsvSpecial = SearchValues.Create("\t\r\n\"");

    private CancellationTokenSource? _copyCts;   // the copy being built, if any
    private IBrush? _selectionBrush, _caretBrush;
    private Pen? _caretPen;

    /// <summary>The selected cells (UI thread). Reset to the first cell when the rows are replaced or renumbered.</summary>
    public CellSelection Selection { get; } = new();

    /// <summary>Raised on the UI thread when the selection changed, or when its cells may show other content (rows
    /// replaced or renumbered, the first rows arrived).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Raised on the UI thread when a copy was refused because its text exceeds the clipboard limit
    /// (<see cref="SelectionText.MaxClipboardChars"/> chars = 64 MB of UTF-16).</summary>
    public event EventHandler? CopyTooLarge;

    /// <summary>Clipboard limit in chars (tests lower it).</summary>
    internal long MaxCopyChars { get; set; } = SelectionText.MaxClipboardChars;

    /// <summary>True while a copy text is being built.</summary>
    internal bool IsCopying => _copyCts is not null;

    /// <summary>Selects from <paramref name="anchor"/> to <paramref name="caret"/> (clamped to the grid); with
    /// <paramref name="reveal"/>, scrolls as little as possible to show the caret cell.</summary>
    public void Select(GridPosition anchor, GridPosition caret, bool reveal)
    {
        Selection.Select(Clamp(anchor), Clamp(caret));
        if (reveal) RevealCaret();
    }

    /// <summary>Selects every row × column (Ctrl+A, Edit › Select All).</summary>
    internal void SelectAll()
    {
        if (Viewport.RowCount > 0 && ColumnTotal > 0)
            Selection.Select(new GridPosition(0, 0), new GridPosition(Viewport.RowCount - 1, ColumnTotal - 1));
    }

    /// <summary>The TSV text of the selection, built on the thread pool from full cells; null when the rows changed
    /// meanwhile, the text exceeds <see cref="MaxCopyChars"/> (then <see cref="CopyTooLarge"/> is raised) or the build
    /// was cancelled — by <paramref name="ct"/>, a newer copy, a selection change, Escape, new rows or detaching.</summary>
    /// <remarks>With <paramref name="withHeader"/>, the text starts with a row of the selected columns' names.</remarks>
    public async Task<string?> GetSelectedTextAsync(CancellationToken ct, bool withHeader = false)
    {
        var cts = BeginCopy(ct);
        try
        {
            return await BuildSelectedTextAsync(cts.Token, withHeader);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            EndCopy(cts);
        }
    }

    /// <summary>Copies the selection to the clipboard as TSV (nothing for a refused or cancelled copy).</summary>
    /// <remarks>As in <see cref="LogTextView.CopyAsync"/>: cancellation is checked on the UI thread right before the
    /// clipboard write.</remarks>
    /// <remarks>With <paramref name="withHeader"/>, the text starts with a row of the selected columns' names.</remarks>
    public async Task CopyAsync(bool withHeader = false)
    {
        var cts = BeginCopy(CancellationToken.None);
        try
        {
            string? text = await BuildSelectedTextAsync(cts.Token, withHeader);
            if (text is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            cts.Token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(text);
            cts.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            EndCopy(cts);
        }
    }

    /// <summary>Cancels the copy being built, if any.</summary>
    public void CancelCopy()
    {
        var cts = _copyCts;
        _copyCts = null;
        cts?.Cancel();
    }

    /// <summary>Ctrl+C (Ctrl+Shift+C <paramref name="withHeader"/>): copies without blocking the caller; failures are
    /// traced, not thrown.</summary>
    internal async void CopyInBackground(bool withHeader = false)
    {
        try
        {
            await CopyAsync(withHeader);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"CsvGridView: copy failed: {ex}");
        }
    }

    /// <summary>Where to read the full text of <paramref name="p"/> from, with its row number and column name; null
    /// outside the grid's rows and columns.</summary>
    internal GridCellSource? CellSource(GridPosition p)
    {
        if (Document is not { } doc || Index is not { } index || Rows is not { } rows) return null;
        if ((ulong)p.Row >= (ulong)rows.RowCount || (uint)p.Column >= (uint)ColumnTotal) return null;
        long record = rows.DocumentLine(p.Row);
        if (record < 0 || record >= index.RecordCount) return null;
        return new GridCellSource(doc, index, record, p.Column, DataRowNumber(p.Row), ColumnName(p.Column));
    }

    /// <summary>The 1-based data row number shown for <paramref name="row"/> (M4/M10): its record, less the header,
    /// plus one — under a filter, view rows and data rows differ.</summary>
    internal long DataRowNumber(long row) =>
        Rows?.DocumentLine(row) is >= 0 and var record ? DataRowOfRecord(record, HasHeader) : row + 1;

    /// <summary>The 1-based data row number of <paramref name="record"/> (M4/M10): the record less the header, plus
    /// one. Every row number the user sees — row-number column, details bar, status, find all, go to row — comes
    /// from here.</summary>
    internal static long DataRowOfRecord(long record, bool hasHeader) => record - (hasHeader ? 1 : 0) + 1;

    /// <summary>The record of 1-based data row <paramref name="dataRow"/> (the inverse of
    /// <see cref="DataRowOfRecord"/>).</summary>
    internal static long RecordOfDataRow(long dataRow, bool hasHeader) => dataRow - 1 + (hasHeader ? 1 : 0);

    /// <summary>The header name of <paramref name="column"/>, or its letter when the header has no (or an empty) name
    /// for it.</summary>
    internal string ColumnName(int column) =>
        HeaderNames is { } names && column < names.Count && names[column].Length > 0 ? names[column] : CsvColumns.Name(column);

    private CancellationTokenSource BeginCopy(CancellationToken ct)
    {
        CancelCopy();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _copyCts = cts;
        return cts;
    }

    private void EndCopy(CancellationTokenSource cts)
    {
        if (_copyCts == cts) _copyCts = null;
        cts.Dispose();
    }

    /// <summary>Builds the selection's TSV on the thread pool; throws <see cref="OperationCanceledException"/> when
    /// <paramref name="token"/> is cancelled, also after the build but before this continuation ran on the UI thread.</summary>
    private async Task<string?> BuildSelectedTextAsync(CancellationToken token, bool withHeader)
    {
        if (Document is not { } doc || Index is not { } index || Rows is not { } rows || ColumnTotal == 0
            || rows.RowCount == 0)
            return null;
        var (from, to) = Selection.Ordered;
        long version = rows.Version, indexVersion = index.Version, max = MaxCopyChars;
        string? header = withHeader ? HeaderTsv(from.Column, to.Column) : null;
        var result = await Task.Run(
            () => BuildTsv(doc, index, rows, version, indexVersion, from, to, max, token, header), token);
        token.ThrowIfCancellationRequested();
        if (result.TooLarge) CopyTooLarge?.Invoke(this, EventArgs.Empty);
        return result.Text;
    }

    /// <summary>
    /// The TSV text of the cells from <paramref name="from"/> to <paramref name="to"/> (inclusive corners): each record
    /// read whole with cells cut at what is left of <paramref name="maxChars"/> (so a cell is copied in full or the
    /// copy is too large). Null text when the rows or the index changed (<paramref name="version"/>,
    /// <paramref name="indexVersion"/>); <see cref="SelectionText.Result.TooLarge"/> beyond <paramref name="maxChars"/>
    /// or for a record over <see cref="MaxCopyRecordBytes"/>. Any thread; reads the document.
    /// </summary>
    internal static SelectionText.Result BuildTsv(ITextDocument doc, CsvRecordIndex index, IRowSource rows, long version,
        long indexVersion, GridPosition from, GridPosition to, long maxChars, CancellationToken ct, string? headerRow = null)
    {
        var sb = new StringBuilder(headerRow);
        if (sb.Length > maxChars) return new SelectionText.Result(null, true);
        for (long row = from.Row; row <= to.Row; row++)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Version != version || index.Version != indexVersion || row >= rows.RowCount) return default;
            long record = rows.DocumentLine(row);
            if (record < 0 || record >= index.RecordCount) return default;
            if (row > from.Row || headerRow is not null) sb.Append("\r\n");
            long bytes = index.RecordEnd(record) - index.RecordStart(record);
            long left = maxChars - sb.Length;
            // A UTF-16 char takes at most 4 bytes in any encoding: a record longer than that (plus slack) cannot fit
            // what is left, and is not decoded at all.
            long cap = Math.Min(MaxCopyRecordBytes, 4 * (left + 1) + CopyRecordSlackBytes);
            if (left < 0 || bytes > cap) return new SelectionText.Result(null, true);
            var rec = CsvRecordReader.Read(doc, index, record, (int)Math.Min(int.MaxValue, left + 1), (int)Math.Max(0, bytes));
            for (int c = from.Column; c <= to.Column; c++)
            {
                if (c > from.Column) sb.Append('\t');
                if (c >= rec.Cells.Count) continue;
                var cell = rec.Cells[c];
                if (cell.Truncated) return new SelectionText.Result(null, true);
                AppendTsvCell(sb, cell.Text);
            }
            if (sb.Length > maxChars) return new SelectionText.Result(null, true);
        }
        if (rows.Version != version || index.Version != indexVersion) return default;
        return new SelectionText.Result(sb.ToString(), false);
    }

    /// <summary>The names of columns <paramref name="from"/> to <paramref name="to"/> as one TSV row (no line break).</summary>
    private string HeaderTsv(int from, int to)
    {
        var sb = new StringBuilder();
        for (int c = from; c <= to; c++)
        {
            if (c > from) sb.Append('\t');
            AppendTsvCell(sb, ColumnName(c));
        }
        return sb.ToString();
    }

    /// <summary>Appends a cell as Excel reads TSV: quoted, with its quotes doubled, when it holds a tab, CR, LF or
    /// quote.</summary>
    private static void AppendTsvCell(StringBuilder sb, string text)
    {
        if (text.AsSpan().IndexOfAny(TsvSpecial) < 0)
        {
            sb.Append(text);
            return;
        }
        sb.Append('"').Append(text.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
    }

    /// <summary><paramref name="p"/> within the rows and columns (the first cell when there are none).</summary>
    private GridPosition Clamp(GridPosition p) =>
        new(Math.Clamp(p.Row, 0, Math.Max(0, Viewport.RowCount - 1)), Math.Clamp(p.Column, 0, Math.Max(0, ColumnTotal - 1)));

    private void RevealCaret() => ScrollToCell(Selection.Caret.Row, Selection.Caret.Column);

    private void OnSelectionModelChanged(object? sender, EventArgs e)
    {
        CancelCopy();
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Rows replaced or renumbered: the selection goes back to the first cell, and its listeners re-read
    /// what it shows even when it was there already.</summary>
    private void ResetSelection()
    {
        CancelCopy();
        _dragging = false;
        var first = new GridPosition(0, 0);
        if (Selection.Anchor == first && Selection.Caret == first) SelectionChanged?.Invoke(this, EventArgs.Empty);
        else Selection.Select(first, first);
    }

    /// <summary>Keeps the selection within the rows and columns when they shrank without being renumbered.</summary>
    private void ClampSelection()
    {
        var (anchor, caret) = (Clamp(Selection.Anchor), Clamp(Selection.Caret));
        Selection.Select(anchor, caret);
    }

    /// <summary>Fills the selected cells of the drawn rows (a range of more than one cell), under their text.</summary>
    private void DrawSelection(DrawingContext context, int firstColumn, int lastColumn, int drawnRows, GridSettings s)
    {
        if (Selection.IsSingleCell || firstColumn < 0) return;
        var (a, b) = Selection.Ordered;
        long top = Viewport.TopRow;
        long r0 = Math.Max(a.Row, top), r1 = Math.Min(b.Row, top + drawnRows - 1);
        int c0 = Math.Max(a.Column, firstColumn), c1 = Math.Min(b.Column, lastColumn);
        if (r0 > r1 || c0 > c1) return;
        double x = _cellRect.X + _layout.Left(c0) - Viewport.HorizontalOffset;
        double right = _cellRect.X + _layout.Right(c1) - Viewport.HorizontalOffset;
        double y = _cellRect.Y + (r0 - top) * s.RowHeight;
        context.FillRectangle(SelectionBrush, new Rect(x, y, right - x, (r1 - r0 + 1) * s.RowHeight));
    }

    /// <summary>Outlines the caret cell when it is drawn.</summary>
    private void DrawCaretCell(DrawingContext context, int drawnRows, GridSettings s)
    {
        var caret = Selection.Caret;
        long top = Viewport.TopRow;
        if (caret.Row < top || caret.Row >= top + drawnRows || (uint)caret.Column >= (uint)_layout.Count) return;
        double x = _cellRect.X + _layout.Left(caret.Column) - Viewport.HorizontalOffset;
        double y = _cellRect.Y + (caret.Row - top) * s.RowHeight;
        _caretPen ??= new Pen(_caretBrush ??= CreateAccentBrush(1), 2);
        using (context.PushClip(_cellRect))
            context.DrawRectangle(null, _caretPen, new Rect(x + 1, y + 1, Math.Max(0, _layout.Width(caret.Column) - 2), s.RowHeight - 2));
    }

    private IBrush SelectionBrush => _selectionBrush ??= CreateAccentBrush(0.3);

    private IBrush CreateAccentBrush(double opacity)
    {
        var color = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? value) && value is Color c
            ? c
            : Color.FromRgb(0x33, 0x99, 0xFF);
        return new ImmutableSolidColorBrush(color, opacity);
    }

    /// <summary>Theme changed: the accent brushes are made again.</summary>
    private void ResetSelectionBrushes()
    {
        _selectionBrush = _caretBrush = null;
        _caretPen = null;
    }

    /// <summary>Formats the details text of a cell.</summary>
    internal static string DetailsText(GridCellSource source, string text) =>
        string.Create(CultureInfo.InvariantCulture, $"Row {source.RowNumber:N0}, {source.ColumnName}: {text}");
}
