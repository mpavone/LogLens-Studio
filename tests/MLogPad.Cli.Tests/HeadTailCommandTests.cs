using System.Diagnostics;
using System.Text;
using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

public class HeadTailCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-headtail").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string content)
    {
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }

    private string Numbered(int count, bool trailingNewline = true)
    {
        var s = string.Join("\n", Enumerable.Range(1, count).Select(i => "line " + i));
        return trailingNewline ? s + "\n" : s;
    }

    private static string Lines(int from, int to) =>
        string.Concat(Enumerable.Range(from, to - from + 1).Select(i => $"line {i}\n"));

    [Fact]
    public void Head_Default_First10()
    {
        var r = CliRunner.Run("head", Make(Numbered(25)));
        Assert.Equal(0, r.Exit);
        Assert.Equal(Lines(1, 10), r.Out);
    }

    [Fact]
    public void Head_N3()
    {
        var r = CliRunner.Run("head", Make(Numbered(25)), "-n", "3");
        Assert.Equal(0, r.Exit);
        Assert.Equal(Lines(1, 3), r.Out);
    }

    [Fact]
    public void Head_FewerLinesThanN_PrintsAll_IncludingPartialLast()
    {
        var r = CliRunner.Run("head", Make(Numbered(3, trailingNewline: false)));
        Assert.Equal(0, r.Exit);
        Assert.Equal(Lines(1, 3), r.Out);
    }

    [Fact]
    public void Tail_Default_Last10()
    {
        var r = CliRunner.Run("tail", Make(Numbered(25)));
        Assert.Equal(0, r.Exit);
        Assert.Equal(Lines(16, 25), r.Out);
    }

    [Fact]
    public void Tail_N3()
    {
        var r = CliRunner.Run("tail", Make(Numbered(25)), "-n", "3");
        Assert.Equal(0, r.Exit);
        Assert.Equal(Lines(23, 25), r.Out);
    }

    [Fact]
    public void Tail_WithoutTrailingNewline_IncludesPartialLastLine()
    {
        var r = CliRunner.Run("tail", Make(Numbered(25, trailingNewline: false)), "-n", "2");
        Assert.Equal(0, r.Exit);
        Assert.Equal(Lines(24, 25), r.Out);
    }

    [Fact]
    public void Tail_FewerLinesThanN_PrintsAll()
    {
        var r = CliRunner.Run("tail", Make(Numbered(3)), "-n", "50");
        Assert.Equal(Lines(1, 3), r.Out);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void NegativeN_Exit2(string cmd)
    {
        var r = CliRunner.Run(cmd, Make(Numbered(5)), "-n", "-1");
        Assert.Equal(2, r.Exit);
        Assert.Contains("mlogpad:", r.Err);
        Assert.Equal("", r.Out);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void NonNumericN_Exit2(string cmd)
    {
        var r = CliRunner.Run(cmd, Make(Numbered(5)), "-n", "abc");
        Assert.Equal(2, r.Exit);
        Assert.Contains("mlogpad:", r.Err);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void NZero_PrintsNothing(string cmd)
    {
        var r = CliRunner.Run(cmd, Make(Numbered(5)), "-n", "0");
        Assert.Equal(0, r.Exit);
        Assert.Equal("", r.Out);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void EmptyFile_NoOutput_Exit0(string cmd)
    {
        var r = CliRunner.Run(cmd, Make(""));
        Assert.Equal(0, r.Exit);
        Assert.Equal("", r.Out);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void MissingFile_Exit2(string cmd)
    {
        var r = CliRunner.Run(cmd, Path.Combine(_dir, "nope.log"));
        Assert.Equal(2, r.Exit);
        Assert.Contains("No such file", r.Err);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void Utf8Bom_NotInOutput(string cmd)
    {
        var p = Path.Combine(_dir, "bom.log");
        File.WriteAllText(p, "first\nsecond\n", new UTF8Encoding(true));
        var r = CliRunner.Run(cmd, p, "-n", "2");
        Assert.Equal("first\nsecond\n", r.Out);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public void Crlf_OutputsLf(string cmd)
    {
        var r = CliRunner.Run(cmd, Make("a\r\nb\r\nc\r\n"), "-n", "2");
        Assert.Equal(cmd == "head" ? "a\nb\n" : "b\nc\n", r.Out);
    }

    [Fact]
    public void Head_EmptyLines_ArePrinted()
    {
        var r = CliRunner.Run("head", Make("a\n\n\nb\n"), "-n", "3");
        Assert.Equal("a\n\n\n", r.Out);
    }

    private sealed class FirstWriteWriter(Stopwatch sw) : StringWriter
    {
        public TimeSpan? First;
        public override void Write(char value) { First ??= sw.Elapsed; base.Write(value); }
        public override void Write(string? value) { First ??= sw.Elapsed; base.Write(value); }
        public override void Write(char[] buffer, int index, int count) { First ??= sw.Elapsed; base.Write(buffer, index, count); }
        public override void Write(ReadOnlySpan<char> buffer) { First ??= sw.Elapsed; base.Write(buffer); }
    }

    [Fact]
    [Trait("Category", "Timing")]
    public async Task Head_OnLargeFile_PrintsFirstLineWithoutWaitingForIndex()
    {
        var path = Path.Combine(_dir, "big.log");
        var block = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 2000)
            .Select(i => $"2026-01-01 12:00:00 INFO line {i} some typical log message payload\n")));
        await using (var fs = File.Create(path))
            for (int i = 0; i < 200_000_000 / block.Length + 1; i++) fs.Write(block);

        async Task<(int Exit, TimeSpan? First)> RunOnce()
        {
            var sw = Stopwatch.StartNew();
            var o = new FirstWriteWriter(sw);
            var console = new CliConsole(o, new StringWriter(), new StringReader(""), true, false);
            int exit = await CliApp.RunAsync(["head", path, "-n", "3"], console, CancellationToken.None);
            return (exit, o.First);
        }

        await RunOnce(); // warm up JIT
        var (exit, first) = await RunOnce();
        Assert.Equal(0, exit);
        Assert.NotNull(first);
        Assert.True(first < TimeSpan.FromMilliseconds(300), $"first output after {first!.Value.TotalMilliseconds:F0} ms");
    }
}
