namespace MLogPad.Core.IO;

/// <summary>The file could not be opened with the requested read mode: another process holds it exclusively
/// (MLogPad itself never locks a file).</summary>
public sealed class FileLockException(string path, LockMode requested, Exception inner)
    : IOException($"Could not open '{path}' with lock mode {requested}: {inner.Message}", inner)
{
    public string Path { get; } = path;
    public LockMode RequestedMode { get; } = requested;
}
