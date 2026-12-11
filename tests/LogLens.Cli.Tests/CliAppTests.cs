using LogLens.Cli.Tests.TestSupport;

namespace LogLens.Cli.Tests;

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

    [Theory]
    [InlineData("write")]
    [InlineData("exclusive")]
    public void Lock_FormerLockModes_AreInvalid_Exit2(string mode)
    {
        // LogLens never locks files: only the read modes detached and none exist.
        var r = CliRunner.Run("lines", "--lock", mode, "x.log", "1");
        Assert.Equal(2, r.Exit);
        Assert.Contains($"'{mode}'", r.Err);
        Assert.Equal("", r.Out);
    }

    [Fact]
    public void Help_LockOption_ListsOnlyTheReadModes()
    {
        var r = CliRunner.Run("lines", "--help");
        Assert.Equal(0, r.Exit);
        Assert.Contains("--lock <detached|none>", r.Out);
        Assert.DoesNotContain("exclusive", r.Out);
    }

    [Fact]
    public void Encoding_Utf32_Exit2_WithMessage()
    {
        var path = Path.GetTempFileName();
        try
        {
            var r = CliRunner.Run("lines", "--encoding", "utf-32", path, "1");
            Assert.Equal(2, r.Exit);
            Assert.Contains("loglens: Unsupported encoding 'utf-32'", r.Err);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MissingFile_Exit2_StderrMessage()
    {
        var r = CliRunner.Run("lines", "missing.log", "1");
        Assert.Equal(2, r.Exit);
        Assert.Equal("loglens: missing.log: No such file or directory" + Environment.NewLine, r.Err);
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
        Assert.Contains("loglens <file>", r.Out);
    }

    [Fact]
    public void ParseError_InSubcommand_PointsToItsHelp_NotRootHelp()
    {
        var r = CliRunner.Run("head");
        Assert.Equal(2, r.Exit);
        Assert.Contains("Run 'loglens head --help' for usage.", r.Err);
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
        Assert.Contains("Run 'loglens stats --help' for usage.", r.Err);
    }

    [Theory]
    [InlineData("detached")]
    [InlineData("none")]
    public void Directory_Exit2_IsADirectory(string lockMode)
    {
        var dir = Directory.CreateTempSubdirectory("loglens-dir").FullName;
        try
        {
            var r = CliRunner.Run("lines", "--lock", lockMode, dir, "1");
            Assert.Equal(2, r.Exit);
            Assert.Equal($"loglens: {dir}: Is a directory" + Environment.NewLine, r.Err);
            Assert.Equal("", r.Out);
        }
        finally { Directory.Delete(dir); }
    }

    [Fact]
    public void Detached_FileHeldExclusively_ReportsLocked()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "a\n");
            using var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var r = CliRunner.Run("lines", "--lock", "detached", path);
            Assert.Equal(2, r.Exit);
            Assert.Equal($"loglens: {path}: File is locked by another process (detached)" + Environment.NewLine, r.Err);
        }
        finally { File.Delete(path); }
    }

    public static TheoryData<Exception, string> ReportedExceptions => new()
    {
        { new LogLens.Core.IO.FileLockException("f.log", LogLens.Core.IO.LockMode.None, new IOException("busy")),
            "loglens: f.log: File is locked by another process (none)" },
        { new UnauthorizedAccessException("Access to the path 'f.log' is denied."), "loglens: f.log: Permission denied" },
        { new LogLens.Core.IO.PathIsDirectoryException("f.log"), "loglens: f.log: Is a directory" },
        { new FileNotFoundException("gone"), "loglens: f.log: No such file or directory" },
    };

    [Theory]
    [MemberData(nameof(ReportedExceptions))]
    public void Report_MapsExceptionsToMessages(Exception ex, string expected)
    {
        var err = new StringWriter();
        var console = new CliConsole(new StringWriter(), err, new StringReader(""), true, false);
        Assert.Equal(2, CliApp.Report(console, ex, "f.log"));
        Assert.Equal(expected + Environment.NewLine, err.ToString());
    }

    [Fact]
    public void GlobalOptionBeforeCommand_StillApplies()
    {
        var dir = Directory.CreateTempSubdirectory("loglens-dir").FullName;
        try
        {
            var r = CliRunner.Run("--lock", "detached", "lines", dir, "1");
            Assert.Equal(2, r.Exit);
            Assert.Equal($"loglens: {dir}: Is a directory" + Environment.NewLine, r.Err);
        }
        finally { Directory.Delete(dir); }
    }

    [Fact]
    public void WriteError_NotBrokenPipe_Exit2_WithMessage()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "a\nb\n");
            var r = CliRunner.RunWithOut(new ClosedPipeWriter(IoErrors.DiskFull), null, "lines", path);
            Assert.Equal(2, r.Exit);
            Assert.Equal("loglens: write error: No space left on device" + Environment.NewLine, r.Err);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WriteError_Search_StopsFurtherFiles_Exit2()
    {
        var a = Path.GetTempFileName();
        try
        {
            File.WriteAllText(a, "error\n");
            var missing = a + ".missing";
            var r = CliRunner.RunWithOut(new ClosedPipeWriter(IoErrors.DiskFull), null, "search", "error", a, missing);
            Assert.Equal(2, r.Exit);
            Assert.Equal("loglens: write error: No space left on device" + Environment.NewLine, r.Err);
        }
        finally { File.Delete(a); }
    }
}
