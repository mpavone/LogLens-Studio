namespace LogGen;

/// <summary>
/// Where benchmarks and large tests put generated files: env <c>LOGLENS_DATA_DIR</c>, else
/// <c>$HOME/.cache/loglens-bench</c> (never the temp dir: it may be RAM-backed).
/// </summary>
public static class DataDirectory
{
    public const string EnvironmentVariable = "LOGLENS_DATA_DIR";

    /// <summary>The directory (created if missing).</summary>
    public static string Resolve()
    {
        string? dir = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "loglens-bench");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A new unique file path in the directory.</summary>
    public static string NewFilePath(string prefix) =>
        Path.Combine(Resolve(), $"{prefix}-{Guid.NewGuid():N}.log");
}
