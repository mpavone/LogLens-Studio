using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using LogLens.Core.Search;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Grid;

/// <summary>How a grid text is drawn: a data cell, a header name, a header letter beyond the header names (dim), a
/// row number, or a row number marked with the warning brush (ragged or malformed record).</summary>
internal enum CellStyle
{
    Text,
    Header,
    Dim,
    RowNumber,
    Warning,
}

/// <summary>Font metrics and brushes of the grid; a different instance (value equality) means every shaped cell is
/// stale.</summary>
internal sealed record GridSettings(Typeface Typeface, Typeface HeaderTypeface, double FontSize, double CharWidth,
    double LineHeight, double RowHeight, IBrush Foreground, IBrush Dim, IBrush RowNumber, IBrush Warning)
{
    /// <summary>Space left and right of a cell's text: half an average char each.</summary>
    public double Padding => CharWidth / 2;

    /// <summary>Column width of <paramref name="chars"/> average chars, padding included.</summary>
    public double WidthOfChars(int chars) => (chars + 1) * CharWidth;
}

/// <summary>One grid text shaped for drawing: the display text (line breaks as <c>↵</c>), cut with an ellipsis to
/// <see cref="MaxWidth"/>, aligned in it; plus the search highlights computed for it.</summary>
internal sealed class ShapedCell(object source, string text, TextAlignment alignment, CellStyle style, double maxWidth,
    TextLayout layout) : IDisposable
{
    /// <summary>What the text was made from (a <see cref="LogLens.Core.Csv.CsvCell"/> or a label string): the identity
    /// of the cache entry.</summary>
    public object Source { get; } = source;

    /// <summary>The display text, before any cut to the column width.</summary>
    public string Text { get; } = text;

    public TextAlignment Alignment { get; } = alignment;
    public CellStyle Style { get; } = style;
    public double MaxWidth { get; } = maxWidth;
    public TextLayout Layout { get; } = layout;

    /// <summary>The text was cut with an ellipsis to fit <see cref="MaxWidth"/>.</summary>
    public bool Collapsed => Layout.TextLines.Count > 0 && Layout.TextLines[0].HasCollapsed;

    /// <summary>The matcher <see cref="Highlights"/> were computed for (null: none).</summary>
    public TextMatcher? HighlightMatcher { get; private set; }

    /// <summary>Rectangles of the matches in layout coordinates.</summary>
    public IReadOnlyList<Rect> Highlights { get; private set; } = [];

    public void SetHighlights(TextMatcher? matcher)
    {
        HighlightMatcher = matcher;
        if (matcher is null)
        {
            Highlights = [];
            return;
        }
        var rects = new List<Rect>();
        foreach (var (start, length) in HighlightSpans.For(Text, matcher))
        {
            if (length <= 0) continue;
            rects.AddRange(Layout.HitTestTextRange(start, length));
        }
        Highlights = rects;
    }

    public void Dispose() => Layout.Dispose();
}

/// <summary>
/// <see cref="TextLayout"/>s of recently drawn grid texts (UI thread only), keyed by (row-source version, index
/// version, row, column), with row -1 for the header and column -1 for the row numbers. An entry is reused only for the
/// same source, width, style and alignment and the current <see cref="Settings"/>. Least recently used entries are
/// evicted while the entry <see cref="Capacity"/> or the char budget (chars shaped) is exceeded; entries used by the
/// current frame (<see cref="BeginFrame"/>) are never evicted.
/// </summary>
internal sealed class ShapedCellCache : IDisposable
{
    /// <summary>Default char budget of the shaped texts kept beyond the current frame.</summary>
    public const long DefaultMaxChars = 1_048_576;

    /// <summary>Chars shaped per cell beyond what its width can show (at most ~2 chars per average char width are
    /// visible); the rest is cut before shaping and replaced by the ellipsis.</summary>
    private const int ShapeSlack = 16;

    private readonly record struct Key(long RowsVersion, long IndexVersion, long Row, int Column);

    private sealed class Entry(Key key, ShapedCell cell, int chars)
    {
        public Key Key { get; } = key;
        public ShapedCell Cell { get; } = cell;
        public int Chars { get; } = chars;
        public long Frame;
    }

