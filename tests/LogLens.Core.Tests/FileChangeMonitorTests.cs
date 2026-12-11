using LogLens.Core.IO;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class FileChangeMonitorTests
{
    private static void Overwrite(string path, int offset, byte value)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Position = offset;
        fs.WriteByte(value);
    }

    [Fact]
    public void Append_ReportsGrew_ThenNull()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var monitor = new FileChangeMonitor(source);
        Assert.Null(monitor.Poll());
        f.AppendText("x");
        Assert.Equal(new FileChange(FileChangeKind.Grew, 10, 11), monitor.Poll());
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void Truncate_ReportsShrunk()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var monitor = new FileChangeMonitor(source);
        f.Truncate(4);
        Assert.Equal(new FileChange(FileChangeKind.Shrunk, 10, 4), monitor.Poll());
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void InPlaceRewrite_ReportsReplaced()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var monitor = new FileChangeMonitor(source);
        Overwrite(f.Path, 0, (byte)'X');
        Assert.Equal(FileChangeKind.Replaced, monitor.Poll()?.Kind);
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void MoveAndRecreate_ReportsRotatedOnce()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var monitor = new FileChangeMonitor(source);
        var moved = f.Path + ".1";
        try
        {
            File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "new");
            Assert.Equal(FileChangeKind.Rotated, monitor.Poll()?.Kind);
            Assert.Null(monitor.Poll());
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public void Delete_ReportsDeletedOnce()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var monitor = new FileChangeMonitor(source);
        File.Delete(f.Path);
        Assert.Equal(FileChangeKind.Deleted, monitor.Poll()?.Kind);
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void SmallFileGrowingPastSampleSize_ReportsGrew()
    {
        using var f = TempFile.WithBytes(new byte[100]);
        using var source = FileSource.Open(f.Path);
        var monitor = new FileChangeMonitor(source);
        f.AppendBytes(new byte[4900]);
        Assert.Equal(new FileChange(FileChangeKind.Grew, 100, 5000), monitor.Poll());
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void Detached_InPlaceRewrite_ReportsReplaced()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached);
        var monitor = new FileChangeMonitor(source);
        Overwrite(f.Path, 0, (byte)'X');
        Assert.Equal(FileChangeKind.Replaced, monitor.Poll()?.Kind);
    }

    [Fact]
    public void Detached_Delete_ReportsDeleted()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached);
        var monitor = new FileChangeMonitor(source);
        File.Delete(f.Path);
        Assert.Equal(FileChangeKind.Deleted, monitor.Poll()?.Kind);
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void Detached_PathVanishesAfterExistsCheck_ReportsDeletedNotShrunk()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached);
        var calls = 0;
        var monitor = new FileChangeMonitor(source, _ => ++calls <= 1 ? true : false);
        calls = 0;
        File.Delete(f.Path);
        Assert.Equal(FileChangeKind.Deleted, monitor.Poll()?.Kind);
    }

    [Fact]
    public void Detached_IOExceptionDuringRead_ReturnsNull()
    {
        using var f = TempFile.WithText("0123456789");
        var fail = false;
        using var source = FileSource.Open(f.Path, LockMode.Detached, (path, _) =>
            fail
                ? throw new IOException("sharing violation")
                : File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var monitor = new FileChangeMonitor(source);
        fail = true;
        Assert.Null(monitor.Poll());
    }

    [Fact]
    public void Detached_FingerprintReadFailsInAccept_BaselineKept_ShrunkReportedNextPoll()
    {
        using var f = TempFile.WithText("0123456789");
        var failOnce = false;
        using var source = FileSource.Open(f.Path, LockMode.Detached, (path, _) =>
        {
            if (failOnce)
            {
                failOnce = false;
                throw new IOException("sharing violation");
            }
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        });
        var monitor = new FileChangeMonitor(source);
        f.Truncate(4);
        failOnce = true;
        Assert.Null(monitor.Poll());
        Assert.Equal(new FileChange(FileChangeKind.Shrunk, 10, 4), monitor.Poll());
        Assert.Null(monitor.Poll());
    }
}
