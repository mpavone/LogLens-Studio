namespace LogLens.Core.Folding;

/// <summary>Finds the node a line belongs to and the state that shows a line hidden inside collapsed nodes.</summary>
public static class FoldNavigator
{
    private const int BlockLines = 64 * 1024;

    /// <summary>The opening line of the node that <paramref name="line"/> belongs to: the line itself when it opens a
    /// node; for a closing line (<see cref="FoldKind.Closing"/>) its own opener; for any other line the nearest earlier
    /// line that is shallower. -1 at top level (or when the depth of the line is not known). Runs on the thread
    /// pool.</summary>
    /// <param name="depths">The depths of the view's lines.</param>
    /// <param name="kind">How a node ends.</param>
    /// <param name="line">The line to start from.</param>
    /// <param name="ct">Cancels the search.</param>
    public static Task<long> EnclosingOpenerAsync(IDepthSource depths, FoldKind kind, long line, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(depths);
        return Task.Run(() => Enclosing(depths, kind, line, ct), ct);
    }

    /// <summary>A state, derived from the current <see cref="FoldingRowSource.State"/>, in which
    /// <paramref name="line"/> is shown: every collapsed ancestor (by level or by toggle) is expanded, the other
    /// nodes keep their state. Applies nothing; the caller passes the result to
    /// <see cref="FoldingRowSource.SetState"/>. Runs on the thread pool.</summary>
    /// <param name="rows">The folded rows.</param>
    /// <param name="line">The line to reveal.</param>
    /// <param name="ct">Cancels the walk.</param>
    public static Task<FoldState> RevealAsync(FoldingRowSource rows, long line, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return Task.Run(() =>
        {
            var depths = rows.Depths;
            var state = rows.State;
            // A separator hidden after a collapsed record is revealed by expanding the record before it.
            long start = line;
            if (line > 0 && rows.IsRecordSeparator is { } isSeparator && isSeparator(line)
                && TryDepth(depths, line, out int own) && own == 0
                && TryDepth(depths, line - 1, out int before) && before == 0)
                start = line - 1;
            long opener = Enclosing(depths, rows.Kind, start, ct);
            if (opener == start) opener = start < 0 ? -1 : ParentOf(depths, start, ct);
            while (opener >= 0)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryDepth(depths, opener, out int depth)) break;
                if (state.IsCollapsed(opener, depth)) state = state.Toggle(opener);
                opener = ParentOf(depths, opener, ct);
            }
            return state;
        }, ct);
    }

    private static bool TryDepth(IDepthSource depths, long line, out int depth)
    {
        Span<byte> one = stackalloc byte[1];
        bool ok = line >= 0 && depths.Read(line, one) == 1;
        depth = ok ? one[0] : -1;
        return ok;
    }

    private static long Enclosing(IDepthSource depths, FoldKind kind, long line, CancellationToken ct)
    {
        Span<byte> two = stackalloc byte[2];
        if (line < 0 || depths.Read(line, two) < 1) return -1;
        int depth = two[0];
        if (depths.Read(line, two) == 2 && two[1] > depth) return line;
        bool closing = kind == FoldKind.Closing && line > 0 && TryDepth(depths, line - 1, out int before) && before > depth;
        // A closing line has its opener at its own depth; any other line has it one level up.
        return closing ? LastAtMost(depths, line, depth, ct) : LastAtMost(depths, line, depth - 1, ct);
    }

    private static long ParentOf(IDepthSource depths, long line, CancellationToken ct) =>
        TryDepth(depths, line, out int depth) ? LastAtMost(depths, line, depth - 1, ct) : -1;

    /// <summary>The nearest line before <paramref name="line"/> whose depth is at most <paramref name="maxDepth"/>;
    /// -1 when none.</summary>
    private static long LastAtMost(IDepthSource depths, long line, int maxDepth, CancellationToken ct)
    {
        if (maxDepth < 0) return -1;
        var buffer = new byte[(int)Math.Min(BlockLines, Math.Max(1, line))];
        long end = line;   // exclusive
        while (end > 0)
        {
            ct.ThrowIfCancellationRequested();
            long start = Math.Max(0, end - buffer.Length);
            int n = depths.Read(start, buffer.AsSpan(0, (int)(end - start)));
            if (n < end - start) return -1;
            for (int i = n - 1; i >= 0; i--)
                if (buffer[i] <= maxDepth) return start + i;
            end = start;
        }
        return -1;
    }
}
