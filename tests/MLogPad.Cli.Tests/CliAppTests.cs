using MLogPad.Cli.Tests.TestSupport;

namespace MLogPad.Cli.Tests;

public class CliAppTests
{
    [Fact]
    public void NoArgs_PrintsUsage_Exit2()
    {
        var r = CliRunner.Run();
        Assert.Equal(2, r.Exit);
        Assert.Contains("Usage", r.Err + r.Out);
    }

    [Fact]
    public void UnknownCommand_Exit2()
    {
        var r = CliRunner.Run("frobnicate", "x");
        Assert.Equal(2, r.Exit);
        Assert.NotEqual("", r.Err);
    }

    [Fact]
    public void Help_Exit0_ListsCommands()
    {
        var r = CliRunner.Run("--help");
        Assert.Equal(0, r.Exit);
        foreach (var c in new[] { "lines", "head", "tail", "search", "stats" })
            Assert.Contains(c, r.Out);
    }

    [Fact]
    public void Lock_InvalidValue_Exit2()
    {
        var r = CliRunner.Run("lines", "--lock", "bogus", "x.log", "1");
        Assert.Equal(2, r.Exit);
        Assert.NotEqual("", r.Err);
    }

    [Fact]
    public void Encoding_Utf32_Exit2_WithMessage()
    {
        var path = Path.GetTempFileName();
        try
        {
            var r = CliRunner.Run("lines", "--encoding", "utf-32", path, "1");
            Assert.Equal(2, r.Exit);
            Assert.Contains("mlogpad: Unsupported encoding 'utf-32'", r.Err);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MissingFile_Exit2_StderrMessage()
    {
        var r = CliRunner.Run("lines", "missing.log", "1");
        Assert.Equal(2, r.Exit);
        Assert.Equal("mlogpad: missing.log: No such file or directory" + Environment.NewLine, r.Err);
    }
}
