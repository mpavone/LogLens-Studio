using System.Text;
using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

/// <summary>Once standard output is gone, no further input is processed (in-process).</summary>
public class PipeClosedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-pipe").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }

    [Fact]
    public void Search_PipeClosed_RemainingFilesNotProcessed()
    {
        var a = Make("a.log", "error 1\n");
        var missing = Path.Combine(_dir, "missing.log");
        var r = CliRunner.RunWithOut(new ClosedPipeWriter(), null, "search", "error", a, missing);
        Assert.Equal("", r.Err);
        Assert.Equal(0, r.Exit);
    }

    [Fact]
    public void Stats_PipeClosed_RemainingFilesNotProcessed()
    {
        var a = Make("a.log", "x\n");
        var missing = Path.Combine(_dir, "missing.log");
        var r = CliRunner.RunWithOut(new ClosedPipeWriter(), null, "stats", a, missing);
        Assert.Equal("", r.Err);
        Assert.Equal(0, r.Exit);
    }
}
