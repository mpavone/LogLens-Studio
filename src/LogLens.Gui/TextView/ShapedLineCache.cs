using LogLens.Core.Viewing;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using LogLens.Core.Formatting.Syntax;
using LogLens.Core.Search;

namespace LogLens.Gui.TextView;

/// <summary>Font and brush settings every shaped line depends on. A different instance (value equality) means
/// every cached layout is stale. <see cref="CharWidth"/> is the font's average advance (tab grid and gutter).
/// <see cref="SyntaxBrushes"/> are the brushes of the <see cref="TokenClass"/> values, indexed by class (null: syntax
/// colours are drawn in <see cref="Foreground"/>).</summary>
internal sealed record ShapingSettings(Typeface Typeface, double FontSize, int TabWidth, double LineHeight, double CharWidth,
    IBrush Foreground, IBrush DimForeground, IBrush GutterForeground, IReadOnlyList<IBrush>? SyntaxBrushes = null);

/// <summary>One rectangle of a search match on a shaped row: the match (<see cref="Start"/>, <see cref="Length"/> in
/// the display text) and the area it covers in layout coordinates.</summary>
internal readonly record struct HighlightRect(int Start, int Length, Rect Bounds);

/// <summary>One row shaped for drawing: the text layout (display text plus the dim truncation marker, if any)
/// and the gutter's line-number layout, plus the search highlights computed for it (<see cref="SetHighlights"/>).</summary>
internal sealed class ShapedLine(DisplayLine source, string text, int markerStart, TextLayout layout, TextLayout lineNumber,
    string gutterText, IReadOnlyList<ColorSpan> colors)
    : IDisposable
{
    /// <summary>The display line this was shaped from (identity of the cache entry).</summary>
    public DisplayLine Source { get; } = source;

    /// <summary>Shaped text: <see cref="DisplayLine.Text"/>, followed by the truncation marker when truncated.</summary>
    public string Text { get; } = text;

    /// <summary>Index in <see cref="Text"/> where the truncation marker starts; -1 when not truncated.</summary>
    public int MarkerStart { get; } = markerStart;

    public TextLayout Layout { get; } = layout;

    /// <summary>1-based document line number (or the line's label), drawn right-aligned in the gutter.</summary>
    public TextLayout LineNumber { get; } = lineNumber;

    /// <summary>The text of <see cref="LineNumber"/> ("" for a line without a label).</summary>
    public string GutterText { get; } = gutterText;

    /// <summary>Vertical offset to draw <see cref="Layout"/> at, so its baseline is the primary font's baseline (the
    /// line number's) even when fallback fonts with a larger ascent (CJK, emoji) moved it within the fixed line height.</summary>
    public double TextOffsetY => LineNumber.Baseline - Layout.Baseline;

    /// <summary>Advance width of the whole row (trailing whitespace included): the horizontal extent it needs.</summary>
    public double Width => Layout.WidthIncludingTrailingWhitespace;

    /// <summary>The syntax colours the row was shaped with (char indices into <see cref="DisplayLine.Text"/>, as the
    /// search highlights'); empty when uncoloured.</summary>
    public IReadOnlyList<ColorSpan> Colors { get; } = colors;

    /// <summary>The matcher <see cref="Highlights"/> were computed for (null: none).</summary>
    public TextMatcher? HighlightMatcher { get; private set; }

    /// <summary>Search highlights of the row: one entry per rectangle of a match (a match on a bidi line can have
    /// several), in layout coordinates.</summary>
    public IReadOnlyList<HighlightRect> Highlights { get; private set; } = [];

    /// <summary>Computes <see cref="Highlights"/> for <paramref name="matcher"/> (null clears them); the view does this
    /// when it draws the row with a new matcher, within its per-frame shaping budget.</summary>
    public void SetHighlights(TextMatcher? matcher)
    {
        HighlightMatcher = matcher;
        if (matcher is null)
        {
            Highlights = [];
            return;
        }
        var spans = HighlightSpans.For(Source.Text, matcher);
        var rects = new List<HighlightRect>(spans.Count);
        foreach (var (start, length) in spans)
        {
            if (length <= 0) continue;
            foreach (var r in Layout.HitTestTextRange(start, length)) rects.Add(new HighlightRect(start, length, r));
        }
        Highlights = rects;
    }

    public void Dispose()
    {
        Layout.Dispose();
        LineNumber.Dispose();
    }
}

