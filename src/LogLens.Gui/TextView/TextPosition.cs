using LogLens.Core.Viewing;
namespace LogLens.Gui.TextView;

/// <summary>A caret or selection end: a row of the view's <see cref="IRowSource"/> and a char index into that row's
/// display text (<see cref="DisplayLine.Text"/>, which maps 1:1 to the decoded line). <see cref="LineEnd"/> as
/// <see cref="CharIndex"/> means "the end of the whole line" (used before the line's text is known, e.g. by
/// select-all; copy then takes the full line even when it is truncated for display).</summary>
public readonly record struct TextPosition(long Row, int CharIndex) : IComparable<TextPosition>
{
    /// <summary><see cref="CharIndex"/> meaning the end of the full line.</summary>
    public const int LineEnd = int.MaxValue;

    public int CompareTo(TextPosition other) =>
        Row != other.Row ? Row.CompareTo(other.Row) : CharIndex.CompareTo(other.CharIndex);

    public static bool operator <(TextPosition a, TextPosition b) => a.CompareTo(b) < 0;
    public static bool operator >(TextPosition a, TextPosition b) => a.CompareTo(b) > 0;
    public static bool operator <=(TextPosition a, TextPosition b) => a.CompareTo(b) <= 0;
    public static bool operator >=(TextPosition a, TextPosition b) => a.CompareTo(b) >= 0;
}
