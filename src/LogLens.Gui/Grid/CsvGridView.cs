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

    /// <summary>Record 0 is the header (its row source skips it): data row numbers count from record 1 (M4).</summary>
    public static readonly StyledProperty<bool> HasHeaderProperty =
        AvaloniaProperty.Register<CsvGridView, bool>(nameof(HasHeader));

    /// <summary>The column the rows are sorted by (its header starts with ▲ or ▼); null = file order.</summary>
    public static readonly StyledProperty<int?> SortColumnProperty =
        AvaloniaProperty.Register<CsvGridView, int?>(nameof(SortColumn));

    /// <summary>The sort of <see cref="SortColumn"/> is descending (▼).</summary>
    public static readonly StyledProperty<bool> SortDescendingProperty =
        AvaloniaProperty.Register<CsvGridView, bool>(nameof(SortDescending));

    /// <summary>Records sampled for the column widths.</summary>
    internal const int SampleRecords = 1000;

    /// <summary>Chars the width sample stops at, counted as the record cache charges them
    /// (<see cref="VisibleRecordCache.ChargeOf"/>: text plus a per-cell overhead): a quarter of the cache's budget, so
    /// the sample never evicts the visible rows (1,000 records of a 2,000-column file would not fit the cache at all).</summary>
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
    private int _sampleStalls;              // arrivals in a row that brought nothing of the requested chunk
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
        Selection.Changed += OnSelectionModelChanged;
        ActualThemeVariantChanged += (_, _) =>
        {
            ResetSelectionBrushes();
            InvalidateSettings();
        };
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

    public int? SortColumn
    {
        get => GetValue(SortColumnProperty);
        set => SetValue(SortColumnProperty, value);
    }

    public bool SortDescending
    {
        get => GetValue(SortDescendingProperty);
        set => SetValue(SortDescendingProperty, value);
    }

    /// <summary>A click on a column's header (not on its border): the column.</summary>
    public event EventHandler<int>? HeaderClicked;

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

    public bool HasHeader
    {
        get => GetValue(HasHeaderProperty);
        set => SetValue(HasHeaderProperty, value);
    }

    /// <summary>Scroll state (UI thread only).</summary>
    public GridViewport Viewport { get; }

    /// <summary>Raised on the UI thread whenever <see cref="Viewport"/> changed.</summary>
    public event EventHandler? ViewportChanged;

    /// <summary>Shows <paramref name="row"/> as <paramref name="align"/> says, taking the rows that arrived meanwhile
    /// first (a row the owner just learnt of is not clamped away).</summary>
    public void ScrollToRow(long row, ScrollAlign align)
    {
        if (SyncRows()) Prefetch();
        Viewport.ScrollToRow(row, align);
    }

    /// <summary>Shows the last row (follow), taking the rows that arrived meanwhile first.</summary>
    public void ScrollToEnd()
    {
        if (SyncRows()) Prefetch();
        Viewport.ScrollToEnd();
    }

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

    /// <summary>Budget chars (<see cref="VisibleRecordCache.ChargeOf"/>) of the records taken into the width sample.</summary>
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
            ClampSelection();   // fewer names may mean fewer columns
            HarvestSample();
            InvalidateVisual();
            SelectionChanged?.Invoke(this, EventArgs.Empty);   // the column names changed
        }
        else if (change.Property == FontFamilyProperty || change.Property == FontSizeProperty)
        {
            InvalidateSettings();
        }
        else if (change.Property == SortColumnProperty || change.Property == SortDescendingProperty)
        {
            _cells.Clear();   // the header's arrow
            InvalidateVisual();
        }
        else if (change.Property == HasHeaderProperty)
        {
            _cells.Clear();   // the row numbers change
            InvalidateVisual();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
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
        CancelCopy();
        ClearCellTip();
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

    /// <summary>Width of the row-number column: the digits of the last row number (a data row number: under a filter
    /// it exceeds the row count), a space and the ⚠ marker, plus padding.</summary>
    private double RowNumberWidth(GridSettings s) =>
        s.WidthOfChars(Digits(Viewport.RowCount == 0 ? 0 : DataRowNumber(Viewport.RowCount - 1)) + 2);

    private static int Digits(long rows) => Math.Max(1, (int)Math.Floor(Math.Log10(Math.Max(1, rows))) + 1);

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
        ResetSelection();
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
        _records = new VisibleRecordCache(doc, index, rows, maxCells: MaxColumns);   // the fields shown, no more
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
        long before = Viewport.RowCount;
        int digits = Digits(before);
        Viewport.SetRowCount(rows.RowCount);
        if (Digits(Viewport.RowCount) != digits) InvalidateArrange();
        UpdateColumns();
        if (renumbered) ResetSelection();
        else if (before == 0 && Viewport.RowCount > 0) SelectionChanged?.Invoke(this, EventArgs.Empty);  // its cell has content now
        else ClampSelection();
        return renumbered;
    }

    /// <summary>Most columns the grid shows (Excel's limit, M15): a record with more fields (e.g. minified JSON viewed
    /// as CSV) shows its first ones; the layout, header and width estimate never grow past it.</summary>
    public const int MaxColumns = 16_384;

    /// <summary>Column count = the header names or the most fields of any record, whichever is more, at most
    /// <see cref="MaxColumns"/> (the layout follows it once the font is measured).</summary>
    private int ColumnTotal => Math.Min(MaxColumns, Math.Max(HeaderNames?.Count ?? 0, Index?.MaxFieldCount ?? 0));

    /// <summary>Sets the layout's columns to <see cref="ColumnTotal"/>.</summary>
    private void UpdateColumns()
    {
        int count = ColumnTotal;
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
        _sampleStalls = 0;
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
    /// or with every row of a complete index (rows appended later reopen it while under both caps); no request is made
    /// while it is done.
    /// </summary>
    private void HarvestSample()
    {
        if (_records is not { } cache || Rows is not { } rows || Index is not { } index) return;
        long limit = Math.Min(SampleRecords, rows.RowCount);
        if (_sampleState == SampleState.Done)
        {
            // Done because every row was in: rows appended since then join the sample (up to its record and char caps).
            if (_sampledCount >= limit || SampledChars >= SampleMaxChars) return;
            _sampleState = SampleState.None;
        }
        List<CsvRecord>? fresh = null;
        for (int r = 0; r < limit && SampledChars < SampleMaxChars; r++)
        {
            if (_sampled[r] || !cache.TryPeek(r, out var rec)) continue;
            _sampled[r] = true;
            _sampledCount++;
            (fresh ??= []).Add(rec);
            SampledChars += VisibleRecordCache.ChargeOf(rec);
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
            bool complete = true;
            for (long r = _sampleFrom; r < _sampleEnd && complete; r++) complete = _sampled[r];
            if (!complete)
            {
                // Still arriving, unless arrivals keep bringing nothing of it (the request was replaced, or its rows
                // were evicted before they were taken): then it is asked again, and after a few such rounds the
                // sample ends with what it has, so it always reaches Done.
                if (fresh is not null) _sampleStalls = 0;
                else if (++_sampleStalls >= MaxSampleStalls)
                {
                    _sampleState = SampleState.Done;
                    Prefetch();
                    return;
                }
                else return;
            }
            _sampleState = SampleState.None;
            Prefetch();
        }
        if (_sampledCount >= limit || !VisibleRowsCached(cache, rows)) return;

        int from = 0;
        while (from < limit && _sampled[from]) from++;
        // Size the chunk by the records' charge in the cache (sampled ones, else the visible ones) and never ask for
        // more than the cache holds next to the prefetch window around the screen.
        double average = _sampledCount > 0 ? (double)SampledChars / _sampledCount : VisibleAverageCharge(cache, rows);
        average = Math.Max(1.0, average);
        long room = VisibleRecordCache.DefaultMaxChars - (long)(average * 3 * Math.Max(1, Viewport.RenderedRows));
        long fit = (long)(Math.Min(SampleMaxChars - SampledChars, room) / average);
        if (fit < 1)
        {
            _sampleState = SampleState.Done;   // no room left for a sample next to the screen
            return;
        }
        int count = (int)Math.Clamp(fit, 1, limit - from);
        _sampleFrom = from;
        _sampleEnd = from + count;
        _sampleState = SampleState.Requested;
        SampleRequests++;
        cache.Prefetch(from, count);
    }

    /// <summary>Arrivals that bring nothing of a requested sample chunk before the sample gives up on it.</summary>
    private const int MaxSampleStalls = 3;

    /// <summary>The average charge of the visible rows (all cached when called).</summary>
    private double VisibleAverageCharge(VisibleRecordCache cache, IRowSource rows)
    {
        long top = Viewport.TopRow, end = Math.Min(rows.RowCount, top + Math.Max(1, Viewport.RenderedRows));
        long sum = 0;
        int n = 0;
        for (long r = top; r < end; r++)
            if (cache.TryPeek(r, out var rec)) { sum += VisibleRecordCache.ChargeOf(rec); n++; }
        return n == 0 ? 1.0 : (double)sum / n;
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
        int count = Math.Min(widths.Length, MaxColumns);
        if (count > _estimate.Length)
        {
            int old = _estimate.Length;
            Array.Resize(ref _estimate, count);
            Array.Fill(_estimate, CsvColumns.MinWidth, old, count - old);
        }
        for (int c = 0; c < count; c++) _estimate[c] = Math.Max(_estimate[c], widths[c]);
    }

    private void ApplyEstimate()
    {
        if (_settings is { } s) _layout.SetAutoWidths(c => s.WidthOfChars(EstimatedChars(c)));
    }

    /// <summary>Fetches the rendered rows plus a page above and below, so scrolling finds them ready; the rendered
    /// rows are pinned in the cache (<see cref="PinScreen"/>).</summary>
    private void Prefetch()
    {
        if (_records is null) return;
        PinScreen();
        var (first, count) = PrefetchWindow();
        _records.Prefetch(first, count);
    }

    /// <summary>Pins the rendered rows of the current numbering in the record cache: however wide, they stay cached
    /// (no endless refetch of a screen over the cache's budget).</summary>
    private void PinScreen() => _records?.Pin(Viewport.TopRow, Math.Max(1, Viewport.RenderedRows));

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
        ClearCellTip();   // the pointer is over another cell now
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
