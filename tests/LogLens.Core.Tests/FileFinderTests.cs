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
    public void SplitPatterns_EmptyMeansEverything_SemicolonsSeparate_CommasBelongToNames()
    {
        Assert.Equal(["*"], FileFinder.SplitPatterns(null));
        Assert.Equal(["*"], FileFinder.SplitPatterns("  ; "));
        Assert.Equal(["*.log", "*.txt", "app,1.*"], FileFinder.SplitPatterns(" *.log; *.txt ;app,1.* "));
    }

    [Fact]
    public void Find_DoesNotFollowDirectorySymlinks()
    {
        if (OperatingSystem.IsWindows()) return;   // creating links needs privileges there
        using var dir = Tree();
        Directory.CreateSymbolicLink(Path.Combine(dir.Path, "sub", "loop"), dir.Path);   // sub/loop -> root

        Assert.Equal(["a.log", "b.log", "sub/c.log", "sub/deeper/d.log"],
            Relative(dir, FileFinder.Find(dir.Path, "*.log", recursive: true, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void Find_UnreadableFolder_Throws()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var dir = Tree();
        string locked = Path.Combine(dir.Path, "sub");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => FileFinder.Find(locked, "*", recursive: true, TestContext.Current.CancellationToken));
            FileFinder.CheckReadable(dir.Path);   // the parent is fine
            Assert.Throws<UnauthorizedAccessException>(() => FileFinder.CheckReadable(locked));
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void Find_SkipsEmptyAndSpecialFiles()
    {
        using var dir = Tree();
        dir.Write("empty.log", "");
        if (!OperatingSystem.IsWindows())
        {
            using var mkfifo = System.Diagnostics.Process.Start("mkfifo", Path.Combine(dir.Path, "pipe.log"));
            mkfifo.WaitForExit();
        }

        Assert.Equal(["a.log", "b.log"], Relative(dir, FileFinder.Find(dir.Path, "*.log", recursive: false, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void Find_Cancelled_Throws()
    {
        using var dir = Tree();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => FileFinder.Find(dir.Path, "*", recursive: true, cts.Token));
    }

    [Fact]
    public void Find_TopLevelOnly_SortedByName()
    {
        using var dir = Tree();
        Assert.Equal(["a.log", "app.log.1", "b.log", "notes.txt"], Relative(dir, FileFinder.Find(dir.Path, "*", recursive: false, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void Find_Pattern_MatchesFileNameOnly()
    {
        using var dir = Tree();
        Assert.Equal(["a.log", "b.log"], Relative(dir, FileFinder.Find(dir.Path, "*.log", recursive: false, TestContext.Current.CancellationToken)));
        Assert.Equal(["a.log", "app.log.1", "b.log", "notes.txt"],
            Relative(dir, FileFinder.Find(dir.Path, "*.log;*.log.*;*.txt", recursive: false, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void Find_Recursive_IncludesSubfoldersSortedByRelativePath()
    {
        using var dir = Tree();
        Assert.Equal(["a.log", "b.log", "sub/c.log", "sub/deeper/d.log"],
            Relative(dir, FileFinder.Find(dir.Path, "*.log", recursive: true, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void Find_MissingFolder_Throws()
    {
        using var dir = new TempFolder();
        Assert.Throws<DirectoryNotFoundException>(() => FileFinder.Find(Path.Combine(dir.Path, "nope"), "*", recursive: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Matches_IgnoresCaseExceptOnLinux()
    {
        var patterns = FileFinder.SplitPatterns("*.LOG");
        Assert.Equal(!OperatingSystem.IsLinux(), FileFinder.Matches("app.log", patterns));
        Assert.True(FileFinder.Matches("APP.LOG", patterns));
    }
}
