using System.Buffers;

namespace LogLens.Core.Formatting;

/// <summary>
/// Formats one JSON document (one value, with comments and trailing commas accepted) fed as UTF-8 bytes in pieces of
/// any size. A byte-level lexer and state machine of its own: no recursion, no token held whole (a long string or
/// comment goes to the sink in <see cref="IFormatSink.WriteLinePart"/> pieces), so memory stays bounded on any input.
/// Token bytes are copied unchanged. Layout: <c>{</c>/<c>[</c> end their line, one member or element per line,
/// <c>}</c>/<c>]</c> on their own line at the parent depth, empty containers on one line, indentation capped at
/// <see cref="FormatOptions.MaxIndentLevels"/> levels. A comment after a value on the same source line stays at the
/// end of that value's line (after its comma); any other comment goes on its own line(s) at the depth where it
/// appears, after the line that was open when it was met.
/// </summary>
internal sealed class JsonValueWriter
{
    /// <summary>Depth levels 0 … <see cref="MaxDepth"/> - 1 are allowed; the bracket that would open level
    /// <see cref="MaxDepth"/> is an error.</summary>
    public const int MaxDepth = 100_000;

    private const string DepthMessage = "maximum depth 100,000 exceeded";
    private const int LinePartBytes = 64 * 1024;
    private const int MaxPendingCommentBytes = 64 * 1024;

    private static readonly SearchValues<byte> StringStops = SearchValues.Create(
        [(byte)'"', (byte)'\\', .. Enumerable.Range(0, 0x20).Select(b => (byte)b)]);
    private static readonly byte[] Spaces = Enumerable.Repeat((byte)' ', 4096).ToArray();
    private static readonly byte[] True = "true"u8.ToArray();
    private static readonly byte[] False = "false"u8.ToArray();
    private static readonly byte[] Null = "null"u8.ToArray();

    private enum State : byte
    {
        RootValue, AfterRoot,
        ObjectFirst, ObjectKey, Colon, MemberValue, ObjectNext,
        ArrayFirst, ArrayValue, ArrayNext,
    }

    private enum Token : byte { None, String, Number, Literal, CommentStart, LineComment, BlockComment }

    private enum Num : byte { Minus, Zero, Int, Dot, Frac, Exp, ExpSign, ExpDigits }

    /// <summary>A held comment; a trailing one follows a value on the same source line and ends that value's line.</summary>
    private readonly record struct Comment(int Start, int Length, int Depth, long Offset, bool Trailing);

    private readonly IFormatSink _sink;
    private readonly int _indent;

    // Parser
    private byte[] _stack = new byte[64];   // '{' or '[' per open container
    private int _depth;
    private State _state = State.RootValue;
    private Token _token;
    private bool _stringIsKey;
    private int _escape;                    // 0 none, 1 after '\', 2 in \uXXXX
    private int _hexLeft;
    private Num _num;
    private bool _numFirst;                 // the number's first byte is still to be read
    private byte[] _literal = [];
    private int _literalIndex;
    private bool _star;                     // block comment: the last byte was '*'

    // Separators: a ',' was read and not yet placed / the previous item's comma is already written.
    private bool _commaPending;
    private bool _commaWritten;

    // Trailing comments: a value ended and no LF was read since.
    private bool _afterValue;
    private bool _lfSinceValue;
    private bool _commentTrailing;

    // The open output line.
    private readonly byte[] _line = new byte[LinePartBytes];
    private int _lineLength;
    private bool _lineOpen;
    private bool _lineParts;
    private int _lineDepth;
    private long _lineOffset;

    // Comments met while a line is open wait here until the line ends.
    private byte[] _pending = new byte[256];
    private int _pendingLength;
    private readonly List<Comment> _comments = [];
    private bool _commentDirect;            // the current comment goes straight to the open line
    private int _commentStart;              // pending: where the current comment starts
    private int _commentDepth;
    private long _commentOffset;

    // The piece being fed.
    private long _feedOffset;
    private bool _exact = true;

    public JsonValueWriter(IFormatSink sink, int indent)
    {
        _sink = sink;
        _indent = indent;
    }

