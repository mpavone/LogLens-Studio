using System.Text;

namespace LogLens.Core.Formatting;

/// <summary>A line of the source is longer than the reader's limit.</summary>
internal sealed class LineTooLongException : Exception
{
    public LineTooLongException() : base("a line is too long") { }
}

/// <summary>
/// A <see cref="TextReader"/> over <see cref="SourceText"/>: decodes its UTF-8 windows to chars, holding one window
/// at a time. Counts the chars since the last LF and throws <see cref="LineTooLongException"/> past
/// <see cref="MaxLineChars"/>; observes the cancellation token at every window.
/// </summary>
internal sealed class SourceTextReader : TextReader
{
    private readonly SourceText _source;
    private readonly int _maxLineChars;
    private readonly CancellationToken _ct;
    private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
    private char[] _chars = [];
    private int _position;
    private int _length;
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

    private bool Fill()
    {
        while (_position >= _length)
        {
            if (_eof) return false;
            _ct.ThrowIfCancellationRequested();
            if (!_source.ReadNext(_ct))
            {
                _eof = true;
                return false;
            }
            ReadOnlySpan<byte> bytes = _source.Window.Span;
            int max = _decoder.GetCharCount(bytes, flush: false) + 1;
            if (_chars.Length < max) _chars = new char[max];
            _length = _decoder.GetChars(bytes, _chars, flush: false);
            _position = 0;
            CheckLines();
            WindowRead?.Invoke();
        }
        return true;
    }

    private void CheckLines()
    {
        ReadOnlySpan<char> span = _chars.AsSpan(0, _length);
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
