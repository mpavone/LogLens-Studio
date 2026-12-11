using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace LogLens.Gui.TextView;

/// <summary>
/// Search highlights (<see cref="Highlighter"/>): the matches of each drawn row get a translucent background under
/// the selection and the text; the current match — the one the selection covers exactly — a stronger one. The spans
/// and their rectangles are computed once per shaped row and matcher (<see cref="ShapedLine.SetHighlights"/>), in
/// the per-frame shaping budget; only rectangles within the horizontal view are drawn.
/// </summary>
public sealed partial class LogTextView
{
    // Translucent, so the same colours read on light and dark themes.
    private static readonly IBrush MatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x00), 0.35);
    private static readonly IBrush CurrentMatchBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0x8C, 0x00), 0.8);

    private void DrawHighlights(DrawingContext context, long row, ShapedLine shaped, double y, double lineHeight)
    {
        var highlights = shaped.Highlights;
        if (highlights.Count == 0) return;
        var (start, end) = Selection.Ordered;
        bool selectionOnRow = start.Row == row && end.Row == row && end.CharIndex > start.CharIndex;
        double left = _textRect.X - Viewport.HorizontalOffset;
        double visibleFrom = Viewport.HorizontalOffset, visibleTo = visibleFrom + _textRect.Width;
        foreach (var h in highlights)
        {
            var r = h.Bounds;
            if (r.Right < visibleFrom || r.Left > visibleTo) continue;
            bool current = selectionOnRow && h.Start == start.CharIndex && h.Start + h.Length == end.CharIndex;
            context.FillRectangle(current ? CurrentMatchBrush : MatchBrush, new Rect(left + r.Left, y, r.Width, lineHeight));
        }
    }
}