/// <summary>
/// <see cref="TextLayout"/>s of recently drawn rows (UI thread only), so a frame only shapes rows it has not drawn
/// before. Entries are keyed by (row-source version, row) and are valid only for the same display text (same
/// <see cref="DisplayLine"/>: text compared by reference first, then by value — no hash collisions) and the
/// current <see cref="Settings"/>; changing the settings drops every entry. Least recently used entries are
/// evicted (and their layouts disposed) while the row <see cref="Capacity"/> (the view keeps it at about twice
/// the rendered rows) or the char budget is exceeded — a layout costs tens of bytes per char, so long lines are
/// bounded by chars, not rows. Rows of the current frame — its visible range and every row it used — are never
/// evicted (see <see cref="BeginFrame"/>).
/// <para>With a <see cref="Colorizer"/>, rows are shaped with their syntax colours: the view colours the rows of a frame
/// that are not shaped yet (<see cref="NeedsColors"/>, <see cref="AddColors"/>) before shaping them, and the colours of
/// rows left for a later frame (shaping budget) wait here, so no row is coloured twice.</para>
/// </summary>
internal sealed class ShapedLineCache : IDisposable
{
    /// <summary>Default char budget of the layouts kept beyond the current frame (about 32 lines at the display cap).</summary>
    public const long DefaultMaxChars = 2_097_152;

    private readonly record struct Key(long Version, long Row);

    private sealed class Entry(Key key, ShapedLine line)
    {
        public Key Key { get; } = key;
        public ShapedLine Line { get; } = line;
        public long Frame;
    }

    private readonly Dictionary<Key, LinkedListNode<Entry>> _map = [];
    private readonly Dictionary<Key, (DisplayLine Line, IReadOnlyList<ColorSpan> Spans)> _pendingColors = [];
    private readonly LinkedList<Entry> _lru = new(); // most recently used first
    private readonly long _maxChars;
    private ShapingSettings? _settings;
    private ILineLabels? _labels;
    private ISyntaxColorizer? _colorizer;
    private int _capacity;
    private long _chars;
    private long _frame;
    private long _visibleVersion, _visibleFirst, _visibleEnd;

    public ShapedLineCache(int capacity = 128, long maxChars = DefaultMaxChars)
    {
        _capacity = Math.Max(1, capacity);
        _maxChars = Math.Max(1, maxChars);
    }

    /// <summary>Settings used to shape new lines; assigning different settings clears the cache.</summary>
    public ShapingSettings? Settings
    {
        get => _settings;
        set
        {
            if (Equals(_settings, value)) return;
            _settings = value;
            Clear();
        }
    }

    /// <summary>Gutter labels in place of the 1-based line numbers (null: the numbers); assigning others clears the
    /// cache.</summary>
    public ILineLabels? Labels
    {
        get => _labels;
        set
        {
            if (ReferenceEquals(_labels, value)) return;
            _labels = value;
            Clear();
        }
    }

    /// <summary>The colorizer of the shaped rows (null: uncoloured); assigning another clears the cache.</summary>
    public ISyntaxColorizer? Colorizer
    {
        get => _colorizer;
        set
        {
            if (ReferenceEquals(_colorizer, value)) return;
            _colorizer = value;
            Clear();
        }
    }

    /// <summary>Maximum number of cached rows (at least 1).</summary>
    public int Capacity
    {
        get => _capacity;
        set
        {
            _capacity = Math.Max(1, value);
            Trim();
        }
    }

    public int Count => _map.Count;

    /// <summary>Chars of the cached shaped texts.</summary>
    public long Chars => _chars;

