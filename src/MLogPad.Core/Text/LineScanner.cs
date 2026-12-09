using System.Runtime.InteropServices;
using MLogPad.Core.IO;

namespace MLogPad.Core.Text;

/// <summary>
/// Fills a <see cref="LineIndex"/> with line-start offsets by scanning a byte source in large
/// buffers with a vectorized LF search. Incremental: each <see cref="Scan"/> continues from
/// <see cref="LineIndex.ScannedBytes"/>. Single writer of the index; not thread-safe.
/// </summary>
/// <remarks>
/// Line rules: the first line starts at the preamble end once data exists beyond it; a line
/// starts after each LF only once data exists beyond that LF (so a trailing LF adds no empty
/// line). CRLF is counted when the LF code unit is preceded by a CR code unit, even across
/// buffers and scans.
/// </remarks>
public sealed class LineScanner
{
    private readonly LineIndex _index;
    private readonly int _preamble;
    private readonly int _unitSize;
    private readonly bool _swapUnits; // UTF-16 file byte order differs from the machine's
    private readonly byte[] _buffer;

    private bool _firstLineAppended;
    private long _pendingStart = -1;
    private bool _prevWasCr;
    private long _lfCount;
    private long _crLfCount;

    public LineScanner(LineIndex index, DetectedEncoding encoding, int bufferSize = 1 << 20)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(encoding);
        _index = index;
        _preamble = encoding.PreambleLength;
        _unitSize = encoding.CodeUnitSize;
        _swapUnits = encoding.Kind switch
        {
            TextEncodingKind.Utf16LE => !BitConverter.IsLittleEndian,
            TextEncodingKind.Utf16BE => BitConverter.IsLittleEndian,
            _ => false,
        };
        int size = Math.Max(_unitSize, bufferSize - bufferSize % _unitSize);
        _buffer = GC.AllocateUninitializedArray<byte>(size);
    }

    /// <summary>
    /// Scans <c>[ScannedBytes, endOffset)</c>, with <paramref name="endOffset"/> rounded down to a
    /// code-unit boundary after the preamble. A short read ends the scan early. Commits and reports
    /// progress after every buffer; on cancellation the committed prefix stays consistent.
    /// </summary>
    public void Scan(IByteSource source, long endOffset, CancellationToken ct, Action<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (endOffset <= _preamble) return;
        endOffset -= (endOffset - _preamble) % _unitSize;

        long pos = Math.Max(_index.ScannedBytes, _preamble);
        while (pos < endOffset)
        {
            ct.ThrowIfCancellationRequested();

            int want = (int)Math.Min(_buffer.Length, endOffset - pos);
            int read = source.Read(pos, _buffer.AsSpan(0, want));
            read -= read % _unitSize;
            if (read <= 0) break;

            ProcessBuffer(_buffer.AsSpan(0, read), pos);
            pos += read;
            _index.Commit(pos, _lfCount, _crLfCount);
            progress?.Invoke(pos);

            if (read < want) break; // file shorter than expected: this is the new end
        }
    }

    /// <summary>Clears the index and all scanner state. Writer-side only.</summary>
    public void Reset()
    {
        _index.Clear();
        _firstLineAppended = false;
        _pendingStart = -1;
        _prevWasCr = false;
        _lfCount = 0;
        _crLfCount = 0;
    }

    private void ProcessBuffer(Span<byte> bytes, long bufferStart)
    {
        // Data now exists at bufferStart: emit any start that was waiting for it.
        if (!_firstLineAppended)
        {
            _index.Append(_preamble);
            _firstLineAppended = true;
        }
        if (_pendingStart >= 0)
        {
            _index.Append(_pendingStart);
            _pendingStart = -1;
        }

        if (_unitSize == 1)
        {
            ScanUnits<byte>(bytes, (byte)'\n', (byte)'\r', bufferStart);
        }
        else
        {
            ushort lf = _swapUnits ? (ushort)0x0A00 : (ushort)0x000A;
            ushort cr = _swapUnits ? (ushort)0x0D00 : (ushort)0x000D;
            ScanUnits(MemoryMarshal.Cast<byte, ushort>(bytes), lf, cr, bufferStart);
        }
    }

    private void ScanUnits<T>(ReadOnlySpan<T> units, T lf, T cr, long bufferStart)
        where T : unmanaged, IEquatable<T>
    {
        long lfCount = _lfCount, crLfCount = _crLfCount;
        int i = 0;
        while (true)
        {
            int hit = units[i..].IndexOf(lf); // vectorized
            if (hit < 0) break;
            int p = i + hit;
            lfCount++;
            if (p > 0 ? units[p - 1].Equals(cr) : _prevWasCr) crLfCount++;
            i = p + 1;
            long start = bufferStart + (long)i * _unitSize;
            if (i < units.Length) _index.Append(start);
            else { _pendingStart = start; break; }
        }
        _prevWasCr = units[^1].Equals(cr);
        _lfCount = lfCount;
        _crLfCount = crLfCount;
    }
}
