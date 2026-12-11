using System.Buffers;
using System.Globalization;
using System.Text;

namespace LogLens.Gui.TextView;

/// <summary>
/// Logical caret stops of one line (spec §7.10): extended grapheme clusters (UAX #29, via
/// <see cref="StringInfo.GetNextTextElementLength(string, int)"/>) and words. Grapheme breaking is only reliable
/// from a known boundary (a pair of regional indicators, for instance, depends on every indicator before it), so
/// each call starts the enumeration at the nearest earlier position between two "plain" chars (always a boundary)
/// or at the line start; in log lines that is usually a few chars back. Word functions enumerate the clusters
/// once (linear in the line length). An index inside a
/// cluster is treated as that cluster's position: <see cref="Next"/> goes to the cluster's end,
/// <see cref="Previous"/> to its start. Indexes are clamped to [0, text length].
/// </summary>
public static class GraphemeNavigator
{
    /// <summary>The first grapheme boundary after <paramref name="index"/> (the text length at the end).</summary>
    public static int Next(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (index >= text.Length) return text.Length;
        int i = SafeStart(text, Math.Max(0, index));
        while (i <= index) i += StringInfo.GetNextTextElementLength(text, i);
        return i;
    }

    /// <summary>The last grapheme boundary before <paramref name="index"/> (0 at the start).</summary>
    public static int Previous(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        index = Math.Min(index, text.Length);
        if (index <= 0) return 0;
        int i = SafeStart(text, index - 1);
        while (true)
        {
            int next = i + StringInfo.GetNextTextElementLength(text, i);
            if (next >= index) return i;
            i = next;
        }
    }

    /// <summary>The grapheme boundary at or before <paramref name="index"/> (snaps an index inside a cluster to its start).</summary>
    public static int Floor(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (index >= text.Length) return text.Length;
        return index <= 0 ? 0 : Previous(text, index + 1);
    }

    /// <summary>Start of the next word: skips the rest of the run at <paramref name="index"/> (word chars, or a
    /// run of punctuation/symbols), then any whitespace. In <c>"foo.bar baz"</c>: 0→3→4→8→11.</summary>
    public static int WordRight(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        int i = Floor(text, Math.Max(0, index));
        if (i >= text.Length) return text.Length;
        var kind = KindAt(text, i);
        if (kind != CharKind.Space)
            while (i < text.Length && KindAt(text, i) == kind) i += StringInfo.GetNextTextElementLength(text, i);
        while (i < text.Length && KindAt(text, i) == CharKind.Space) i += StringInfo.GetNextTextElementLength(text, i);
        return i;
    }

    /// <summary>Start of the word before <paramref name="index"/>: skips whitespace backwards, then the run before
    /// it. In <c>"foo.bar baz"</c>: 11→8→4→3→0.</summary>
    public static int WordLeft(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        var b = Boundaries(text, Math.Min(text.Length, Math.Max(0, index)));
        int k = b.Count - 1;                  // b[k] = the start position; cluster j spans [b[j], b[j+1])
        if (b[k] > index) k--;                // index inside a cluster: start from that cluster's start
        while (k > 0 && KindAt(text, b[k - 1]) == CharKind.Space) k--;
        if (k == 0) return 0;
        var kind = KindAt(text, b[k - 1]);
        while (k > 0 && KindAt(text, b[k - 1]) == kind) k--;
        return b[k];
    }

    /// <summary>The run (word, whitespace or punctuation) containing the cluster at <paramref name="index"/>, or the
    /// one ending there when <paramref name="index"/> is the end of the text (double-click selection).</summary>
    public static (int Start, int End) WordAt(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return (0, 0);
        var b = Boundaries(text, text.Length);
        int k = b.BinarySearch(Math.Clamp(index, 0, text.Length));
        if (k < 0) k = ~k - 1;                // inside cluster k
        if (k >= b.Count - 1) k = b.Count - 2; // at the end: the last cluster
        var kind = KindAt(text, b[k]);
        int first = k, last = k;
        while (first > 0 && KindAt(text, b[first - 1]) == kind) first--;
        while (last + 1 < b.Count - 1 && KindAt(text, b[last + 1]) == kind) last++;
        return (b[first], b[last + 1]);
    }

    /// <summary>Grapheme boundaries from 0 up to the first one at or after <paramref name="end"/> (0 and that one included).</summary>
    private static List<int> Boundaries(string text, int end)
    {
        var list = new List<int> { 0 };
        for (int i = 0; i < end && i < text.Length;)
        {
            i += StringInfo.GetNextTextElementLength(text, i);
            list.Add(i);
        }
        return list;
    }

    private enum CharKind { Space, Word, Other }

    /// <summary>Kind of the cluster starting at <paramref name="i"/>, by its first code point.</summary>
    private static CharKind KindAt(string text, int i)
    {
        if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out _) != OperationStatus.Done) return CharKind.Other;
        if (Rune.IsWhiteSpace(rune)) return CharKind.Space;
        if (Rune.IsLetterOrDigit(rune) || rune.Value == '_') return CharKind.Word;
        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
                or UnicodeCategory.LetterNumber or UnicodeCategory.ConnectorPunctuation => CharKind.Word,
            _ => CharKind.Other,
        };
    }

    /// <summary>A grapheme boundary at or before <paramref name="index"/>: where two "plain" chars meet (UAX #29
    /// always breaks between them, see <see cref="IsPlain"/>), else 0.</summary>
    private static int SafeStart(string text, int index)
    {
        for (int j = Math.Min(index, text.Length - 1); j > 0; j--)
            if (IsPlain(text[j]) && IsPlain(text[j - 1])) return j;
        return 0;
    }

    /// <summary>Chars of Grapheme_Cluster_Break = Other that are neither Extended_Pictographic nor Indic consonants,
    /// or Hangul syllables (which only join following jamo): printable ASCII, Latin-1 and Latin Extended-A/B letters
    /// (not ©, ®, soft hyphen), basic Cyrillic, kana, CJK unified ideographs, control pictures. No UAX #29 rule keeps
    /// two of them together, so there is always a boundary between two adjacent ones.</summary>
    private static bool IsPlain(char c) =>
        c is (>= ' ' and <= '~') or (>= '\u2400' and <= '\u2426') or (>= '\u0400' and <= '\u0482')
            or (>= '\u3041' and <= '\u3096') or (>= '\u30A0' and <= '\u30FF') or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7A3')
        || (c is >= '\u00A0' and <= '\u024F' && c is not ('\u00A9' or '\u00AD' or '\u00AE'));
}
