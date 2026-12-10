using System.Diagnostics;
using System.Text;
using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

public class LinesCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-lines").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string content, Encoding? enc = null)
    {
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(p, content, enc ?? new UTF8Encoding(false));
        return p;
    }

    [Theory]
    [InlineData("2-3", "b\nc\n")]
    [InlineData("2", "b\n")]
    [InlineData("2-", "b\nc\n")]
    [InlineData("2-99", "b\nc\n")]
    public void Range_PrintsSelectedLines(string range, string expected)
    {
        var f = Make("a\r\nb\nc");
        var r = CliRunner.Run("lines", f, range);
        Assert.Equal(0, r.Exit);
        Assert.Equal(expected, r.Out);
    }

    [Fact]
    public void StartBeyondEnd_NoOutput_Exit0()
    {
        var r = CliRunner.Run("lines", Make("a\nb\n"), "9");
        Assert.Equal(0, r.Exit);
        Assert.Equal("", r.Out);
    }

    [Theory]
    [InlineData("3-2")]
    [InlineData("0")]
    [InlineData("x")]
    [InlineData("-3")]
    [InlineData("1-2-3")]
    public void InvalidRange_Exit2(string range)
    {
        var r = CliRunner.Run("lines", Make("a\nb\nc"), range);
        Assert.Equal(2, r.Exit);
        Assert.Contains("invalid line range", r.Err);
    }

    [Fact]
    public void Utf16File_OutputsUtf8()
    {
        var f = Make("héllo\r\nwörld", Encoding.Unicode);
        var r = CliRunner.Run("lines", f, "1-2");
        Assert.Equal(0, r.Exit);
        Assert.Equal("héllo\nwörld\n", r.Out);
    }

    [Fact]
    public void BareFile_PrintsWholeFile()
    {
        var r = CliRunner.Run(Make("a\r\nb\nc"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("a\nb\nc\n", r.Out);
    }

    [Fact]
    public void View_PrintsWholeFile()
    {
        var r = CliRunner.Run("view", Make("a\r\nb\nc"));
        Assert.Equal(0, r.Exit);
        Assert.Equal("a\nb\nc\n", r.Out);
    }

    [Fact]
    public void BareFile_MissingFile_Exit2()
    {
        var r = CliRunner.Run("nope.log");
        Assert.Equal(2, r.Exit);
        Assert.Equal("mlogpad: nope.log: No such file or directory" + Environment.NewLine, r.Err);
    }

    [Fact]
    public void LockExclusive_WorksOnNormalFile()
    {
        var r = CliRunner.Run("lines", "--lock", "exclusive", Make("a\nb"), "2");
        Assert.Equal(0, r.Exit);
        Assert.Equal("b\n", r.Out);
    }

    [Fact]
    public void TwentyMegabyteLine_PrintedWhole_Fast()
    {
        const int size = 20 * 1024 * 1024;
        var p = Path.Combine(_dir, "big.log");
        using (var fs = File.Create(p))
        {
            var chunk = new byte[1 << 20];
            Array.Fill(chunk, (byte)'x');
            for (int i = 0; i < size / chunk.Length; i++) fs.Write(chunk);
            fs.WriteByte((byte)'\n');
            fs.Write("tail"u8);
        }

        var sw = Stopwatch.StartNew();
        var r = CliRunner.Run("lines", p, "1");
        sw.Stop();
        Assert.Equal(0, r.Exit);
        Assert.Equal(size + 1, r.Out.Length);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }
}
