namespace MLogPad.Cli.Tests;

public class FileArgumentsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-fa").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>A directory that cannot be listed; null where that cannot be arranged (Windows, root).</summary>
    internal static string? MakeUnlistableDir(string parent)
    {
        if (OperatingSystem.IsWindows()) return null;
        var dir = Directory.CreateDirectory(Path.Combine(parent, "noperm")).FullName;
        File.WriteAllText(Path.Combine(dir, "x.log"), "error\n");
        File.SetUnixFileMode(dir, UnixFileMode.None);
        try
        {
            _ = Directory.EnumerateFiles(dir).ToList();
        }
        catch (UnauthorizedAccessException)
        {
            return dir;
        }
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // root
        return null;
    }

    /// <summary>Lets the test directory be deleted again.</summary>
    internal static void RestoreDir(string? dir)
    {
        if (dir is not null && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void PlainName_PassesThrough()
    {
        var r = Assert.Single(FileArguments.Expand(["a.log"]));
        Assert.Equal("a.log", r.Display);
        Assert.Equal("a.log", r.Path);
        Assert.False(r.IsStdin);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Glob_ExpandsSorted()
    {
        foreach (var n in new[] { "b.log", "a.log", "c.txt" }) File.WriteAllText(Path.Combine(_dir, n), "x");
        var r = FileArguments.Expand([Path.Combine(_dir, "*.log")]);
        Assert.Equal([Path.Combine(_dir, "a.log"), Path.Combine(_dir, "b.log")], r.Select(x => x.Path));
        Assert.All(r, x => Assert.Null(x.Error));
    }

    [Fact]
    public void Glob_NoMatch_IsError()
    {
        var r = Assert.Single(FileArguments.Expand([Path.Combine(_dir, "*.log")]));
        Assert.NotNull(r.Error);
        Assert.Null(r.Path);
    }

    [Fact]
    public void Dash_IsStdin()
    {
        var r = Assert.Single(FileArguments.Expand(["-"]));
        Assert.True(r.IsStdin);
        Assert.Null(r.Path);
    }

    [Fact]
    public void Glob_UnlistableDirectory_ErrorForThatArgumentOnly()
    {
        var noperm = MakeUnlistableDir(_dir);
        Assert.SkipWhen(noperm is null, "needs a Unix directory the test user cannot list");
        try
        {
            var glob = Path.Combine(noperm!, "*.log");
            var a = Path.Combine(_dir, "a.log");
            var r = FileArguments.Expand([glob, a]);
            Assert.Equal(2, r.Count);
            Assert.Equal(glob, r[0].Display);
            Assert.Null(r[0].Path);
            Assert.Equal("Permission denied", r[0].Error);
            Assert.Equal(a, r[1].Path);
        }
        finally { RestoreDir(noperm); }
    }
}
