using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Viewing;
using LogLens.Gui.TextView;
using MediaFontFamily = Avalonia.Media.FontFamily;

namespace LogLens.Gui.Grid;

/// <summary>What the last grid frame drew (diagnostics, tests): the first and last row and column in view, the data
/// cells drawn (visible columns × rows whose record was available), the rows whose record was available (the others
/// were drawn empty and are redrawn when their records arrive), and the cells this frame shaped.</summary>
internal readonly record struct GridFrameInfo(long FirstRow, long LastRow, int FirstColumn, int LastColumn, int DrawnCells,
    int TextRows, int ShapedCells = 0);

/// <summary>
/// Custom-drawn CSV/TSV grid: a frozen header row (the <see cref="HeaderNames"/>, or column letters), a frozen column of
/// 1-based data row numbers, and the cells of the visible rows × columns only, with own vertical and horizontal
/// scrollbars. Records come from a <see cref="VisibleRecordCache"/> the view creates over
/// <see cref="Document"/>, <see cref="Index"/> and <see cref="Rows"/>, which reads on the thread pool: the UI thread
/// never reads the document. A row whose record has not arrived is drawn empty and redrawn when it arrives (background
/// notifications are marshalled with <see cref="Dispatcher.UIThread"/> and coalesced into one refresh per posted job).
/// Column widths come from <see cref="CsvColumns.EstimateWidths"/> over the header names and the first 1,000 records as
/// they arrive in the cache; a header border can be dragged, or double-clicked to fit the visible rows.
/// </summary>
public sealed partial class CsvGridView : Control
{
    public static readonly StyledProperty<ITextDocument?> DocumentProperty =
        AvaloniaProperty.Register<CsvGridView, ITextDocument?>(nameof(Document));

    public static readonly StyledProperty<CsvRecordIndex?> IndexProperty =
        AvaloniaProperty.Register<CsvGridView, CsvRecordIndex?>(nameof(Index));

    public static readonly StyledProperty<IRowSource?> RowsProperty =
        AvaloniaProperty.Register<CsvGridView, IRowSource?>(nameof(Rows));

    /// <summary>Column names (decoded from the header record by the owner, off the UI thread); null = letters. Columns
    /// beyond the names show their letter, dim.</summary>
    public static readonly StyledProperty<IReadOnlyList<string>?> HeaderNamesProperty =
        AvaloniaProperty.Register<CsvGridView, IReadOnlyList<string>?>(nameof(HeaderNames));

    /// <summary>null = the default monospace font of the text view.</summary>
    public static readonly StyledProperty<MediaFontFamily?> FontFamilyProperty =
        AvaloniaProperty.Register<CsvGridView, MediaFontFamily?>(nameof(FontFamily));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<CsvGridView, double>(nameof(FontSize), 13);

    /// <summary>Search highlights: every match of this matcher in the drawn cells gets a background; null = none.</summary>
    public static readonly StyledProperty<TextMatcher?> HighlighterProperty =
        AvaloniaProperty.Register<CsvGridView, TextMatcher?>(nameof(Highlighter));

    /// <summary>When set, only the cells of this column are highlighted (a search restricted to one column).</summary>
    public static readonly StyledProperty<int?> ColumnFilterProperty =
        AvaloniaProperty.Register<CsvGridView, int?>(nameof(ColumnFilter));

    /// <summary>Records sampled for the column widths.</summary>
    internal const int SampleRecords = 1000;

    /// <summary>Chars of cell text the width sample stops at: a quarter of the record cache's budget, so the sample
    /// never evicts the visible rows (1,000 records of a 2,000-column file would not fit the cache at all).</summary>
    internal const long SampleMaxChars = VisibleRecordCache.DefaultMaxChars / 4;

    /// <summary>Width limits of a fitted column, in average chars.</summary>
    internal const int FitMinChars = 4, FitMaxChars = 200;

    /// <summary>Widest column a drag can make, in average chars.</summary>
    private const int DragMaxChars = 1000;

    /// <summary>Distance from a header border, in px, within which the pointer grabs it.</summary>
    private const double BorderGrip = 4;

    private const int WheelRows = 3;

    private const string AdvanceSample = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private static Cursor? s_resizeCursor;