    /// <summary>Starts a frame: rows returned by <see cref="GetOrCreate"/> from now on are kept until the next frame.</summary>
    /// <summary>Starts a frame that draws rows [<paramref name="firstRow"/>, +<paramref name="rowCount"/>) of
    /// <paramref name="version"/>: those rows, and rows returned by <see cref="GetOrCreate"/> until the next frame,
    /// are never evicted — so rows that stay visible are not evicted (and reshaped) before the frame reaches them.</summary>
    public void BeginFrame(long version, long firstRow, int rowCount)
    {
        _frame++;
        _visibleVersion = version;
        _visibleFirst = firstRow;
        _visibleEnd = firstRow + Math.Max(0, rowCount);
        if (_pendingColors.Count > 0)
        {
            foreach (var key in _pendingColors.Keys)
                if (key.Version != version || key.Row < _visibleFirst || key.Row >= _visibleEnd) _pendingColors.Remove(key);
        }
    }

    /// <summary>True when <paramref name="line"/> is to be coloured before it is shaped: there is a
    /// <see cref="Colorizer"/>, and the row is neither shaped nor coloured for this text yet (no LRU change).</summary>
    public bool NeedsColors(long version, DisplayLine line)
    {
        if (_colorizer is null) return false;
        var key = new Key(version, line.Row);
        if (_map.TryGetValue(key, out var node) && node.Value.Line.Source == line) return false;
        return !(_pendingColors.TryGetValue(key, out var pending) && pending.Line == line);
    }

    /// <summary>The colours of <paramref name="line"/>, used when it is shaped (in this or a later frame while the row
    /// stays visible).</summary>
    public void AddColors(long version, DisplayLine line, IReadOnlyList<ColorSpan> spans) =>
        _pendingColors[new Key(version, line.Row)] = (line, spans);

    /// <summary>Rows shaped so far (diagnostics, tests).</summary>
    internal int ShapeCount { get; private set; }

    /// <summary>The cached shaped form of <paramref name="line"/> if it is still valid (no shaping; touches the LRU order).</summary>
    public bool TryGetCurrent(long version, DisplayLine line, out ShapedLine shaped)
    {
        if (_map.TryGetValue(new Key(version, line.Row), out var node) && node.Value.Line.Source == line)
        {
            Touch(node);
            shaped = node.Value.Line;
            return true;
        }
        shaped = null!;
        return false;
    }

    /// <summary>Cached shaped row, if any (diagnostics, tests; does not touch the LRU order).</summary>
    public bool TryGet(long version, long row, out ShapedLine line)
    {
        if (_map.TryGetValue(new Key(version, row), out var node))
        {
            line = node.Value.Line;
            return true;
        }
        line = null!;
        return false;
    }

    /// <summary>Returns the shaped form of <paramref name="line"/>, shaping it with <see cref="Settings"/> on a miss.</summary>
    public ShapedLine GetOrCreate(long version, DisplayLine line)
    {
        var settings = _settings ?? throw new InvalidOperationException("Settings not set.");
        var key = new Key(version, line.Row);
        if (_map.TryGetValue(key, out var node))
        {
            if (node.Value.Line.Source == line)
            {
                Touch(node);
                return node.Value.Line;
            }
            Remove(node);
        }
        IReadOnlyList<ColorSpan> colors = [];
        if (_pendingColors.Remove(key, out var pending) && pending.Line == line) colors = pending.Spans;
        var entry = new Entry(key, Shape(line, settings, _labels, colors)) { Frame = _frame };
        ShapeCount++;
        _map[key] = _lru.AddFirst(entry);
        _chars += entry.Line.Text.Length;
        Trim();
        return entry.Line;
    }

    public void Clear()
    {
        foreach (var e in _lru) e.Line.Dispose();
        _lru.Clear();
        _map.Clear();
        _pendingColors.Clear();
        _chars = 0;
    }

    public void Dispose() => Clear();

