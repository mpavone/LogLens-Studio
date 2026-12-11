namespace LogLens.Core.Search;

public enum SearchMode { Literal, Regex }

/// <summary>What to search for. Matches never span lines.</summary>
public sealed record SearchQuery(string Pattern, SearchMode Mode = SearchMode.Literal,
    bool MatchCase = true, bool WholeWord = false, bool NonBacktracking = false)
{
    public TimeSpan RegexTimeout { get; init; } = TimeSpan.FromSeconds(2);
}
