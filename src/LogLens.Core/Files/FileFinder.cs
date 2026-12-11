using System.IO.Enumeration;

namespace LogLens.Core.Files;

/// <summary>
/// The files of a folder whose names match simple patterns (<c>*</c> and <c>?</c>), optionally with its subfolders:
/// what Find in Files searches. Skipped: hidden and system entries, unreadable subfolders, symbolic links to folders
/// (never followed: a link back to a parent would loop) and empty or special files (FIFOs, sockets, devices: opening
/// a FIFO blocks until a writer appears).
/// </summary>
public static class FileFinder
{
    /// <summary>Name comparison follows the platform's file system: case-sensitive on Linux only.</summary>
    private static bool IgnoreCase => !OperatingSystem.IsLinux();

    /// <summary>The patterns of <paramref name="patterns"/> (separated by ';'), trimmed; <c>*</c> when none.</summary>
    public static IReadOnlyList<string> SplitPatterns(string? patterns)
    {
        var list = (patterns ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return list.Length == 0 ? ["*"] : list;
    }

    /// <summary>True when <paramref name="fileName"/> matches one of <paramref name="patterns"/>.</summary>
    public static bool Matches(string fileName, IReadOnlyList<string> patterns)
    {
        foreach (var p in patterns)
            if (FileSystemName.MatchesSimpleExpression(p, fileName, IgnoreCase)) return true;
        return false;
    }

    /// <summary>Throws when <paramref name="folder"/> is missing (<see cref="DirectoryNotFoundException"/>) or cannot be
    /// listed (<see cref="UnauthorizedAccessException"/>, <see cref="IOException"/>): enumerations that ignore
    /// inaccessible entries would otherwise show an unreadable folder as empty.</summary>
    public static void CheckReadable(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"Folder not found: {folder}");
        using var probe = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
        probe.MoveNext();
    }

    /// <summary>Full paths of the matching files, sorted by their path relative to <paramref name="folder"/>
    /// (ordinal). Throws the errors of <see cref="CheckReadable"/>; <paramref name="ct"/> is checked for every entry.</summary>
    public static IReadOnlyList<string> Find(string folder, string? patterns, bool recursive, CancellationToken ct = default)
    {
        CheckReadable(folder);
        var list = SplitPatterns(patterns);
        var options = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true };
        var files = new FileSystemEnumerable<string>(folder, (ref FileSystemEntry e) => e.ToFullPath(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                ct.ThrowIfCancellationRequested();
                // A regular file has a length; FIFOs, sockets and devices report 0, as empty files (nothing to find).
                return !e.IsDirectory && e.Length > 0 && Matches(e.FileName.ToString(), list);
            },
            ShouldRecursePredicate = (ref FileSystemEntry e) =>
            {
                ct.ThrowIfCancellationRequested();
                return (e.Attributes & FileAttributes.ReparsePoint) == 0;   // never into a linked folder
            },
        }.ToList();
        // Sort by relative path with '/' so "a.log" < "sub/c.log" on every OS.
        string root = Path.GetFullPath(folder);
        return files
            .OrderBy(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'), StringComparer.Ordinal)
            .ToList();
    }
}
