using System.Text;
using LogLens.Cli.Tests.TestSupport;

namespace LogLens.Cli.Tests;

public class SearchCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-search").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string content)
    {
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }

    private string Sample() => Make("error a\nok\nx error error\nok2\nError\n");

    private string Ten() =>
        Make(string.Concat(Enumerable.Range(1, 10).Select(i => $"l{i}{(i is 3 or 8 ? " hit" : "")}\n")));

    [Fact]
    public void Plain_PrintsMatchingLinesOnce()
    {
        var r = CliRunner.Run("search", "error", Sample());
        Assert.Equal(0, r.Exit);
        Assert.Equal("error a\nx error error\n", r.Out);
    }

    [Fact]
    public void LineNumbers()
    {
        var r = CliRunner.Run("search", "error", Sample(), "-n");
        Assert.Equal(0, r.Exit);
        Assert.Equal("1:error a\n3:x error error\n", r.Out);
    }

    [Fact]
    public void IgnoreCase_Count_CountsLinesNotHits()
    {
        var r = CliRunner.Run("search", "error", Sample(), "-i", "-c");
        Assert.Equal(0, r.Exit);
        Assert.Equal("3\n", r.Out);
    }

    [Fact]
    public void WholeWord_NoMatch_Exit1()
    {
        var r = CliRunner.Run("search", "err", Sample(), "-w");
        Assert.Equal(1, r.Exit);
        Assert.Equal("", r.Out);
    }

    [Fact]
    public void Count_NoMatch_Prints0_Exit1()
    {
        var r = CliRunner.Run("search", "zzz", Sample(), "-c");
        Assert.Equal(1, r.Exit);
        Assert.Equal("0\n", r.Out);
    }

    [Fact]
    public void Regex()
    {
        var r = CliRunner.Run("search", "e.r+or", Sample(), "-E", "-n");
        Assert.Equal(0, r.Exit);
        Assert.Equal("1:error a\n3:x error error\n", r.Out);
    }

    [Fact]
    public void Max1_OnlyFirstMatchingLine()
    {
        var r = CliRunner.Run("search", "error", Sample(), "-m", "1");
        Assert.Equal(0, r.Exit);
        Assert.Equal("error a\n", r.Out);
    }

    [Fact]
    public void Context_GroupsSeparatedByDashes()
    {
        var r = CliRunner.Run("search", "hit", Ten(), "-C", "1", "-n");
        Assert.Equal(0, r.Exit);
        Assert.Equal("2-l2\n3:l3 hit\n4-l4\n--\n7-l7\n8:l8 hit\n9-l9\n", r.Out);
    }

    [Fact]
    public void Context_OverlappingWindowsMerge()
    {
        var f = Make("a\nb\nhit\nhit\ne\nf\ng\n");
        var r = CliRunner.Run("search", "hit", f, "-C", "1", "-n");
        Assert.Equal(0, r.Exit);
        Assert.Equal("2-b\n3:hit\n4:hit\n5-e\n", r.Out);
    }

    [Fact]
    public void Context_AdjacentWindowsMergeWithoutSeparator()
    {
        // hits on 3 and 6 with C=1: windows 2-4 and 5-7 touch.
        var f = Make("a\nb\nhit\nd\ne\nhit\ng\nh\n");
        var r = CliRunner.Run("search", "hit", f, "-C", "1");
        Assert.Equal("b\nhit\nd\ne\nhit\ng\n", r.Out);
    }

    [Fact]
    public void Context_WithoutLineNumbers_NoPrefix()
    {
        var r = CliRunner.Run("search", "hit", Ten(), "-C", "1");
        Assert.Equal("l2\nl3 hit\nl4\n--\nl7\nl8 hit\nl9\n", r.Out);
    }

    [Fact]
    public void Context_ClippedAtFileEnds()
    {
        var f = Make("hit\nb\nc\n");
        var r = CliRunner.Run("search", "hit", f, "-C", "5", "-n");
        Assert.Equal("1:hit\n2-b\n3-c\n", r.Out);
    }

    [Fact]
    public void Context_WithMax_PrintsTrailingContextOfLastMatch()
    {
        var r = CliRunner.Run("search", "hit", Ten(), "-C", "1", "-m", "1", "-n");
        Assert.Equal(0, r.Exit);
        Assert.Equal("2-l2\n3:l3 hit\n4-l4\n", r.Out);
    }

    [Fact]
    public void InvalidRegex_Exit2_WithMessage()
    {
        var r = CliRunner.Run("search", "(", Sample(), "-E");
        Assert.Equal(2, r.Exit);
        Assert.StartsWith("loglens: ", r.Err);
        Assert.Equal("", r.Out);
    }

    [Fact]
    public void Crlf_NoCarriageReturnInOutput()
    {
        var f = Make("error a\r\nok\r\nerror b\r\n");
        var r = CliRunner.Run("search", "error", f, "-C", "1", "-n");
        Assert.DoesNotContain('\r', r.Out);
        Assert.Equal("1:error a\n2-ok\n3:error b\n", r.Out);
    }

    [Fact]
    public void MissingFile_Exit2()
    {
        var r = CliRunner.Run("search", "x", Path.Combine(_dir, "nope.log"));
        Assert.Equal(2, r.Exit);
        Assert.Contains("No such file or directory", r.Err);
    }
}