    /// <summary>Starts a new document (keeping the buffers), e.g. the next record of JSON Lines.</summary>
    public void Reset()
    {
        _depth = 0;
        _state = State.RootValue;
        _token = Token.None;
        _stringIsKey = false;
        _escape = 0;
        _hexLeft = 0;
        _num = Num.Minus;
        _numFirst = false;
        _literal = [];
        _literalIndex = 0;
        _star = false;
        _commaPending = false;
        _commaWritten = false;
        _afterValue = false;
        _lfSinceValue = false;
        _commentTrailing = false;
        _lineLength = 0;
        _lineOpen = false;
        _lineParts = false;
        _lineDepth = 0;
        _lineOffset = 0;
        _pendingLength = 0;
        _comments.Clear();
        _commentDirect = false;
        _commentStart = 0;
        _commentDepth = 0;
        _commentOffset = 0;
        _feedOffset = 0;
        _exact = true;
        ErrorMessage = null;
        HasComments = false;
    }

    /// <summary>A comment was met in the current document.</summary>
    public bool HasComments { get; private set; }

    /// <summary>The error met by the last failed <see cref="Feed"/> or <see cref="Finish"/>.</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>Formats the next piece of the document. <paramref name="dataOffset"/> is the source offset of
    /// <c>data[0]</c>; with <paramref name="exactOffsets"/> false every byte maps to it. On a syntax error everything
    /// read before it has been written, <paramref name="errorIndex"/> is the failing byte and the result is false.</summary>
    public bool Feed(ReadOnlySpan<byte> data, long dataOffset, bool exactOffsets, out int errorIndex)
    {
        _feedOffset = dataOffset;
        _exact = exactOffsets;
        int i = 0;
        while (i < data.Length)
        {
            if (_token != Token.None)
            {
                i = _token switch
                {
                    Token.String => ContinueString(data, i),
                    Token.Number => ContinueNumber(data, i),
                    Token.Literal => ContinueLiteral(data, i),
                    Token.CommentStart => ContinueCommentStart(data, i),
                    Token.LineComment => ContinueLineComment(data, i),
                    _ => ContinueBlockComment(data, i),
                };
                if (i < 0) break;
                continue;
            }

            byte b = data[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                if (b == '\n') _lfSinceValue = true;
                i++;
                continue;
            }
            if (b == '/')
            {
                BeginComment(i);
                i++;
                continue;
            }
            if (!Structural(data, i)) break;
            if (_token != Token.Number) i++;   // a number is read from its first byte by ContinueNumber
        }

        if (ErrorMessage is null)
        {
            errorIndex = data.Length;
            return true;
        }
        errorIndex = i < 0 ? ~i : i;
        Abort();
        return false;
    }

    /// <summary>Ends the document; false (with <see cref="ErrorMessage"/>) when it is incomplete.</summary>
    public bool Finish()
    {
        string? error = _token switch
        {
            Token.String => "unexpected end of input in string",
            Token.Number when _num is Num.Zero or Num.Int or Num.Frac or Num.ExpDigits => null,
            Token.Number => "unexpected end of input, expected a digit",
            Token.Literal => $"unexpected end of input, expected '{System.Text.Encoding.ASCII.GetString(_literal)}'",
            Token.CommentStart => "unexpected end of input, expected '/' or '*'",
            Token.BlockComment => "unexpected end of input in comment",
            _ => null,
        };
        if (error is null)
        {
            if (_token == Token.Number) { _token = Token.None; ValueDone(); }
            else if (_token == Token.LineComment) EndComment(lineComment: true);
            if (_state != State.AfterRoot) error = "unexpected end of input, " + Expected(_state);
        }
        if (error is not null)
        {
            ErrorMessage = error;
            Abort();
            return false;
        }
        if (_lineOpen) EndOpenLine(comma: false);
        FlushComments();
        return true;
    }

    // ---- structure -------------------------------------------------------------------------------------------

