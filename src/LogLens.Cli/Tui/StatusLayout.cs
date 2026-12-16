using System.Globalization;
using System.Text;

namespace LogLens.Cli.Tui;

/// <summary>One part of the status line after the file name; a lower <paramref name="Priority"/> is kept first when
/// the line is too narrow for all of them. <paramref name="IsProgress"/> marks a part whose numbers change by
/// themselves while the file is read (position, indexing, filter count): the window redraws a change in those numbers
/// alone at a limited rate.</summary>
internal readonly record struct StatusSegment(string Text, int Priority, bool IsProgress = false);

/// <summary>
/// Fits the status line into a width (pure: no view, no terminal). Parts show in their order — file name, then the
/// segments, two spaces apart — but space goes by priority: the segments in ascending
/// <see cref="StatusSegment.Priority"/> (the model: notice, FOLLOW, filter, search, indexing, read mode, deleted,
/// position), each kept whole if it fits and dropped if not; the file name gets what is left, shortened in the middle
/// with an ellipsis, or dropped when too little is left. The highest-priority segment alone wider than the line is cut
/// with an ellipsis (less shows its messages in place of everything else). Widths are terminal columns
/// (<see cref="CellText"/>).
/// </summary>
internal static class StatusLayout
{
    public const string Separator = "  ";

    private const char Ellipsis = '…';
    private const int MinNameColumns = 4;   // shorter than this, a shortened name says nothing

    /// <summary>All parts, whatever their width (the status as text).</summary>
    public static string Join(string name, IReadOnlyList<StatusSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var sb = new StringBuilder(name);
        foreach (var s in segments) sb.Append(Separator).Append(s.Text);
        return sb.ToString();
    }

    /// <summary>The status with the numbers of its progress parts masked: when it is unchanged, only those numbers
    /// changed (a progress part appearing or going, or a notice, changes it).</summary>
    public static string Steady(IReadOnlyList<StatusSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var sb = new StringBuilder();
        foreach (var s in segments)
        {
            sb.Append('\n');
            foreach (char ch in s.Text)
                if (!s.IsProgress || !char.IsAsciiDigit(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>The status in at most <paramref name="width"/> columns.</summary>
    public static string Fit(string name, IReadOnlyList<StatusSegment> segments, int width)
    {
        ArgumentNullException.ThrowIfNull(segments);
        name ??= "";
        if (width <= 0) return "";

        var kept = new bool[segments.Count];
        int used = 0;   // columns of the kept segments, each with the separator before it
        bool first = true;
        foreach (int i in Enumerable.Range(0, segments.Count).OrderBy(i => segments[i].Priority))
        {
            int cost = Columns(segments[i].Text) + Separator.Length;
            if (used + cost - Separator.Length <= width)   // the first part shown has no separator before it
            {
                kept[i] = true;
                used += cost;
            }
            else if (first)
            {
                return CutEnd(segments[i].Text, width);   // the most important part does not fit alone
            }
            first = false;
        }

        int forName = width - used;
        string shownName = Columns(name) <= forName ? name
            : forName >= MinNameColumns ? CutMiddle(name, forName)
            : "";
        var sb = new StringBuilder(shownName);
        for (int i = 0; i < segments.Count; i++)
        {
            if (!kept[i]) continue;
            if (sb.Length > 0) sb.Append(Separator);
            sb.Append(segments[i].Text);
        }
        return sb.ToString();
    }

    private static int Columns(string s) => CellText.ColumnOf(s, s.Length);

    /// <summary>The longest start of <paramref name="s"/> (whole graphemes) that fits in <paramref name="columns"/>.</summary>
    private static string Head(string s, int columns)
    {
        int[] starts = StringInfo.ParseCombiningCharacters(s);
        int end = 0;
        foreach (int start in starts.Skip(1).Append(s.Length))
        {
            if (Columns(s[..start]) > columns) break;
            end = start;
        }
        return s[..end];
    }

    /// <summary>The longest end of <paramref name="s"/> (whole graphemes) that fits in <paramref name="columns"/>.</summary>
    private static string Tail(string s, int columns)
    {
        int[] starts = StringInfo.ParseCombiningCharacters(s);
        int begin = s.Length;
        for (int k = starts.Length - 1; k >= 0; k--)
        {
            if (Columns(s[starts[k]..]) > columns) break;
            begin = starts[k];
        }
        return s[begin..];
    }

    private static string CutEnd(string s, int columns) =>
        Columns(s) <= columns ? s : Head(s, columns - 1) + Ellipsis;

    private static string CutMiddle(string s, int columns)
    {
        int room = columns - 1, tail = room / 2;
        string end = Tail(s, tail);
        return Head(s, room - Columns(end)) + Ellipsis + end;
    }
}
