namespace LogLens.Core.Formatting;

/// <summary>What a finished JSON or XML copy was made from: the source file as it was, the format and the indent.</summary>
internal sealed record CopyKey(string SourcePath, long Length, DateTime LastWriteUtc, DocumentFormat Format, int Indent)
{
    /// <summary>The key of <paramref name="sourcePath"/> as it is on disk now (length -1 when it cannot be read).</summary>
    public static CopyKey Of(string sourcePath, DocumentFormat format, int indent)
    {
        string full = Path.GetFullPath(sourcePath);
        var (length, lastWrite) = Stat(full);
        return new CopyKey(full, length, lastWrite, format, indent);
    }

    /// <summary>The source file differs from this key now (changed, replaced or gone).</summary>
    public bool SourceChanged() => Stat(SourcePath) != (Length, LastWriteUtc);

    private static (long Length, DateTime LastWriteUtc) Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1, DateTime.MinValue);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (-1, DateTime.MinValue);
        }
    }
}

/// <summary>A finished copy kept for reuse, with what its session knew about it.</summary>
internal sealed record CachedCopy(CopyKey Key, string CopyPath, PositionMap Positions, IReadOnlyList<FormatError> Errors,
    long ErrorCount, bool HasComments);

/// <summary>
/// Finished JSON and XML copies kept after their formatted view closed, so that switching it on again reuses them.
/// At most one copy per source path (the latest); process-wide and thread-safe. A kept copy is deleted when its tab
/// closes, when the feature is switched off (<see cref="FormattingSession.DiscardKeptCopy"/>,
/// <see cref="FormattingSession.DiscardKeptCopies"/>) and when the process exits.
/// </summary>
internal static class FormattedCopyCache
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, CachedCopy> Copies = new(StringComparer.Ordinal);

    static FormattedCopyCache() => AppDomain.CurrentDomain.ProcessExit += (_, _) => Clear();

    /// <summary>Keeps <paramref name="copy"/>, replacing (and deleting) the copy kept for the same source.</summary>
    public static void Put(CachedCopy copy)
    {
        CachedCopy? replaced;
        lock (Gate)
        {
            Copies.TryGetValue(copy.Key.SourcePath, out replaced);
            Copies[copy.Key.SourcePath] = copy;
        }
        if (replaced is not null && replaced.CopyPath != copy.CopyPath) DeleteFiles(replaced.CopyPath);
    }

    /// <summary>Removes the copy kept for the key's source and returns it when it matches the key and its files still
    /// exist; otherwise deletes it and returns null.</summary>
    public static CachedCopy? Take(CopyKey key)
    {
        CachedCopy? copy;
        lock (Gate)
        {
            if (!Copies.Remove(key.SourcePath, out copy)) return null;
        }
        if (copy.Key == key && File.Exists(copy.CopyPath) && File.Exists(copy.CopyPath + ".depth")) return copy;
        DeleteFiles(copy.CopyPath);
        return null;
    }

    /// <summary>Forgets the copy kept for <paramref name="sourcePath"/> (a full path) and deletes its files.</summary>
    public static void Remove(string sourcePath)
    {
        CachedCopy? copy;
        lock (Gate)
        {
            if (!Copies.Remove(sourcePath, out copy)) return;
        }
        DeleteFiles(copy.CopyPath);
    }

    /// <summary>Forgets every kept copy and deletes its files (feature off, process exit; tests).</summary>
    internal static void Clear()
    {
        CachedCopy[] all;
        lock (Gate)
        {
            all = [.. Copies.Values];
            Copies.Clear();
        }
        foreach (var copy in all) DeleteFiles(copy.CopyPath);
    }

    /// <summary>Deletes a copy and its .depth and .offsets files; a failure is ignored (stale cleanup removes them later).</summary>
    internal static void DeleteFiles(string copyPath)
    {
        foreach (string file in (string[])[copyPath, copyPath + ".depth", copyPath + ".offsets"])
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
