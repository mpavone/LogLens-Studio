using LogLens.Core.IO;

namespace LogLens.Gui.ViewModels;

/// <summary>User-facing messages for failures to open a file; the same texts as the CLI (`loglens: file: message`).</summary>
public static class OpenErrorMessage
{
    public static string Describe(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
        PathIsDirectoryException => "Is a directory",
        UnauthorizedAccessException => "Permission denied",
        FileLockException l => $"File is locked by another process ({l.RequestedMode.ToString().ToLowerInvariant()})",
        _ => ex.Message,
    };

    /// <summary>Failures an open reports to the user instead of crashing.</summary>
    public static bool IsOpenFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