    private readonly ScrollBar _vbar;
    private readonly ScrollBar _hbar;
    private readonly GridLayout _layout = new();
    private readonly ShapedCellCache _cells = new();
    private VisibleRecordCache? _records;
    private IRowSource? _subscribedRows;
    private GridSettings? _settings;
    private Rect _cellRect;
    private long _rowsVersion, _indexVersion;
    private int _rowsEpoch;           // incremented whenever the rows are replaced or renumbered
    private int _refreshPosted;       // 1 while a background refresh is queued on the UI thread
    private bool _syncingScrollBars;
    private bool _attached;
    private double _wheelRemainder;
    private GridFrameInfo _lastFrame = new(-1, -1, -1, -1, 0, 0);

    // Column-width sample: which of the first rows were seen, and the widest cell per column (chars, 4-60).
    private readonly bool[] _sampled = new bool[SampleRecords];
    private int _sampledCount;
    private int[] _estimate = [];
    private SampleState _sampleState;
    private long _sampleFrom, _sampleEnd;   // the rows of the sample chunk last requested
    private bool _subscribePosted;
    private double _widthsCharWidth;        // the char width the automatic column widths were computed with

    // A header border being dragged.
    private int _resizeColumn = -1;
    private double _dragStartX, _dragStartWidth;

    private enum SampleState { None, Requested, Done }

    public CsvGridView()
    {
        Focusable = true;
        ClipToBounds = true;
        Viewport = new GridViewport(_layout);
        _vbar = new ScrollBar { Orientation = Orientation.Vertical, AllowAutoHide = false, Visibility = ScrollBarVisibility.Visible };
        _hbar = new ScrollBar { Orientation = Orientation.Horizontal, AllowAutoHide = false, Visibility = ScrollBarVisibility.Visible };
        _vbar.ValueChanged += (_, e) => { if (!_syncingScrollBars) Viewport.SetFromScrollBar(e.NewValue); };
        _hbar.ValueChanged += (_, e) => { if (!_syncingScrollBars) Viewport.SetHorizontal(e.NewValue); };
        VisualChildren.Add(_vbar);
        VisualChildren.Add(_hbar);
        LogicalChildren.Add(_vbar);
        LogicalChildren.Add(_hbar);
        Viewport.Changed += OnViewportChanged;
        ActualThemeVariantChanged += (_, _) => InvalidateSettings();
    }

    public ITextDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    public CsvRecordIndex? Index
    {
        get => GetValue(IndexProperty);
        set => SetValue(IndexProperty, value);
    }

    public IRowSource? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public IReadOnlyList<string>? HeaderNames
    {
        get => GetValue(HeaderNamesProperty);
        set => SetValue(HeaderNamesProperty, value);
    }

    public MediaFontFamily? FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public TextMatcher? Highlighter
    {
        get => GetValue(HighlighterProperty);
        set => SetValue(HighlighterProperty, value);
    }

    public int? ColumnFilter
    {
        get => GetValue(ColumnFilterProperty);
        set => SetValue(ColumnFilterProperty, value);
    }

    /// <summary>Scroll state (UI thread only).</summary>
    public GridViewport Viewport { get; }

    /// <summary>Raised on the UI thread whenever <see cref="Viewport"/> changed.</summary>
    public event EventHandler? ViewportChanged;

    /// <summary>Scrolls as little as possible to show the cell (row and column clamped to the grid).</summary>
    public void ScrollToCell(long row, int column)
    {
        Viewport.ScrollToRow(row, ScrollAlign.MinimalReveal);
        if (_layout.Count > 0) Viewport.ScrollToColumn(Math.Clamp(column, 0, _layout.Count - 1));
    }

    internal GridFrameInfo LastFrame => _lastFrame;

    /// <summary>Test hook: called after every frame.</summary>
    internal Action<GridFrameInfo>? FrameRendered { get; set; }

    internal double RowHeight => _settings?.RowHeight ?? 0;
    internal double CharWidth => _settings?.CharWidth ?? 0;
    internal int ColumnCount => _layout.Count;
    internal double ColumnWidth(int column) => _layout.Width(column);

    /// <summary>Width of <paramref name="column"/> in average chars (padding excluded).</summary>
    internal int ColumnChars(int column) => CharWidth > 0 ? (int)Math.Round(_layout.Width(column) / CharWidth) - 1 : 0;

    /// <summary>x of the right border of <paramref name="column"/> in the view's coordinates.</summary>
    internal double ColumnBorderX(int column) => _cellRect.X + _layout.Right(column) - Viewport.HorizontalOffset;

