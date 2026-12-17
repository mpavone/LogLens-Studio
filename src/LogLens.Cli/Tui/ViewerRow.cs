namespace LogLens.Cli.Tui;

/// <summary>One screen row of the viewer: 0-based document <paramref name="Line"/> (-1 when not known yet, e.g. a
/// row read from bytes before the index reached it), display <paramref name="Text"/> (control characters made
/// visible, at most <see cref="Core.Viewing.VisibleLineCache.MaxDisplayBytes"/> of the line; empty while the line
/// is still loading) and whether the text was cut at that cap.</summary>
internal readonly record struct ViewerRow(long Line, string Text, bool Truncated);
