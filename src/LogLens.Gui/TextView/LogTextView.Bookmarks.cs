using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace LogLens.Gui.TextView;

/// <summary>
/// Bookmark markers (<see cref="Bookmarks"/>, document lines): a mark in the gutter's left padding of each drawn row
/// whose line is bookmarked, or a bar at the text's left edge when the line numbers are hidden.
/// </summary>
public sealed partial class LogTextView
{
    public static readonly StyledProperty<IReadOnlySet<long>?> BookmarksProperty =
        AvaloniaProperty.Register<LogTextView, IReadOnlySet<long>?>(nameof(Bookmarks));

    private static readonly IBrush BookmarkBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x2F, 0x80, 0xED));

    /// <summary>Bookmarked 0-based document lines; null = none. Replace the set to redraw.</summary>
    public IReadOnlySet<long>? Bookmarks
    {
        get => GetValue(BookmarksProperty);
        set => SetValue(BookmarksProperty, value);
    }

    private void DrawBookmark(DrawingContext context, double y, double lineHeight, double charWidth, double numbers)
    {
        if (numbers > 0)
        {
            double size = Math.Max(2, Math.Min(charWidth * 0.7, lineHeight * 0.7));
            var rect = new Rect((charWidth - size) / 2, y + (lineHeight - size) / 2, size, size);
            context.DrawRectangle(BookmarkBrush, null, rect, size / 4, size / 4);
        }
        else
        {
            context.FillRectangle(BookmarkBrush, new Rect(_textRect.X, y, 3, lineHeight));
        }
    }
}