    private bool Structural(ReadOnlySpan<byte> data, int i)
    {
        byte b = data[i];
        switch (_state)
        {
            case State.RootValue or State.MemberValue:
                return StartValue(b, i);
            case State.ArrayFirst or State.ArrayValue:
                if (b == ']') { Close(b, i); return true; }
                return StartValue(b, i);
            case State.ObjectFirst or State.ObjectKey:
                if (b == '}') { Close(b, i); return true; }
                if (b != '"') return Fail(b);
                BeginItem(i);
                Append(b);
                _token = Token.String;
                _stringIsKey = true;
                return true;
            case State.Colon:
                if (b != ':') return Fail(b);
                EnsureLine(i);
                Append(": "u8);
                _state = State.MemberValue;
                return true;
            case State.ObjectNext:
                if (b == '}') { Close(b, i); return true; }
                if (b != ',') return Fail(b);
                _commaPending = true;
                _state = State.ObjectKey;
                return true;
            case State.ArrayNext:
                if (b == ']') { Close(b, i); return true; }
                if (b != ',') return Fail(b);
                _commaPending = true;
                _state = State.ArrayValue;
                return true;
            default:
                return Fail(b);
        }
    }

    private bool StartValue(byte b, int i)
    {
        Token token;
        switch (b)
        {
            case (byte)'{' or (byte)'[':
                if (_depth + 1 >= MaxDepth)
                {
                    ErrorMessage = DepthMessage;
                    return false;
                }
                token = Token.None;
                break;
            case (byte)'"': token = Token.String; break;
            case (byte)'-' or (>= (byte)'0' and <= (byte)'9'): token = Token.Number; break;
            case (byte)'t': _literal = True; token = Token.Literal; break;
            case (byte)'f': _literal = False; token = Token.Literal; break;
            case (byte)'n': _literal = Null; token = Token.Literal; break;
            default: return Fail(b);
        }

        if (_state == State.MemberValue) EnsureLine(i);
        else BeginItem(i);

        _token = token;
        switch (token)
        {
            case Token.None:
                Append(b);
                Push(b);
                _state = b == '{' ? State.ObjectFirst : State.ArrayFirst;
                break;
            case Token.String:
                Append(b);
                _stringIsKey = false;
                break;
            case Token.Number:
                _num = Num.Minus;   // ContinueNumber reads the first byte (a '-' or a digit) itself
                _numFirst = true;
                break;
            case Token.Literal:
                Append(b);
                _literalIndex = 1;
                break;
        }
        return true;
    }

    private void Push(byte container)
    {
        if (_depth == _stack.Length) Array.Resize(ref _stack, Math.Min(_stack.Length * 2, MaxDepth));
        _stack[_depth++] = container;
    }

    /// <summary>A member, an element or the root value starts at <c>data[i]</c>: the previous line ends (with the
    /// comma read since), waiting comments are written, and the item's line starts.</summary>
    private void BeginItem(int i)
    {
        if (_commaPending)
        {
            if (_lineOpen)
            {
                EndOpenLine(comma: !_commaWritten);
            }
            else if (!_commaWritten)
            {
                StartLine(_depth, Offset(i));
                Append((byte)',');
                EndLine();
            }
        }
        else if (_lineOpen)
        {
            EndOpenLine(comma: false);
        }
        _commaPending = false;
        _commaWritten = false;
        _afterValue = false;
        FlushComments();
        StartLine(_depth, Offset(i));
    }

    private void Close(byte b, int i)
    {
        bool empty = _state is State.ObjectFirst or State.ArrayFirst;
        _depth--;
        if (empty && _lineOpen && _comments.Count == 0)
        {
            Append(b);
        }
        else
        {
            if (_lineOpen) EndOpenLine(comma: false);   // a trailing comma is dropped
            FlushComments();
            StartLine(_depth, Offset(i));
            Append(b);
        }
        _commaPending = false;
        _commaWritten = false;
        ValueDone();
    }

    private void ValueDone()
    {
        _state = _depth == 0 ? State.AfterRoot : _stack[_depth - 1] == '{' ? State.ObjectNext : State.ArrayNext;
        _afterValue = true;
        _lfSinceValue = false;
    }

