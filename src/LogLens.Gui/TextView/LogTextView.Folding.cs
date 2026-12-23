using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using LogLens.Core.Folding;

namespace LogLens.Gui.TextView;

/// <summary>A row the last frame drew with a fold marker (test hook): its row, its document line, the marker and the
/// summary drawn after it (null when none).</summary>
internal readonly record struct DrawnFold(long Row, long Line, FoldMarker Marker, string? Suffix);

/// <summary>Arguments of <see cref="LogTextView.FoldToggleRequested"/>: the opening line whose marker was clicked.</summary>
/// <param name="line">The 0-based document line of the clicked marker.</param>
public sealed class FoldToggleRequestedEventArgs(long line) : RoutedEventArgs(LogTextView.FoldToggleRequestedEvent)
{
    /// <summary>The 0-based document line of the clicked marker (it opens a node).</summary>
    public long Line { get; } = line;
}

/// <summary>
/// The fold column (<see cref="FoldDepths"/> set): two average chars after the line numbers, also when they are hidden,
/// with <c>▾</c> on a line that opens an expanded node and <c>▸</c> on a collapsed one; a left click on a marker raises
/// <see cref="FoldToggleRequested"/> (the caret does not move). A collapsed row gets its summary
/// (<see cref="FoldSummaries"/>) drawn dimmed after its text: it is not text, so selection, caret, search and copy see
/// only the line. Markers read the depths synchronously through their block cache (Ruling M5-2); depth and summary
/// changes arrive on any thread and are marshalled into one redraw per posted job.
/// </summary>
public sealed partial class LogTextView
{
    /// <summary>The depths of the lines (the markers before anything is collapsed); null = no fold column.</summary>
    public static readonly StyledProperty<IDepthSource?> FoldDepthsProperty =
        AvaloniaProperty.Register<LogTextView, IDepthSource?>(nameof(FoldDepths));

    /// <summary>The folded rows, whose state says which markers are collapsed; null = nothing collapsed.</summary>
    public static readonly StyledProperty<FoldingRowSource?> FoldRowsProperty =
        AvaloniaProperty.Register<LogTextView, FoldingRowSource?>(nameof(FoldRows));

    /// <summary>The summaries drawn after collapsed rows; null = none.</summary>
    public static readonly StyledProperty<FoldSummaries?> FoldSummariesProperty =
        AvaloniaProperty.Register<LogTextView, FoldSummaries?>(nameof(FoldSummaries));

    /// <summary>Raised (bubbling) by a left click on a fold marker.</summary>
    public static readonly RoutedEvent<FoldToggleRequestedEventArgs> FoldToggleRequestedEvent =
        RoutedEvent.Register<LogTextView, FoldToggleRequestedEventArgs>(nameof(FoldToggleRequested), RoutingStrategies.Bubble);

    /// <summary>Most summary layouts kept for reuse (they are dropped all at once beyond it).</summary>
    private const int MaxSuffixLayouts = 256;

    private readonly Dictionary<string, TextLayout> _suffixLayouts = new(StringComparer.Ordinal);
    private TextLayout? _expandedMarker, _collapsedMarker;
    private ShapingSettings? _foldSettings;   // the settings the marker and summary layouts were made with
    private IDepthSource? _subscribedDepths;
    private FoldSummaries? _subscribedSummaries;
    private int _foldRedrawPosted;            // 1 while a fold redraw is queued on the UI thread
    private List<DrawnFold> _drawnFolds = [];

    /// <summary>The depths of the lines; null = no fold column.</summary>
    public IDepthSource? FoldDepths
    {
        get => GetValue(FoldDepthsProperty);
        set => SetValue(FoldDepthsProperty, value);
    }

    /// <summary>The folded rows (which nodes are collapsed); null = nothing collapsed.</summary>
    public FoldingRowSource? FoldRows
    {
        get => GetValue(FoldRowsProperty);
        set => SetValue(FoldRowsProperty, value);
    }

