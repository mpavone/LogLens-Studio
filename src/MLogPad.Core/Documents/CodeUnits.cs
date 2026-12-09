using System.Runtime.InteropServices;
using MLogPad.Core.Text;

namespace MLogPad.Core.Documents;

/// <summary>Code-unit level helpers for an encoding: terminator search and code-point-safe cuts.</summary>
internal sealed class CodeUnits
{
    private readonly TextEncodingKind _kind;
    private readonly bool _bigEndianUnits;

    public CodeUnits(DetectedEncoding encoding)
    {
        _kind = encoding.Kind;
        Size = encoding.CodeUnitSize;
        _bigEndianUnits = _kind == TextEncodingKind.Utf16BE;
    }

    public int Size { get; }

    /// <summary>Index (a multiple of <see cref="Size"/>) of the first LF code unit, or -1.
    /// A trailing partial code unit is ignored.</summary>
    public int IndexOfLf(ReadOnlySpan<byte> bytes)
    {
        if (Size == 1) return bytes.IndexOf((byte)'\n');
        var units = MemoryMarshal.Cast<byte, ushort>(bytes[..(bytes.Length & ~1)]);
        ushort lf = _bigEndianUnits == BitConverter.IsLittleEndian ? (ushort)0x0A00 : (ushort)0x000A;
        int i = units.IndexOf(lf); // vectorized
        return i < 0 ? -1 : i * 2;
    }

    /// <summary>Index (a multiple of <see cref="Size"/>) of the last LF code unit, or -1.
    /// A trailing partial code unit is ignored.</summary>
    public int LastIndexOfLf(ReadOnlySpan<byte> bytes)
    {
        if (Size == 1) return bytes.LastIndexOf((byte)'\n');
        var units = MemoryMarshal.Cast<byte, ushort>(bytes[..(bytes.Length & ~1)]);
        ushort lf = _bigEndianUnits == BitConverter.IsLittleEndian ? (ushort)0x0A00 : (ushort)0x000A;
        int i = units.LastIndexOf(lf); // vectorized
        return i < 0 ? -1 : i * 2;
    }

    /// <summary>True when the code unit at <paramref name="pos"/> is the ASCII character <paramref name="c"/>.</summary>
    public bool IsUnit(ReadOnlySpan<byte> bytes, int pos, char c)
    {
        if (pos < 0 || pos + Size > bytes.Length) return false;
        if (Size == 1) return bytes[pos] == c;
        return _bigEndianUnits
            ? bytes[pos] == 0 && bytes[pos + 1] == c
            : bytes[pos] == c && bytes[pos + 1] == 0;
    }

    /// <summary>Largest length ≤ <paramref name="length"/> that does not end inside a code point.</summary>
    public int TrimToCodePoint(ReadOnlySpan<byte> bytes, int length)
    {
        if (Size == 2)
        {
            length &= ~1;
            if (length < 2) return length;
            int hi = _bigEndianUnits ? bytes[length - 2] : bytes[length - 1];
            return hi is >= 0xD8 and <= 0xDB ? length - 2 : length; // dangling high surrogate
        }
        if (_kind is not (TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom)) return length;

        int i = length - 1;
        int continuations = 0;
        while (i >= 0 && continuations < 3 && (bytes[i] & 0xC0) == 0x80) { i--; continuations++; }
        if (i < 0) return length;
        byte lead = bytes[i];
        int need = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
        return need > length - i ? i : length;
    }
}
