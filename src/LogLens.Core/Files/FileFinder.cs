using System.IO.Enumeration;

namespace LogLens.Core.Files;

/// <summary>
/// The files of a folder whose names match simple patterns (<c>*</c> and <c>?</c>), optionally with its subfolders:
/// what Find in Files searches. Hidden and system entries and unreadable subfolders are skipped.
/// </summary>
public static class FileFinder
{
    private static readonly char[] Separators = [';', ','];

    /// <summary>Name comparison follows the platform's file system: case-sensitive on Linux only.</summary>
    private static bool IgnoreCase => !OperatingSystem.IsLinux();

    /// <summary>The patterns of <paramref name="patterns"/> (separated by ';' or ','), trimmed; <c>*</c> when none.</summary>
    public static IReadOnlyList<string> SplitPatterns(string? patterns)
    {
        var list = (patterns ?? "").Split(Separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return list.Length == 0 ? ["*"] : list;
    }

    /// <summary>True when <paramref name="fileName"/> matches one of <paramref name="patterns"/>.</summary>
    public static bool Matches(string fileName, IReadOnlyList<string> patterns)
    {
        foreach (var p in patterns)
            if (FileSystemName.MatchesSimpleExpression(p, fileName, IgnoreCase)) return true;
        return false;
    }

    /// <summary>Full paths of the matching files, sorted by their path relative to <paramref name="folder"/>
    /// (ordinal). Throws <see cref="DirectoryNotFoundException"/> or the access error of the folder itself.</summary>
    public static IReadOnlyList<string> Find(string folder, string? patterns, bool recursive)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"Folder not found: {folder}");
        var list = SplitPatterns(patterns);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };
        var files = Directory.EnumerateFiles(folder, "*", options)
            .Where(f => Matches(Path.GetFileName(f), list))
            .ToList();
        // Sort by relative path with '/' so "a.log" < "sub/c.log" on every OS.
        string root = Path.GetFullPath(folder);
        return files
            .OrderBy(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'), StringComparer.Ordinal)
            .ToList();
    }
}
