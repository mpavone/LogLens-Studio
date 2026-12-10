using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

/// <summary>The built `mlogpad` with standard output redirected to a file (shared with other writers
/// of the same shell redirection) or to a device that fails writes.</summary>
[Trait("Category", "Process")]
public class ProcessStdoutFileTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-stdout").FullName;

    public ProcessStdoutFileTests()
    {
        File.WriteAllText(Path.Combine(_dir, "a.log"), "a1\na2\n");
        File.WriteAllText(Path.Combine(_dir, "b.log"), "b1\nb2\n");
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<string> RunAsync(string script)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "bash redirections");
        var (exit, err) = await MlogpadProcess.RunShellAsync(script, _dir, Timeout);
        Assert.Equal("", err);
        Assert.Equal(0, exit);
        return File.ReadAllText(Path.Combine(_dir, "out"));
    }

    [Fact]
    public async Task TwoCommandsIntoOneRedirect_BothOutputsKept() =>
        Assert.Equal("a1\nb1\n",
            await RunAsync("{ \"$MLOGPAD\" head -n 1 a.log; \"$MLOGPAD\" head -n 1 b.log; } > out"));

    [Fact]
    public async Task LoopIntoOneRedirect_AllFilesKept() =>
        Assert.Equal("a1\na2\nb1\nb2\n",
            await RunAsync("for f in a.log b.log; do \"$MLOGPAD\" lines $f; done > out"));

    [Fact]
    public async Task BetweenShellWrites_OrderKept() =>
        Assert.Equal("hdr\na1\na2\ntail\n",
            await RunAsync("{ echo hdr; \"$MLOGPAD\" lines a.log; echo tail; } > out"));

    [Fact]
    public async Task DevFull_WriteError_Exit2()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists("/dev/full"), "/dev/full is Linux-only");
        var (exit, err) = await MlogpadProcess.RunShellAsync("\"$MLOGPAD\" lines a.log > /dev/full", _dir, Timeout);
        Assert.Equal(2, exit);
        Assert.StartsWith("mlogpad: write error: No space left on device", err);
    }
}
