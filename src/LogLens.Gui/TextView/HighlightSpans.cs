using System.Runtime.CompilerServices;
using LogLens.Core.Search;

namespace LogLens.Gui.TextView;

/// <summary>Search highlights of one displayed line (UI thread, while the view draws the line).</summary>
public static class HighlightSpans
{
    /// <summary>Most spans kept for one line: each span is hit-tested and drawn, so a pattern matching nearly every
    /// char of a line at the display cap stays cheap.</summary>
    public const int MaxSpansPerLine = 4096;

    // Matchers whose regex timed out once: not used again (a pathological pattern would stall every frame).
    private static readonly ConditionalWeakTable<TextMatcher, object> TimedOut = new();
    private static readonly object Marker = new();

    /// <summary>The matches of <paramref name="matcher"/> in <paramref name="text"/> (the display text: at most the
    /// display cap of 64 KiB, which bounds the work), left to right, at most <see cref="MaxSpansPerLine"/>. A regex
    /// match that times out ends the line's spans (the ones found before are kept) and disables the matcher: from then
    /// on it gives no spans on any line, so a pathological pattern costs its timeout once, not on every frame.
    /// Highlighting never fails.</summary>
    public static IReadOnlyList<(int Start, int Length)> For(string text, TextMatcher matcher)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(matcher);
        if (TimedOut.TryGetValue(matcher, out _)) return [];
        var hits = new List<SearchHit>();
        try
        {
            matcher.Matches(text, hits, 0);
        }
        catch (InvalidSearchPatternException)
        {
            // Timed out: keep what was found, and stop using this matcher.
            TimedOut.AddOrUpdate(matcher, Marker);
        }
        int count = Math.Min(hits.Count, MaxSpansPerLine);
        if (count == 0) return [];
        var spans = new (int, int)[count];
        for (int i = 0; i < count; i++) spans[i] = (hits[i].MatchStart, hits[i].MatchLength);
        return spans;
    }

    /// <summary>True once <paramref name="matcher"/> timed out here: it gives no spans from then on.</summary>
    internal static bool IsDisabled(TextMatcher matcher) => TimedOut.TryGetValue(matcher, out _);
}
