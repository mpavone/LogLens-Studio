namespace LogLens.Core.Search;

/// <summary>A match: <paramref name="MatchStart"/> and <paramref name="MatchLength"/> are char
/// positions in the full decoded line <paramref name="Line"/>.</summary>
public readonly record struct SearchHit(long Line, int MatchStart, int MatchLength);
