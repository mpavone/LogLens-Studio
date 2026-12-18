using System.Runtime.InteropServices;
using LogLens.Core.Text;

namespace LogLens.Core.Csv;

/// <summary>Receives record boundaries from a <see cref="CsvScanner"/>, in order.</summary>
internal interface ICsvRecordSink
{
    /// <summary>A record starts at <paramref name="offset"/> (byte offset); data exists there.</summary>
    void RecordStart(long offset);

    /// <summary>
    /// The open record ends; the next one would start at <paramref name="nextStart"/> (after the LF, or the end of
    /// data). <paramref name="malformed"/> marks a record cut at its first LF by the size limits.
    /// </summary>
    void RecordEnd(long nextStart, int fieldCount, bool malformed);
}

/// <summary>
/// Finds CSV record boundaries in raw bytes, quote-aware (RFC 4180): a quote opens a quoted field only at the start
/// of a field, <c>""</c> inside it is an escaped quote, and delimiters and line breaks inside it are data. Incremental
/// and single-threaded: state is carried from one <see cref="Scan"/> call to the next. No object per record.
/// </summary>
/// <remarks>
/// Code units are 1 byte (UTF-8, single-byte) or 2 bytes (UTF-16 LE/BE); delimiter, quote and LF are compared as
/// code units. An LF outside quotes ends a record (a CR before it is part of the terminator and needs no handling
/// here); the next record starts only once data exists beyond the LF, as in <see cref="LineScanner"/>. A quoted field
/// still open after <see cref="MaxQuotedFieldBytes"/>, or a record longer than <see cref="MaxRecordBytes"/>, makes the
/// record malformed: it ends at the first LF after its start and scanning restarts there with fresh state. When that
/// LF lies before the bytes of the current call, <see cref="ResumeOffset"/> moves back to it and the caller re-reads
/// from there; when it is not seen yet, the scanner keeps looking for it in later calls.
/// </remarks>
internal sealed class CsvScanner
{
    public const int MaxQuotedFieldBytes = 1 << 20;
    public const int MaxRecordBytes = 16 << 20;

    private enum Mode : byte
    {
        Normal,      // outside quotes
        InQuotes,    // inside a quoted field
        QuoteSeen,   // inside a quoted field, the last unit was a quote: "" (escaped) or closing
        SeekLf,      // malformed record whose first LF is not seen yet
    }

    private readonly int _preamble;
    private readonly int _unitSize;
    private readonly bool _quoteEnabled;
    private readonly byte _lf8, _delim8, _quote8;
    private readonly ushort _lf16, _delim16, _quote16;

    private long _resume;
    private long _recordStart;
    private bool _recordOpen;
    private int _fieldCount;
    private bool _fieldStart;
    private Mode _mode;
    private long _quoteStart;
    private long _firstLfNext;     // offset after the record's first LF (seen inside quotes), or -1
    private int _fieldsAtFirstLf;
    private bool _hasCarry;        // UTF-16: odd trailing byte of the previous call
    private byte _carry;

    public CsvScanner(CsvDialect dialect, DetectedEncoding encoding)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        ArgumentNullException.ThrowIfNull(encoding);
        _preamble = encoding.PreambleLength;
        _unitSize = encoding.CodeUnitSize;
        _quoteEnabled = dialect.Quote != CsvDialect.NoQuote;

        char maxChar = _unitSize == 1 ? '\x7F' : '￿';
        if (dialect.Delimiter is '\n' or '\r' or CsvDialect.NoQuote || dialect.Delimiter > maxChar || char.IsSurrogate(dialect.Delimiter))
            throw new ArgumentException($"Delimiter U+{(int)dialect.Delimiter:X4} is not supported for this encoding.", nameof(dialect));
        if (_quoteEnabled && (dialect.Quote is '\n' or '\r' || dialect.Quote == dialect.Delimiter || dialect.Quote > maxChar || char.IsSurrogate(dialect.Quote)))
            throw new ArgumentException($"Quote U+{(int)dialect.Quote:X4} is not supported for this encoding.", nameof(dialect));

