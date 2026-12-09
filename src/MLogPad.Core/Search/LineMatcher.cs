namespace MLogPad.Core.Search;

/// <summary>
/// Finds the matches of a <see cref="SearchQuery"/> inside one decoded line: non-overlapping,
/// left to right. Created through <see cref="Create"/>, which validates the query. Thread-safe.
/// </summary>
internal sealed class LineMatcher
{
    private readonly string _pattern;

    private LineMatcher(string pattern) => _pattern = pattern;

    /// <summary>
    /// Text that every match contains verbatim (ordinal), so a byte-level pre-filter may skip
    /// lines without it; null when no such text is known.
    /// </summary>
    public string? RequiredLiteral => _pattern;

    /// <exception cref="InvalidSearchPatternException">Empty pattern, or a literal with CR/LF.</exception>
    /// <exception cref="NotSupportedException">Options not implemented yet (regex, ignore case, whole word).</exception>
    public static LineMatcher Create(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        string pattern = query.Pattern ?? throw new InvalidSearchPatternException("The search pattern is null.");
        if (pattern.Length == 0) throw new InvalidSearchPatternException("The search pattern is empty.");
        if (query.Mode == SearchMode.Literal && pattern.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new InvalidSearchPatternException("A literal search pattern cannot contain a line break.");
        if (query.Mode != SearchMode.Literal || !query.MatchCase || query.WholeWord)
            throw new NotSupportedException("Only literal, case-sensitive search is supported.");
        return new LineMatcher(pattern);
    }

    /// <summary>Appends the matches in <paramref name="text"/> (line <paramref name="line"/>) to <paramref name="hits"/>.</summary>
    public void FindAll(string text, long line, List<SearchHit> hits)
    {
        int length = _pattern.Length;
        for (int i = text.IndexOf(_pattern, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(_pattern, i + length, StringComparison.Ordinal))
        {
            hits.Add(new SearchHit(line, i, length));
        }
    }
}
