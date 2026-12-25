using System.Reflection;

namespace LogLens.Gui.Help;

/// <summary>What the Help menu shows and opens: the version, the project's web pages, and the license files shipped
/// with the programs.</summary>
public static class AppInfo
{
    public const string ProductName = "LogLens Studio";
    public const string RepositoryUrl = "https://github.com/mpavone/LogLens-Studio";
    public const string IssuesUrl = RepositoryUrl + "/issues";
    public const string LicenseFile = "LICENSE";
    public const string NoticesFile = "THIRD-PARTY-NOTICES.txt";

    /// <summary>The version without its build metadata ("1.1.0", not "1.1.0+ef4b2a3…").</summary>
    public static string Version { get; } = VersionOf(
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string VersionOf(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational)) return "0.0.0";
        int plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }

    /// <summary>A new bug report (the repository's bug form), with this version filled in.</summary>
    public static string BugReportUrl => BugReportUrlOf(Version);

    internal static string BugReportUrlOf(string version) =>
        $"{IssuesUrl}/new?template=bug_report.yml&version={Uri.EscapeDataString(version)}";

    /// <summary>A new feature request (the repository's feature form).</summary>
    public const string FeatureRequestUrl = IssuesUrl + "/new?template=feature_request.yml";

    /// <summary>The user guide of this version (its release tag), on the project's site.</summary>
    public static string GuideUrl => GuideUrlOf(Version);

    internal static string GuideUrlOf(string version) => $"{RepositoryUrl}/blob/v{version}/docs/gui.md";

    /// <summary>A shipped file (<see cref="LicenseFile"/>, <see cref="NoticesFile"/>) on the project's site, for this
    /// version.</summary>
    public static string OnlineUrlOf(string file) => $"{RepositoryUrl}/blob/v{Version}/{file}";

    /// <summary>Where <paramref name="file"/> is: next to the program (an unpacked archive), else where the Linux
    /// installer puts it (share/doc/loglens beside the bin folder, or in the user's or the system's data folder).
    /// Null when it is in none of them (a build from the source code).</summary>
    public static string? FindShippedFile(string file) =>
        ShippedFileCandidates(file, AppContext.BaseDirectory, Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).FirstOrDefault(File.Exists);

    internal static IEnumerable<string> ShippedFileCandidates(string file, string programFolder, string? xdgDataHome,
        string home)
    {
        yield return Path.Combine(programFolder, file);
        yield return Path.GetFullPath(Path.Combine(programFolder, "..", "share", "doc", "loglens", file));
        if (!string.IsNullOrEmpty(xdgDataHome)) yield return Path.Combine(xdgDataHome, "doc", "loglens", file);
        if (!string.IsNullOrEmpty(home)) yield return Path.Combine(home, ".local", "share", "doc", "loglens", file);
        yield return Path.Combine("/usr/local/share/doc/loglens", file);
    }
}
