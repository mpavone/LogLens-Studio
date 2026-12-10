using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MLogPad.Cli;

/// <summary>The real process streams, set up so that a vanished pipe reader is noticed and text is UTF-8.</summary>
internal static class StandardStreams
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Standard output as a 64 KiB buffered UTF-8 writer (no BOM, AutoFlush off).</summary>
    /// <remarks>The stream of <see cref="Console.OpenStandardOutput()"/> silently drops writes to a
    /// closed pipe (EPIPE on Unix; ERROR_NO_DATA / ERROR_BROKEN_PIPE on Windows), so `mlogpad ... | head -1`
    /// would never learn that its reader is gone. A file stream on the same handle reports it as an
    /// <see cref="IOException"/>, which <see cref="Output.LineWriter"/> turns into "stop producing".</remarks>
    public static StreamWriter CreateStdout(bool redirected) =>
        new(OpenStdout(redirected), Utf8NoBom, 1 << 16) { AutoFlush = false };

    /// <summary>Standard input decoded as UTF-8 (a UTF-8 or UTF-16 BOM is honoured and skipped),
    /// whatever the console code page or locale.</summary>
    public static TextReader CreateStdin() =>
        new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true);

    /// <remarks>The raw handle is used only when it is not seekable (a pipe, socket or terminal). A
    /// <see cref="FileStream"/> on a regular file writes at its own position instead of the file
    /// offset shared with the shell, so `{ mlogpad ...; mlogpad ...; } &gt; out` would overwrite
    /// earlier output; the console stream writes with plain write(2)/WriteFile and keeps it. A file
    /// has no reader to lose, and the console stream reports its other errors (e.g. disk full).</remarks>
    private static Stream OpenStdout(bool redirected)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return RawUnlessSeekable(new SafeFileHandle(1, ownsHandle: false));
            // Windows (unverified on a real Windows pipe): a console window cannot go away under us,
            // so only redirected output needs the raw handle.
            if (redirected && GetStdHandle(StdOutputHandle) is var h && h != 0 && h != -1)
                return RawUnlessSeekable(new SafeFileHandle(h, ownsHandle: false));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // No usable handle (e.g. stdout closed): fall back to the console stream.
        }
        return Console.OpenStandardOutput();
    }

    private static Stream RawUnlessSeekable(SafeFileHandle handle)
    {
        var raw = new FileStream(handle, FileAccess.Write, bufferSize: 1);
        if (!raw.CanSeek) return raw;
        raw.Dispose(); // does not close the handle (not owned)
        return Console.OpenStandardOutput();
    }

    private const int StdOutputHandle = -11;

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int nStdHandle);
}
