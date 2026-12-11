using LogLens.Core.IO;

namespace LogLens.Core.Documents;

/// <summary>
/// Thread-safe wrapper over the document's current <see cref="FileSource"/>: concurrent reads
/// (background scanner, block cache, change monitor) share a read lock; changing the lock mode and
/// swapping the file (rotation) take the write lock, so no read ever sees a closed or half-replaced handle.
/// </summary>
internal sealed class GuardedFileSource(FileSource file) : IByteSource, IDisposable
{
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private FileSource _file = file;
    private bool _disposed;   // written under the write lock

    public LockMode LockMode
    {
        get { _lock.EnterReadLock(); try { return _file.LockMode; } finally { _lock.ExitReadLock(); } }
    }

    public long Length
    {
        get { _lock.EnterReadLock(); try { return _file.Length; } finally { _lock.ExitReadLock(); } }
    }

    public int Read(long offset, Span<byte> destination)
    {
        _lock.EnterReadLock();
        try { return _file.Read(offset, destination); }
        finally { _lock.ExitReadLock(); }
    }

    /// <exception cref="ObjectDisposedException">Disposed (checked under the lock Dispose takes, so a change racing
    /// Dispose never reopens a handle that nothing would close).</exception>
    public void ChangeLockMode(LockMode mode)
    {
        _lock.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _file.ChangeLockMode(mode);
        }
        finally { _lock.ExitWriteLock(); }
    }

    /// <summary>Runs <paramref name="action"/> on the current file under the read lock.</summary>
    public T Use<T>(Func<FileSource, T> action)
    {
        _lock.EnterReadLock();
        try { return action(_file); }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>Replaces the current file with <paramref name="file"/> and disposes the old one. Returns false (and
    /// disposes <paramref name="file"/>) when already disposed.</summary>
    public bool Swap(FileSource file)
    {
        ArgumentNullException.ThrowIfNull(file);
        _lock.EnterWriteLock();
        try
        {
            if (_disposed)
            {
                file.Dispose();
                return false;
            }
            var old = _file;
            _file = file;
            old.Dispose();
            return true;
        }
        finally { _lock.ExitWriteLock(); }
    }

    public void Dispose()
    {
        _lock.EnterWriteLock();
        try
        {
            _disposed = true;
            _file.Dispose();
        }
        finally { _lock.ExitWriteLock(); }
    }
}
