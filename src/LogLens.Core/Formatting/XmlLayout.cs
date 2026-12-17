using System.Buffers;

namespace LogLens.Core.Formatting;

/// <summary>
/// Writes XML tokens, piece by piece, as formatted lines; the caller (<see cref="XmlLookahead"/>) says for each start
/// tag whether its element is copied as written. Layout:
/// <list type="bullet">
/// <item>Markup (declaration, processing instruction, comment, CDATA, DOCTYPE, tags) goes on its own line at its depth,
/// bytes unchanged.</item>
/// <item>A copied element goes out as written from its start tag to its end tag: its first line indented at its depth,
/// every following source line unchanged, at the same depth.</item>
/// <item>Whitespace-only text between elements is dropped. Other text outside a copied element (only met after the
/// lookahead gave up, see <see cref="XmlLookahead"/>) goes on its own line(s) at its depth, without its leading and
/// trailing whitespace, its bytes otherwise unchanged.</item>
/// </list>
/// Wherever a token's bytes hold an LF, the line ends there (one CR before it dropped) and the next line continues
/// unchanged, without indentation. Indentation is capped at <see cref="FormatOptions.MaxIndentLevels"/> levels, the
/// depth given to the sink is not. A line too long to hold goes to the sink in pieces.
/// </summary>
internal sealed class XmlLayout
{
    private const int LinePartBytes = 64 * 1024;
    private const int MaxHeldWhitespace = 64 * 1024;

