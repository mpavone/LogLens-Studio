namespace MLogPad.Core.Search;

/// <summary>The search pattern is not usable (empty, contains a line break, invalid regex).</summary>
public sealed class InvalidSearchPatternException(string message, Exception? inner = null)
    : ArgumentException(message, inner);
