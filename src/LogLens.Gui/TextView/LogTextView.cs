using LogLens.Core.Viewing;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using MediaFontFamily = Avalonia.Media.FontFamily;

namespace LogLens.Gui.TextView;

/// <summary>What the last frame drew (diagnostics, tests): first and last row in the viewport, and how many of
/// them had their text available (the others were drawn empty and are redrawn when their lines arrive), how many
/// rows this frame shaped and the time it spent shaping.</summary>
internal readonly record struct FrameInfo(long FirstRow, long LastRow, int TextRows, int ShapedRows = 0, double ShapingMs = 0);

/// <summary>
/// Custom-drawn log view: a gutter with 1-based document line numbers and the text area, with vertical and
/// horizontal scrollbars. Draws visible rows only, shaped with <see cref="TextLayout"/> and cached in a
/// <see cref="ShapedLineCache"/>. Line text comes from a <see cref="VisibleLineCache"/>, which reads on the
/// thread pool: the UI thread never reads the document. Rows not fetched yet are drawn empty and redrawn when
/// they arrive. Background notifications (<see cref="IRowSource.Changed"/>, lines arrived) are marshalled with
/// <see cref="Dispatcher.UIThread"/> and coalesced into one refresh per posted job.
/// </summary>
public sealed partial class LogTextView : Control
{
    public static readonly StyledProperty<ITextDocument?> DocumentProperty =
        AvaloniaProperty.Register<LogTextView, ITextDocument?>(nameof(Document));

    public static readonly StyledProperty<IRowSource?> RowsProperty =
        AvaloniaProperty.Register<LogTextView, IRowSource?>(nameof(Rows));

    /// <summary>null = the default monospace font (see <see cref="ResolveDefaultFontName"/>).</summary>
    public static readonly StyledProperty<MediaFontFamily?> FontFamilyProperty =
        AvaloniaProperty.Register<LogTextView, MediaFontFamily?>(nameof(FontFamily));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<LogTextView, double>(nameof(FontSize), 13);

    public static readonly StyledProperty<int> TabWidthProperty =
        AvaloniaProperty.Register<LogTextView, int>(nameof(TabWidth), 4);

    public static readonly StyledProperty<bool> ShowLineNumbersProperty =
        AvaloniaProperty.Register<LogTextView, bool>(nameof(ShowLineNumbers), true);

    /// <summary>Gutter labels drawn in place of the 1-based line numbers (a JSON Lines formatted view: the source line
    /// number on each record's first line, blank elsewhere); null = the line numbers.</summary>
    public static readonly StyledProperty<ILineLabels?> LineLabelsProperty =
        AvaloniaProperty.Register<LogTextView, ILineLabels?>(nameof(LineLabels));

    /// <summary>Search highlights: every match of this matcher in the drawn rows gets a background, the match equal to
    /// the selection a stronger one; null = none.</summary>
    public static readonly StyledProperty<TextMatcher?> HighlighterProperty =
        AvaloniaProperty.Register<LogTextView, TextMatcher?>(nameof(Highlighter));

    /// <summary>Default font list (first installed wins), then the generic <c>monospace</c>.</summary>
    internal static readonly string[] DefaultFontNames = ["Cascadia Mono", "JetBrains Mono", "DejaVu Sans Mono", "Menlo", "Consolas"];

    /// <summary>Rows scrolled by one mouse-wheel notch (and columns, ×average char width, with Shift).</summary>
    private const int WheelRows = 3;

    /// <summary>Shaping time per frame after which further unshaped rows are left for the next frames (the
    /// first unshaped row is always shaped, so a frame can exceed this by one row's shaping).</summary>
    private static readonly TimeSpan ShapingBudget = TimeSpan.FromMilliseconds(8);

    /// <summary>Sample used to measure the font's average advance.</summary>
    private const string AdvanceSample = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private static MediaFontFamily? s_defaultFont;

    private readonly ScrollBar _vbar;
    private readonly ScrollBar _hbar;
    private readonly ShapedLineCache _shaped = new();
    private VisibleLineCache? _lines;
    private IRowSource? _subscribedRows;
    private ShapingSettings? _settings;
    private Rect _textRect;
    private long _rowsVersion;
    private long _maxLineNumber;      // largest 1-based line number seen (gutter width); reset with the rows
    private int _maxLabelChars;       // widest label drawn (gutter width with LineLabels); reset with the rows
    private int _rowsEpoch;           // incremented whenever rows are replaced or renumbered
    private int _refreshPosted;       // 1 while a background refresh is queued on the UI thread
    private bool _syncingScrollBars;
    private bool _attached;
    private double _wheelRemainder;
    private FrameInfo _lastFrame = new(-1, -1, 0);

