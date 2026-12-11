using LogLens.Core.Files;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class FileFinderTests
{
    private static List<string> Relative(TempFolder dir, IEnumerable<string> paths) =>
        paths.Select(p => Path.GetRelativePath(dir.Path, p).Replace(Path.DirectorySeparatorChar, '/')).ToList();

    private static TempFolder Tree()
    {
        var dir = new TempFolder();
        dir.Write("b.log", "b");
        dir.Write("a.log", "a");
        dir.Write("notes.txt", "n");
        dir.Write("app.log.1", "r");
        dir.Write("sub/c.log", "c");
        dir.Write("sub/deeper/d.log", "d");
        return dir;
    }

    [Fact]
    public void SplitPatterns_EmptyMeansEverything_SemicolonsAndCommasSeparate()
    {
        Assert.Equal(["*"], FileFinder.SplitPatterns(null));
        Assert.Equal(["*"], FileFinder.SplitPatterns("  ; "));
        Assert.Equal(["*.log", "*.txt", "app.*"], FileFinder.SplitPatterns(" *.log; *.txt ,app.* "));
    }

    [Fact]
    public void Find_TopLevelOnly_SortedByName()
    {
        using var dir = Tree();
        Assert.Equal(["a.log", "app.log.1", "b.log", "notes.txt"], Relative(dir, FileFinder.Find(dir.Path, "*", recursive: false)));
    }

    [Fact]
    public void Find_Pattern_MatchesFileNameOnly()
    {
        using var dir = Tree();
        Assert.Equal(["a.log", "b.log"], Relative(dir, FileFinder.Find(dir.Path, "*.log", recursive: false)));
        Assert.Equal(["a.log", "app.log.1", "b.log", "notes.txt"],
            Relative(dir, FileFinder.Find(dir.Path, "*.log;*.log.*;*.txt", recursive: false)));
    }

    [Fact]
    public void Find_Recursive_IncludesSubfoldersSortedByRelativePath()
    {
        using var dir = Tree();
        Assert.Equal(["a.log", "b.log", "sub/c.log", "sub/deeper/d.log"],
            Relative(dir, FileFinder.Find(dir.Path, "*.log", recursive: true)));
    }

    [Fact]
    public void Find_MissingFolder_Throws()
    {
        using var dir = new TempFolder();
        Assert.Throws<DirectoryNotFoundException>(() => FileFinder.Find(Path.Combine(dir.Path, "nope"), "*", recursive: true));
    }

    [Fact]
    public void Matches_IgnoresCaseExceptOnLinux()
    {
        var patterns = FileFinder.SplitPatterns("*.LOG");
        Assert.Equal(!OperatingSystem.IsLinux(), FileFinder.Matches("app.log", patterns));
        Assert.True(FileFinder.Matches("APP.LOG", patterns));
    }
}
