namespace MLogPad.Cli;

/// <summary>Ctrl+C policy: the first press cancels the running command (which then ends with 130,
/// or 0 for `tail -f`); a second press lets the default handling terminate the process at once, in
/// case something does not observe cancellation.</summary>
internal sealed class InterruptHandler(CancellationTokenSource cts)
{
    private int _presses;

    /// <summary>Handles one press; returns true when the default termination must be suppressed.</summary>
    public bool OnInterrupt()
    {
        if (Interlocked.Increment(ref _presses) > 1) return false;
        cts.Cancel();
        return true;
    }
}
