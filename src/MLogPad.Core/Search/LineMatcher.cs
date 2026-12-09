using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MLogPad.Core.Search;

/// <summary>
/// Finds the matches of a <see cref="SearchQuery"/> inside one decoded line: non-overlapping,
/// left to right. Created through <see cref="Create"/>, which validates the query. Thread-safe.
/// </summary>
internal sealed class LineMatcher
{
    private readonly string _pattern;
    private readonly StringComparison _comparison;
    private readonly bool _wholeWord;
    private readonly Regex? _regex;

    private LineMatcher(string pattern, StringComparison comparison, bool wholeWord, Regex? regex)
    {
        _pattern = pattern;
        _comparison = comparison;
        _wholeWord = wholeWord;
        _regex = regex;
    }

    /// <summary>
    /// Text that every match contains verbatim (ordinal), so a byte-level pre-filter may skip
    /// lines without it; null when no such text is known (ignore case, regex).
    /// </summary>
    public string? RequiredLiteral => _regex is null && _comparison == StringComparison.Ordinal ? _pattern : null;

    /// <exception cref="InvalidSearchPatternException">Empty pattern, a literal with CR/LF, or an invalid regex.</exception>
    public static LineMatcher Create(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        string pattern = query.Pattern ?? throw new InvalidSearchPatternException("The search pattern is null.");
        if (pattern.Length == 0) throw new InvalidSearchPatternException("The search pattern is empty.");
        if (query.Mode == SearchMode.Regex)
        {
            var options = RegexOptions.CultureInvariant;
            if (!query.MatchCase) options |= RegexOptions.IgnoreCase;
            options |= query.NonBacktracking ? RegexOptions.NonBacktracking : RegexOptions.Compiled;
            try
            {
                return new LineMatcher(pattern, StringComparison.Ordinal, query.WholeWord,
                    new Regex(pattern, options, query.RegexTimeout));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                // ArgumentException: parse error or bad timeout; NotSupportedException: construct
                // (backreference, lookaround, atomic group) unsupported by NonBacktracking.
                string hint = ex is NotSupportedException ? " (unsupported with NonBacktracking)" : "";
                throw new InvalidSearchPatternException($"Invalid regular expression{hint}: {ex.Message}", ex);
            }
        }
        if (pattern.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new InvalidSearchPatternException("A literal search pattern cannot contain a line break.");
        return new LineMatcher(pattern,
            query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase, query.WholeWord, null);
    }

    /// <summary>Appends the matches in <paramref name="text"/> (line <paramref name="line"/>) to <paramref name="hits"/>.</summary>
    /// <exception cref="InvalidSearchPatternException">A regex match timed out.</exception>
    public void FindAll(string text, long line, List<SearchHit> hits)
    {
        if (_regex is null) FindLiteral(text, line, hits);
        else FindRegex(text, line, hits);
    }

    private void FindLiteral(string text, long line, List<SearchHit> hits)
    {
        int length = _pattern.Length;
        int from = 0;
        while (from <= text.Length - length)
        {
            int i = text.IndexOf(_pattern, from, _comparison);
            if (i < 0) return;
            if (_wholeWord && !IsWholeWord(text, i, length)) { from = i + 1; continue; }
            hits.Add(new SearchHit(line, i, length));
            from = i + length;
        }
    }

    private void FindRegex(string text, long line, List<SearchHit> hits)
    {
        try
        {
            int from = 0;
            while (from <= text.Length)
            {
                var m = _regex!.Match(text, from);
                if (!m.Success) return;
                if (m.Length == 0 || (_wholeWord && !IsWholeWord(text, m.Index, m.Length)))
                {
                    from = m.Index + 1;
                    continue;
                }
                hits.Add(new SearchHit(line, m.Index, m.Length));
                from = m.Index + m.Length;
            }
        }
        catch (RegexMatchTimeoutException ex)
        {
            throw new InvalidSearchPatternException("The regular expression is too complex: the match timed out.", ex);
        }
    }

    private static bool IsWholeWord(string text, int start, int length)
    {
        if (start > 0 &&
            Rune.DecodeLastFromUtf16(text.AsSpan(0, start), out var before, out _) == OperationStatus.Done &&
            IsWordRune(before)) return false;
        int end = start + length;
        if (end < text.Length &&
            Rune.DecodeFromUtf16(text.AsSpan(end), out var after, out _) == OperationStatus.Done &&
            IsWordRune(after)) return false;
        return true;
    }

    private static bool IsWordRune(Rune r) =>
        Rune.IsLetterOrDigit(r) || r.Value == '_' ||
        Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
}
