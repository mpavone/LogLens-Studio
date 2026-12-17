using System.Buffers.Binary;

namespace LogLens.Core.Formatting;

/// <summary>
/// Holds the formatted lines of one record in front of the real sink, so a record that fails can be dropped and
/// replaced by its error line and its unchanged source line. One reused buffer: once a record's buffered output
/// (lines plus a small header each) passes <c>limit</c> bytes it is written out and the rest of the record streams
/// straight through, so memory stays bounded; a later failure of such a record then keeps the partial output
/// (deferred edge case: only records formatting to more than the limit are affected).
/// Only the line calls are buffered; <see cref="BeginRecord"/>, <see cref="WriteError"/> and
/// <see cref="CopyRaw"/> go straight to the real sink.
/// </summary>
internal sealed class RecordBuffer(IFormatSink sink, int limit) : IFormatSink
{
    private const byte Line = 0, Part = 1, End = 2;
    private const int HeaderBytes = 1 + 4 + 8 + 4;

    private byte[] _bytes = new byte[Math.Min(limit, 64 * 1024) + HeaderBytes];
    private int _length;
    private bool _streaming = true;

    public long LinesWritten => sink.LinesWritten;

    /// <summary>Starts buffering a new record.</summary>
    public void Begin()
    {
        _length = 0;
        _streaming = false;
    }

    /// <summary>The record is complete: writes what is held.</summary>
    public void Commit()
    {
        Flush();
        _streaming = true;
    }

    /// <summary>The record failed: drops what is held (output already streamed stays).</summary>
    public void Discard()
    {
        _length = 0;
        _streaming = true;
    }

    public void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        if (_streaming) sink.WriteLine(utf8, depth, sourceOffset);
        else Hold(Line, utf8, depth, sourceOffset);
    }

    public void WriteLinePart(ReadOnlySpan<byte> utf8)
    {
        if (_streaming) sink.WriteLinePart(utf8);
        else Hold(Part, utf8, 0, 0);
    }

    public void EndLine(int depth, long sourceOffset)
    {
        if (_streaming) sink.EndLine(depth, sourceOffset);
        else Hold(End, [], depth, sourceOffset);
    }

    public void BeginRecord(long sourceLine) => sink.BeginRecord(sourceLine);

    public void WriteError(FormatError error, string formatName) => sink.WriteError(error, formatName);

    public void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset) => sink.CopyRaw(utf8, sourceOffset);

    private void Hold(byte kind, ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        int need = _length + HeaderBytes + utf8.Length;
        if (need > _bytes.Length) Array.Resize(ref _bytes, Math.Max(need, Math.Min(_bytes.Length * 2, limit + HeaderBytes)));
        Span<byte> entry = _bytes.AsSpan(_length);
        entry[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(entry[1..], depth);
        BinaryPrimitives.WriteInt64LittleEndian(entry[5..], sourceOffset);
        BinaryPrimitives.WriteInt32LittleEndian(entry[13..], utf8.Length);
        utf8.CopyTo(entry[HeaderBytes..]);
        _length = need;
        if (_length > limit)
        {
            Flush();
            _streaming = true;   // too big to hold: the rest of this record streams
        }
    }

    private void Flush()
    {
        int position = 0;
        while (position < _length)
        {
            ReadOnlySpan<byte> entry = _bytes.AsSpan(position);
            int depth = BinaryPrimitives.ReadInt32LittleEndian(entry[1..]);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(entry[5..]);
            int length = BinaryPrimitives.ReadInt32LittleEndian(entry[13..]);
            ReadOnlySpan<byte> utf8 = entry.Slice(HeaderBytes, length);
            switch (entry[0])
            {
                case Line: sink.WriteLine(utf8, depth, offset); break;
                case Part: sink.WriteLinePart(utf8); break;
                default: sink.EndLine(depth, offset); break;
            }
            position += HeaderBytes + length;
        }
        _length = 0;
    }
}
