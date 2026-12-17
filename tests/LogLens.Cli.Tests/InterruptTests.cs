using System.Diagnostics;
using LogLens.Cli.Tests.TestSupport;

namespace LogLens.Cli.Tests;

/// <summary>Ctrl+C: cancels even a read blocked on standard input; a second press terminates.</summary>
[Collection(nameof(InterruptHandler))]   // InterruptHandler.Suspended is process-wide
public class InterruptTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Standard input whose reads never complete and ignore cancellation (a FIFO or terminal
    /// nobody writes to: the console stream's read is not cancellable).</summary>
    private sealed class BlockedReader : TextReader
    {
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(new TaskCompletionSource<string?>().Task);
    }

    /// <summary>Standard input whose writer dies on the same Ctrl+C: the read sees the cancellation
    /// requested, then end of input.</summary>
    private sealed class EndsOnInterruptReader(CancellationTokenSource interrupt) : TextReader
    {
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            interrupt.Cancel();
            return new((string?)null);
        }
    }

    private static Task<int> RunSearchStdin(TextReader stdin, CancellationToken ct)
    {
        var console = new CliConsole(new StringWriter(), new StringWriter(), stdin,
            IsOutputRedirected: true, IsInputRedirected: true);
        return CliApp.RunAsync(["search", "x"], console, ct);
    }

    [Fact]
    public async Task SearchStdin_BlockedRead_CtrlC_Exit130()
    {
        using var cts = new CancellationTokenSource();
        var run = RunSearchStdin(new BlockedReader(), cts.Token);
        await Task.Delay(100, Ct);
        cts.Cancel();
        Assert.Equal(130, await run.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task SearchStdin_InputEndsOnCtrlC_Exit130()
    {
        using var cts = new CancellationTokenSource();
        Assert.Equal(130, await RunSearchStdin(new EndsOnInterruptReader(cts), cts.Token).WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public void FirstPress_Cancels_SecondPress_Terminates()
    {
        using var cts = new CancellationTokenSource();
        var handler = new InterruptHandler(cts);
        Assert.True(handler.OnInterrupt());   // suppress termination: the command ends itself
        Assert.True(cts.IsCancellationRequested);
        Assert.False(handler.OnInterrupt());  // default handling: terminate now
    }

    /// <summary>RF 4: while the terminal viewer runs, Ctrl+C is a key for Terminal.Gui, never a cancel or exit 130.</summary>
    [Fact]
    public void CtrlC_WhileSuspended_DoesNotCancel()
    {
        using var cts = new CancellationTokenSource();
        var handler = new InterruptHandler(cts);
        InterruptHandler.Suspended = true;
        try
        {
            Assert.True(handler.OnInterrupt());   // suppress termination
            Assert.True(handler.OnInterrupt());   // also on further presses
            Assert.False(cts.IsCancellationRequested);
        }
        finally
        {
            InterruptHandler.Suspended = false;
        }
        Assert.True(handler.OnInterrupt());       // normal again: the first press after the viewer cancels
        Assert.True(cts.IsCancellationRequested);
        Assert.False(handler.OnInterrupt());
    }

    [Fact]
    [Trait("Category", "Process")]
    [Trait("Category", "Timing")]
    public async Task Process_SigInt_DuringBlockedStdinRead_Exit130()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGINT delivery via kill(1) is Unix-only");
        using var p = LoglensProcess.Start(["search", "x"]); // stdin is a pipe nobody writes to
        await Task.Delay(500, Ct); // let it start and block in the read
        using (var kill = Process.Start("kill", ["-INT", p.Id.ToString()])) await kill.WaitForExitAsync(Ct);
        Assert.Equal(130, await LoglensProcess.WaitForExitAsync(p, TimeSpan.FromSeconds(5), "SIGINT during a stdin read"));
    }
}