    private static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);
    private static readonly byte[] Spaces = Enumerable.Repeat((byte)' ', 4096).ToArray();

    private readonly IFormatSink _sink;
    private readonly int _indent;
    private readonly bool _exact;

    private int _depth;                     // open elements
    private int _copyDepth = -1;            // depth of the element being copied as written, or -1

    // The open output line.
    private readonly byte[] _line = new byte[LinePartBytes];
    private int _lineLength;
    private bool _lineOpen;
    private bool _lineParts;
    private int _lineDepth;
    private long _lineOffset;

    // Text outside a copied element: a line is open for it; its trailing whitespace waits here.
    private bool _textLine;
    private byte[] _whitespace = new byte[256];
    private int _whitespaceLength;
    private long _whitespaceOffset;

    /// <param name="exact">Source offsets are exact per byte (UTF-8 source); otherwise each piece's offset is used for
    /// all its lines.</param>
    public XmlLayout(IFormatSink sink, int indent, bool exact)
    {
        _sink = sink;
        _indent = indent;
        _exact = exact;
    }

    /// <summary>True while an element is being copied as written.</summary>
    public bool InCopy => _copyDepth >= 0;

    /// <summary>Writes a piece of a token. <paramref name="copy"/>, on the last piece of a start tag: the element is
    /// copied as written.</summary>
    public void Piece(XmlTokenKind kind, ReadOnlySpan<byte> bytes, long offset, bool first, bool last, bool copy)
    {
        if (_copyDepth >= 0)
        {
            if (first && kind == XmlTokenKind.EndTag) _depth--;
            AppendRaw(bytes, offset);
            if (!last) return;
            if (kind == XmlTokenKind.StartTag)
            {
                _depth++;
            }
            else if (kind == XmlTokenKind.EndTag && _depth == _copyDepth)
            {
                EndLine();
                _copyDepth = -1;
            }
            return;
        }

        if (kind == XmlTokenKind.Text)
        {
            Text(bytes, offset, last);
            return;
        }

        if (first)
        {
            if (kind == XmlTokenKind.EndTag) _depth--;
            StartLine(_depth, offset, indent: true);
        }
        AppendRaw(bytes, offset);
        if (!last) return;
        if (kind == XmlTokenKind.StartTag)
        {
            if (copy)
            {
                _copyDepth = _depth++;
                return;
            }
            _depth++;
        }
        EndLine();
    }

    /// <summary>On an error: ends the open line, so everything read so far is written.</summary>
    public void Abort()
    {
        if (_lineOpen) EndLine();
        _textLine = false;
        _whitespaceLength = 0;
        _copyDepth = -1;
    }

    private void Text(ReadOnlySpan<byte> bytes, long offset, bool last)
    {
        if (!_textLine)
        {
            int start = bytes.IndexOfAnyExcept(Whitespace);
            if (start >= 0)
            {
                offset = Advance(offset, start);
                bytes = bytes[start..];
                StartLine(_depth, offset, indent: true);
                _textLine = true;
                _whitespaceLength = 0;
            }
        }
        if (_textLine && !bytes.IsEmpty)
        {
            int end = bytes.LastIndexOfAnyExcept(Whitespace) + 1;
            if (end > 0)
            {
                FlushWhitespace();
                AppendRaw(bytes[..end], offset);
            }
            HoldWhitespace(bytes[end..], Advance(offset, end));
        }
        if (last && _textLine)
        {
            _whitespaceLength = 0;   // trailing whitespace is dropped
            EndLine();
            _textLine = false;
        }
    }

    private void HoldWhitespace(ReadOnlySpan<byte> bytes, long offset)
    {
        if (bytes.IsEmpty) return;
        if (_whitespaceLength + bytes.Length > MaxHeldWhitespace)
        {
            FlushWhitespace();   // too much to hold: written as it is
            AppendRaw(bytes, offset);
            return;
        }
        if (_whitespaceLength == 0) _whitespaceOffset = offset;
        if (_whitespaceLength + bytes.Length > _whitespace.Length)
            Array.Resize(ref _whitespace, Math.Max(_whitespace.Length * 2, _whitespaceLength + bytes.Length));
        bytes.CopyTo(_whitespace.AsSpan(_whitespaceLength));
        _whitespaceLength += bytes.Length;
    }

    private void FlushWhitespace()
    {
        if (_whitespaceLength == 0) return;
        int length = _whitespaceLength;
        _whitespaceLength = 0;
        AppendRaw(_whitespace.AsSpan(0, length), _whitespaceOffset);
    }

    private long Advance(long offset, int count) => _exact ? offset + count : offset;

    // ---- output line -----------------------------------------------------------------------------------------

    /// <summary>Appends bytes to the open line; each LF ends the line and starts the next one, unindented.</summary>
    private void AppendRaw(ReadOnlySpan<byte> bytes, long offset)
    {
        while (true)
        {
            int lf = bytes.IndexOf((byte)'\n');
            if (lf < 0)
            {
                Append(bytes);
                return;
            }
            Append(bytes[..lf]);
            StripTrailingCr();
            int depth = _lineDepth;
            EndLine();
            offset = Advance(offset, lf + 1);
            bytes = bytes[(lf + 1)..];
            StartLine(depth, offset, indent: false);
        }
    }

    private void StartLine(int depth, long offset, bool indent)
    {
        _lineOpen = true;
        _lineParts = false;
        _lineLength = 0;
        _lineDepth = depth;
        _lineOffset = offset;
        if (!indent) return;
        for (int spaces = Math.Min(depth, FormatOptions.MaxIndentLevels) * _indent; spaces > 0; spaces -= Spaces.Length)
            Append(Spaces.AsSpan(0, Math.Min(spaces, Spaces.Length)));
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (_lineLength == _line.Length) FlushPart();
            int n = Math.Min(bytes.Length, _line.Length - _lineLength);
            bytes[..n].CopyTo(_line.AsSpan(_lineLength));
            _lineLength += n;
            bytes = bytes[n..];
        }
    }

    /// <summary>Writes the line so far as a piece, keeping a trailing CR back (it may precede an LF).</summary>
    private void FlushPart()
    {
        int keep = _line[_lineLength - 1] == '\r' ? 1 : 0;
        _sink.WriteLinePart(_line.AsSpan(0, _lineLength - keep));
        _lineParts = true;
        _lineLength = keep;
        if (keep == 1) _line[0] = (byte)'\r';
    }

    private void StripTrailingCr()
    {
        if (_lineLength > 0 && _line[_lineLength - 1] == '\r') _lineLength--;
    }

    private void EndLine()
    {
        if (_lineParts)
        {
            _sink.WriteLinePart(_line.AsSpan(0, _lineLength));
            _sink.EndLine(_lineDepth, _lineOffset);
        }
        else
        {
            _sink.WriteLine(_line.AsSpan(0, _lineLength), _lineDepth, _lineOffset);
        }
        _lineOpen = false;
        _lineLength = 0;
    }
}
