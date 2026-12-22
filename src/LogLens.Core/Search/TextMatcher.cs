namespace LogLens.Core.Search;

/// <summary>
/// Matches a <see cref="SearchQuery"/> against single lines of text supplied by the caller
/// (e.g. streaming input), with the same semantics as <see cref="SearchEngine"/>. Thread-safe.
/// </summary>
public sealed class TextMatcher
{
    [ThreadStatic] private static List<SearchHit>? t_scratch;

    private readonly LineMatcher _matcher;

    private TextMatcher(LineMatcher matcher) => _matcher = matcher;

    /// <summary>Text every match contains verbatim (ordinal), for a byte-level pre-filter; null when none is known.</summary>
    internal string? RequiredLiteral => _matcher.RequiredLiteral;

    /// <exception cref="InvalidSearchPatternException">The pattern is not usable.</exception>
    public static TextMatcher Create(SearchQuery query) => new(LineMatcher.Create(query));

    /// <summary>True when <paramref name="line"/> contains at least one match.</summary>
    /// <exception cref="InvalidSearchPatternException">A regex match timed out.</exception>
    public bool IsMatch(ReadOnlySpan<char> line)
    {
        var scratch = t_scratch ??= new List<SearchHit>();
        scratch.Clear();
        _matcher.FindAll(line, 0, scratch);
        return scratch.Count > 0;
    }

    /// <summary>Appends the matches in <paramref name="line"/> to <paramref name="hits"/>; returns how many.</summary>
    /// <exception cref="InvalidSearchPatternException">A regex match timed out.</exception>
    public int Matches(ReadOnlySpan<char> line, List<SearchHit> hits, long lineNumber)
    {
        ArgumentNullException.ThrowIfNull(hits);
        int before = hits.Count;
        _matcher.FindAll(line, lineNumber, hits);
        return hits.Count - before;
    }
}
