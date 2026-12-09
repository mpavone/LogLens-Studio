namespace MLogPad.Core.IO;

/// <summary>How a <see cref="FileSource"/> holds the underlying file. See docs/locking.md.</summary>
public enum LockMode
{
    /// <summary>No handle held; each read opens and closes the file.</summary>
    Detached,
    /// <summary>Handle held with FileShare.ReadWrite | Delete.</summary>
    None,
    /// <summary>Handle held with FileShare.Read (others may not write).</summary>
    Write,
    /// <summary>Handle held with FileShare.None.</summary>
    Exclusive,
}
