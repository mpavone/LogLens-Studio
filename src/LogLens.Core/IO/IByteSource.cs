namespace LogLens.Core.IO;

/// <summary>Random-access, read-only byte source.</summary>
public interface IByteSource
{
    long Length { get; }

    /// <summary>Reads up to <c>destination.Length</c> bytes at <paramref name="offset"/>.
    /// Returns bytes read: 0 at/after EOF, fewer than requested near EOF. Never throws for offset ≥ Length.</summary>
    int Read(long offset, Span<byte> destination);
}