    /// <summary>The summaries drawn after collapsed rows; null = none.</summary>
    public FoldSummaries? FoldSummaries
    {
        get => GetValue(FoldSummariesProperty);
        set => SetValue(FoldSummariesProperty, value);
    }

    /// <summary>Raised (bubbling) by a left click on a fold marker, with the marker's opening line.</summary>
    public event EventHandler<FoldToggleRequestedEventArgs>? FoldToggleRequested
    {
        add => AddHandler(FoldToggleRequestedEvent, value);
        remove => RemoveHandler(FoldToggleRequestedEvent, value);
    }

    /// <summary>Width of the fold column: two average chars when <see cref="FoldDepths"/> is set, else 0.</summary>
    internal double FoldColumnWidth => FoldDepths is null ? 0 : 2 * CharWidth;

    /// <summary>Test hook: the rows the last frame drew with a marker, in row order.</summary>
    internal IReadOnlyList<DrawnFold> DrawnFolds => _drawnFolds;

    /// <summary>The marker of <paramref name="line"/>: from <see cref="FoldRows"/> when set, else from the depths (an
    /// opening line, the next line deeper, is expanded). Reads the depths synchronously (block cache, Ruling M5-2).</summary>
    /// <param name="line">The 0-based document line.</param>
    private FoldMarker FoldMarkerOf(long line)
    {
        if (FoldRows is { } folding) return folding.MarkerOf(line);
        if (FoldDepths is not { } depths || line < 0) return FoldMarker.None;
        Span<byte> two = stackalloc byte[2];
        return depths.Read(line, two) >= 2 && two[1] > two[0] ? FoldMarker.Expanded : FoldMarker.None;
    }

