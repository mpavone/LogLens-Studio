namespace LogLens.Core.Documents;

/// <summary>Whether a document looks like a binary file rather than text.</summary>
public static class BinaryCheck
{
    /// <summary>A NUL byte in this many leading bytes marks a (single-byte or UTF-8) file as binary.</summary>
    public const int SampleBytes = 64 * 1024;

    /// <summary>True when the first <see cref="SampleBytes"/> contain a NUL byte; UTF-16 documents are never binary
    /// (their text is full of NUL bytes).</summary>
    public static bool LooksBinary(LogDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Encoding.CodeUnitSize != 1) return false;
        var sample = new byte[(int)Math.Min(doc.ByteLength, SampleBytes)];
        int read = doc.ReadBytes(0, sample);
        return sample.AsSpan(0, read).Contains((byte)0);
    }
}