        _lf8 = (byte)'\n';
        _delim8 = (byte)dialect.Delimiter;
        _quote8 = (byte)dialect.Quote;
        bool swap = encoding.Kind switch
        {
            TextEncodingKind.Utf16LE => !BitConverter.IsLittleEndian,
            TextEncodingKind.Utf16BE => BitConverter.IsLittleEndian,
            _ => false,
        };
        _lf16 = Unit('\n', swap);
        _delim16 = Unit(dialect.Delimiter, swap);
        _quote16 = Unit(dialect.Quote, swap);
        Reset(0);
    }

    private static ushort Unit(char c, bool swap) => swap ? (ushort)((c >> 8) | (c << 8)) : c;

    /// <summary>
    /// Where the next <see cref="Scan"/> call must start. Equal to the end of the bytes seen so far, except after a
    /// malformed-record recovery that must re-read bytes from an earlier call.
    /// </summary>
    public long ResumeOffset => _resume;

    /// <summary>Drops all state; the next record starts at <paramref name="startOffset"/> (never inside the preamble).</summary>
    public void Reset(long startOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startOffset);
        _resume = startOffset;
        _hasCarry = false;
        StartRecord(Math.Max(startOffset, _preamble));
    }

    /// <summary>
    /// Scans <paramref name="bytes"/>, which start at <paramref name="baseOffset"/> (must equal
    /// <see cref="ResumeOffset"/>). <paramref name="final"/> means end of data: the open record is closed. If the call
    /// leaves <see cref="ResumeOffset"/> below its end, the rest of the bytes were not used (and <paramref name="final"/>
    /// was not applied): call again from <see cref="ResumeOffset"/>.
    /// </summary>
    public void Scan(ReadOnlySpan<byte> bytes, long baseOffset, ICsvRecordSink sink, bool final)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (baseOffset != _resume)
            throw new ArgumentException($"Scan must continue at {_resume}, not {baseOffset}.", nameof(baseOffset));

        long end = baseOffset + bytes.Length;
        _resume = end;
        if (baseOffset < _preamble)
        {
            int skip = (int)Math.Min(bytes.Length, _preamble - baseOffset);
            bytes = bytes[skip..];
            baseOffset += skip;
        }

        bool completed = _unitSize == 1
            ? ScanUnits(bytes, baseOffset, sink, _lf8, _delim8, _quote8)
            : ScanWide(bytes, baseOffset, sink);
        if (!completed) return; // malformed recovery: _resume moved back

        if (final)
        {
            if (_hasCarry && !_recordOpen)
            {
                // A lone trailing byte of a 2-byte encoding is still data of the last record.
                sink.RecordStart(_recordStart);
                _recordOpen = true;
            }
            _hasCarry = false;
            if (_recordOpen) EndRecord(sink, end, _fieldCount, _mode == Mode.SeekLf);
        }
    }

    private bool ScanWide(ReadOnlySpan<byte> bytes, long baseOffset, ICsvRecordSink sink)
    {
        if (bytes.IsEmpty) return true;
        if (_hasCarry)
        {
            Span<byte> pair = [_carry, bytes[0]];
            _hasCarry = false;
            if (!ScanUnits(MemoryMarshal.Cast<byte, ushort>(pair), baseOffset - 1, sink, _lf16, _delim16, _quote16)) return false;
            bytes = bytes[1..];
            baseOffset++;
        }
        int even = bytes.Length & ~1;
        if (!ScanUnits(MemoryMarshal.Cast<byte, ushort>(bytes[..even]), baseOffset, sink, _lf16, _delim16, _quote16)) return false;
        if (even < bytes.Length)
        {
            _carry = bytes[even];
            _hasCarry = true;
        }
        return true;
    }

    /// <summary>Returns false when a malformed record ended before <paramref name="baseOffset"/> (re-read needed).</summary>
    private bool ScanUnits<T>(ReadOnlySpan<T> units, long baseOffset, ICsvRecordSink sink, T lf, T delim, T quote)
        where T : unmanaged, IEquatable<T>
    {
        int unit = _unitSize;
        int n = units.Length;
        int i = 0;
        while (i < n)
        {
            if (!_recordOpen)
            {
                sink.RecordStart(_recordStart);
                _recordOpen = true;
            }

            switch (_mode)
            {
                case Mode.Normal:
                {
                    ReadOnlySpan<T> rest = units[i..];
                    int hit = _quoteEnabled ? rest.IndexOfAny(lf, quote) : rest.IndexOf(lf);
                    int p = hit < 0 ? n : i + hit;
                    // Quotes not at a field start are literal, so between hits only delimiters matter.
                    bool fieldStart = _fieldStart;
                    if (p > i)
                    {
                        ReadOnlySpan<T> seg = units[i..p];
                        _fieldCount += seg.Count(delim);
                        fieldStart = seg[^1].Equals(delim);
                    }
                    long at = baseOffset + (long)p * unit;
                    if (at - _recordStart > MaxRecordBytes)
                    {
                        if (!Malformed(sink, baseOffset, p, ref i)) return false;
                        break;
                    }
                    if (hit < 0)
                    {
                        _fieldStart = fieldStart;
                        return true;
                    }
                    i = p + 1;
                    if (units[p].Equals(lf))
                    {
                        EndRecord(sink, at + unit, _fieldCount, malformed: false);
                    }
                    else if (fieldStart)
                    {
                        _mode = Mode.InQuotes;
                        _quoteStart = at;
                    }
                    else
                    {
                        _fieldStart = false; // literal quote inside a field
                    }
                    break;
                }

                case Mode.InQuotes:
                {
                    ReadOnlySpan<T> rest = units[i..];
                    int hit = _firstLfNext < 0 ? rest.IndexOfAny(quote, lf) : rest.IndexOf(quote);
                    int p = hit < 0 ? n : i + hit;
                    long at = baseOffset + (long)p * unit;
                    if (at - _quoteStart > MaxQuotedFieldBytes || at - _recordStart > MaxRecordBytes)
                    {
                        if (!Malformed(sink, baseOffset, p, ref i)) return false;
                        break;
                    }
                    if (hit < 0) return true;
                    i = p + 1;
                    if (units[p].Equals(lf))
                    {
                        _firstLfNext = at + unit;
                        _fieldsAtFirstLf = _fieldCount;
                    }
                    else
                    {
                        _mode = Mode.QuoteSeen;
                    }
                    break;
                }

                case Mode.QuoteSeen:
                    if (units[i].Equals(quote))
                    {
                        _mode = Mode.InQuotes; // "" is an escaped quote
                        i++;
                    }
                    else
                    {
                        _mode = Mode.Normal;   // closing quote; text after it is literal
                        _fieldStart = false;
                    }
                    break;

                default: // Mode.SeekLf
                {
                    int hit = units[i..].IndexOf(lf);
                    if (hit < 0) return true;
                    int p = i + hit;
                    EndRecord(sink, baseOffset + (long)(p + 1) * unit, _fieldCount, malformed: true);
                    i = p + 1;
                    break;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// The open record broke a limit while scanning at unit <paramref name="p"/>: end it at its first LF. Returns false
    /// when that LF lies before <paramref name="baseOffset"/>, so the caller must re-read from <see cref="ResumeOffset"/>.
    /// </summary>
    private bool Malformed(ICsvRecordSink sink, long baseOffset, int p, ref int i)
    {
        if (_firstLfNext < 0)
        {
            // Every unit before p was checked for LF: keep looking from p, in this call or later ones.
            _mode = Mode.SeekLf;
            i = p;
            return true;
        }

        long next = _firstLfNext;
        EndRecord(sink, next, _fieldsAtFirstLf, malformed: true);
        if (next < baseOffset)
        {
            _resume = next;
            _hasCarry = false;
            return false;
        }
        i = (int)((next - baseOffset) / _unitSize);
        return true;
    }

    private void EndRecord(ICsvRecordSink sink, long nextStart, int fieldCount, bool malformed)
    {
        sink.RecordEnd(nextStart, fieldCount, malformed);
        StartRecord(nextStart);
    }

    private void StartRecord(long start)
    {
        _recordStart = start;
        _recordOpen = false;
        _fieldCount = 1;
        _fieldStart = true;
        _mode = Mode.Normal;
        _quoteStart = -1;
        _firstLfNext = -1;
        _fieldsAtFirstLf = 0;
    }
}