    private void Remove(LinkedListNode<Entry> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.Key);
        _chars -= node.Value.Line.Text.Length;
        node.Value.Line.Dispose();
    }

    private void Touch(LinkedListNode<Entry> node)
    {
        _lru.Remove(node);
        _lru.AddFirst(node);
        node.Value.Frame = _frame;
    }

    /// <summary>Evicts from the least recently used end while a limit is exceeded, skipping protected rows.</summary>
    private void Trim()
    {
        var node = _lru.Last;
        while (node is not null && (_map.Count > _capacity || _chars > _maxChars))
        {
            var previous = node.Previous;
            if (!IsProtected(node.Value)) Remove(node);
            node = previous;
        }
    }

    private bool IsProtected(Entry e) =>
        e.Frame == _frame || (e.Key.Version == _visibleVersion && e.Key.Row >= _visibleFirst && e.Key.Row < _visibleEnd);

    private static ShapedLine Shape(DisplayLine line, ShapingSettings s, ILineLabels? labels, IReadOnlyList<ColorSpan> colors)
    {
        string text = line.Text;
        int markerStart = -1;
        if (line.Truncated)
        {
            markerStart = text.Length;
            text += string.Format(CultureInfo.InvariantCulture, DisplayText.TruncationFormat, line.FullByteLength);
        }
        var normal = new GenericTextRunProperties(s.Typeface, s.FontSize, foregroundBrush: s.Foreground);
        var dim = new GenericTextRunProperties(s.Typeface, s.FontSize, foregroundBrush: s.DimForeground);
        var paragraph = new LineParagraphProperties(normal, s.LineHeight, s.TabWidth * s.CharWidth);
        var styles = new RunStyles(normal, dim, colors, s);
        var layout = Layout(text, markerStart, styles, paragraph);

        var gutter = new GenericTextRunProperties(s.Typeface, s.FontSize, foregroundBrush: s.GutterForeground);
        string number = labels is null
            ? (line.DocumentLine + 1).ToString(CultureInfo.InvariantCulture)
            : labels.Label(line.DocumentLine) ?? "";
        // A blank label is laid out as a space: the row keeps the gutter font's baseline (TextOffsetY).
        var lineNumber = new TextLayout(new LineSource(number.Length == 0 ? " " : number, -1, new RunStyles(gutter, gutter, [], s), null),
            new LineParagraphProperties(gutter, s.LineHeight, 0));
        return new ShapedLine(line, text, markerStart, layout, lineNumber, number, colors);
    }

    /// <summary>
    /// Shapes the row. Tabs advance on a column grid of <see cref="TextParagraphProperties.DefaultIncrementalTab"/>
    /// px — each tab reaches the next stop after the text before it — while Avalonia alone gives every tab the same
    /// fixed advance. So each tab is a <see cref="TabRun"/>: the line is formatted once with zero-width tabs to
    /// measure the text between them, the tab widths are set, and the line is formatted again reusing the shaped
    /// runs through a shared <see cref="TextRunCache"/> (without the cache it is shaped twice, with the same result).
    /// Positions are summed in visual order, which equals logical order for left-to-right text; tabs separate bidi
    /// segments (UAX #9 rule L1), so right-to-left text between tabs does not move a tab.
    /// </summary>
    private static TextLayout Layout(string text, int markerStart, RunStyles styles, LineParagraphProperties paragraph)
    {
        int end = markerStart >= 0 ? markerStart : text.Length;
        List<TabRun>? tabs = null;
        for (int i = text.IndexOf('\t', 0, end); i >= 0; i = i + 1 < end ? text.IndexOf('\t', i + 1, end - i - 1) : -1)
            (tabs ??= []).Add(new TabRun(i, styles.Normal));
        if (tabs is null) return new TextLayout(new LineSource(text, markerStart, styles, null), paragraph);

        TabRun[] runs = [.. tabs];
        using var runCache = new TextRunCache();
        using var probe = new TextLayout(new LineSource(text, markerStart, styles, runs), paragraph, textRunCache: runCache);
        double stop = paragraph.DefaultIncrementalTab, x = 0;
        foreach (var line in probe.TextLines)
        {
            foreach (var run in line.TextRuns)
            {
                if (run is TabRun tab)
                {
                    double width = stop - x % stop;
                    if (width < 0.5) width += stop;    // x just short of a stop (rounding): go to the next one
                    tab.Width = width;
                    x += width;
                }
                else if (run is DrawableTextRun drawable)
                {
                    x += drawable.Size.Width;
                }
            }
        }
        return new TextLayout(new LineSource(text, markerStart, styles, runs), paragraph, textRunCache: runCache);
    }

    /// <summary>The run styles of a row: the text in the normal style or, inside a colour span, its class's brush (an
    /// error in bold, so it stands out); the truncation marker dim.</summary>
    private sealed class RunStyles(TextRunProperties normal, TextRunProperties dim, IReadOnlyList<ColorSpan> colors,
        ShapingSettings settings)
    {
        private TextRunProperties?[]? _classes;

        public TextRunProperties Normal => normal;
        public TextRunProperties Dim => dim;

        /// <summary>The style at char <paramref name="index"/> of the display text and where it ends (at most
        /// <paramref name="end"/>).</summary>
        public TextRunProperties At(int index, ref int end)
        {
            if (colors.Count == 0 || settings.SyntaxBrushes is not { } brushes) return normal;
            int lo = 0, hi = colors.Count;   // first span ending after index (spans are sorted and do not overlap)
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (colors[mid].Start + colors[mid].Length <= index) lo = mid + 1; else hi = mid;
            }
            if (lo == colors.Count) return normal;
            var span = colors[lo];
            if (span.Start > index)
            {
                end = Math.Min(end, span.Start);
                return normal;
            }
            end = Math.Min(end, span.Start + span.Length);
            int c = (int)span.Class;
            if ((uint)c >= (uint)brushes.Count) return normal;
            _classes ??= new TextRunProperties?[brushes.Count];
            return _classes[c] ??= new GenericTextRunProperties(
                span.Class == TokenClass.Error ? new Typeface(settings.Typeface.FontFamily, settings.Typeface.Style, FontWeight.Bold) : settings.Typeface,
                settings.FontSize, foregroundBrush: brushes[c]);
        }
    }

    /// <summary>One paragraph: the text in its styles (normal or syntax colours), the marker (from <c>markerStart</c>) in
    /// the dim style, each tab as its <see cref="TabRun"/> when <c>tabs</c> is given.</summary>
    private sealed class LineSource(string text, int markerStart, RunStyles styles, TabRun[]? tabs)
        : ITextSource
    {
        public TextRun? GetTextRun(int textSourceIndex)
        {
            if (textSourceIndex >= text.Length) return new TextEndOfParagraph();
            int end = markerStart >= 0 && textSourceIndex < markerStart ? markerStart : text.Length;
            if (tabs is not null && FirstTabAtOrAfter(textSourceIndex) is { } tab)
            {
                if (tab.Index == textSourceIndex) return tab;
                if (tab.Index < end) end = tab.Index;
            }
            var props = markerStart >= 0 && textSourceIndex >= markerStart ? styles.Dim : styles.At(textSourceIndex, ref end);
            return new TextCharacters(text.AsMemory(textSourceIndex, end - textSourceIndex), props);
        }

        private TabRun? FirstTabAtOrAfter(int index)
        {
            int lo = 0, hi = tabs!.Length;   // tabs are sorted by Index
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (tabs[mid].Index < index) lo = mid + 1; else hi = mid;
            }
            return lo < tabs.Length ? tabs[lo] : null;
        }
    }

    /// <summary>A tab character drawn as empty space; <see cref="Width"/> is set once the text before it is measured.
    /// Zero height, so it never changes the line's ascent or descent.</summary>
    private sealed class TabRun(int index, TextRunProperties properties) : DrawableTextRun
    {
        public int Index { get; } = index;
        public double Width { get; set; }
        public override int Length => 1;
        public override ReadOnlyMemory<char> Text => "\t".AsMemory();
        public override TextRunProperties Properties => properties;
        public override Size Size => new(Width, 0);
        public override double Baseline => 0;
        public override void Draw(DrawingContext drawingContext, Point origin) { }
    }

    /// <summary>Single-line, no-wrap paragraph with a fixed line height and a tab grid of <c>incrementalTab</c> px.</summary>
    private sealed class LineParagraphProperties(TextRunProperties defaults, double lineHeight, double incrementalTab)
        : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => lineHeight;
        public override bool FirstLineInParagraph => true;
        public override TextRunProperties DefaultTextRunProperties => defaults;
        public override TextWrapping TextWrapping => TextWrapping.NoWrap;
        public override double Indent => 0;
        public override double DefaultIncrementalTab => incrementalTab;
    }
}
