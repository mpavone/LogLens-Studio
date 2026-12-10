using System.Diagnostics;
using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

/// <summary>Ctrl+C: cancels even a read blocked on standard input; a second press terminates.</summary>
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

    [Fact]
    [Trait("Category", "Process")]
    [Trait("Category", "Timing")]
    public async Task Process_SigInt_DuringBlockedStdinRead_Exit130()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGINT delivery via kill(1) is Unix-only");
        using var p = MlogpadProcess.Start(["search", "x"]); // stdin is a pipe nobody writes to
        await Task.Delay(500, Ct); // let it start and block in the read
        using (var kill = Process.Start("kill", ["-INT", p.Id.ToString()])) await kill.WaitForExitAsync(Ct);
        Assert.Equal(130, await MlogpadProcess.WaitForExitAsync(p, TimeSpan.FromSeconds(5), "SIGINT during a stdin read"));
    }
}
