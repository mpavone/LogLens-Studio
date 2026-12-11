namespace LogLens.Core.Search;

/// <summary>A short piece of a long line around a hit, for result lists.</summary>
public static class LinePreview
{
    /// <summary>Chars kept before the hit when the line is cut.</summary>
    public const int Lead = 40;

    /// <summary><paramref name="text"/> when at most <paramref name="maxChars"/> long; else at most
    /// <paramref name="maxChars"/> chars around the hit, cut ends marked with "…" (surrogate pairs never split).</summary>
    public static string Window(string text, int hitStart, int hitLength, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maxChars) return text;
        int window = maxChars - 2;   // room for both ellipses
        // Some text before the hit, but the hit's end in the window when it fits.
        int lead = Math.Clamp(window - Math.Max(0, hitLength), 0, Lead);
        int start = Math.Clamp(hitStart - lead, 0, text.Length - window);
        if (start > 0 && char.IsLowSurrogate(text[start])) start++;
        int end = Math.Min(start + window, text.Length);
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        return (start > 0 ? "…" : "") + text[start..end] + (end < text.Length ? "…" : "");
    }
}
