using MLogPad.Core.Documents;
using MLogPad.Core.IO;
using MLogPad.Core.Tests.TestSupport;

namespace MLogPad.Core.Tests;

/// <summary><see cref="LogDocument.ChangeLockMode"/> reports why a change failed (missing path, directory,
/// access denied, lock refused) and keeps the previous mode and the content readable.</summary>
public class ChangeLockModeErrorTests
{
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static async Task<LogDocument> OpenIndexed(string path, LockMode mode)
    {
        var doc = LogDocument.Open(path, Manual with { LockMode = mode });
        await doc.WaitForIndexAsync(TestContext.Current.CancellationToken);
        return doc;
    }

    [Theory]
    [InlineData(LockMode.None, LockMode.Write)]
    [InlineData(LockMode.None, LockMode.Exclusive)]
    [InlineData(LockMode.None, LockMode.Detached)]
    [InlineData(LockMode.Detached, LockMode.None)]
    public async Task VanishedPath_ThrowsFileNotFound_ModeUnchanged(LockMode from, LockMode to)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() && from != LockMode.Detached,
            "Windows keeps a deleted file with an open handle at its path until the handle closes");
        using var f = TempFile.WithText("one\ntwo\n");
        using var doc = await OpenIndexed(f.Path, from);

        File.Delete(f.Path);

        var ex = Assert.Throws<FileNotFoundException>(() => doc.ChangeLockMode(to));
        Assert.Equal(f.Path, ex.FileName);
        Assert.Equal(from, doc.LockMode);
        if (from != LockMode.Detached)
            Assert.Equal("two", doc.GetLine(1).Text);   // still read through the kept handle
    }

    [Theory]
    [InlineData(LockMode.None)]
    [InlineData(LockMode.Write)]
    [InlineData(LockMode.Exclusive)]
    public async Task HeldExclusivelyByAnother_ThrowsFileLockException_ModeUnchanged(LockMode to)
    {
        using var f = TempFile.WithText("one\ntwo\n");
        using var doc = await OpenIndexed(f.Path, LockMode.Detached);

        using (new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ex = Assert.Throws<FileLockException>(() => doc.ChangeLockMode(to));
            Assert.Equal(to, ex.RequestedMode);
            Assert.Equal(LockMode.Detached, doc.LockMode);
        }

        doc.ChangeLockMode(to);   // the holder is gone
        Assert.Equal(to, doc.LockMode);
    }

    [Fact]
    public async Task PathReplacedByDirectory_ThrowsPathIsDirectory_ModeUnchanged()
    {
        using var f = TempFile.WithText("one\n");
        using var doc = await OpenIndexed(f.Path, LockMode.Detached);
        File.Delete(f.Path);
        Directory.CreateDirectory(f.Path);
        try
        {
            Assert.Throws<PathIsDirectoryException>(() => doc.ChangeLockMode(LockMode.None));
            Assert.Equal(LockMode.Detached, doc.LockMode);
        }
        finally
        {
            Directory.Delete(f.Path);
        }
    }

    [Theory]
    [InlineData(LockMode.Detached, LockMode.None)]
    [InlineData(LockMode.None, LockMode.Write)]
    [InlineData(LockMode.Write, LockMode.Exclusive)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AccessDenied_ThrowsUnauthorizedAccess_ModeAndHandleUnchanged(LockMode from, LockMode to)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses Unix file permissions");
        Assert.SkipWhen(Environment.UserName == "root", "root ignores file permissions");
        using var f = TempFile.WithText("one\ntwo\n");
        using var doc = await OpenIndexed(f.Path, from);
        var mode = File.GetUnixFileMode(f.Path);
        File.SetUnixFileMode(f.Path, UnixFileMode.None);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => doc.ChangeLockMode(to));
            Assert.Equal(from, doc.LockMode);   // not the Detached fallback of a failed rollback
        }
        finally
        {
            File.SetUnixFileMode(f.Path, mode);
        }
    }

    [Fact]
    public void GuardedSource_ChangeAfterDispose_ThrowsAndOpensNothing()
    {
        using var f = TempFile.WithText("one\n");
        var guarded = new GuardedFileSource(FileSource.Open(f.Path, LockMode.None));
        guarded.Dispose();

        Assert.Throws<ObjectDisposedException>(() => guarded.ChangeLockMode(LockMode.Exclusive));

        using (new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.None)) { }   // no handle left
    }

    [Fact]
    public void GuardedSource_SwapAfterDispose_DisposesTheNewFile()
    {
        using var f = TempFile.WithText("one\n");
        var guarded = new GuardedFileSource(FileSource.Open(f.Path, LockMode.None));
        guarded.Dispose();

        Assert.False(guarded.Swap(FileSource.Open(f.Path, LockMode.Exclusive)));

        using (new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
    }

    [Fact]
    public async Task DisposeBetweenTheCheckAndTheReopen_ThrowsAndLeaksNoHandle()
    {
        using var f = TempFile.WithText("one\ntwo\n");
        var doc = await OpenIndexed(f.Path, LockMode.None);
        // Deterministic interleaving: Dispose runs after ChangeLockMode passed its disposed check, before the reopen.
        doc.BeforeSourceLockChange = doc.Dispose;

        Assert.Throws<ObjectDisposedException>(() => doc.ChangeLockMode(LockMode.Exclusive));

        using (new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.None)) { }   // no Exclusive handle leaked
    }

    [Fact]
    public async Task UndefinedMode_ThrowsArgumentOutOfRange_ModeUnchanged()
    {
        using var f = TempFile.WithText("one\n");
        using var doc = await OpenIndexed(f.Path, LockMode.None);

        Assert.Throws<ArgumentOutOfRangeException>(() => doc.ChangeLockMode((LockMode)42));
        Assert.Equal(LockMode.None, doc.LockMode);
    }
}