    public LogTextView()
    {
        Focusable = true;
        ClipToBounds = true;
        _vbar = new ScrollBar { Orientation = Orientation.Vertical, AllowAutoHide = false, Visibility = ScrollBarVisibility.Visible };
        _hbar = new ScrollBar { Orientation = Orientation.Horizontal, AllowAutoHide = false, Visibility = ScrollBarVisibility.Visible };
        _vbar.ValueChanged += (_, e) => { if (!_syncingScrollBars) Viewport.SetFromScrollBar(e.NewValue); };
        _hbar.ValueChanged += (_, e) => { if (!_syncingScrollBars) Viewport.SetHorizontal(e.NewValue); };
        VisualChildren.Add(_vbar);
        VisualChildren.Add(_hbar);
        LogicalChildren.Add(_vbar);
        LogicalChildren.Add(_hbar);
        Viewport.Changed += OnViewportChanged;
        Selection.Changed += OnSelectionChanged;
        ActualThemeVariantChanged += (_, _) => InvalidateSettings();
    }

    public ITextDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    public IRowSource? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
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

    public int TabWidth
    {
        get => GetValue(TabWidthProperty);
        set => SetValue(TabWidthProperty, value);
    }

    public ILineLabels? LineLabels
    {
        get => GetValue(LineLabelsProperty);
        set => SetValue(LineLabelsProperty, value);
    }

    public bool ShowLineNumbers
    {
        get => GetValue(ShowLineNumbersProperty);
        set => SetValue(ShowLineNumbersProperty, value);
    }

    public TextMatcher? Highlighter
    {
        get => GetValue(HighlighterProperty);
        set => SetValue(HighlighterProperty, value);
    }

    /// <summary>Scroll state (UI thread only).</summary>
    public Viewport Viewport { get; } = new();

    /// <summary>Raised on the UI thread whenever <see cref="Viewport"/> changed.</summary>
    public event EventHandler? ViewportChanged;

    public void ScrollToRow(long row, ScrollAlign align) => Viewport.ScrollTo(row, align);

    public void ScrollToEnd() => Viewport.ScrollToEnd();

    internal FrameInfo LastFrame => _lastFrame;

    /// <summary>Test hook: called after every frame that drew rows.</summary>
    internal Action<FrameInfo>? FrameRendered { get; set; }
    internal ShapedLineCache ShapedLines => _shaped;
    internal VisibleLineCache? LineCache => _lines;
    internal ScrollBar VerticalScrollBar => _vbar;
    internal ScrollBar HorizontalScrollBar => _hbar;
    internal double CharWidth => _settings?.CharWidth ?? 0;
    internal double LineHeight => _settings?.LineHeight ?? 0;
    internal double TextAreaWidth => _textRect.Width;

    /// <summary>Digits of the largest line number seen (at least 1).</summary>
    internal int GutterDigits => Math.Max(1, (int)Math.Floor(Math.Log10(Math.Max(1, _maxLineNumber))) + 1);

    /// <summary>Chars of the gutter text: the digits of the largest line number seen, or with <see cref="LineLabels"/>
    /// the widest label drawn so far (it never shrinks while scrolling).</summary>
    internal int GutterChars => LineLabels is null ? GutterDigits : Math.Max(1, _maxLabelChars);

    /// <summary>Width of the line numbers: the gutter text plus one average char of padding on each side; 0 when
    /// hidden.</summary>
    internal double LineNumbersWidth => ShowLineNumbers ? (GutterChars + 2) * CharWidth : 0;

    /// <summary>Gutter width (where the text starts): the line numbers, then the fold column
    /// (<see cref="FoldColumnWidth"/>); 0 when both are absent.</summary>
    internal double GutterWidth => LineNumbersWidth + FoldColumnWidth;

