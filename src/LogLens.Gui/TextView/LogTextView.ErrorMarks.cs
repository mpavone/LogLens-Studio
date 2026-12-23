using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace LogLens.Gui.TextView;

/// <summary>
/// Error markers (<see cref="ErrorMarks"/>, document line → message, the YAML view's syntax errors): a red mark in the
/// gutter's left padding and a 3 px red bar at the text's left edge on each drawn row whose line has one; hovering the
/// gutter mark shows the message as tooltip.
/// </summary>
public sealed partial class LogTextView
{
    public static readonly StyledProperty<IReadOnlyDictionary<long, string>?> ErrorMarksProperty =
        AvaloniaProperty.Register<LogTextView, IReadOnlyDictionary<long, string>?>(nameof(ErrorMarks));

    private static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));

    private string? _errorTip;

    /// <summary>0-based document line → message; null = none. Replace the dictionary to redraw.</summary>
    public IReadOnlyDictionary<long, string>? ErrorMarks
    {
        get => GetValue(ErrorMarksProperty);
        set => SetValue(ErrorMarksProperty, value);
    }

    private void DrawErrorMark(DrawingContext context, double y, double lineHeight, double charWidth, double numbers)
    {
        if (numbers > 0)
        {
            double size = Math.Max(2, Math.Min(charWidth * 0.7, lineHeight * 0.7));
            context.DrawRectangle(ErrorBrush, null, new Rect((charWidth - size) / 2, y + (lineHeight - size) / 2, size, size),
                size / 2, size / 2);
        }
        context.FillRectangle(ErrorBrush, new Rect(_textRect.X, y, 3, lineHeight));
    }

    /// <summary>The message of the error mark under <paramref name="p"/> (view coordinates) when it is in the line
    /// numbers' part of the gutter (not the fold column); else null.</summary>
    internal string? ErrorMarkAt(Point p)
    {
        if (ErrorMarks is not { } marks || LineCache is not { } lines || LineHeight <= 0) return null;
        if (p.X < 0 || p.X >= _textRect.X - FoldColumnWidth || p.Y < 0 || p.Y >= _textRect.Height) return null;
        long row = Viewport.TopRow + (long)(p.Y / LineHeight);
        return row < Viewport.RowCount && lines.TryGet(row, out var line) && marks.TryGetValue(line.DocumentLine, out var message)
            ? message
            : null;
    }

    private void UpdateErrorToolTip(Point p)
    {
        if (ErrorMarks is null && _errorTip is null) return;
        string? tip = ErrorMarkAt(p);
        if (tip == _errorTip) return;
        _errorTip = tip;
        ToolTip.SetTip(this, tip);
    }
}