    /// <summary>Requests made to the record cache for the width sample (tests).</summary>
    internal int SampleRequests { get; private set; }

    /// <summary>Chars of the records taken into the width sample (tests).</summary>
    internal long SampledChars { get; private set; }

    /// <summary>Record caches created (tests: one per batch of Document/Index/Rows changes).</summary>
    internal int CachesCreated { get; private set; }

    /// <summary>The width sample is complete: no further sample requests (tests).</summary>
    internal bool SampleComplete => _sampleState == SampleState.Done;

    internal ScrollBar VerticalScrollBar => _vbar;
    internal ScrollBar HorizontalScrollBar => _hbar;
    internal VisibleRecordCache? RecordCache => _records;

    /// <summary>The text shaped for a cell of the current rows (row -1: the header; column -1: the row number), if
    /// it was drawn and is still cached.</summary>
    internal ShapedCell? DrawnCell(long row, int column) =>
        Rows is { } rows && Index is { } index ? _cells.Peek(rows.Version, index.Version, row, column) : null;

    /// <summary>The row-number tooltip of <paramref name="row"/>: why it is marked, or null.</summary>
    internal string? RowWarning(long row)
    {
        if (Rows is not { } rows || Index is not { } index) return null;
        long record = rows.DocumentLine(row);
        if (record < 0 || record >= index.RecordCount) return null;
        CsvRecord? rec = _records is { } cache && cache.TryPeek(row, out var r) ? r : null;
        return WarningFor(index, record, rec);
    }

    /// <summary>Sets <paramref name="column"/> to the widest text of the visible rows and its header (only records
    /// already in the cache are measured), clamped to 4–200 chars.</summary>
    internal void FitColumn(int column)
    {
        if ((uint)column >= (uint)_layout.Count) return;
        var s = EnsureSettings();
        double widest = 0;
        if (HeaderText(column) is { } header) widest = Measure(header.Text, s, header.Style);
        if (_records is { } cache && Rows is { } rows)
        {
            long top = Viewport.TopRow, end = Math.Min(rows.RowCount, top + Viewport.RenderedRows);
            for (long row = top; row < end; row++)
            {
                if (!cache.TryPeek(row, out var rec) || column >= rec.Cells.Count) continue;
                string text = rec.Cells[column].Text;
                if (text.Length == 0) continue;
                if (text.Length > FitMaxChars * 2) text = text[..(FitMaxChars * 2)];
                widest = Math.Max(widest, Measure(CsvColumns.Display(text), s, CellStyle.Text));
            }
        }
        int chars = Math.Clamp((int)Math.Ceiling(widest / s.CharWidth - 0.01), FitMinChars, FitMaxChars);
        _layout.SetUserWidth(column, s.WidthOfChars(chars));
    }

