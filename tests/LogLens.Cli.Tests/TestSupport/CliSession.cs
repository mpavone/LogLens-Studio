using System.Diagnostics;
using LogLens.Cli;

namespace LogLens.Cli.Tests.TestSupport;

/// <summary>A long-running command (e.g. `tail -f`) started in the background; output can be
/// awaited while it runs and <see cref="StopAsync"/> cancels it like Ctrl+C.</summary>
internal sealed class CliSession : IAsyncDisposable
{
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    private readonly CapturingWriter _out = new();
    private readonly CapturingWriter _err = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task<int> _run;

    private CliSession(string[] args)
    {
        var console = new CliConsole(_out, _err, new StringReader(""), IsOutputRedirected: true, IsInputRedirected: false);
        _run = Task.Run(() => CliApp.RunAsync(args, console, _cts.Token));
    }

    public static CliSession Start(params string[] args) => new(args);

    public string Out => _out.ToString();
    public string Err => _err.ToString();

    /// <summary>Waits until stdout satisfies <paramref name="done"/>; fails with the output seen after <see cref="WaitTimeout"/>.</summary>
    public Task WaitForOutAsync(Func<string, bool> done, string what) => WaitAsync(_out, done, what);

    public Task WaitForOutAsync(string expected) => WaitForOutAsync(o => o == expected, $"stdout == {expected}");

    public Task WaitForErrAsync(string expected) => WaitAsync(_err, e => e.Contains(expected), $"stderr contains {expected}");

    private async Task WaitAsync(CapturingWriter writer, Func<string, bool> done, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!done(writer.ToString()))
        {
            if (_run.IsCompleted)
                Assert.Fail($"Command ended (exit {await _run}) before {what}. stdout: {Out} stderr: {Err}");
            if (clock.Elapsed > WaitTimeout)
                Assert.Fail($"Timed out waiting for {what}. stdout: {Out} stderr: {Err}");
            await Task.Delay(10);
        }
    }

    /// <summary>Cancels the command (as Ctrl+C does) and returns its exit code.</summary>
    public async Task<int> StopAsync()
    {
        _cts.Cancel();
        return await _run.WaitAsync(WaitTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _run.WaitAsync(WaitTimeout); } catch (Exception) { /* already reported by the test */ }
        _cts.Dispose();
    }
}
