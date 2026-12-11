namespace LogLens.Cli.Output;

/// <summary>
/// Writes lines with a single '\n' terminator. The first failed write or flush sets
/// <see cref="IsStopped"/> and silences all further output; callers stop producing when it is set.
/// A broken pipe (the reader went away, `loglens ... | head`) is a normal end: the exit code is
/// unaffected. Any other failure (e.g. disk full) is kept in <see cref="WriteError"/>, which
/// <see cref="CliApp"/> reports as `loglens: write error: ...` with exit code 2.
/// </summary>
internal sealed class LineWriter(TextWriter inner) : IAsyncDisposable
{
    /// <summary>No further output is written: the reader went away, or a write failed (<see cref="WriteError"/>).</summary>
    public bool IsStopped { get; private set; }

    /// <summary>The first write failure that was not a broken pipe; null otherwise.</summary>
    public IOException? WriteError { get; private set; }

    /// <summary>True for the IOException .NET raises when writing to a pipe whose reader is gone:
    /// errno EPIPE (32 on Linux, macOS and the BSDs; .NET puts the errno in HResult) or, on Windows,
    /// ERROR_BROKEN_PIPE (109) / ERROR_NO_DATA (232) as HRESULT_FROM_WIN32.</summary>
    internal static bool IsBrokenPipe(IOException e) => OperatingSystem.IsWindows()
        ? e.HResult is unchecked((int)0x8007006D) or unchecked((int)0x800700E8)
        : e.HResult == 32;

    public void Write(ReadOnlySpan<char> text)
    {
        if (IsStopped) return;
        try { inner.Write(text); }
        catch (IOException e) { Fail(e); }
    }

    public void WriteLine(ReadOnlySpan<char> text)
    {
        Write(text);
        Write("\n");
    }

    public async Task FlushAsync()
    {
        if (IsStopped) return;
        try { await inner.FlushAsync().ConfigureAwait(false); }
        catch (IOException e) { Fail(e); }
    }

    public async ValueTask DisposeAsync() => await FlushAsync().ConfigureAwait(false);

    private void Fail(IOException e)
    {
        IsStopped = true;
        if (!IsBrokenPipe(e)) WriteError = e;
    }
}
