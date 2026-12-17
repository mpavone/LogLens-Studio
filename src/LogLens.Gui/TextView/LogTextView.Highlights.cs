using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace LogLens.Gui.TextView;

/// <summary>
/// Search highlights (<see cref="Highlighter"/>): the matches of each drawn row get a translucent background under
/// the selection and the text; the current match — the one the selection covers exactly — a stronger one. The spans
/// and their rectangles are computed once per shaped row and matcher (<see cref="ShapedLine.SetHighlights"/>), in
/// the per-frame shaping budget; only rectangles within the horizontal view are drawn. The current match's text is drawn
/// without syntax colours (<see cref="DrawText"/>).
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
        double left = _textRect.X - Viewport.HorizontalOffset;
        double visibleFrom = Viewport.HorizontalOffset, visibleTo = visibleFrom + _textRect.Width;
        foreach (var h in highlights)
        {
            var r = h.Bounds;
            if (r.Right < visibleFrom || r.Left > visibleTo) continue;
            context.FillRectangle(IsCurrentMatch(row, h) ? CurrentMatchBrush : MatchBrush, new Rect(left + r.Left, y, r.Width, lineHeight));
        }
    }

    /// <summary>The match the selection covers exactly.</summary>
    private bool IsCurrentMatch(long row, HighlightRect h)
    {
        var (start, end) = Selection.Ordered;
        return start.Row == row && end.Row == row && h.Start == start.CharIndex && h.Start + h.Length == end.CharIndex
            && h.Length > 0;
    }

    /// <summary>Draws the row's text. On the current match's strong background, syntax colours can lack contrast (a
    /// dark-theme string on orange), so a coloured row draws the current match's text in the plain foreground: the
    /// coloured layout clipped around the match, the plain one clipped to it.</summary>
    private void DrawText(DrawingContext context, long row, ShapedLine shaped, double y, double lineHeight, bool highlighted)
    {
        var origin = new Point(_textRect.X - Viewport.HorizontalOffset, y + shaped.TextOffsetY);
        List<Rect>? current = null;
        if (highlighted && shaped.Colors.Count > 0)
        {
            foreach (var h in shaped.Highlights)
                if (IsCurrentMatch(row, h)) (current ??= []).Add(new Rect(origin.X + h.Bounds.Left, y, h.Bounds.Width, lineHeight));
        }
        if (current is null)
        {
            shaped.Layout.Draw(context, origin);
            return;
        }
        var plain = _shaped.PlainLayout(shaped);
        double from = _textRect.Left;
        foreach (var area in current.OrderBy(r => r.Left))
        {
            if (area.Left > from)
                using (context.PushClip(new Rect(from, y, area.Left - from, lineHeight))) shaped.Layout.Draw(context, origin);
            using (context.PushClip(area)) plain.Draw(context, origin);
            from = Math.Max(from, area.Right);
        }
        if (from < _textRect.Right)
            using (context.PushClip(new Rect(from, y, _textRect.Right - from, lineHeight))) shaped.Layout.Draw(context, origin);
    }
}