    // ---- tokens ----------------------------------------------------------------------------------------------

    private int ContinueString(ReadOnlySpan<byte> data, int i)
    {
        while (i < data.Length)
        {
            byte b;
            if (_escape == 0)
            {
                int stop = data[i..].IndexOfAny(StringStops);
                if (stop < 0)
                {
                    Append(data[i..]);
                    return data.Length;
                }
                Append(data.Slice(i, stop));
                i += stop;
                b = data[i];
                if (b == '"')
                {
                    Append(b);
                    _token = Token.None;
                    if (_stringIsKey) _state = State.Colon;
                    else ValueDone();
                    return i + 1;
                }
                if (b != '\\') return Fail(i, $"unexpected {Describe(b)} in string");
                Append(b);
                _escape = 1;
                i++;
                continue;
            }

            b = data[i];
            if (_escape == 1)
            {
                if (b == 'u')
                {
                    _escape = 2;
                    _hexLeft = 4;
                }
                else if (b is (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t')
                {
                    _escape = 0;
                }
                else
                {
                    return Fail(i, $"unexpected {Describe(b)}, expected an escape sequence");
                }
            }
            else
            {
                if (!char.IsAsciiHexDigit((char)b)) return Fail(i, $"unexpected {Describe(b)}, expected a hex digit");
                if (--_hexLeft == 0) _escape = 0;
            }
            Append(b);
            i++;
        }
        return i;
    }

    private int ContinueNumber(ReadOnlySpan<byte> data, int i)
    {
        int start = i;
        while (i < data.Length)
        {
            byte b = data[i];
            bool digit = b is >= (byte)'0' and <= (byte)'9';
            Num next;
            if (_numFirst)
            {
                _numFirst = false;
                next = b == '-' ? Num.Minus : b == '0' ? Num.Zero : Num.Int;
            }
            else
            {
                switch (_num)
                {
                    case Num.Minus:
                        if (!digit) return FailNumber(data, start, i, b);
                        next = b == '0' ? Num.Zero : Num.Int;
                        break;
                    case Num.Zero or Num.Int or Num.Frac:
                        if (digit && _num != Num.Zero) next = _num;
                        else if (b == '.' && _num != Num.Frac) next = Num.Dot;
                        else if (b is (byte)'e' or (byte)'E') next = Num.Exp;
                        else
                        {
                            Append(data[start..i]);
                            _token = Token.None;
                            ValueDone();
                            return i;   // this byte belongs to what follows the number
                        }
                        break;
                    case Num.Dot:
                        if (!digit) return FailNumber(data, start, i, b);
                        next = Num.Frac;
                        break;
                    case Num.Exp:
                        if (b is (byte)'+' or (byte)'-') next = Num.ExpSign;
                        else if (digit) next = Num.ExpDigits;
                        else return FailNumber(data, start, i, b);
                        break;
                    case Num.ExpSign:
                        if (!digit) return FailNumber(data, start, i, b);
                        next = Num.ExpDigits;
                        break;
                    default:   // ExpDigits
                        if (digit) next = Num.ExpDigits;
                        else
                        {
                            Append(data[start..i]);
                            _token = Token.None;
                            ValueDone();
                            return i;
                        }
                        break;
                }
            }
            _num = next;
            i++;
        }
        Append(data[start..i]);
        return i;
    }

    private int FailNumber(ReadOnlySpan<byte> data, int start, int i, byte b)
    {
        Append(data[start..i]);
        return Fail(i, $"unexpected {Describe(b)}, expected a digit");
    }

    private int ContinueLiteral(ReadOnlySpan<byte> data, int i)
    {
        while (i < data.Length && _literalIndex < _literal.Length)
        {
            byte b = data[i];
            if (b != _literal[_literalIndex])
                return Fail(i, $"unexpected {Describe(b)}, expected '{System.Text.Encoding.ASCII.GetString(_literal)}'");
            Append(b);
            _literalIndex++;
            i++;
        }
        if (_literalIndex == _literal.Length)
        {
            _token = Token.None;
            ValueDone();
        }
        return i;
    }

    // ---- comments --------------------------------------------------------------------------------------------

    private bool InComment => _token is Token.CommentStart or Token.LineComment or Token.BlockComment;

    private void BeginComment(int i)
    {
        HasComments = true;
        _token = Token.CommentStart;
        _commentDepth = _depth;
        _commentOffset = Offset(i);
        _commentDirect = !_lineOpen;
        _commentTrailing = !_commentDirect && _afterValue && !_lfSinceValue;
        if (_commentDirect) StartLine(_depth, _commentOffset);
        else _commentStart = _pendingLength;
        CommentAppend("/"u8, i);
    }

    private int ContinueCommentStart(ReadOnlySpan<byte> data, int i)
    {
        byte b = data[i];
        if (b == '/') _token = Token.LineComment;
        else if (b == '*') { _token = Token.BlockComment; _star = false; }
        else return Fail(i, $"unexpected {Describe(b)}, expected '/' or '*'");
        CommentAppend(data.Slice(i, 1), i);
        return i + 1;
    }

    private int ContinueLineComment(ReadOnlySpan<byte> data, int i)
    {
        int lf = data[i..].IndexOf((byte)'\n');
        if (lf < 0)
        {
            CommentAppend(data[i..], i);
            return data.Length;
        }
        CommentAppend(data.Slice(i, lf), i);
        EndComment(lineComment: true);
        return i + lf;   // the LF itself is whitespace
    }

    private int ContinueBlockComment(ReadOnlySpan<byte> data, int i)
    {
        while (i < data.Length)
        {
            if (_star && data[i] == '/')
            {
                CommentAppend(data.Slice(i, 1), i);
                EndComment(lineComment: false);
                return i + 1;
            }
            int star = data[i..].IndexOf((byte)'*');
            if (star < 0)
            {
                CommentAppend(data[i..], i);
                _star = false;
                return data.Length;
            }
            CommentAppend(data.Slice(i, star + 1), i);
            _star = true;
            i += star + 1;
        }
        return i;
    }

    private void CommentAppend(ReadOnlySpan<byte> bytes, int i)
    {
        if (_commentDirect)
        {
            DirectCommentAppend(bytes, Offset(i));
            return;
        }
        if (_pendingLength + bytes.Length > _pending.Length)
            Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _pendingLength + bytes.Length));
        bytes.CopyTo(_pending.AsSpan(_pendingLength));
        _pendingLength += bytes.Length;
        if (_pendingLength > MaxPendingCommentBytes) ForceEnd();   // too much to hold: the open line ends now
    }