    /// <summary>A fold property changed: the column may appear or go, the subscriptions follow the sources.</summary>
    private void OnFoldPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == FoldDepthsProperty) InvalidateArrange();
        if (_attached) SubscribeFolding();
        InvalidateVisual();
    }

    /// <summary>Subscribes to the changes of the current depths and summaries (dropping older subscriptions).</summary>
    private void SubscribeFolding()
    {
        if (!ReferenceEquals(_subscribedDepths, FoldDepths))
        {
            if (_subscribedDepths is not null) _subscribedDepths.Changed -= OnFoldBackgroundChange;
            _subscribedDepths = FoldDepths;
            if (_subscribedDepths is not null) _subscribedDepths.Changed += OnFoldBackgroundChange;
        }
        if (!ReferenceEquals(_subscribedSummaries, FoldSummaries))
        {
            if (_subscribedSummaries is not null) _subscribedSummaries.Arrived -= OnFoldBackgroundChange;
            _subscribedSummaries = FoldSummaries;
            if (_subscribedSummaries is not null) _subscribedSummaries.Arrived += OnFoldBackgroundChange;
        }
    }

    private void UnsubscribeFolding()
    {
        if (_subscribedDepths is not null) _subscribedDepths.Changed -= OnFoldBackgroundChange;
        if (_subscribedSummaries is not null) _subscribedSummaries.Arrived -= OnFoldBackgroundChange;
        _subscribedDepths = null;
        _subscribedSummaries = null;
    }

    /// <summary>Any thread: queue one redraw on the UI thread unless one is already queued.</summary>
    private void OnFoldBackgroundChange(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _foldRedrawPosted, 1) == 0)
            Dispatcher.UIThread.Post(() =>
            {
                Volatile.Write(ref _foldRedrawPosted, 0);
                InvalidateVisual();
            });
    }

    /// <summary>Starts a frame's fold drawing: the layouts follow the settings, the drawn markers start empty.</summary>
    private void BeginFoldFrame(ShapingSettings s)
    {
        if (!ReferenceEquals(_foldSettings, s)) ClearFoldLayouts();
        _foldSettings = s;
        _drawnFolds = [];
    }

    private void ClearFoldLayouts()
    {
        _expandedMarker?.Dispose();
        _collapsedMarker?.Dispose();
        _expandedMarker = _collapsedMarker = null;
        foreach (var layout in _suffixLayouts.Values) layout.Dispose();
        _suffixLayouts.Clear();
    }

    /// <summary>Draws the marker of a drawn row in the fold column (from <paramref name="left"/>) and returns it.</summary>
    private FoldMarker DrawFoldMarker(DrawingContext context, ShapingSettings s, long line, double left, double y)
    {
        var marker = FoldMarkerOf(line);
        if (marker == FoldMarker.None) return marker;
        var layout = marker == FoldMarker.Collapsed
            ? _collapsedMarker ??= new TextLayout("\u25B8", s.Typeface, s.FontSize, s.GutterForeground)
            : _expandedMarker ??= new TextLayout("\u25BE", s.Typeface, s.FontSize, s.GutterForeground);
        double x = left + (2 * s.CharWidth - layout.WidthIncludingTrailingWhitespace) / 2;
        layout.Draw(context, new Point(x, y + (s.LineHeight - layout.Height) / 2));
        return marker;
    }

    /// <summary>The summary of a collapsed row, shaped in the gutter's brush (null when there is none yet).</summary>
    private TextLayout? SuffixLayout(ShapingSettings s, long line, out string? suffix)
    {
        suffix = FoldSummaries?.SuffixOf(line);
        if (string.IsNullOrEmpty(suffix)) return null;
        if (_suffixLayouts.TryGetValue(suffix, out var layout)) return layout;
        if (_suffixLayouts.Count >= MaxSuffixLayouts)
        {
            foreach (var old in _suffixLayouts.Values) old.Dispose();
            _suffixLayouts.Clear();
        }
        layout = new TextLayout(suffix, s.Typeface, s.FontSize, s.GutterForeground);
        _suffixLayouts[suffix] = layout;
        return layout;
    }

    /// <summary>Draws the fold column and summary of one drawn row; returns the width the row needs with its summary
    /// (the horizontal extent).</summary>
    private double DrawFold(DrawingContext context, ShapingSettings s, long row, long line, ShapedLine shaped, double y)
    {
        double left = _textRect.X - FoldColumnWidth;
        var marker = DrawFoldMarker(context, s, line, left, y);
        if (marker == FoldMarker.None) return shaped.Width;
        string? suffix = null;
        double width = shaped.Width;
        if (marker == FoldMarker.Collapsed && SuffixLayout(s, line, out suffix) is { } layout)
        {
            // After the line's own text, following it when scrolled; drawn only, never hit-tested.
            using (context.PushClip(_textRect))
                layout.Draw(context, new Point(_textRect.X - Viewport.HorizontalOffset + shaped.Width,
                    y + shaped.LineNumber.Baseline - layout.Baseline));
            width += layout.WidthIncludingTrailingWhitespace;
        }
        _drawnFolds.Add(new DrawnFold(row, line, marker, suffix));
        return width;
    }

    /// <summary>A left click on a marker in the fold column raises <see cref="FoldToggleRequested"/> (a double click
    /// raises it once); true when the press was on a marker (it is handled and does not reach the caret).</summary>
    private bool HandleFoldClick(PointerPressedEventArgs e)
    {
        if (FoldDepths is null || Rows is not { } rows || LineHeight <= 0) return false;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return false;
        var p = point.Position;
        double right = _textRect.X, left = right - FoldColumnWidth;
        if (p.X < left || p.X >= right || p.Y < 0 || p.Y >= _textRect.Height) return false;
        long row = Viewport.TopRow + (long)Math.Floor(p.Y / LineHeight);
        if (row >= Viewport.RowCount) return false;
        long line = rows.DocumentLine(row);
        if (line < 0 || FoldMarkerOf(line) == FoldMarker.None) return false;
        // The second press of a double click (or a later one) is swallowed: one click, one toggle.
        if (e.ClickCount <= 1) RaiseEvent(new FoldToggleRequestedEventArgs(line));
        e.Handled = true;
        return true;
    }
}
