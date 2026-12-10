namespace MLogPad.Cli.Output;

/// <summary>
/// Writes lines with a single '\n' terminator. An <see cref="IOException"/> (e.g. the reader of a
/// pipe went away) sets <see cref="PipeClosed"/> and silences all further output; callers stop
/// producing when it is set and the exit code is unaffected.
/// </summary>
internal sealed class LineWriter(TextWriter inner) : IAsyncDisposable
{
    public bool PipeClosed { get; private set; }

    public void Write(ReadOnlySpan<char> text)
    {
        if (PipeClosed) return;
        try { inner.Write(text); }
        catch (IOException) { PipeClosed = true; }
    }

    public void WriteLine(ReadOnlySpan<char> text)
    {
        Write(text);
        Write("\n");
    }

    public async Task FlushAsync()
    {
        if (PipeClosed) return;
        try { await inner.FlushAsync().ConfigureAwait(false); }
        catch (IOException) { PipeClosed = true; }
    }

    public async ValueTask DisposeAsync() => await FlushAsync().ConfigureAwait(false);
}
