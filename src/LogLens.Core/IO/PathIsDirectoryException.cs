namespace LogLens.Core.IO;

/// <summary>The path names a directory, not a file.</summary>
public sealed class PathIsDirectoryException(string path)
    : IOException($"'{path}' is a directory.")
{
    public string Path { get; } = path;
}
