using System.Text;
using LogLens.Cli.Tests.TestSupport;

namespace LogLens.Cli.Tests;

public class SearchMultiTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-multi").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }

    [Fact]
    public void TwoFiles_PrefixedInOrder()
    {
        var a = Make("a.log", "error 1\nok\n");
        var b = Make("b.log", "ok\nerror 2\n");
        var r = CliRunner.Run("search", "error", a, b, "-n");
        Assert.Equal(0, r.Exit);
        Assert.Equal($"{a}:1:error 1\n{b}:2:error 2\n", r.Out);
    }

    [Fact]
    public void TwoFiles_Count_PerFile()
    {
        var a = Make("a.log", "error 1\nerror\n");
        var b = Make("b.log", "ok\n");
        var r = CliRunner.Run("search", "error", a, b, "-c");
        Assert.Equal(0, r.Exit);
        Assert.Equal($"{a}:2\n{b}:0\n", r.Out);
    }

    [Fact]
    public void TwoFiles_ContextUsesDash()
    {
        var a = Make("a.log", "x\nerror\ny\n");
        var b = Make("b.log", "error\n");
        var r = CliRunner.Run("search", "error", a, b, "-C", "1", "-n");
        Assert.Equal($"{a}-1-x\n{a}:2:error\n{a}-3-y\n{b}:1:error\n", r.Out);
    }

    [Fact]
    public void Glob_ThreeFiles_Sorted()
    {
        Make("c.log", "error c\n");
        Make("a.log", "error a\n");
        Make("b.log", "error b\n");
        Make("skip.txt", "error z\n");
        var r = CliRunner.Run("search", "error", Path.Combine(_dir, "*.log"));
        Assert.Equal(0, r.Exit);
        Assert.Equal($"{Path.Combine(_dir, "a.log")}:error a\n{Path.Combine(_dir, "b.log")}:error b\n{Path.Combine(_dir, "c.log")}:error c\n", r.Out);
    }

    [Fact]
    public void SingleGlobMatch_NoPrefix()
    {
        Make("only.log", "error\n");
        var r = CliRunner.Run("search", "error", Path.Combine(_dir, "*.log"));
        Assert.Equal("error\n", r.Out);
    }

    [Fact]
    public void MissingFile_ReportedOthersPrinted_Exit2()
    {
        var a = Make("a.log", "error a\n");
        var missing = Path.Combine(_dir, "nope.log");
        var r = CliRunner.Run("search", "error", missing, a);
        Assert.Equal(2, r.Exit);
        Assert.Equal($"{a}:error a\n", r.Out);
        Assert.Equal($"loglens: {missing}: No such file or directory{Environment.NewLine}", r.Err);   // stderr: console newline
    }

    [Fact]
    public void GlobWithoutMatch_Exit2()
    {
        var r = CliRunner.Run("search", "error", Path.Combine(_dir, "*.nothing"));
        Assert.Equal(2, r.Exit);
        Assert.Contains("No such file or directory", r.Err);
    }

    [Fact]
    public void Stdin_NoFile()
    {
        var r = CliRunner.RunWithStdin("x\nerror\n", "search", "error");
        Assert.Equal(0, r.Exit);
        Assert.Equal("error\n", r.Out);
    }

    [Fact]
    public void Stdin_Dash_NoMatch_Exit1()
    {
        var r = CliRunner.RunWithStdin("x\n", "search", "error", "-");
        Assert.Equal(1, r.Exit);
        Assert.Equal("", r.Out);
    }

    [Fact]
    public void Stdin_LineNumbers_IgnoreCase_CrLf()
    {
        var r = CliRunner.RunWithStdin("x\r\nERROR a\r\nok\r\nError\r\n", "search", "error", "-n", "-i");
        Assert.Equal("2:ERROR a\n4:Error\n", r.Out);
    }

    [Fact]
    public void Stdin_Context_AndMax()
    {
        var text = string.Concat(Enumerable.Range(1, 10).Select(i => $"l{i}{(i is 3 or 8 ? " hit" : "")}\n"));
        var r = CliRunner.RunWithStdin(text, "search", "hit", "-C", "1", "-n");
        Assert.Equal("2-l2\n3:l3 hit\n4-l4\n--\n7-l7\n8:l8 hit\n9-l9\n", r.Out);
        r = CliRunner.RunWithStdin(text, "search", "hit", "-C", "1", "-n", "-m", "1");
        Assert.Equal("2-l2\n3:l3 hit\n4-l4\n", r.Out);
    }

    [Fact]
    public void Stdin_Count_AmongFiles_UsesStandardInputName()
    {
        var a = Make("a.log", "error\n");
        var r = CliRunner.RunWithStdin("error\nerror\n", "search", "error", a, "-", "-c");
        Assert.Equal($"{a}:1\n(standard input):2\n", r.Out);
    }

    [Fact]
    public void NoFile_StdinNotRedirected_Exit2()
    {
        var r = CliRunner.Run("search", "error");
        Assert.Equal(2, r.Exit);
        Assert.NotEqual("", r.Err);
    }

    [Fact]
    public void MaxZero_InvalidPattern_Exit2()
    {
        var a = Make("a.log", "x\n");
        var r = CliRunner.Run("search", "(", a, "-E", "-m", "0");
        Assert.Equal(2, r.Exit);
    }

    [Fact]
    public void MaxZero_Count_PrintsZeroPerFile()
    {
        var a = Make("a.log", "error\n");
        var b = Make("b.log", "error\n");
        Assert.Equal("0\n", CliRunner.Run("search", "error", a, "-c", "-m", "0").Out);
        Assert.Equal($"{a}:0\n{b}:0\n", CliRunner.Run("search", "error", a, b, "-c", "-m", "0").Out);
    }

    [Fact]
    public void GlobInUnlistableDirectory_OtherFilesStillSearched_Exit2()
    {
        var noperm = FileArgumentsTests.MakeUnlistableDir(_dir);
        Assert.SkipWhen(noperm is null, "needs a Unix directory the test user cannot list");
        try
        {
            var glob = Path.Combine(noperm!, "*.log");
            var a = Make("a.log", "error 1\nok\n");
            var r = CliRunner.Run("search", "error", glob, a);
            Assert.Equal(2, r.Exit);
            Assert.Equal($"{a}:error 1\n", r.Out);
            Assert.Equal($"loglens: {glob}: Permission denied" + Environment.NewLine, r.Err);
        }
        finally { FileArgumentsTests.RestoreDir(noperm); }
    }

    [Fact]
    public void Stdin_MaxContext_PrintsAllLines()
    {
        var r = CliRunner.RunWithStdin("a\nhit\nb\n", "search", "hit", "-C", "2147483647", "-n");
        Assert.Equal("", r.Err);
        Assert.Equal(0, r.Exit);
        Assert.Equal("1-a\n2:hit\n3-b\n", r.Out);
    }

    [Fact]
    public void Stdin_HugeContext_BufferSizedByLinesRead()
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var r = CliRunner.RunWithStdin("a\nhit\n", "search", "hit", "-C", "100000000");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.Equal(0, r.Exit);
        Assert.Equal("a\nhit\n", r.Out);
        Assert.True(allocated < 200_000_000, $"allocated {allocated:N0} bytes for 2 lines of input"); // was 800 MB up front
    }
}
