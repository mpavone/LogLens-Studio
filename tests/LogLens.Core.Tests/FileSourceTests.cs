using System.Text;
using LogLens.Core.IO;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class FileSourceTests
{
    private static string Str(byte[] b, int n) => Encoding.ASCII.GetString(b, 0, n);

    [Fact]
    public void Read_ReturnsRequestedRange()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var buf = new byte[4];
        Assert.Equal(4, source.Read(3, buf));
        Assert.Equal("3456", Str(buf, 4));
    }

    [Fact]
    public void Read_PastEnd_ReturnsZero()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path);
        var buf = new byte[4];
        Assert.Equal(0, source.Read(10, buf));
        Assert.Equal(0, source.Read(100, buf));
        Assert.Equal(2, source.Read(8, buf));
    }

    [Fact]
    public void ByteArraySource_ReadsLikeFileSource()
    {
        var source = new ByteArraySource("0123456789"u8.ToArray());
        var buf = new byte[4];
        Assert.Equal(10, source.Length);
        Assert.Equal(4, source.Read(3, buf));
        Assert.Equal("3456", Str(buf, 4));
        Assert.Equal(2, source.Read(8, buf));
        Assert.Equal(0, source.Read(10, buf));
        Assert.Equal(0, source.Read(99, buf));
    }

    [Fact]
    public void LockMode_HasOnlyTheTwoReadModes()
    {
        // LogLens never locks files (spec §7.1): the former Write and Exclusive modes are gone.
        Assert.Equal([LockMode.Detached, LockMode.None], Enum.GetValues<LockMode>());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ChangeLockMode_FormerLockModes_AreRejected(int value)
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.None);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.ChangeLockMode((LockMode)value));
        Assert.Equal(LockMode.None, source.LockMode);
    }

    [Fact]
    public void None_AllowsOtherRename()
    {
        using var f = TempFile.WithText("0123456789");
        string moved = f.Path + ".moved";
        try
        {
            using var source = FileSource.Open(f.Path, LockMode.None);
            File.Move(f.Path, moved);
            var buf = new byte[4];
            Assert.Equal(4, source.Read(0, buf));   // still read through the held handle
            Assert.Equal("0123", Str(buf, 4));
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public void None_AllowsOtherWriterAndDelete()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.None);
        using (var w = new FileStream(f.Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            w.Write("x"u8);
        Assert.Equal(11, source.Length);
        File.Delete(f.Path);
    }

    [Fact]
    public void Detached_AllowsExclusiveOpenByOthers()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached);
        Assert.True(source.IsDetached);
        var buf = new byte[4];
        Assert.Equal(4, source.Read(0, buf));
        using (var other = new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            other.Seek(0, SeekOrigin.End);
            other.Write("ab"u8);
        }
        Assert.Equal(12, source.Length);
        Assert.Equal(2, source.Read(10, buf));
        Assert.Equal("ab", Str(buf, 2));
    }

    [Fact]
    public void Detached_ExclusiveHolder_ReadRetriesThenReportsBusy()
    {
        using var f = TempFile.WithText("0123456789");
        int opens = 0;
        using var source = FileSource.Open(f.Path, LockMode.Detached, (path, mode) =>
        {
            opens++;
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        });
        using (new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.ThrowsAny<IOException>(() => source.Read(0, new byte[4]));
            Assert.IsType<FileBusyException>(ex);
            Assert.Equal(FileSource.BusyOpenAttempts, opens);
            Assert.Equal(10, source.Length); // length needs no open
        }
        Assert.Equal(4, source.Read(0, new byte[4]));
    }

    [Fact]
    public void Detached_FileDeleted_ReadReturnsZeroAndLengthZero()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached);
        File.Delete(f.Path);
        Assert.Equal(0, source.Length);
        Assert.Equal(0, source.Read(0, new byte[4]));
    }

    [Fact]
    public void ChangeLockMode_DetachedToNoneAndBack()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached);
        var buf = new byte[4];
        Assert.Equal(4, source.Read(1, buf));
        Assert.Equal("1234", Str(buf, 4));
        source.ChangeLockMode(LockMode.None);
        Assert.Equal(LockMode.None, source.LockMode);
        Assert.Equal(4, source.Read(2, buf));
        Assert.Equal("2345", Str(buf, 4));
        source.ChangeLockMode(LockMode.Detached);
        Assert.True(source.IsDetached);
        Assert.Equal(4, source.Read(3, buf));
        Assert.Equal("3456", Str(buf, 4));
    }

    [Fact]
    public void ChangeLockMode_ToNone_WhenTheOpenIsRefused_StaysDetachedAndReadable()
    {
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.Detached, (path, mode) =>
        {
            if (mode != LockMode.Detached) throw new IOException("refused " + mode);
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        });
        var ex = Assert.Throws<IOException>(() => source.ChangeLockMode(LockMode.None));
        Assert.Equal("refused None", ex.Message);
        Assert.True(source.IsDetached);
        var buf = new byte[4];
        Assert.Equal(4, source.Read(0, buf));
        Assert.Equal("0123", Str(buf, 4));
    }

    [Fact]
    public void UnixNone_BlocksExclusiveOpen()
    {
        // Observed on Linux/.NET 10: None holds a shared flock, which still conflicts with
        // the LOCK_EX that a FileShare.None open requests. (Brief assumed it would not block.)
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix characterization");
        using var f = TempFile.WithText("0123456789");
        using var source = FileSource.Open(f.Path, LockMode.None);
        Assert.Throws<IOException>(() =>
            new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.None));
    }

    [Theory]
    [InlineData(LockMode.Detached)]
    [InlineData(LockMode.None)]
    public void Open_Directory_ThrowsPathIsDirectory(LockMode mode)
    {
        var dir = Directory.CreateTempSubdirectory("loglens-dir").FullName;
        try
        {
            var ex = Assert.Throws<PathIsDirectoryException>(() => FileSource.Open(dir, mode));
            Assert.Equal(dir, ex.Path);
        }
        finally { Directory.Delete(dir); }
    }
}