    private static double Measure(string text, GridSettings s, CellStyle style)
    {
        using var layout = new TextLayout(text, style is CellStyle.Header or CellStyle.Dim ? s.HeaderTypeface : s.Typeface,
            s.FontSize, s.Foreground);
        return layout.WidthIncludingTrailingWhitespace;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty || change.Property == IndexProperty)
        {
            _layout.Clear();
            ReplaceRows();
        }
        else if (change.Property == RowsProperty)
        {
            ReplaceRows();
        }
        else if (change.Property == HeaderNamesProperty)
        {
            ResetSample();
            UpdateColumns();
            HarvestSample();
            InvalidateVisual();
        }
        else if (change.Property == FontFamilyProperty || change.Property == FontSizeProperty)
        {
            InvalidateSettings();
        }
        else if (change.Property == HighlighterProperty || change.Property == ColumnFilterProperty)
        {
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Subscribe();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Unsubscribe();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _vbar.Measure(availableSize);
        _hbar.Measure(availableSize);
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 400,
            double.IsFinite(availableSize.Height) ? availableSize.Height : 300);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var s = EnsureSettings();
        if (_widthsCharWidth != s.CharWidth)
        {
            // Widths made in another font (user sizes included) are recomputed from the estimate.
            _widthsCharWidth = s.CharWidth;
            _layout.SetAutoWidths(c => s.WidthOfChars(EstimatedChars(c)), includeUser: true);
        }
        UpdateColumns();
        double vw = _vbar.DesiredSize.Width, hh = _hbar.DesiredSize.Height;
        double header = Math.Min(s.RowHeight, finalSize.Height);
        double gutter = Math.Min(RowNumberWidth(s), Math.Max(0, finalSize.Width - vw));
        double cellW = Math.Max(0, finalSize.Width - vw - gutter);
        double cellH = Math.Max(0, finalSize.Height - hh - header);
        _cellRect = new Rect(gutter, header, cellW, cellH);
        _vbar.Arrange(new Rect(Math.Max(0, finalSize.Width - vw), header, vw, cellH));
        _hbar.Arrange(new Rect(gutter, header + cellH, cellW, hh));
        Viewport.SetSize(cellW, cellH, s.RowHeight);
        UpdateScrollBars();
        return finalSize;
    }

    /// <summary>Width of the row-number column: the digits of the last row number, a space and the ⚠ marker, plus
    /// padding.</summary>
    private double RowNumberWidth(GridSettings s) => s.WidthOfChars(Digits(Viewport.RowCount) + 2);

    private static int Digits(long rows) => Math.Max(1, (int)Math.Floor(Math.Log10(Math.Max(1, rows))) + 1);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = e.GetPosition(this);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || BorderAt(p) is not { } column) return;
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
        var cursor = BorderAt(p) is not null ? s_resizeCursor ??= new Cursor(StandardCursorType.SizeWestEast) : null;
        if (!ReferenceEquals(Cursor, cursor)) Cursor = cursor;
        ToolTip.SetTip(this, RowNumberWarningAt(p));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_resizeColumn < 0) return;
        _resizeColumn = -1;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _resizeColumn = -1;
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

    /// <summary>Document, index or rows replaced: a new record cache, fresh shaped cells and width sample.</summary>
    private void ReplaceRows()
    {
        Unsubscribe();
        _rowsEpoch++;
        _rowsVersion = Rows?.Version ?? 0;
        _indexVersion = Index?.Version ?? 0;
        ResetSample();
        Viewport.SetHorizontal(0);
        Viewport.SetRowCount(Rows?.RowCount ?? 0);
        UpdateColumns();
        ScheduleSubscribe();
        InvalidateArrange();
        InvalidateVisual();
    }

    /// <summary>Subscribes once the current batch of property changes is done: setting Document, Index and Rows one
    /// after another creates one record cache, not one per mismatched combination.</summary>
    private void ScheduleSubscribe()
    {
        if (!_attached || _subscribePosted) return;
        _subscribePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _subscribePosted = false;
            if (_attached) Subscribe();
        });
    }

    private void Subscribe()
    {
        if (_records is not null || Document is not { } doc || Index is not { } index || Rows is not { } rows) return;
        _records = new VisibleRecordCache(doc, index, rows);
        CachesCreated++;
        if (_sampleState == SampleState.Requested) _sampleState = SampleState.None;   // asked of a disposed cache
        _records.RecordsArrived += OnBackgroundChange;
        _subscribedRows = rows;
        rows.Changed += OnBackgroundChange;
        SyncRows();
        Prefetch();
    }

    private void Unsubscribe()
    {
        if (_subscribedRows is not null) _subscribedRows.Changed -= OnBackgroundChange;
        _subscribedRows = null;
        if (_records is not null)
        {
            _records.RecordsArrived -= OnBackgroundChange;
            _records.Dispose();
            _records = null;
        }
        _cells.Clear();
    }

    /// <summary>Any thread: queue one refresh on the UI thread unless one is already queued.</summary>
    private void OnBackgroundChange(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) == 0)
            Dispatcher.UIThread.Post(Refresh);
    }

    private void Refresh()
    {
        Volatile.Write(ref _refreshPosted, 0);
        if (_records is null) return;
        if (SyncRows()) Prefetch();
        HarvestSample();
        InvalidateVisual();
    }

    /// <summary>Takes the row count, versions and column count from the row source and index; true when the rows were
    /// renumbered or the index rebuilt.</summary>
    private bool SyncRows()
    {
        if (Rows is not { } rows || Index is not { } index) return false;
        long rv = rows.Version, iv = index.Version;
        bool renumbered = rv != _rowsVersion || iv != _indexVersion;
        if (renumbered)
        {
            _rowsVersion = rv;
            _indexVersion = iv;
            _rowsEpoch++;
            _cells.Clear();
            ResetSample();
        }
        int digits = Digits(Viewport.RowCount);
        Viewport.SetRowCount(rows.RowCount);
        if (Digits(Viewport.RowCount) != digits) InvalidateArrange();
        UpdateColumns();
        return renumbered;
    }

    /// <summary>Column count = the header names or the most fields of any record, whichever is more.</summary>
    private void UpdateColumns()
    {
        int count = Math.Max(HeaderNames?.Count ?? 0, Index?.MaxFieldCount ?? 0);
        if (count < _layout.Count) _layout.Clear();
        if (_settings is { } s) _layout.SetCount(count, c => s.WidthOfChars(EstimatedChars(c)));
        else if (count == 0) _layout.Clear();
    }

    private int EstimatedChars(int column) => column < _estimate.Length ? _estimate[column] : CsvColumns.MinWidth;

    private void ResetSample()
    {
        Array.Clear(_sampled);
        _sampledCount = 0;
        SampledChars = 0;
        _estimate = [];
        _sampleState = SampleState.None;
        if (HeaderNames is { Count: > 0 } names)
            MergeEstimate([new CsvRecord(-1, names.Select(n => new CsvCell(n, false, false)).ToArray(), false, false)]);
        ApplyEstimate();
    }

    /// <summary>
    /// Takes the records of the first <see cref="SampleRecords"/> rows that arrived in the cache into the width
    /// estimate (never reading: only what the cache holds). Once the visible rows are in, asks the cache for the rest
    /// in chunks sized to what is left of <see cref="SampleMaxChars"/> (at the average record size seen), so the sample
    /// never pushes the visible rows out. Done at <see cref="SampleMaxChars"/>, at <see cref="SampleRecords"/> records,
    /// or with every row of a complete index; no request is made after that.
    /// </summary>
    private void HarvestSample()
    {
        if (_records is not { } cache || Rows is not { } rows || Index is not { } index || _sampleState == SampleState.Done)
            return;
        long limit = Math.Min(SampleRecords, rows.RowCount);
        List<CsvRecord>? fresh = null;
        for (int r = 0; r < limit && SampledChars < SampleMaxChars; r++)
        {
            if (_sampled[r] || !cache.TryPeek(r, out var rec)) continue;
            _sampled[r] = true;
            _sampledCount++;
            (fresh ??= []).Add(rec);
            foreach (var cell in rec.Cells) SampledChars += cell.Text.Length;
        }
        if (fresh is not null)
        {
            MergeEstimate(fresh);
            ApplyEstimate();
        }

        bool requested = _sampleState == SampleState.Requested;
        if (SampledChars >= SampleMaxChars || _sampledCount >= SampleRecords || (_sampledCount >= limit && index.IsComplete))
        {
            _sampleState = SampleState.Done;
            if (requested) Prefetch();   // the cache's growth refetch follows the last window it was asked for
            return;
        }
        if (requested)
        {
            for (long r = _sampleFrom; r < _sampleEnd; r++)
                if (!_sampled[r]) return;   // the chunk is still arriving
            _sampleState = SampleState.None;
            Prefetch();
        }
        if (_sampledCount >= limit || !VisibleRowsCached(cache, rows)) return;

        int from = 0;
        while (from < limit && _sampled[from]) from++;
        long fit = _sampledCount == 0 ? 16 : (long)((SampleMaxChars - SampledChars) / Math.Max(1.0, (double)SampledChars / _sampledCount));
        int count = (int)Math.Clamp(fit, 1, limit - from);
        _sampleFrom = from;
        _sampleEnd = from + count;
        _sampleState = SampleState.Requested;
        SampleRequests++;
        cache.Prefetch(from, count);
    }

    private bool VisibleRowsCached(VisibleRecordCache cache, IRowSource rows)
    {
        long top = Viewport.TopRow, end = Math.Min(rows.RowCount, top + Math.Max(1, Viewport.RenderedRows));
        for (long r = top; r < end; r++)
            if (!cache.TryPeek(r, out _)) return false;
        return true;
    }

    private void MergeEstimate(IReadOnlyList<CsvRecord> records)
    {
        var widths = CsvColumns.EstimateWidths(records);
        if (widths.Length > _estimate.Length)
        {
            int old = _estimate.Length;
            Array.Resize(ref _estimate, widths.Length);
            Array.Fill(_estimate, CsvColumns.MinWidth, old, widths.Length - old);
        }
        for (int c = 0; c < widths.Length; c++) _estimate[c] = Math.Max(_estimate[c], widths[c]);
    }

    private void ApplyEstimate()
    {
        if (_settings is { } s) _layout.SetAutoWidths(c => s.WidthOfChars(EstimatedChars(c)));
    }

    /// <summary>Fetches the rendered rows plus a page above and below, so scrolling finds them ready.</summary>
    private void Prefetch()
    {
        if (_records is null) return;
        var (first, count) = PrefetchWindow();
        _records.Prefetch(first, count);
    }

    private (long First, int Count) PrefetchWindow()
    {
        int page = Math.Max(1, Viewport.RenderedRows);
        return (Viewport.TopRow - page, 3 * page);
    }

    /// <summary>Every row of the prefetch window is cached (so a <see cref="Prefetch"/> changes no request).</summary>
    private bool WindowCached()
    {
        var (first, count) = PrefetchWindow();
        long start = Math.Max(0, first), end = Math.Min(Viewport.RowCount, first + count);
        for (long r = start; r < end; r++)
            if (!_records!.TryPeek(r, out _)) return false;
        return true;
    }

    private void OnViewportChanged(object? sender, EventArgs e)
    {
        _cells.Capacity = Math.Max(1024, 4 * (Viewport.RenderedRows + 1) * Math.Max(1, VisibleColumnCount()));
        UpdateScrollBars();
        // A viewport window that is not all cached replaces the cache's pending request (a sample chunk included).
        bool replaces = _records is not null && !WindowCached();
        Prefetch();
        if (replaces && _sampleState == SampleState.Requested) _sampleState = SampleState.None;
        InvalidateVisual();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    private int VisibleColumnCount()
    {
        if (_layout.Count == 0) return 0;
        int first = _layout.ColumnAt(Viewport.HorizontalOffset);
        int last = _layout.ColumnAt(Viewport.HorizontalOffset + Viewport.Width);
        return last - first + 1;
    }

    private void UpdateScrollBars()
    {
        _syncingScrollBars = true;
        try
        {
            double thumb = Viewport.ScrollBarViewportSize;
            _vbar.Maximum = Viewport.ScrollBarMaximum;
            _vbar.ViewportSize = thumb;
            _vbar.LargeChange = Math.Max(1, thumb);
            _vbar.SmallChange = Viewport.VisibleRows > 0 ? thumb / Viewport.VisibleRows : 1;
            _vbar.Value = Viewport.ScrollBarValue;

            double cellW = _cellRect.Width;
            _hbar.Maximum = Viewport.MaxHorizontal;
            _hbar.ViewportSize = cellW;
            _hbar.LargeChange = Math.Max(1, cellW * 0.9);
            _hbar.SmallChange = Math.Max(1, WheelRows * CharWidth);
            _hbar.Value = Viewport.HorizontalOffset;
        }
        finally
        {
            _syncingScrollBars = false;
        }
    }

    private void InvalidateSettings()
    {
        _settings = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Font metrics and brushes, measured once per font/theme change (UI thread). Columns follow in the next
    /// arrange.</summary>
    private GridSettings EnsureSettings()
    {
        if (_settings is { } current) return current;
        var typeface = new Typeface(FontFamily ?? LogTextView.DefaultFontFamily);
        var header = new Typeface(typeface.FontFamily, typeface.Style, FontWeight.SemiBold);
        double size = FontSize is > 0 and < 1000 ? FontSize : 13;
        double charWidth, lineHeight;
        using (var sample = new TextLayout(AdvanceSample, typeface, size, Brushes.Black))
        {
            charWidth = sample.WidthIncludingTrailingWhitespace / AdvanceSample.Length;
            lineHeight = Math.Ceiling(sample.Height);
        }
        if (!(charWidth > 0)) charWidth = size * 0.6;
        if (!(lineHeight > 0)) lineHeight = Math.Ceiling(size * 1.3);

        var s = new GridSettings(typeface, header, size, charWidth, lineHeight, lineHeight + 4,
            Brush("SystemControlForegroundBaseHighBrush", Brushes.Black),
            Brush("SystemControlForegroundBaseMediumBrush", Brushes.Gray),
            Brush("SystemControlForegroundBaseMediumBrush", Brushes.Gray),
            Brushes.DarkOrange);
        _settings = s;
        _cells.Settings = s;
        return s;
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush ? brush : fallback;
}
