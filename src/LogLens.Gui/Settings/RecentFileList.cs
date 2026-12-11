using System.Security;

namespace LogLens.Gui.Settings;

/// <summary>Rules of the recent files list: most recent first, at most <see cref="MaxCount"/>, one entry per full
/// path (compared case-insensitively on Windows and macOS, whose file systems usually are).</summary>
public static class RecentFileList
{
    public const int MaxCount = 20;

    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The absolute form of <paramref name="path"/> (no disk access); the path itself when it is not valid.</summary>
    public static string FullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return path;
        }
    }

    /// <summary>The list without blank entries and duplicates (the first one stays), cut to <see cref="MaxCount"/>.</summary>
    public static List<string> Normalize(IEnumerable<string?> paths)
    {
        var seen = new HashSet<string>(PathComparer);
        var list = new List<string>();
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p) || !seen.Add(p)) continue;
            list.Add(p);
            if (list.Count == MaxCount) break;
        }
        return list;
    }

    /// <summary><paramref name="list"/> with <paramref name="fullPath"/> moved (or added) to the top.</summary>
    public static List<string> Add(IEnumerable<string> list, string fullPath) => Normalize(list.Prepend(fullPath));

    /// <summary><paramref name="list"/> without <paramref name="fullPath"/>.</summary>
    public static List<string> Remove(IEnumerable<string> list, string fullPath) =>
        list.Where(p => !PathComparer.Equals(p, fullPath)).ToList();
}
