namespace LogLens.Core.Formatting;

/// <summary>Where formatted temporary copies live, and their cleanup.</summary>
public static class CacheDirectory
{
    public const string EnvironmentVariable = "LOGLENS_CACHE_DIR";

    public static string FormattedCopies()
    {
        string? overridden = Environment.GetEnvironmentVariable(EnvironmentVariable);
        string path;
        if (!string.IsNullOrWhiteSpace(overridden)) path = overridden;
        else if (OperatingSystem.IsWindows())
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LogLens", "formatted");
        else if (OperatingSystem.IsMacOS())
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "LogLens", "formatted");
        else
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            string root = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            path = Path.Combine(root, "loglens", "formatted");
        }
        Directory.CreateDirectory(path);
        return path;
    }

    public static string NewCopyPath() =>
        Path.Combine(FormattedCopies(), $"fmt-{Environment.ProcessId}-{Guid.NewGuid():N}.txt");

    /// <summary>Deletes copies (and their .depth and .offsets files) not modified for <paramref name="olderThan"/>; returns how many files went.</summary>
    public static int RemoveStale(TimeSpan olderThan)
    {
        int removed = 0;
        DateTime limit = DateTime.UtcNow - olderThan;
        try
        {
            foreach (string file in Directory.EnumerateFiles(FormattedCopies(), "fmt-*"))
            {
                if (!file.EndsWith(".txt", StringComparison.Ordinal) && !file.EndsWith(".txt.depth", StringComparison.Ordinal)
                    && !file.EndsWith(".txt.offsets", StringComparison.Ordinal)) continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= limit) continue;
                    File.Delete(file);
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return removed;
    }
}
