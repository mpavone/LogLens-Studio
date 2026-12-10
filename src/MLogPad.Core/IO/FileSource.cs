using Microsoft.Win32.SafeHandles;

namespace MLogPad.Core.IO;

/// <summary>Owns the OS file handle (unless Detached) and reads byte ranges from it.</summary>
public sealed class FileSource : IByteSource, IDisposable
{
    private SafeFileHandle? _handle;
    private readonly Func<string, LockMode, SafeFileHandle> _opener;

    public string Path { get; }
    public LockMode LockMode { get; private set; }
    public bool IsDetached => LockMode == LockMode.Detached;

    /// <summary>True when the OS only offers advisory locks (everything but Windows).</summary>
    public static bool LocksAreAdvisory => !OperatingSystem.IsWindows();

    private FileSource(string path, Func<string, LockMode, SafeFileHandle> opener)
    {
        Path = path;
        _opener = opener;
    }

    /// <exception cref="PathIsDirectoryException"><paramref name="path"/> is a directory (any lock mode;
    /// the OS would report it as access denied, and Detached would not notice at all).</exception>
    public static FileSource Open(string path, LockMode lockMode = LockMode.None) =>
        Open(path, lockMode, OpenOsHandle);

    /// <summary>Test seam: lets tests control how handles are opened.</summary>
    internal static FileSource Open(string path, LockMode lockMode, Func<string, LockMode, SafeFileHandle> opener)
    {
        if (Directory.Exists(path)) throw new PathIsDirectoryException(path);
        var source = new FileSource(path, opener);
        try
        {
            source.Apply(lockMode);
            if (lockMode == LockMode.Detached) source.ProbeExists();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            source.Dispose();
            throw;
        }
        catch (IOException e)
        {
            throw new FileLockException(path, lockMode, e);
        }
        return source;
    }

    /// <summary>Detached holds no handle, so a missing file would go unnoticed: check it here
    /// (no open, so the injected opener is not involved).</summary>
    private void ProbeExists()
    {
        if (File.Exists(Path)) return;
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
        if (dir is not null && !Directory.Exists(dir))
            throw new DirectoryNotFoundException($"Could not find a part of the path '{Path}'.");
        if (!Directory.Exists(Path))
            throw new FileNotFoundException($"Could not find file '{Path}'.", Path);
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
            using var h = OpenDetached();
            return ReadAll(h, offset, destination);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>Attempts a Detached open makes before giving up on a sharing violation.</summary>
    internal const int BusyOpenAttempts = 3;
    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Opens the path for one Detached read. Another process holding the file exclusively is a
    /// transient condition: retried briefly (bounded, a few tens of milliseconds), then reported
    /// as <see cref="FileBusyException"/> so callers can tell it from a real I/O failure.
    /// </summary>
    private SafeFileHandle OpenDetached()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return _opener(Path, LockMode.Detached);
            }
            catch (IOException e) when (FileBusyException.IsSharingViolation(e))
            {
                if (attempt >= BusyOpenAttempts) throw new FileBusyException(Path, e);
                Thread.Sleep(BusyRetryDelay);
            }
        }
    }

    /// <summary>
    /// Reopens the file with <paramref name="mode"/>. On any failure the previous mode and handle are kept;
    /// only when the reopen fails and restoring the previous handle fails too does the source fall back to
    /// <see cref="LockMode.Detached"/> (reads keep working) and report both failures as a <see cref="FileLockException"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The path no longer names a file (checked before the current
    /// handle is closed, so a deleted file stays readable through it).</exception>
    /// <exception cref="PathIsDirectoryException">The path now names a directory.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    /// <exception cref="FileLockException">Another handle's share mode or lock refuses the open.</exception>
    /// <exception cref="IOException">Any other I/O failure.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="LockMode"/>.</exception>
    public void ChangeLockMode(LockMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown lock mode.");
        var previous = LockMode;
        if (mode == previous) return;
        try
        {
            Preflight(mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var reported = Classify(e, mode);   // nothing changed yet
            if (ReferenceEquals(reported, e)) throw;
            throw reported;
        }
        // Our own open handle would conflict with the new share mode, so close first.
        CloseHandle();
        try
        {
            Apply(mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                Apply(previous);
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            {
                // Could not restore the previous lock either: fall back to a consistent
                // handle-less state (reads keep working) and report both failures.
                _handle = null;
                LockMode = LockMode.Detached;
                throw new FileLockException(Path, mode, new AggregateException(e, rollback));
            }
            var reported = Classify(e, mode);
            if (ReferenceEquals(reported, e)) throw;
            throw reported;
        }
    }

    /// <summary>
    /// Checks what can be checked while the current handle is still held, so the common failures (path gone,
    /// replaced by a directory, access denied) never close it: closing the only handle to a deleted file would
    /// lose its content, and a failed rollback would end in Detached. The access probe is a Detached-style open,
    /// which does not conflict with our own handle unless we hold the file exclusively.
    /// </summary>
    private void Preflight(LockMode target)
    {
        if (Directory.Exists(Path)) throw new PathIsDirectoryException(Path);
        if (!File.Exists(Path)) throw new FileNotFoundException($"Could not find file '{Path}'.", Path);
        if (target != LockMode.Detached && LockMode != LockMode.Exclusive)
            _opener(Path, LockMode.Detached).Dispose();
    }

    /// <summary>The exception a failed change reports: sharing/lock refusals become <see cref="FileLockException"/>,
    /// a missing path <see cref="FileNotFoundException"/>; the rest keep their type.</summary>
    private Exception Classify(Exception e, LockMode requested) => e switch
    {
        PathIsDirectoryException or FileNotFoundException => e,
        DirectoryNotFoundException => new FileNotFoundException(e.Message, Path, e),
        UnauthorizedAccessException when Directory.Exists(Path) => new PathIsDirectoryException(Path),
        IOException io when FileBusyException.IsSharingViolation(io) => new FileLockException(Path, requested, e),
        _ => e,
    };

    public void Dispose() => CloseHandle();

    private void Apply(LockMode mode)
    {
        _handle = mode == LockMode.Detached ? null : _opener(Path, mode);
        LockMode = mode;
    }

    private void CloseHandle()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private static SafeFileHandle OpenOsHandle(string path, LockMode mode)
    {
        var share = mode switch
        {
            LockMode.Write => FileShare.Read,
            LockMode.Exclusive => FileShare.None,
            _ => FileShare.ReadWrite | FileShare.Delete,
        };
        return File.OpenHandle(path, FileMode.Open, FileAccess.Read, share, FileOptions.RandomAccess);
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
