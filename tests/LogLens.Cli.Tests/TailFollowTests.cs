using System.Text;
using LogLens.Cli.Tests.TestSupport;

namespace LogLens.Cli.Tests;

/// <summary>`tail -f` against a file changed while it runs: waits on wall-clock polling, so timing-sensitive.</summary>
[Trait("Category", "Timing")]
public class TailFollowTests : IDisposable
{
    private const int PollMs = 50;
    private static readonly UTF8Encoding Utf8 = new(false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-follow").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string content)
    {
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(p, content, Utf8);
        return p;
    }

    private static CliSession Follow(string path, params string[] extra) =>
        CliSession.Start(["tail", "-f", "--poll-interval", PollMs.ToString(), path, .. extra]);

    /// <summary>One write by another process-like writer (separate handle, shared with the reader).</summary>
    private static void Append(string path, string text)
    {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Write(Utf8.GetBytes(text));
    }

    /// <summary>Lets several poll intervals pass, so output that should not appear would have.</summary>
    private static Task Settle() => Task.Delay(PollMs * 6, Ct);

    [Fact]
    public async Task Appends_EachLinePrintedOnce_InOrder()
    {
        var path = Make("a\nb\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("a\nb\n");

        Append(path, "one\n");
        await Task.Delay(PollMs, Ct);
        Append(path, "two\n");
        await Task.Delay(PollMs, Ct);
        Append(path, "three\n");

        await s.WaitForOutAsync("a\nb\none\ntwo\nthree\n");
        await Settle();
        Assert.Equal("a\nb\none\ntwo\nthree\n", s.Out);
        Assert.Equal(0, await s.StopAsync());
        Assert.Equal("", s.Err);
    }

    [Fact]
    public async Task InitialLines_HonourN()
    {
        var path = Make("1\n2\n3\n4\n");
        await using var s = Follow(path, "-n", "2");
        await s.WaitForOutAsync("3\n4\n");
        Append(path, "5\n");
        await s.WaitForOutAsync("3\n4\n5\n");
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task LineWrittenInTwoChunks_PrintedWholeOnce()
    {
        var path = Make("a\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("a\n");

        Append(path, "par");
        Append(path, "tial\n");

        await s.WaitForOutAsync("a\npartial\n");
        await Settle();
        Assert.Equal("a\npartial\n", s.Out);
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task StalePartialLine_PrintedOnce_ContinuationNotReprinted()
    {
        var path = Make("a\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("a\n");

        Append(path, "stale");
        await s.WaitForOutAsync("a\nstale\n");
        Append(path, " more\nnext\n");

        await s.WaitForOutAsync("a\nstale\nnext\n");
        await Settle();
        Assert.Equal("a\nstale\nnext\n", s.Out);
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task Rotation_NoticeOnStderr_NewFilePrintedFromFirstLine()
    {
        var path = Make("old1\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("old1\n");

        File.Move(path, path + ".1");
        File.WriteAllText(path, "new1\nnew2\n", Utf8);

        await s.WaitForOutAsync("old1\nnew1\nnew2\n");
        Assert.Equal($"loglens: {path}: file rotated; following new file" + Environment.NewLine, s.Err);

        Append(path, "new3\n");
        await s.WaitForOutAsync("old1\nnew1\nnew2\nnew3\n");
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task AppendThenRotate_InOneInterval_OldLinesPrintedOnceInOrder()
    {
        var path = Make("start\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("start\n");

        var expected = new StringBuilder("start\n");
        for (int gen = 1; gen <= 3; gen++)
        {
            // Back to back: the last lines of the old file and the rotation land in one poll.
            Append(path, $"last-of-gen{gen}a\nlast-of-gen{gen}b\n");
            File.Move(path, $"{path}.{gen}");
            File.WriteAllText(path, $"first-of-gen{gen + 1}\n", Utf8);
            expected.Append($"last-of-gen{gen}a\nlast-of-gen{gen}b\nfirst-of-gen{gen + 1}\n");
            await s.WaitForOutAsync(o => o.Contains($"first-of-gen{gen + 1}\n"), $"first-of-gen{gen + 1}");
        }

        await Settle();
        Assert.Equal(expected.ToString(), s.Out);
        var notice = $"loglens: {path}: file rotated; following new file" + Environment.NewLine;
        Assert.Equal(notice + notice + notice, s.Err);
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task DeletedThenRecreated_FollowsNewFile()
    {
        var path = Make("old\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("old\n");

        File.Delete(path);
        await Settle(); // the deletion is noticed first
        File.WriteAllText(path, "new\n", Utf8);

        await s.WaitForOutAsync("old\nnew\n");
        Assert.Equal($"loglens: {path}: file rotated; following new file" + Environment.NewLine, s.Err);
        Append(path, "more\n");
        await s.WaitForOutAsync("old\nnew\nmore\n");
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task N0_PreexistingPartialLine_IsNotSkipped()
    {
        var path = Make("a\npar");
        await using var s = Follow(path, "-n", "0");

        // The partial line is part of what follows: printed once stale, its continuation is not.
        await s.WaitForOutAsync("par\n");
        Append(path, "tial\nnext\n");
        await s.WaitForOutAsync("par\nnext\n");
        await Settle();
        Assert.Equal("par\nnext\n", s.Out);
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task Truncation_NoticeOnStderr_ThenFollowsFromFirstLine()
    {
        var path = Make("a\nb\n");
        await using var s = Follow(path);
        await s.WaitForOutAsync("a\nb\n");

        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            fs.SetLength(0);
        Append(path, "x\n");

        await s.WaitForOutAsync("a\nb\nx\n");
        Assert.Equal($"loglens: {path}: file truncated" + Environment.NewLine, s.Err);
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task ConcurrentWriter_10000Lines_PrintedExactlyInSequence()
    {
        const int count = 10_000;
        var path = Make("");
        await using var s = Follow(path);
        await Settle(); // the follower has opened the (empty) file

        var expected = new StringBuilder();
        for (int i = 1; i <= count; i++) expected.Append("line ").Append(i).Append('\n');

        var writer = Task.Run(async () =>
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var random = new Random(42);
            int i = 1;
            while (i <= count)
            {
                // Batches of whole lines of varying size, flushed as one write each.
                var batch = new StringBuilder();
                for (int n = random.Next(1, 200); n > 0 && i <= count; n--, i++)
                    batch.Append("line ").Append(i).Append('\n');
                fs.Write(Utf8.GetBytes(batch.ToString()));
                fs.Flush();
                if (random.Next(4) == 0) await Task.Delay(random.Next(1, 20), Ct);
            }
        }, Ct);

        await writer;
        await s.WaitForOutAsync(o => o.Length >= expected.Length, $"{count} lines");
        await Settle();
        Assert.Equal(expected.ToString(), s.Out);
        Assert.Equal(0, await s.StopAsync());
    }

    [Fact]
    public async Task Follow_PreCancelled_Exit0()
    {
        var path = Make("a\n");
        var o = new StringWriter();
        var e = new StringWriter();
        var console = new CliConsole(o, e, new StringReader(""), IsOutputRedirected: true, IsInputRedirected: false);
        int exit = await CliApp.RunAsync(["tail", "-f", path], console, new CancellationToken(canceled: true));
        Assert.Equal(0, exit);
        Assert.Equal("", e.ToString());
    }

    [Fact]
    public async Task LongCommand_PreCancelled_Exit130()
    {
        var path = Make(string.Concat(Enumerable.Range(1, 200_000).Select(i => $"line {i}\n")));
        var o = new StringWriter();
        var e = new StringWriter();
        var console = new CliConsole(o, e, new StringReader(""), IsOutputRedirected: true, IsInputRedirected: false);
        int exit = await CliApp.RunAsync(["lines", path], console, new CancellationToken(canceled: true));
        Assert.Equal(130, exit);
        Assert.Equal("", e.ToString());
    }

    [Fact]
    public void PollInterval_Invalid_Exit2()
    {
        var r = CliRunner.Run("tail", "-f", "--poll-interval", "0", Make("a\n"));
        Assert.Equal(2, r.Exit);
        Assert.Contains("--poll-interval", r.Err);
    }
}
