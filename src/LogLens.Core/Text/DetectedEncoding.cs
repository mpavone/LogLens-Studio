using System.Text;

namespace LogLens.Core.Text;

public enum TextEncodingKind { Utf8, Utf8Bom, Utf16LE, Utf16BE, SingleByte }

/// <summary>
/// A detected or user-chosen encoding. <see cref="Encoding"/> never emits a preamble and
/// replaces invalid input with U+FFFD.
/// </summary>
public sealed record DetectedEncoding(TextEncodingKind Kind, Encoding Encoding, int PreambleLength)
{
    public int CodeUnitSize => Kind is TextEncodingKind.Utf16LE or TextEncodingKind.Utf16BE ? 2 : 1;
}