    private readonly Dictionary<Key, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = new();
    private readonly long _maxChars;
    private GridSettings? _settings;
    private int _capacity;
    private long _chars;
    private long _frame;

    public ShapedCellCache(int capacity = 1024, long maxChars = DefaultMaxChars)
    {
        _capacity = Math.Max(1, capacity);
        _maxChars = Math.Max(1, maxChars);
    }

    /// <summary>Settings used to shape new cells; assigning different settings clears the cache.</summary>
    public GridSettings? Settings
    {
        get => _settings;
        set
        {
            if (Equals(_settings, value)) return;
            _settings = value;
            Clear();
        }
    }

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

    /// <summary>Starts a frame: cells returned from now on are kept until the next frame.</summary>
    public void BeginFrame() => _frame++;

    /// <summary>Cached cell, if any (diagnostics, tests; does not touch the LRU order).</summary>
    public ShapedCell? Peek(long rowsVersion, long indexVersion, long row, int column) =>
        _map.TryGetValue(new Key(rowsVersion, indexVersion, row, column), out var node) ? node.Value.Cell : null;

    /// <summary>The cached cell when it is still valid (no shaping), else null. A null <paramref name="alignment"/>
    /// accepts any: for a text whose alignment follows from its source (a cell's number test), so a hit skips it.</summary>
    public ShapedCell? TryGetCurrent(long rowsVersion, long indexVersion, long row, int column, object source, double maxWidth,
        CellStyle style, TextAlignment? alignment)
    {
        if (!_map.TryGetValue(new Key(rowsVersion, indexVersion, row, column), out var node)) return null;
        var c = node.Value.Cell;
        if (c.MaxWidth != maxWidth || c.Style != style || (alignment is { } a && c.Alignment != a) || !Equals(c.Source, source))
            return null;
        _lru.Remove(node);
        _lru.AddFirst(node);
        node.Value.Frame = _frame;
        return c;
    }

    /// <summary>Shapes <paramref name="text"/> and stores it, replacing any entry of the same key.</summary>
    public ShapedCell Add(long rowsVersion, long indexVersion, long row, int column, object source, string text,
        double maxWidth, CellStyle style, TextAlignment alignment)
    {
        var s = _settings ?? throw new InvalidOperationException("Settings not set.");
        var key = new Key(rowsVersion, indexVersion, row, column);
        if (_map.TryGetValue(key, out var old)) Remove(old);

        // Only what the width can show is shaped: a 4,096-char cell in a 10-char column costs 10 chars, not 4,096.
        string shaped = text;
        int limit = (int)Math.Min(int.MaxValue / 2, Math.Max(1, maxWidth / s.CharWidth)) * 2 + ShapeSlack;
        if (shaped.Length > limit)
        {
            int cut = char.IsHighSurrogate(shaped[limit - 1]) ? limit - 1 : limit;
            shaped = string.Concat(shaped.AsSpan(0, cut), "…");
        }
        var brush = style switch
        {
            CellStyle.Dim => s.Dim,
            CellStyle.RowNumber => s.RowNumber,
            CellStyle.Warning => s.Warning,
            _ => s.Foreground,
        };
        var layout = new TextLayout(shaped, style is CellStyle.Header or CellStyle.Dim ? s.HeaderTypeface : s.Typeface,
            s.FontSize, brush, textAlignment: alignment, textWrapping: TextWrapping.NoWrap,
            textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(1, maxWidth), lineHeight: s.LineHeight);
        var cell = new ShapedCell(source, text, alignment, style, maxWidth, layout);
        var entry = new Entry(key, cell, shaped.Length) { Frame = _frame };
        _map[key] = _lru.AddFirst(entry);
        _chars += entry.Chars;
        Trim();
        return cell;
    }

    public void Clear()
    {
        foreach (var e in _lru) e.Cell.Dispose();
        _lru.Clear();
        _map.Clear();
        _chars = 0;
    }

    public void Dispose() => Clear();

    private void Remove(LinkedListNode<Entry> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.Key);
        _chars -= node.Value.Chars;
        node.Value.Cell.Dispose();
    }

    private void Trim()
    {
        var node = _lru.Last;
        while (node is not null && (_map.Count > _capacity || _chars > _maxChars))
        {
            var previous = node.Previous;
            if (node.Value.Frame != _frame) Remove(node);
            node = previous;
        }
    }
}
