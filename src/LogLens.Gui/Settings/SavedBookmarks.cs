using System.Security.Cryptography;

namespace LogLens.Gui.Settings;

/// <summary>The bookmarks of a file's plain view, kept for the next start: 0-based document lines, with the file's
/// length and a hash of its start when they were saved. They are given back only to the same file, or to that file
/// grown at the end (a log being written): its length is at least <see cref="Length"/> and its first
/// <see cref="HeadLength"/> bytes hash to <see cref="Head"/>.</summary>
public sealed record SavedBookmarks
{
    /// <summary>How many bytes of the start of the file are hashed.</summary>
    public const int MaxHeadLength = 4096;

    /// <summary>At most this many bookmarks are kept per file.</summary>
    public const int MaxLines = 10_000;

    public long Length { get; init; }
    /// <summary>SHA-256 (hex) of the first min(<see cref="Length"/>, <see cref="MaxHeadLength"/>) bytes.</summary>
    public string Head { get; init; } = "";
    public IReadOnlyList<long> Lines { get; init; } = [];

    private int HeadLength => (int)Math.Min(Length, MaxHeadLength);

    /// <summary>Any thread: the bookmarks <paramref name="lines"/> of the file at <paramref name="path"/> as it is now;
    /// null when the file cannot be read.</summary>
    public static SavedBookmarks? Capture(string path, IEnumerable<long> lines)
    {
        try
        {
            using var file = OpenShared(path);
            long length = file.Length;
            return new SavedBookmarks
            {
                Length = length,
                Head = HashHead(file, (int)Math.Min(length, MaxHeadLength)),
                Lines = lines.Where(l => l >= 0).Distinct().Order().Take(MaxLines).ToList(),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Any thread: true when the file at <paramref name="path"/> is the one these bookmarks were saved for (the
    /// same, or grown at the end).</summary>
    public bool Matches(string path)
    {
        try
        {
            using var file = OpenShared(path);
            return file.Length >= Length && HashHead(file, HeadLength) == Head;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Usable as read from the settings: a hash, a length and lines that make sense.</summary>
    internal bool IsValid => Length >= 0 && Head is { Length: 64 } && Lines is { Count: > 0 and <= MaxLines }
        && Lines.All(l => l >= 0);

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string HashHead(FileStream file, int count)
    {
        var buffer = new byte[count];
        file.ReadExactly(buffer);
        return Convert.ToHexString(SHA256.HashData(buffer));
    }
}