    /// <summary>First of <see cref="DefaultFontNames"/> among <paramref name="installed"/> (case-insensitive),
    /// else <c>monospace</c>.</summary>
    internal static string ResolveDefaultFontName(IEnumerable<string> installed)
    {
        var set = new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase);
        return DefaultFontNames.FirstOrDefault(set.Contains) ?? "monospace";
    }

    /// <summary>The default font, resolved once from the installed families.</summary>
    internal static MediaFontFamily DefaultFontFamily =>
        s_defaultFont ??= new MediaFontFamily(ResolveDefaultFontName(FontManager.Current.SystemFonts.Select(f => f.Name)));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty || change.Property == RowsProperty)
        {
            ReplaceRows();
        }
        else if (change.Property == FontFamilyProperty || change.Property == FontSizeProperty || change.Property == TabWidthProperty)
        {
            InvalidateSettings();
        }
        else if (change.Property == LineLabelsProperty)
        {
            _shaped.Labels = LineLabels;
            _maxLabelChars = LineLabels?.LastLabel?.Length ?? 0;   // seeded: the first frame does not shift the text
            InvalidateArrange();
            InvalidateVisual();
        }
        else if (change.Property == ShowLineNumbersProperty)
        {
            InvalidateArrange();
            InvalidateVisual();
        }
        else if (change.Property == ColorizerProperty)
        {
            if (_lines is not null)
            {
                _lines.Colorizer = Colorizer;   // refetches the lines with the new colours
                Prefetch();
            }
            InvalidateVisual();
        }
        else if (change.Property == FoldDepthsProperty || change.Property == FoldRowsProperty
                 || change.Property == FoldSummariesProperty)
        {
            OnFoldPropertyChanged(change);
        }
        else if (change.Property == HighlighterProperty || change.Property == BookmarksProperty
                 || change.Property == ErrorMarksProperty)
        {
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Subscribe();
        SubscribeFolding();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        _blinkTimer?.Stop();
        CancelCopy();
        Unsubscribe();
        UnsubscribeFolding();
        ClearFoldLayouts();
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
        double vw = _vbar.DesiredSize.Width, hh = _hbar.DesiredSize.Height;
        double gutter = Math.Min(GutterWidth, Math.Max(0, finalSize.Width - vw));
        double textW = Math.Max(0, finalSize.Width - vw - gutter);
        double textH = Math.Max(0, finalSize.Height - hh);
        _textRect = new Rect(gutter, 0, textW, textH);
        _vbar.Arrange(new Rect(Math.Max(0, finalSize.Width - vw), 0, vw, textH));
        _hbar.Arrange(new Rect(gutter, textH, textW, hh));
        Viewport.SetSize(textW, textH, s.LineHeight);
        UpdateScrollBars();   // the text width alone (without a Viewport change) moves the horizontal range
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var s = EnsureSettings();
        context.FillRectangle(Brush("SystemControlBackgroundAltHighBrush", Brushes.White), new Rect(Bounds.Size));
        double gutter = _textRect.X;
        if (gutter > 0)
            context.FillRectangle(Brush("SystemControlBackgroundChromeMediumLowBrush", Brushes.LightGray),
                new Rect(0, 0, gutter, _textRect.Height));

        var lines = _lines;
        var rows = Rows;
        if (lines is null || rows is null)
        {
            _lastFrame = new FrameInfo(-1, -1, 0);
            return;
        }

        long version = rows.Version;
        _shaped.BeginFrame(version, Viewport.TopRow, Viewport.RenderedRows);
        long top = Viewport.TopRow, count = Viewport.RowCount;
        int rendered = Viewport.RenderedRows;
        double widest = 0;
        long maxLine = 0, last = -1;
        int maxLabel = 0;
        int textRows = 0, shapedRows = 0;
        bool deferred = false;
        var shaping = new Stopwatch();
        var highlighter = Highlighter;
        var bookmarks = Bookmarks;
        var errorMarks = ErrorMarks;
        bool folds = FoldDepths is not null;
        double numbers = Math.Max(0, gutter - FoldColumnWidth);   // the line numbers' part of the gutter
        BeginFoldFrame(s);
        using (context.PushClip(new Rect(0, 0, _textRect.Right, _textRect.Height)))
        {
            for (int i = 0; i < rendered; i++)
            {
                long row = top + i;
                if (row >= count) break;
                last = row;
                if (!lines.TryGet(row, out var line)) continue;   // drawn empty; LinesArrived redraws
                if (!_shaped.TryGetCurrent(version, line, out var shaped))
                {
                    // Shaping is synchronous: once this frame spent its budget, the rest waits for the next frames.
                    if (shaping.Elapsed >= ShapingBudget) { deferred = true; continue; }
                    shaping.Start();
                    shaped = _shaped.GetOrCreate(version, line);
                    shaping.Stop();
                    shapedRows++;
                }
                // Highlights are matched when a row is drawn with a new matcher, under the same budget (a row over
                // budget is drawn without them and gets them in a later frame).
                if (shaped.HighlightMatcher != highlighter)
                {
                    if (shaping.Elapsed >= ShapingBudget) deferred = true;
                    else
                    {
                        shaping.Start();
                        shaped.SetHighlights(highlighter);
                        shaping.Stop();
                    }
                }
                textRows++;
                maxLine = Math.Max(maxLine, line.DocumentLine + 1);
                maxLabel = Math.Max(maxLabel, shaped.GutterText.Length);
                double y = i * s.LineHeight;
                using (context.PushClip(_textRect))
                {
                    bool highlighted = shaped.HighlightMatcher == highlighter;
                    if (highlighted) DrawHighlights(context, row, shaped, y, s.LineHeight);
                    DrawSelection(context, row, shaped, y, s.LineHeight);
                    DrawText(context, row, shaped, y, s.LineHeight, highlighted);
                }
                widest = Math.Max(widest, folds ? DrawFold(context, s, row, line.DocumentLine, shaped, y) : shaped.Width);
                if (numbers > 0)
                    shaped.LineNumber.Draw(context,
                        new Point(numbers - s.CharWidth - shaped.LineNumber.WidthIncludingTrailingWhitespace, y));
                if (bookmarks is not null && bookmarks.Contains(line.DocumentLine))
                    DrawBookmark(context, y, s.LineHeight, s.CharWidth, numbers);
                if (errorMarks is not null && errorMarks.ContainsKey(line.DocumentLine))
                    DrawErrorMark(context, y, s.LineHeight, s.CharWidth, numbers);
            }
            using (context.PushClip(_textRect))
                DrawCaret(context, s.Foreground);
        }
        _lastFrame = new FrameInfo(top, last, textRows, shapedRows, shaping.Elapsed.TotalMilliseconds);
        FrameRendered?.Invoke(_lastFrame);
        if (deferred) Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Background);

        // Measurements feed the layout state; apply them after the frame, never while rendering.
        if (widest > Viewport.WidestLine || maxLine > _maxLineNumber || maxLabel > _maxLabelChars)
        {
            int epoch = _rowsEpoch;
            Dispatcher.UIThread.Post(() =>
            {
                if (epoch != _rowsEpoch) return;
                Viewport.ReportLineWidth(widest);
                RaiseGutter(maxLine, maxLabel);
            });
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (HandleFoldClick(e)) return;   // a marker: the caret stays
        HandlePointerPressed(e);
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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (HandleCaretKey(e))
        {
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.PageDown: Viewport.ScrollPages(1); break;
            case Key.PageUp: Viewport.ScrollPages(-1); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Document or rows replaced: new line cache, fresh horizontal extent and gutter.</summary>
    private void ReplaceRows()
    {
        Unsubscribe();
        ResetSelection();
        _rowsEpoch++;
        _maxLineNumber = 0;
        _maxLabelChars = 0;
        _shaped.Clear();
        _rowsVersion = Rows?.Version ?? 0;
        Viewport.ResetHorizontalExtent();
        Viewport.SetRowCount(Rows?.RowCount ?? 0);
        if (_attached) Subscribe();
        InvalidateArrange();
        InvalidateVisual();
    }

    private void Subscribe()
    {
        if (_lines is not null || Document is not { } doc || Rows is not { } rows) return;
        _lines = new VisibleLineCache(doc, rows) { Colorizer = Colorizer };
        _lines.LinesArrived += OnBackgroundChange;
        _subscribedRows = rows;
        rows.Changed += OnBackgroundChange;
        SyncRows();
        Prefetch();
    }

    private void Unsubscribe()
    {
        if (_subscribedRows is not null) _subscribedRows.Changed -= OnBackgroundChange;
        _subscribedRows = null;
        if (_lines is not null)
        {
            _lines.LinesArrived -= OnBackgroundChange;
            _lines.Dispose();
            _lines = null;
        }
        _shaped.Clear();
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
        if (_lines is null) return;
        if (SyncRows()) Prefetch();
        RetryPendingReveal();
        InvalidateVisual();
        LinesRefreshed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The row source renumbered itself in place (the same <see cref="Rows"/>, a new
    /// <see cref="IRowSource.Version"/>: a fold change): takes the new numbering now rather than on the posted refresh,
    /// so that a selection set right after is in the numbering the view uses (the refresh would reset it).</summary>
    internal void SyncRowsNow()
    {
        if (_lines is null) return;
        if (SyncRows()) Prefetch();
        InvalidateVisual();
    }

    /// <summary>Raised on the UI thread after lines fetched in the background (or new rows) were taken in.</summary>
    public event EventHandler? LinesRefreshed;

    /// <summary>Takes the row count and version from the row source; true when the rows were renumbered.</summary>
    private bool SyncRows()
    {
        if (Rows is not { } rows) return false;
        long version = rows.Version;
        bool renumbered = version != _rowsVersion;
        if (renumbered)
        {
            _rowsVersion = version;
            ResetSelection();
            _rowsEpoch++;
            _maxLineNumber = 0;
            _maxLabelChars = 0;
            _shaped.Clear();
            Viewport.ResetHorizontalExtent();
        }
        long count = rows.RowCount;
        Viewport.SetRowCount(count);
        ClampSelection(count);
        if (count > 0) RaiseGutter(rows.DocumentLine(count - 1) + 1, LineLabels?.LastLabel?.Length ?? 0);
        return renumbered;
    }

    /// <summary>Widens the gutter for a larger line number or a wider label (it never narrows here).</summary>
    private void RaiseGutter(long lineNumber, int labelChars)
    {
        if (lineNumber <= _maxLineNumber && labelChars <= _maxLabelChars) return;
        int chars = GutterChars;
        _maxLineNumber = Math.Max(_maxLineNumber, lineNumber);
        _maxLabelChars = Math.Max(_maxLabelChars, labelChars);
        if (GutterChars != chars && ShowLineNumbers)
        {
            InvalidateArrange();
            InvalidateVisual();
        }
    }

    /// <summary>Fetches the rendered rows plus up to one page above and below, so scrolling finds them ready.
    /// The margin is limited so the whole window fits the line cache's char budget even with lines at the
    /// display cap (otherwise the prefetch would evict the visible rows).</summary>
    private void Prefetch()
    {
        if (_lines is null) return;
        int page = Math.Max(1, Viewport.RenderedRows);
        int budgetRows = VisibleLineCache.DefaultMaxChars / VisibleLineCache.MaxDisplayBytes;
        int margin = Math.Clamp((budgetRows - page) / 2, 0, page);
        _lines.Prefetch(Viewport.TopRow - margin, page + 2 * margin);
    }

    private void OnViewportChanged(object? sender, EventArgs e)
    {
        _shaped.Capacity = Math.Max(64, 2 * Viewport.RenderedRows);
        UpdateScrollBars();
        Prefetch();
        InvalidateVisual();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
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

            double textW = _textRect.Width;
            _hbar.Maximum = Math.Max(0, Viewport.WidestLine - textW);
            _hbar.ViewportSize = textW;
            _hbar.LargeChange = Math.Max(1, textW * 0.9);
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
        _selectionBrush = null;
        _rowsEpoch++;                       // width reports measured with the old font are stale
        Viewport.ResetHorizontalExtent();
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Font metrics and brushes, measured once per font/theme change (UI thread).</summary>
    private ShapingSettings EnsureSettings()
    {
        if (_settings is { } current) return current;
        var typeface = new Typeface(FontFamily ?? DefaultFontFamily);
        double size = FontSize is > 0 and < 1000 ? FontSize : 13;
        int tab = Math.Clamp(TabWidth, 1, 64);
        double charWidth, lineHeight;
        using (var sample = new TextLayout(AdvanceSample, typeface, size, Brushes.Black))
        {
            charWidth = sample.WidthIncludingTrailingWhitespace / AdvanceSample.Length;
            lineHeight = Math.Ceiling(sample.Height);
        }
        if (!(charWidth > 0)) charWidth = size * 0.6;
        if (!(lineHeight > 0)) lineHeight = Math.Ceiling(size * 1.3);

        var foreground = Brush("SystemControlForegroundBaseHighBrush", Brushes.Black);
        var s = new ShapingSettings(typeface, size, tab, lineHeight, charWidth, foreground,
            Brush("SystemControlForegroundBaseMediumBrush", Brushes.Gray),
            Brush("SystemControlForegroundBaseMediumBrush", Brushes.Gray),
            SyntaxBrushes(foreground));
        _settings = s;
        _shaped.Settings = s;
        return s;
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush ? brush : fallback;
}
