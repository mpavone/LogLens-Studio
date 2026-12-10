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

    [Theory]
    [InlineData("tail")]
    [InlineData("head")]
    [InlineData("lines")]
    [InlineData("stats")]
    public void SubcommandHelp_ShowsOnlyItsOwnFileArgument(string cmd)
    {
        var r = CliRunner.Run(cmd, "--help");
        Assert.Equal(0, r.Exit);
        Assert.Contains($" {cmd} <file>", r.Out); // root name is the test host here
        Assert.DoesNotContain("[<file>]", r.Out);
        Assert.Single(r.Out.Split('\n'), l => l.TrimStart().StartsWith("<file>", StringComparison.Ordinal));
    }

    [Fact]
    public void RootHelp_HasNoFileArgument_MentionsBareFile()
    {
        var r = CliRunner.Run("--help");
        Assert.DoesNotContain("[<file>]", r.Out);
        Assert.Contains("mlogpad <file>", r.Out);
    }

    [Fact]
    public void ParseError_InSubcommand_PointsToItsHelp_NotRootHelp()
    {
        var r = CliRunner.Run("head");
        Assert.Equal(2, r.Exit);
        Assert.Contains("Run 'mlogpad head --help' for usage.", r.Err);
        Assert.DoesNotContain("Commands:", r.Err);
    }

    [Fact]
    public void BareFile_WithOptions_Views()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "a\nb\n");
            var r = CliRunner.Run("--lock", "detached", path);
            Assert.Equal(0, r.Exit);
            Assert.Equal("a\nb\n", r.Out);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BareFile_NamedLikeCommand_CommandWins()
    {
        var r = CliRunner.Run("stats");
        Assert.Equal(2, r.Exit);
        Assert.Contains("Run 'mlogpad stats --help' for usage.", r.Err);
    }
}
