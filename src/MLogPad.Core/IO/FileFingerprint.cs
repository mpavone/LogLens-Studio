using System.IO.Hashing;

namespace MLogPad.Core.IO;

/// <summary>Cheap identity of a file: a hash of its first bytes.</summary>
public readonly record struct FileFingerprint(int SampleLength, ulong Hash)
{
    public const int SampleSize = 4096;

    /// <summary>Hashes the first <c>min(maxLength, Length)</c> bytes of <paramref name="s"/>.</summary>
    public static FileFingerprint Compute(IByteSource s, int maxLength = SampleSize)
    {
        var want = (int)Math.Min(Math.Max(maxLength, 0), s.Length);
        var buffer = new byte[want];
        var total = 0;
        while (total < want)
        {
            var n = s.Read(total, buffer.AsSpan(total));
            if (n == 0) break;
            total += n;
        }
        return new FileFingerprint(total, XxHash3.HashToUInt64(buffer.AsSpan(0, total)));
    }
}
