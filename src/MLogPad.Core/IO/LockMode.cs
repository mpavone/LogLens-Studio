namespace MLogPad.Core.IO;

/// <summary>
/// How a <see cref="FileSource"/> reads the underlying file (its read mode). MLogPad never locks a file: other
/// programs may always write, rename and delete it. See docs/locking.md.
/// </summary>
public enum LockMode
{
    /// <summary>No handle held; each read opens and closes the file.</summary>
    Detached,
    /// <summary>Handle held with FileShare.ReadWrite | Delete (the default).</summary>
    None,
}
