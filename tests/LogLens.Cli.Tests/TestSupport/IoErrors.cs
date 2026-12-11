namespace LogLens.Cli.Tests.TestSupport;

/// <summary>IOExceptions as .NET raises them for real write failures (HResult = errno on Unix,
/// HRESULT_FROM_WIN32 on Windows).</summary>
internal static class IoErrors
{
    /// <summary>EPIPE (32) / ERROR_BROKEN_PIPE (109): the reader went away.</summary>
    public static IOException BrokenPipe() =>
        new("Broken pipe", OperatingSystem.IsWindows() ? unchecked((int)0x8007006D) : 32);

    /// <summary>ENOSPC (28) / ERROR_DISK_FULL (112).</summary>
    public static IOException DiskFull() =>
        new("No space left on device", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
}
