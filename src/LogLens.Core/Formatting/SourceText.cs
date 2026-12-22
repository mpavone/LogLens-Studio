using System.Diagnostics;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;

namespace LogLens.Core.Formatting;

/// <summary>
/// Reads a source as UTF-8 in windows of up to <see cref="WindowBytes"/> source bytes: a document from byte
/// <c>start</c> (the encoding's preamble is skipped), or UTF-8 held in memory (a BOM is skipped). UTF-8 passes
/// through unchanged and every byte keeps its exact source offset (<see cref="ExactOffsets"/>); other encodings are
/// transcoded per window and every byte maps to the source offset of its window start. Counts the LFs read, so a
/// formatter knows the source line of any byte without the line index. Reads only through
/// <see cref="ITextDocument.ReadBytes"/>, so it works while the document is still indexing; a growing document is
/// read up to its length at the time each window is read.
/// </summary>
public sealed class SourceText
{
    public const int WindowBytes = 1 << 20;

    private const int MaxCarryBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly ITextDocument? _document;
    private readonly ReadOnlyMemory<byte> _memory;
    private readonly byte[]? _raw;
    private readonly Decoder? _decoder;
    private readonly Encoder? _encoder;
    private readonly char[]? _chars;
    private readonly byte[]? _utf8;
    private long _next;              // source offset of the next byte to read
    private long _linesBefore;       // LFs in the windows before the current one
    private bool _flushed;           // transcoding: the decoder's final flush is done
    private bool _memoryRead;

    /// <summary>Reads <paramref name="document"/> from byte <paramref name="start"/> (at least past its preamble).</summary>
    public SourceText(ITextDocument document, long start = 0)
        : this(document, start, WindowBytes)
    {
    }