    /// <summary>Appends comment bytes to the open line; each LF ends the line and starts the next one.</summary>
    private void DirectCommentAppend(ReadOnlySpan<byte> bytes, long offset)
    {
        int consumed = 0;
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
            EndLine();
            consumed += lf + 1;
            bytes = bytes[(lf + 1)..];
            StartLine(_commentDepth, _exact ? offset + consumed : offset);
        }
    }

    private void EndComment(bool lineComment)
    {
        _token = Token.None;
        if (_commentDirect)
        {
            if (lineComment) StripTrailingCr();
            EndLine();
            _commentDirect = false;
            return;
        }
        if (lineComment && _pendingLength > _commentStart && _pending[_pendingLength - 1] == '\r') _pendingLength--;
        int length = _pendingLength - _commentStart;
        if (_pending.AsSpan(_commentStart, length).Contains((byte)'\n')) _lfSinceValue = true;
        _comments.Add(new Comment(_commentStart, length, _commentDepth, _commentOffset, _commentTrailing));
    }

    /// <summary>Writes the waiting comments (the open line has ended); a comment still being read continues on its
    /// own open line.</summary>
    private void FlushComments()
    {
        foreach (Comment c in _comments)
        {
            ReadOnlySpan<byte> text = _pending.AsSpan(c.Start, c.Length);
            int consumed = 0;
            while (true)
            {
                int lf = text.IndexOf((byte)'\n');
                StartLine(c.Depth, _exact ? c.Offset + consumed : c.Offset);
                Append(lf < 0 ? text : text[..lf]);
                if (lf >= 0) StripTrailingCr();
                EndLine();
                if (lf < 0) break;
                consumed += lf + 1;
                text = text[(lf + 1)..];
            }
        }
        _comments.Clear();

        bool reading = InComment && !_commentDirect;
        if (reading)
        {
            _commentDirect = true;
            StartLine(_commentDepth, _commentOffset);
            DirectCommentAppend(_pending.AsSpan(_commentStart, _pendingLength - _commentStart), _commentOffset);
        }
        _pendingLength = 0;
        _commentStart = 0;
    }

    /// <summary>Ends the open line now (with the comma read since, if any) and writes the waiting comments.</summary>
    private void ForceEnd()
    {
        if (_lineOpen)
        {
            bool comma = _commaPending && !_commaWritten;
            EndOpenLine(comma);
            if (comma) _commaWritten = true;
        }
        FlushComments();
    }

    /// <summary>Ends the open line: the comma (when kept), then the trailing comments after one space each.</summary>
    private void EndOpenLine(bool comma)
    {
        if (comma) Append((byte)',');
        int trailing = 0;
        while (trailing < _comments.Count && _comments[trailing].Trailing)
        {
            Comment c = _comments[trailing++];
            Append((byte)' ');
            ReadOnlySpan<byte> text = _pending.AsSpan(c.Start, c.Length);
            int consumed = 0;
            int lf;
            while ((lf = text.IndexOf((byte)'\n')) >= 0)   // a block comment spanning lines continues below
            {
                Append(text[..lf]);
                StripTrailingCr();
                EndLine();
                consumed += lf + 1;
                text = text[(lf + 1)..];
                StartLine(c.Depth, _exact ? c.Offset + consumed : c.Offset);
            }
            Append(text);
        }
        _comments.RemoveRange(0, trailing);
        EndLine();
    }

    /// <summary>On an error: writes out everything read so far.</summary>
    private void Abort()
    {
        bool directComment = InComment && _commentDirect;
        if (!directComment) ForceEnd();
        if (_lineOpen) EndLine();
        _token = Token.None;
        _commentDirect = false;
    }

    // ---- output line -----------------------------------------------------------------------------------------

    private long Offset(int i) => _exact ? _feedOffset + i : _feedOffset;

    private void EnsureLine(int i)
    {
        if (!_lineOpen)
        {
            FlushComments();
            StartLine(_depth, Offset(i));
        }
    }

    private void StartLine(int depth, long offset)
    {
        _lineOpen = true;
        _lineParts = false;
        _lineLength = 0;
        _lineDepth = depth;
        _lineOffset = offset;
        for (int spaces = Math.Min(depth, FormatOptions.MaxIndentLevels) * _indent; spaces > 0; spaces -= Spaces.Length)
            Append(Spaces.AsSpan(0, Math.Min(spaces, Spaces.Length)));
    }

    private void Append(byte b)
    {
        if (_lineLength == _line.Length) FlushPart();
        _line[_lineLength++] = b;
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

    // ---- errors ----------------------------------------------------------------------------------------------

    private bool Fail(byte b)
    {
        ErrorMessage = $"unexpected {Describe(b)}, {Expected(_state)}";
        return false;
    }

    /// <summary>Records the error and returns the complement of its index (negative: the feed loop stops).</summary>
    private int Fail(int i, string message)
    {
        ErrorMessage = message;
        return ~i;
    }

    private static string Describe(byte b) =>
        b is > 0x20 and < 0x7F ? $"'{(char)b}'" : $"byte 0x{b:X2}";

    private static string Expected(State state) => state switch
    {
        State.RootValue or State.MemberValue => "expected a value",
        State.ObjectFirst or State.ObjectKey => "expected a property name or '}'",
        State.Colon => "expected ':'",
        State.ObjectNext => "expected ',' or '}'",
        State.ArrayFirst or State.ArrayValue => "expected a value or ']'",
        State.ArrayNext => "expected ',' or ']'",
        _ => "expected end of input",
    };
}
