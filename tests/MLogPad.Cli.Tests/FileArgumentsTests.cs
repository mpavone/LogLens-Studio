namespace MLogPad.Cli.Tests;

public class FileArgumentsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlogpad-fa").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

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
}