    /// <summary>Test seam: windows of <paramref name="windowBytes"/> source bytes.</summary>
    internal SourceText(ITextDocument document, long start, int windowBytes)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowBytes);
        _document = document;
        DetectedEncoding encoding = document.Encoding;
        _next = Math.Max(start, encoding.PreambleLength);
        _raw = new byte[windowBytes];
        ExactOffsets = encoding.Kind is TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom;
        if (!ExactOffsets)
        {
            _decoder = encoding.Encoding.GetDecoder();
            _encoder = Utf8.GetEncoder();
            _chars = new char[encoding.Encoding.GetMaxCharCount(windowBytes)];
            _utf8 = new byte[Utf8.GetMaxByteCount(_chars.Length)];
        }
    }

    private SourceText(ReadOnlyMemory<byte> utf8)
    {
        _memory = utf8;
        _next = utf8.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        ExactOffsets = true;
    }

    /// <summary>UTF-8 held in memory; offsets are indexes into <paramref name="utf8"/>.</summary>
    public static SourceText FromUtf8(ReadOnlyMemory<byte> utf8) => new(utf8);

    /// <summary>The current window (UTF-8); empty before the first <see cref="ReadNext"/>.</summary>
    public ReadOnlyMemory<byte> Window { get; private set; }

    /// <summary>Source offset of <c>Window[0]</c>.</summary>
    public long WindowOffset { get; private set; }

    /// <summary>Source offset just past the bytes read so far.</summary>
    public long EndOffset => _next;

    /// <summary>Source offset the reads stop at even when the document is longer (a growing document is read only
    /// up to a complete line, for example); unlimited by default.</summary>
    internal long ReadLimit { get; set; } = long.MaxValue;

    /// <summary>A UTF-8 source is read only up to the end of its last complete line (an LF): a partial last line, which
    /// a growing document may still complete, is left for a later read. Other encodings are read to the end.</summary>
    internal bool CompleteLinesOnly { get; set; }

    /// <summary>True when the source is UTF-8 and every window byte maps to its exact source offset.</summary>
    public bool ExactOffsets { get; }

    /// <summary>Fraction of the source read so far.</summary>
    public double Progress
    {
        get
        {
            long length = _document?.ByteLength ?? _memory.Length;
            return length <= 0 ? 1 : Math.Clamp((double)_next / length, 0, 1);
        }
    }

    /// <summary>The source offset of <c>Window[index]</c> (its window start for transcoded sources).</summary>
    public long SourceOffsetAt(int index) => ExactOffsets ? WindowOffset + index : WindowOffset;

    /// <summary>The number of LFs before <c>Window[index]</c>, i.e. its 0-based source line.</summary>
    public long LinesBefore(int index) => _linesBefore + Window.Span[..index].Count((byte)'\n');

    /// <summary>Moves to the next window; false at the end of the source.</summary>
    public bool ReadNext(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _linesBefore += Window.Span.Count((byte)'\n');
        Window = ReadOnlyMemory<byte>.Empty;
        WindowOffset = _next;

        if (_document is null)
        {
            if (_memoryRead) return false;
            _memoryRead = true;
            Window = _memory[(int)_next..];
            _next = _memory.Length;
            return !Window.IsEmpty;
        }

        while (true)
        {
            int read = ReadRaw();
            if (ExactOffsets)
            {
                Window = _raw.AsMemory(0, read);
                return read > 0;
            }
            bool last = read == 0;
            if (last && _flushed) return false;
            _flushed = last;
            int chars = _decoder!.GetChars(_raw.AsSpan(0, read), _chars, flush: last);
            int bytes = _encoder!.GetBytes(_chars.AsSpan(0, chars), _utf8, flush: last);
            Window = _utf8.AsMemory(0, bytes);
            if (bytes > 0) return true;
            if (last) return false;
            // Half a code unit decodes to nothing yet: read on, keeping this window's offset.
        }
    }

    /// <summary>Copies the rest of the source, from <c>Window[index]</c> to the end, into <paramref name="sink"/>
    /// unchanged: <see cref="IFormatSink.CopyRaw"/> chunks end just after an LF (except the last); a line too long
    /// to hold goes out in <see cref="IFormatSink.WriteLinePart"/> pieces.</summary>
    public void CopyRestTo(IFormatSink sink, int index, CancellationToken ct = default) =>
        Copy(sink, [], 0, index, oneLine: false, ct);

    /// <summary>Like <see cref="CopyRestTo(IFormatSink, int, CancellationToken)"/>, after <paramref name="carry"/>:
    /// bytes read in earlier windows that come just before <c>Window[index]</c> (no LF in them), at source offset
    /// <paramref name="carryOffset"/>.</summary>
    internal void CopyRestTo(IFormatSink sink, ReadOnlySpan<byte> carry, long carryOffset, int index,
        CancellationToken ct = default) =>
        Copy(sink, carry, carryOffset, index, oneLine: false, ct);

    /// <summary>Like <see cref="CopyRestTo"/>, but stops just after the first LF from <c>Window[index]</c> on
    /// (reading further windows as needed), so exactly one line is copied.</summary>
    internal void CopyLineTo(IFormatSink sink, int index, CancellationToken ct = default) =>
        Copy(sink, [], 0, index, oneLine: true, ct);

    private void Copy(IFormatSink sink, ReadOnlySpan<byte> held, long heldOffset, int index, bool oneLine,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Debug.Assert(!held.Contains((byte)'\n'), "a carry holds no LF");
        var carry = new RestLine(sink);
        if (!held.IsEmpty) carry.Append(held, heldOffset);
        ReadOnlySpan<byte> span = Window.Span[index..];
        int position = index;
        while (true)
        {
            while (!span.IsEmpty)
            {
                int lf = span.IndexOf((byte)'\n');
                if (lf < 0)
                {
                    carry.Append(span, SourceOffsetAt(position));
                    break;
                }
                if (!carry.IsEmpty)
                {
                    carry.Append(span[..lf], SourceOffsetAt(position));   // the content only, never its LF
                    carry.End(terminated: true);
                    if (oneLine) return;
                    span = span[(lf + 1)..];
                    position += lf + 1;
                    continue;
                }
                // Whole lines: one chunk for exact offsets, one line at a time otherwise (each at its window offset).
                int end = ExactOffsets && !oneLine ? span.LastIndexOf((byte)'\n') + 1 : lf + 1;
                sink.CopyRaw(span[..end], SourceOffsetAt(position));
                if (oneLine) return;
                span = span[end..];
                position += end;
            }
            if (!ReadNext(ct)) break;
            span = Window.Span;
            position = 0;
        }
        carry.End(terminated: false);
    }

    private int ReadRaw()
    {
        long length = Math.Min(_document!.ByteLength, ReadLimit);
        int want = (int)Math.Min(_raw!.Length, Math.Max(0, length - _next));
        int read = 0;
        while (read < want)
        {
            int n = _document.ReadBytes(_next + read, _raw.AsSpan(read, want - read));
            if (n <= 0) break;
            read += n;
        }
        if (CompleteLinesOnly && ExactOffsets && read > 0 && _next + read >= length)
            read = _raw.AsSpan(0, read).LastIndexOf((byte)'\n') + 1;   // 0 when no LF: the partial line waits
        _next += read;
        return read;
    }

    /// <summary>A partial line of the copied rest (its content only, never an LF): held up to
    /// <see cref="MaxCarryBytes"/>, then written in pieces, keeping a trailing CR back since it may precede the LF.</summary>
    private sealed class RestLine(IFormatSink sink)
    {
        private readonly MemoryStream _bytes = new();
        private long _offset;
        private bool _parts;

        public bool IsEmpty => _bytes.Length == 0 && !_parts;

        public void Append(ReadOnlySpan<byte> content, long offset)
        {
            if (IsEmpty) _offset = offset;
            _bytes.Write(content);
            if (_bytes.Length <= MaxCarryBytes) return;
            ReadOnlySpan<byte> held = _bytes.GetBuffer().AsSpan(0, (int)_bytes.Length);
            bool cr = held[^1] == (byte)'\r';
            sink.WriteLinePart(cr ? held[..^1] : held);
            _parts = true;
            _bytes.SetLength(0);
            if (cr) _bytes.WriteByte((byte)'\r');
        }

        /// <summary>Writes the held line and starts a new one. <paramref name="terminated"/>: the source line ended
        /// with an LF, so one CR before it is dropped; otherwise this is the source's unterminated last line.</summary>
        public void End(bool terminated)
        {
            if (IsEmpty) return;
            int length = (int)_bytes.Length;
            if (terminated && length > 0 && _bytes.GetBuffer()[length - 1] == (byte)'\r') length--;
            if (_parts)
            {
                sink.WriteLinePart(_bytes.GetBuffer().AsSpan(0, length));
                sink.EndLine(0, _offset);
            }
            else
            {
                _bytes.SetLength(length);
                if (terminated) _bytes.WriteByte((byte)'\n');   // a CopyRaw chunk ends just after its LF
                sink.CopyRaw(_bytes.GetBuffer().AsSpan(0, (int)_bytes.Length), _offset);
            }
            _bytes.SetLength(0);
            _parts = false;
        }
    }
}
