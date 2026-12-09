namespace MLogPad.Core.IO;

/// <summary>
/// A Detached read could not open the file because another process holds it exclusively
/// (sharing or lock violation), even after a brief retry. Transient: a later read may succeed.
/// </summary>
internal sealed class FileBusyException(string path, IOException inner)
    : IOException($"'{path}' is temporarily locked by another process: {inner.Message}", inner)
{
    /// <summary>True for the IOException an open raises when another handle's share mode or
    /// lock forbids it (Windows ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION; Unix flock
    /// EWOULDBLOCK, which .NET reports as the raw errno).</summary>
    public static bool IsSharingViolation(IOException e)
    {
        if (e.GetType() != typeof(IOException)) return false; // not FileNotFound, PathTooLong, ...
        if (OperatingSystem.IsWindows()) return (e.HResult & 0xFFFF) is 32 or 33;
        int ewouldblock = OperatingSystem.IsLinux() ? 11 : 35; // EAGAIN/EWOULDBLOCK: Linux 11, BSD/macOS 35
        return e.HResult == ewouldblock;
    }
}
