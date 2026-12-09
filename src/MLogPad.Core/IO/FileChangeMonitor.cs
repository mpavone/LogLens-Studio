using Microsoft.Win32.SafeHandles;

namespace MLogPad.Core.IO;

public enum FileChangeKind { Grew, Shrunk, Replaced, Deleted, Rotated }

public readonly record struct FileChange(FileChangeKind Kind, long OldLength, long NewLength);

/// <summary>Detects growth, truncation, in-place rewrite, deletion and rotation of the open file.</summary>
public sealed class FileChangeMonitor
{
    private readonly FileSource _source;
    private long _length;
    private FileFingerprint _fingerprint;
    private bool _deletedReported;
    private (FileFingerprint Fingerprint, long Length)? _rotatedReported;

    private readonly Func<string, bool> _exists;

    public FileChangeMonitor(FileSource source) : this(source, File.Exists)
    {
    }

    /// <summary>Test seam: lets tests control the path-existence check.</summary>
    internal FileChangeMonitor(FileSource source, Func<string, bool> exists)
    {
        _source = source;
        _exists = exists;
        ResetBaseline();
    }

    public void ResetBaseline()
    {
        _length = _source.Length;
        _fingerprint = FileFingerprint.Compute(_source);
        _deletedReported = false;
        _rotatedReported = null;
    }

    public FileChange? Poll()
    {
        try
        {
            return PollCore();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return ReportDeleted();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // transient (e.g. sharing violation): no verdict this poll
        }
    }

    private FileChange? PollCore()
    {
        var pathMissing = !_exists(_source.Path);

        // Detached has no handle of its own: a missing path is simply a deleted file.
        if (_source.IsDetached && pathMissing)
            return ReportDeleted();

        var length = _source.Length;
        if (length < _length)
            return VanishedDetached() ? ReportDeleted() : Accept(FileChangeKind.Shrunk, length);

        if (FileFingerprint.Compute(_source, _fingerprint.SampleLength) != _fingerprint)
            return VanishedDetached() ? ReportDeleted() : Accept(FileChangeKind.Replaced, length);

        if (pathMissing)
            return ReportDeleted();
        _deletedReported = false;

        if (!_source.IsDetached && CheckRotated(length) is { } rotated)
            return rotated;

        if (length > _length)
            return Accept(FileChangeKind.Grew, length);
        return null;
    }

    // Detached reads swallow "file not found" as length 0 / empty reads; confirm before trusting them.
    private bool VanishedDetached() => _source.IsDetached && !_exists(_source.Path);

    private FileChange? ReportDeleted()
    {
        if (_deletedReported) return null;
        _deletedReported = true;
        return new FileChange(FileChangeKind.Deleted, _length, 0);
    }

    private FileChange? CheckRotated(long handleLength)
    {
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(_source.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return ReportDeleted();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // cannot inspect the path this poll
        }

        using (handle)
        {
            var path = new HandleSource(handle);
            var pathLength = path.Length;
            var differs = FileFingerprint.Compute(path, _fingerprint.SampleLength) != _fingerprint
                          || pathLength < handleLength;
            if (!differs)
            {
                _rotatedReported = null;
                return null;
            }

            if (_rotatedReported is { } seen
                && pathLength >= seen.Length
                && FileFingerprint.Compute(path, seen.Fingerprint.SampleLength) == seen.Fingerprint)
                return null; // same new file as already reported

            _rotatedReported = (FileFingerprint.Compute(path, _fingerprint.SampleLength), pathLength);
            return new FileChange(FileChangeKind.Rotated, _length, pathLength);
        }
    }

    private FileChange Accept(FileChangeKind kind, long newLength)
    {
        var change = new FileChange(kind, _length, newLength);
        var fingerprint = FileFingerprint.Compute(_source); // may throw: keep baseline untouched then
        _length = newLength;
        _fingerprint = fingerprint;
        return change;
    }

    private sealed class HandleSource(SafeFileHandle handle) : IByteSource
    {
        public long Length => RandomAccess.GetLength(handle);

        public int Read(long offset, Span<byte> destination)
        {
            if (offset < 0 || destination.IsEmpty) return 0;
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
}
