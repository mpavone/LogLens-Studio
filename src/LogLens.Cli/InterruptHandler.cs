namespace LogLens.Cli;

/// <summary>Ctrl+C policy: the first press cancels the running command (which then ends with 130,
/// or 0 for `tail -f`); a second press lets the default handling terminate the process at once, in
/// case something does not observe cancellation. While <see cref="Suspended"/> (the terminal viewer runs), Ctrl+C is
/// a key of the viewer: nothing is cancelled and the process is not terminated.</summary>
internal sealed class InterruptHandler(CancellationTokenSource cts)
{
    private static volatile bool s_suspended;
    private int _presses;

    /// <summary>True while the terminal viewer runs (process-wide: there is one console). Set by
    /// <see cref="Tui.TuiViewer"/>, which resets it when the viewer ends, also on exceptions.</summary>
    public static bool Suspended
    {
        get => s_suspended;
        set => s_suspended = value;
    }

    /// <summary>Handles one press; returns true when the default termination must be suppressed.</summary>
    public bool OnInterrupt()
    {
        if (Suspended) return true;   // a key for the viewer (Terminal.Gui reads it in raw mode anyway)
        if (Interlocked.Increment(ref _presses) > 1) return false;
        cts.Cancel();
        return true;
    }
}
