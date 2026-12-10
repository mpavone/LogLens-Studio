using System.Text;
using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

/// <summary>The built `mlogpad` in a real pipe whose reader goes away (`mlogpad ... | head -1`):
/// the process must notice and exit instead of producing output nobody reads.</summary>
[Trait("Category", "Process")]
public class ProcessPipeTests : IDisposable
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(10);
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-proc").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Lines_BigFile_ReaderClosed_Exits0()
    {
        var path = Path.Combine(_dir, "big.log");
        await using (var w = new StreamWriter(path))
            for (int i = 0; i < 400_000; i++) await w.WriteLineAsync($"line {i} lorem ipsum dolor sit amet consectetur".AsMemory(), Ct);

        using var p = MlogpadProcess.Start(["lines", path]);
        Assert.Equal("line 0 lorem ipsum dolor sit amet consectetur", await p.StandardOutput.ReadLineAsync(Ct));
        p.StandardOutput.Close();

        Assert.Equal(0, await MlogpadProcess.WaitForExitAsync(p, ExitTimeout, "lines after the reader closed"));
        Assert.Equal("", await p.StandardError.ReadToEndAsync(Ct));
    }

    [Fact]
    [Trait("Category", "Timing")]
    public async Task TailFollow_ReaderClosed_ExitsOnNextAppend_Exit0()
    {
        var path = Path.Combine(_dir, "f.log");
        File.WriteAllText(path, "first\n");

        using var p = MlogpadProcess.Start(["tail", "-f", "--poll-interval", "50", path]);
        Assert.Equal("first", await p.StandardOutput.ReadLineAsync(Ct));
        p.StandardOutput.Close();

        // The closed pipe is discovered by the next write: keep appending until the process ends.
        var deadline = DateTime.UtcNow + ExitTimeout;
        while (!p.HasExited && DateTime.UtcNow < deadline)
        {
            File.AppendAllText(path, "more\n");
            await Task.Delay(100, Ct);
        }
        Assert.Equal(0, await MlogpadProcess.WaitForExitAsync(p, TimeSpan.FromSeconds(1), "tail -f after the reader closed"));
    }

    [Fact]
    public async Task SearchStdin_ReaderClosed_StopsReadingInput()
    {
        using var p = MlogpadProcess.Start(["search", "x", "-"]);
        var feed = Task.Run(async () =>
        {
            var line = new string('x', 100) + "\n";
            try
            {
                while (!p.HasExited) await p.StandardInput.WriteAsync(line.AsMemory(), Ct);
            }
            catch (IOException) { /* the process ended */ }
        }, Ct);

        Assert.StartsWith("xxx", await p.StandardOutput.ReadLineAsync(Ct));
        p.StandardOutput.Close();

        Assert.Equal(0, await MlogpadProcess.WaitForExitAsync(p, ExitTimeout, "search on endless stdin after the reader closed"));
        await feed;
    }

    [Fact]
    public async Task Stdin_IsDecodedAsUtf8_RegardlessOfLocale()
    {
        using var p = MlogpadProcess.Start(["search", "caffè", "-"],
            new Dictionary<string, string> { ["LANG"] = "en_US.ISO-8859-1", ["LC_ALL"] = "en_US.ISO-8859-1" });
        var stdin = p.StandardInput.BaseStream;
        await stdin.WriteAsync(new UTF8Encoding(false).GetBytes("un caffè\naltro\n"), Ct);
        stdin.Close();

        var output = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(output, Ct);
        Assert.Equal(0, await MlogpadProcess.WaitForExitAsync(p, ExitTimeout, "search on stdin"));
        Assert.Equal("un caffè\n", new UTF8Encoding(false).GetString(output.ToArray()));
    }
}
