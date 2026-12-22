using System.Text;

namespace LogLens.Core.Formatting;

/// <summary>A line of the source is longer than the reader's limit.</summary>
internal sealed class LineTooLongException : Exception
{
    public LineTooLongException() : base("a line is too long") { }
}

/// <summary>
/// A <see cref="TextReader"/> over <see cref="SourceText"/>: decodes its UTF-8 windows to chars, holding one window
/// and up to <see cref="KeepChars"/> chars before the read position, so a parser's read-ahead can be taken back
/// (<see cref="Seek"/>) and the line of a char found (<see cref="LinesBefore"/>, LFs only, as the line index).
/// Positions are absolute char indexes from the start of the source. Counts the chars since the last LF and throws
/// <see cref="LineTooLongException"/> past the line limit; observes the cancellation token at every window.
/// </summary>
internal sealed class SourceTextReader : TextReader
{
    /// <summary>Chars kept before the read position when the next window is read.</summary>
    internal const int KeepChars = 64 * 1024;

    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly SourceText _source;
    private readonly int _maxLineChars;
    private readonly CancellationToken _ct;
    private readonly Decoder _decoder = Utf8.GetDecoder();
    private char[] _chars = [];
    private int _position;
    private int _length;
    private long _base;          // absolute position of _chars[0]
    private int _markIndex;      // a _chars index whose line is known...
    private long _markLines;     // ...the LFs before it
    private long _lineChars;
    private bool _eof;

    public SourceTextReader(SourceText source, int maxLineChars, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _maxLineChars = maxLineChars;
        _ct = ct;
    }

    /// <summary>Called after each window is read.</summary>
    public Action? WindowRead { get; set; }

    /// <summary>The absolute position of the next char to read.</summary>
    public long Position => _base + _position;

    /// <summary>The first position still held (<see cref="Seek"/> and <see cref="LinesBefore"/> reach back to it).</summary>
    public long HeldStart => _base;

    /// <summary>The position just past the chars decoded so far.</summary>
    public long HeldEnd => _base + _length;

    public override int Peek() => Fill() ? _chars[_position] : -1;

    public override int Read() => Fill() ? _chars[_position++] : -1;

    public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

    public override int Read(Span<char> buffer)
    {
        if (buffer.IsEmpty || !Fill()) return 0;
        int n = Math.Min(buffer.Length, _length - _position);
        _chars.AsSpan(_position, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    /// <summary>Moves the read position to <paramref name="position"/>, between <see cref="HeldStart"/> and
    /// <see cref="HeldEnd"/>.</summary>
    public void Seek(long position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, _base);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position, HeldEnd);
        _position = (int)(position - _base);
    }

    /// <summary>The LFs before <paramref name="position"/> (held), i.e. its 0-based line. Cheap for nearby positions.</summary>
    public long LinesBefore(long position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, _base);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position, HeldEnd);
        int index = (int)(position - _base);
        if (index >= _markIndex) _markLines += _chars.AsSpan(_markIndex, index - _markIndex).Count('\n');
        else _markLines -= _chars.AsSpan(index, _markIndex - index).Count('\n');
        _markIndex = index;
        return _markLines;
    }

    /// <summary>The start of the line holding <paramref name="position"/> (held): just past the LF before it, or 0 at
    /// the start of the source; -1 when that LF is no longer held.</summary>
    public long LineStartOf(long position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, _base);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position, HeldEnd);
        int lf = _chars.AsSpan(0, (int)(position - _base)).LastIndexOf('\n');
        return lf >= 0 ? _base + lf + 1 : _base == 0 ? 0 : -1;
    }

    /// <summary>From <paramref name="from"/> (held; a line start unless <paramref name="skipFirstLine"/>), moves to the
    /// start of the next line that starts a YAML document (<c>---</c> then a space, a tab or the line end) and returns
    /// its position; -1 at the end of the source.</summary>
    public long SkipToDocumentStart(long from, bool skipFirstLine)
    {
        Seek(from);
        bool skip = skipFirstLine;
        while (true)
        {
            if (skip && !SkipLine()) return -1;
            skip = true;
            int n = Ensure(5);
            if (n == 0) return -1;
            if (IsDocumentStart(_chars.AsSpan(_position, n))) return Position;
        }
    }

    private static bool IsDocumentStart(ReadOnlySpan<char> s) =>
        s.StartsWith("---") && (s.Length == 3 || s[3] is ' ' or '\t' or '\n' || (s[3] == '\r' && (s.Length == 4 || s[4] == '\n')));

    /// <summary>Moves past the next LF; false at the end of the source.</summary>
    private bool SkipLine()
    {
        while (Fill())
        {
            int lf = _chars.AsSpan(_position, _length - _position).IndexOf('\n');
            if (lf >= 0)
            {
                _position += lf + 1;
                return true;
            }
            _position = _length;
        }
        return false;
    }

    /// <summary>Reads on until <paramref name="count"/> chars from the read position are held (or the source ends);
    /// the number held, at most <paramref name="count"/>.</summary>
    private int Ensure(int count)
    {
        while (_length - _position < count && !_eof)
            if (!ReadWindow()) _eof = true;
        return Math.Min(count, _length - _position);
    }

    private bool Fill()
    {
        while (_position >= _length)
        {
            if (_eof) return false;
            if (!ReadWindow())
            {
                _eof = true;
                return false;
            }
        }
        return true;
    }

    /// <summary>Appends the next window's chars, dropping those more than <see cref="KeepChars"/> before the read
    /// position; false at the end of the source.</summary>
    private bool ReadWindow()
    {
        _ct.ThrowIfCancellationRequested();
        if (!_source.ReadNext(_ct)) return false;
        ReadOnlySpan<byte> bytes = _source.Window.Span;
        int drop = Math.Max(0, Math.Min(_position, _length) - KeepChars);
        if (_markIndex < drop)
        {
            _markLines += _chars.AsSpan(_markIndex, drop - _markIndex).Count('\n');
            _markIndex = drop;
        }
        int kept = _length - drop;
        int max = kept + Utf8.GetMaxCharCount(bytes.Length);
        if (_chars.Length < max)
        {
            var chars = new char[max];
            _chars.AsSpan(drop, kept).CopyTo(chars);
            _chars = chars;
        }
        else _chars.AsSpan(drop, kept).CopyTo(_chars);
        int decoded = _decoder.GetChars(bytes, _chars.AsSpan(kept), flush: false);
        _base += drop;
        _position -= drop;
        _markIndex -= drop;
        _length = kept + decoded;
        CheckLines(_chars.AsSpan(kept, decoded));
        WindowRead?.Invoke();
        return true;
    }

    private void CheckLines(ReadOnlySpan<char> span)
    {
        while (!span.IsEmpty)
        {
            int lf = span.IndexOf('\n');
            if (lf < 0)
            {
                _lineChars += span.Length;
                span = [];
            }
            else
            {
                _lineChars += lf;
                span = span[(lf + 1)..];
                if (_lineChars > _maxLineChars) throw new LineTooLongException();
                _lineChars = 0;
            }
        }
        if (_lineChars > _maxLineChars) throw new LineTooLongException();
    }
}
