using Microsoft.Win32.SafeHandles;

namespace MLogPad.Core.IO;

/// <summary>Owns the OS file handle (unless Detached) and reads byte ranges from it.</summary>
public sealed class FileSource : IByteSource, IDisposable
{
    private SafeFileHandle? _handle;

    public string Path { get; }
    public LockMode LockMode { get; private set; }
    public bool IsDetached => LockMode == LockMode.Detached;

    /// <summary>True when the OS only offers advisory locks (everything but Windows).</summary>
    public static bool LocksAreAdvisory => !OperatingSystem.IsWindows();

    private FileSource(string path) => Path = path;

    public static FileSource Open(string path, LockMode lockMode = LockMode.None)
    {
        var source = new FileSource(path);
        try
        {
            source.Apply(lockMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new FileLockException(path, lockMode, e);
        }
        return source;
    }

    public long Length
    {
        get
        {
            if (_handle is not null) return RandomAccess.GetLength(_handle);
            var info = new FileInfo(Path);
            return info.Exists ? info.Length : 0;
        }
    }

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0 || destination.IsEmpty) return 0;
        if (_handle is not null) return ReadAll(_handle, offset, destination);

        // Detached: open, read, close on every call.
        try
        {
            using var h = OpenHandle(LockMode.Detached);
            return ReadAll(h, offset, destination);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    public void ChangeLockMode(LockMode mode)
    {
        var previous = LockMode;
        if (mode == previous) return;
        // Our own open handle would conflict with the new share mode, so close first.
        CloseHandle();
        try
        {
            Apply(mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { Apply(previous); } catch (Exception) when (previous == LockMode.Detached) { }
            throw new FileLockException(Path, mode, e);
        }
    }

    public void Dispose() => CloseHandle();

    private void Apply(LockMode mode)
    {
        _handle = mode == LockMode.Detached ? null : OpenHandle(mode);
        LockMode = mode;
    }

    private void CloseHandle()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private SafeFileHandle OpenHandle(LockMode mode)
    {
        var share = mode switch
        {
            LockMode.Write => FileShare.Read,
            LockMode.Exclusive => FileShare.None,
            _ => FileShare.ReadWrite | FileShare.Delete,
        };
        return File.OpenHandle(Path, FileMode.Open, FileAccess.Read, share, FileOptions.RandomAccess);
    }

    private static int ReadAll(SafeFileHandle handle, long offset, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var n = RandomAccess.Read(handle, destination[total..], offset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
