using System.Buffers;
using System.Text;

namespace LogLens.Core.Formatting;

/// <summary>The kinds of token the <see cref="XmlTokenizer"/> reads.</summary>
internal enum XmlTokenKind : byte
{
    Declaration, ProcessingInstruction, Comment, CData, DocType, StartTag, EmptyTag, EndTag, Text,
}

/// <summary>A piece of a token: the pieces of one token are contiguous source bytes, from the one with
/// <see cref="First"/> to the one with <see cref="Last"/>. <see cref="Kind"/> is final on the last piece (before it,
/// a tag is reported as <see cref="XmlTokenKind.StartTag"/> even when it turns out empty). <see cref="Offset"/> is the
/// source offset of the piece's first byte. <see cref="Preserve"/>: on the last piece of a start tag, the tag has
/// <c>xml:space="preserve"</c>.</summary>
internal readonly record struct XmlPiece(XmlTokenKind Kind, long Offset, bool First, bool Last, bool Preserve);

/// <summary>Receives the tokens of an <see cref="XmlTokenizer"/>, piece by piece.</summary>
internal interface IXmlTokenHandler
{
    void Piece(in XmlPiece piece, ReadOnlySpan<byte> bytes);
}

/// <summary>
/// A streaming XML tokenizer over UTF-8 fed in pieces of any size: markup (declaration, processing instructions,
/// comments, CDATA, DOCTYPE, start, empty and end tags) and text, handed out as raw source bytes in pieces, so a token
/// of any size (a text, comment or attribute value of hundreds of MB) never has to be held. It checks well-formedness
/// as far as layout needs it: tag nesting and names, attribute syntax and quoting, terminated markup, no text or CDATA
/// outside an element, a depth limit. It never resolves, expands or looks up an entity or character reference and never
/// processes a DTD: the DOCTYPE, internal subset included, is one raw token. A sequence of top-level documents is
/// accepted (logs concatenate them). No recursion; memory is bounded by the element stack (a name prefix and hash per
/// open element).
/// </summary>
internal sealed class XmlTokenizer
{
    /// <summary>Depth levels 0 … <see cref="MaxDepth"/> - 1 are allowed; the element tag that would open level
    /// <see cref="MaxDepth"/> is an error.</summary>
    public const int MaxDepth = 100_000;

    /// <summary>Longest element or attribute name accepted.</summary>
    public const int MaxNameBytes = 4096;

    private const string DepthMessage = "maximum depth 100,000 exceeded";
    private const string NameMessage = "name longer than 4,096 bytes";
    private const int PrefixBytes = 32;   // names up to this length are kept whole; longer ones as prefix + hash
    private const ulong FnvBasis = 14695981039346656037;
    private const ulong FnvPrime = 1099511628211;

    /// <summary>XML whitespace: space, tab, CR, LF.</summary>
    internal static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);
    private static readonly SearchValues<byte> NameBytes = SearchValues.Create(
        [.. "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_:-."u8, .. Enumerable.Range(0x80, 0x80).Select(b => (byte)b)]);
    private static readonly byte[] XmlSpace = "xml:space"u8.ToArray();
    private static readonly byte[] Preserve = "preserve"u8.ToArray();
    private static readonly byte[] CommentOpen = "--"u8.ToArray();
    private static readonly byte[] CDataOpen = "[CDATA["u8.ToArray();
    private static readonly byte[] DocTypeOpen = "DOCTYPE"u8.ToArray();

    private enum State : byte
    {
        Text,
        Lt, Bang, Question, EndName,                // held: the token's kind or name is not known yet
        EndClose,                                   // end tag after its name
        StartName, InTag, AttrName, AttrEq, AttrQuote, AttrValue, AfterValue, Slash,
        Comment, CData, Pi, DocType,
    }

    private enum Dtd : byte { Outside, Quote, Subset, SubsetQuote, SubsetLt, SubsetBang, SubsetDash, SubsetComment, SubsetPi }

    private readonly IXmlTokenHandler _handler;

    private State _state = State.Text;
    private bool _inToken;
    private bool _first;
    private XmlTokenKind _kind;
    private bool _preserve;
    private int _pieceStart;                // first byte of the current token not handed out yet

    // Held bytes: "<", "<!", "<?xml", "</name" are held back until the token's kind (and an end tag's name) is known.
    private bool _holding;
    private int _holdStart;                 // index in the current data, or -1 when all held bytes are in _held
    private byte[] _held = new byte[64];
    private int _heldLength;
    private long _holdOffset;
    private int _carryLength;

    // Literal after "<!" / "<?", terminators, DOCTYPE.
    private byte[] _literal = [];
    private int _match;
    private int _marks;                     // trailing '-', ']' or '?' bytes before the current position
    private Dtd _dtd;
    private byte _quote;

    // The name being read (element or end tag) and the attribute being read.
    private ulong _nameHash;
    private int _nameLength;
    private readonly byte[] _namePrefix = new byte[PrefixBytes];
    private int _attrLength;
    private bool _attrMatches;              // the attribute name read so far is a prefix of xml:space
    private bool _attrIsXmlSpace;
    private int _valueLength;
    private bool _valueMatches;

    // Open elements.
    private int _depth;
    private ulong[] _hashes = new ulong[64];
    private int[] _lengths = new int[64];
    private int[] _prefixStarts = new int[64];
    private byte[] _prefixes = new byte[1024];
    private int _prefixUsed;
    private bool _rootSeen;

    // The data being fed.
    private long _dataOffset;
    private bool _exact = true;
    private long _endOffset;

    public XmlTokenizer(IXmlTokenHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    /// <summary>True once an element (start or empty tag) has been read.</summary>
    public bool RootSeen => _rootSeen;

    /// <summary>True when the input read so far stops inside markup (a tag, comment, …), not in text.</summary>
    public bool InMarkup => _state != State.Text;

    /// <summary>The error met by the last failed <see cref="Feed"/> or <see cref="Finish"/>.</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>Where the error is: an index into the data of the failed <see cref="Feed"/> (0 after
    /// <see cref="Finish"/>). When <see cref="ErrorCarry"/> is not empty, the error is at its first byte instead.</summary>
    public int ErrorIndex { get; private set; }

    /// <summary>Held bytes, from earlier data, that come just before <c>data[ErrorIndex]</c> and where the error is
    /// (an end tag split across pieces, for example); never contains an LF. Empty otherwise.</summary>
    public ReadOnlySpan<byte> ErrorCarry => _held.AsSpan(0, _carryLength);

    /// <summary>Source offset of the error: of <see cref="ErrorCarry"/>'s first byte when there is a carry, of
    /// <c>data[ErrorIndex]</c> after a failed <see cref="Feed"/>; -1 after a failed <see cref="Finish"/> without a carry
    /// (the error is at the end of the input).</summary>
    public long ErrorOffset { get; private set; }

    /// <summary>Reads the next piece of the input. <paramref name="dataOffset"/> is the source offset of
    /// <c>data[0]</c>; with <paramref name="exactOffsets"/> false every byte maps to it. On a well-formedness error the
    /// bytes before the error have been handed out (except a held carry) and the result is false.</summary>
    public bool Feed(ReadOnlySpan<byte> data, long dataOffset, bool exactOffsets)
    {
        _dataOffset = dataOffset;
        _exact = exactOffsets;
        _endOffset = exactOffsets ? dataOffset + data.Length : dataOffset;
        _pieceStart = 0;
        int i = 0;
        while (i < data.Length)
        {
            i = _state switch
            {
                State.Text => ReadText(data, i),
                State.Lt => ReadLt(data, i),
                State.Bang => ReadBang(data, i),
                State.Question => ReadQuestion(data, i),
                State.EndName => ReadEndName(data, i),
                State.EndClose => ReadEndClose(data, i),
                State.StartName => ReadStartName(data, i),
                State.InTag => ReadInTag(data, i),
                State.AttrName => ReadAttrName(data, i),
                State.AttrEq => ReadAttrEq(data, i),
                State.AttrQuote => ReadAttrQuote(data, i),
                State.AttrValue => ReadAttrValue(data, i),
                State.AfterValue => ReadAfterValue(data, i),
                State.Slash => ReadSlash(data, i),
                State.Comment => ReadTerminated(data, i, (byte)'-', 2),
                State.CData => ReadTerminated(data, i, (byte)']', 2),
                State.Pi => ReadTerminated(data, i, (byte)'?', 1),
                _ => ReadDocType(data, i),
            };
            if (i < 0) return false;
        }

        if (_holding)
        {
            AppendHeld(data[(_holdStart >= 0 ? _holdStart : 0)..]);
            _holdStart = -1;
        }
        else if (_inToken && _pieceStart < data.Length)
        {
            Emit(data, data.Length, last: false);
        }
        return true;
    }

    /// <summary>Ends the input; false (with <see cref="ErrorMessage"/>) when it stops inside markup, with elements
    /// still open, or before any element.</summary>
    public bool Finish()
    {
        string? error = _state switch
        {
            State.Text => null,
            State.AttrValue => "unexpected end of input in an attribute value",
            State.Comment => "unexpected end of input in a comment",
            State.CData => "unexpected end of input in a CDATA section",
            State.Pi => "unexpected end of input in a processing instruction",
            State.DocType => "unexpected end of input in the DOCTYPE",
            _ => "unexpected end of input in a tag",
        };
        if (error is null)
        {
            if (_inToken)
            {
                _handler.Piece(new XmlPiece(_kind, _endOffset, false, true, false), []);
                _inToken = false;
            }
            if (_depth > 0) error = $"unexpected end of input, <{TopName()}> not closed";
            else if (!_rootSeen) error = "unexpected end of input, expected an element";
        }
        if (error is null) return true;

        ErrorMessage = error;
        ErrorIndex = 0;
        _carryLength = _holding ? _heldLength : 0;
        ErrorOffset = _holding ? _holdOffset : -1;
        return false;
    }

    // ---- text and markup start --------------------------------------------------------------------------------

    private int ReadText(ReadOnlySpan<byte> data, int i)
    {
        if (!_inToken)
        {
            if (data[i] == '<')
            {
                Hold(i);
                _state = State.Lt;
                return i + 1;
            }
            Begin(XmlTokenKind.Text, i);
        }
        int lt = data[i..].IndexOf((byte)'<');
        int end = lt < 0 ? data.Length : i + lt;
        if (_depth == 0)
        {
            int text = data[i..end].IndexOfAnyExcept(Whitespace);
            if (text >= 0) return Fail(data, i + text, "text outside the root element");
        }
        if (lt < 0) return data.Length;
        Emit(data, end, last: true);
        return end;
    }

    private int ReadLt(ReadOnlySpan<byte> data, int i)
    {
        byte b = data[i];
        switch (b)
        {
            case (byte)'/':
                StartName();
                _state = State.EndName;
                return i + 1;
            case (byte)'?':
                _match = 0;
                _state = State.Question;
                return i + 1;
            case (byte)'!':
                _match = 0;
                _state = State.Bang;
                return i + 1;
        }
        if (!IsNameStart(b)) return FailHeld($"unexpected {Describe(b)} after '<'");
        if (_depth + 1 >= MaxDepth) return FailHeld(DepthMessage);
        Release(XmlTokenKind.StartTag);
        StartName();
        _state = State.StartName;
        return i;
    }

    private int ReadBang(ReadOnlySpan<byte> data, int i)
    {
        byte b = data[i];
        if (_match == 0)
        {
            _literal = b switch
            {
                (byte)'-' => CommentOpen,
                (byte)'[' => CDataOpen,
                (byte)'D' => DocTypeOpen,
                _ => [],
            };
        }
        if (_match >= _literal.Length || b != _literal[_match]) return FailHeld($"unexpected {Describe(b)} after '<!'");
        if (++_match < _literal.Length) return i + 1;

        _marks = 0;
        if (_literal == CommentOpen)
        {
            Release(XmlTokenKind.Comment);
            _state = State.Comment;
        }
        else if (_literal == CDataOpen)
        {
            if (_depth == 0) return FailHeld("CDATA outside the root element");
            Release(XmlTokenKind.CData);
            _state = State.CData;
        }
        else
        {
            if (_depth > 0) return FailHeld("DOCTYPE inside an element");
            Release(XmlTokenKind.DocType);
            _dtd = Dtd.Outside;
            _state = State.DocType;
        }
        return i + 1;
    }

    /// <summary>After "&lt;?": "&lt;?xml" and whitespace is the declaration, anything else a processing instruction.</summary>
    private int ReadQuestion(ReadOnlySpan<byte> data, int i)
    {
        byte b = data[i];
        if (_match < 3 && b == "xml"u8[_match])
        {
            _match++;
            return i + 1;
        }
        bool declaration = _match == 3 && Whitespace.Contains(b);
        Release(declaration ? XmlTokenKind.Declaration : XmlTokenKind.ProcessingInstruction);
        _marks = 0;
        _state = State.Pi;
        return i;
    }

    /// <summary>Comment, CDATA or processing instruction: ends at the first '&gt;' after <paramref name="need"/>
    /// <paramref name="mark"/> bytes.</summary>
    private int ReadTerminated(ReadOnlySpan<byte> data, int i, byte mark, int need)
    {
        int gt = data[i..].IndexOf((byte)'>');
        if (gt < 0)
        {
            _marks = Trailing(data[i..], mark, _marks);
            return data.Length;
        }
        int end = i + gt;
        if (Trailing(data[i..end], mark, _marks) >= need)
        {
            Emit(data, end + 1, last: true);
            _state = State.Text;
        }
        _marks = 0;
        return end + 1;
    }

    private static int Trailing(ReadOnlySpan<byte> span, byte mark, int before)
    {
        int count = span.Length - 1 - span.LastIndexOfAnyExcept(mark);
        return Math.Min(count == span.Length ? count + before : count, 2);
    }

    /// <summary>The DOCTYPE, copied as one token and never interpreted: only quoted strings, the internal subset and
    /// the comments and processing instructions in it are followed, to find its end.</summary>
    private int ReadDocType(ReadOnlySpan<byte> data, int i)
    {
        for (; i < data.Length; i++)
        {
            byte b = data[i];
            switch (_dtd)
            {
                case Dtd.Outside:
                    if (b is (byte)'"' or (byte)'\'') { _quote = b; _dtd = Dtd.Quote; }
                    else if (b == '[') _dtd = Dtd.Subset;
                    else if (b == '>')
                    {
                        Emit(data, i + 1, last: true);
                        _state = State.Text;
                        return i + 1;
                    }
                    break;
                case Dtd.Quote:
                    if (b == _quote) _dtd = Dtd.Outside;
                    break;
                case Dtd.Subset:
                    if (b is (byte)'"' or (byte)'\'') { _quote = b; _dtd = Dtd.SubsetQuote; }
                    else if (b == '<') _dtd = Dtd.SubsetLt;
                    else if (b == ']') _dtd = Dtd.Outside;
                    break;
                case Dtd.SubsetQuote:
                    if (b == _quote) _dtd = Dtd.Subset;
                    break;
                case Dtd.SubsetLt:
                    if (b == '!') _dtd = Dtd.SubsetBang;
                    else if (b == '?') { _marks = 0; _dtd = Dtd.SubsetPi; }
                    else { _dtd = Dtd.Subset; i--; }
                    break;
                case Dtd.SubsetBang:
                    if (b == '-') _dtd = Dtd.SubsetDash;
                    else { _dtd = Dtd.Subset; i--; }
                    break;
                case Dtd.SubsetDash:
                    if (b == '-') { _marks = 0; _dtd = Dtd.SubsetComment; }
                    else { _dtd = Dtd.Subset; i--; }
                    break;
                case Dtd.SubsetComment:
                    if (b == '>' && _marks >= 2) _dtd = Dtd.Subset;
                    else _marks = b == '-' ? Math.Min(_marks + 1, 2) : 0;
                    break;
                default:   // SubsetPi
                    if (b == '>' && _marks >= 1) _dtd = Dtd.Subset;
                    else _marks = b == '?' ? 1 : 0;
                    break;
            }
        }
        return i;
    }

    // ---- end tag ----------------------------------------------------------------------------------------------

    private int ReadEndName(ReadOnlySpan<byte> data, int i)
    {
        if (_nameLength == 0 && !IsNameStart(data[i])) return FailHeld($"unexpected {Describe(data[i])} after '</'");
        int run = data[i..].IndexOfAnyExcept(NameBytes);
        int end = run < 0 ? data.Length : i + run;
        if (!AddName(data[i..end])) return FailHeld(NameMessage);
        if (run < 0) return data.Length;

        if (_depth == 0) return FailHeld($"unexpected </{HeldName(data, end)}>");
        int top = _depth - 1;
        int prefix = Math.Min(_nameLength, PrefixBytes);
        if (_lengths[top] != _nameLength || _hashes[top] != _nameHash ||
            !_prefixes.AsSpan(_prefixStarts[top], prefix).SequenceEqual(_namePrefix.AsSpan(0, prefix)))
            return FailHeld($"expected </{TopName()}>, found </{HeldName(data, end)}>");

        _depth--;
        _prefixUsed = _prefixStarts[_depth];
        Release(XmlTokenKind.EndTag);
        _state = State.EndClose;
        return end;
    }

    private int ReadEndClose(ReadOnlySpan<byte> data, int i)
    {
        int skip = data[i..].IndexOfAnyExcept(Whitespace);
        if (skip < 0) return data.Length;
        i += skip;
        if (data[i] != '>') return Fail(data, i, $"unexpected {Describe(data[i])}, expected '>'");
        Emit(data, i + 1, last: true);
        _state = State.Text;
        return i + 1;
    }

    // ---- start tag --------------------------------------------------------------------------------------------

    private int ReadStartName(ReadOnlySpan<byte> data, int i)
    {
        int run = data[i..].IndexOfAnyExcept(NameBytes);
        int end = run < 0 ? data.Length : i + run;
        int before = _nameLength;
        if (!AddName(data[i..end])) return Fail(data, i + MaxNameBytes - before, NameMessage);
        if (run < 0) return data.Length;
        _state = State.InTag;
        return end;
    }

    private int ReadInTag(ReadOnlySpan<byte> data, int i)
    {
        int skip = data[i..].IndexOfAnyExcept(Whitespace);
        if (skip < 0) return data.Length;
        i += skip;
        byte b = data[i];
        if (b == '>') return EndStartTag(data, i);
        if (b == '/')
        {
            _state = State.Slash;
            return i + 1;
        }
        if (!IsNameStart(b)) return Fail(data, i, $"unexpected {Describe(b)}, expected an attribute name, '/' or '>'");
        _attrLength = 0;
        _attrMatches = true;
        _state = State.AttrName;
        return i;
    }

    private int ReadAttrName(ReadOnlySpan<byte> data, int i)
    {
        int run = data[i..].IndexOfAnyExcept(NameBytes);
        int end = run < 0 ? data.Length : i + run;
        ReadOnlySpan<byte> name = data[i..end];
        if (_attrMatches)
        {
            _attrMatches = _attrLength + name.Length <= XmlSpace.Length &&
                           name.SequenceEqual(XmlSpace.AsSpan(_attrLength, name.Length));
        }
        if (_attrLength + name.Length > MaxNameBytes) return Fail(data, i + MaxNameBytes - _attrLength, NameMessage);
        _attrLength += name.Length;
        if (run < 0) return data.Length;
        _attrIsXmlSpace = _attrMatches && _attrLength == XmlSpace.Length;
        _state = State.AttrEq;
        return end;
    }

    private int ReadAttrEq(ReadOnlySpan<byte> data, int i)
    {
        int skip = data[i..].IndexOfAnyExcept(Whitespace);
        if (skip < 0) return data.Length;
        i += skip;
        if (data[i] != '=') return Fail(data, i, $"unexpected {Describe(data[i])}, expected '='");
        _state = State.AttrQuote;
        return i + 1;
    }

    private int ReadAttrQuote(ReadOnlySpan<byte> data, int i)
    {
        int skip = data[i..].IndexOfAnyExcept(Whitespace);
        if (skip < 0) return data.Length;
        i += skip;
        byte b = data[i];
        if (b is not ((byte)'"' or (byte)'\'')) return Fail(data, i, $"unexpected {Describe(b)}, expected a quoted value");
        _quote = b;
        _valueLength = 0;
        _valueMatches = true;
        _state = State.AttrValue;
        return i + 1;
    }

    private int ReadAttrValue(ReadOnlySpan<byte> data, int i)
    {
        int quote = data[i..].IndexOf(_quote);
        int end = quote < 0 ? data.Length : i + quote;
        if (_attrIsXmlSpace)
        {
            ReadOnlySpan<byte> value = data[i..end];
            _valueMatches = _valueMatches && _valueLength + value.Length <= Preserve.Length &&
                            value.SequenceEqual(Preserve.AsSpan(_valueLength, value.Length));
            _valueLength += value.Length;
        }
        if (quote < 0) return data.Length;
        if (_attrIsXmlSpace) _preserve = _valueMatches && _valueLength == Preserve.Length;
        _attrIsXmlSpace = false;
        _state = State.AfterValue;
        return end + 1;
    }

    private int ReadAfterValue(ReadOnlySpan<byte> data, int i)
    {
        byte b = data[i];
        if (Whitespace.Contains(b))
        {
            _state = State.InTag;
            return i + 1;
        }
        if (b == '/')
        {
            _state = State.Slash;
            return i + 1;
        }
        if (b == '>') return EndStartTag(data, i);
        return Fail(data, i, $"unexpected {Describe(b)}, expected whitespace, '/' or '>'");
    }

    private int ReadSlash(ReadOnlySpan<byte> data, int i)
    {
        if (data[i] != '>') return Fail(data, i, $"unexpected {Describe(data[i])}, expected '>'");
        _kind = XmlTokenKind.EmptyTag;
        _rootSeen = true;
        Emit(data, i + 1, last: true);
        _state = State.Text;
        return i + 1;
    }

    private int EndStartTag(ReadOnlySpan<byte> data, int i)
    {
        Push();
        _rootSeen = true;
        _kind = XmlTokenKind.StartTag;
        Emit(data, i + 1, last: true);
        _state = State.Text;
        return i + 1;
    }

    // ---- names and the element stack --------------------------------------------------------------------------

    private void StartName()
    {
        _nameHash = FnvBasis;
        _nameLength = 0;
    }

    /// <summary>Adds bytes to the name being read; false when it gets longer than <see cref="MaxNameBytes"/>.</summary>
    private bool AddName(ReadOnlySpan<byte> bytes)
    {
        if (_nameLength + bytes.Length > MaxNameBytes) return false;
        if (_nameLength < PrefixBytes)
        {
            int n = Math.Min(bytes.Length, PrefixBytes - _nameLength);
            bytes[..n].CopyTo(_namePrefix.AsSpan(_nameLength));
        }
        ulong hash = _nameHash;
        foreach (byte b in bytes) hash = (hash ^ b) * FnvPrime;
        _nameHash = hash;
        _nameLength += bytes.Length;
        return true;
    }

    private void Push()
    {
        if (_depth == _hashes.Length)
        {
            int size = Math.Min(_hashes.Length * 2, MaxDepth);
            Array.Resize(ref _hashes, size);
            Array.Resize(ref _lengths, size);
            Array.Resize(ref _prefixStarts, size);
        }
        int prefix = Math.Min(_nameLength, PrefixBytes);
        if (_prefixUsed + prefix > _prefixes.Length) Array.Resize(ref _prefixes, _prefixes.Length * 2);
        _namePrefix.AsSpan(0, prefix).CopyTo(_prefixes.AsSpan(_prefixUsed));
        _hashes[_depth] = _nameHash;
        _lengths[_depth] = _nameLength;
        _prefixStarts[_depth] = _prefixUsed;
        _prefixUsed += prefix;
        _depth++;
    }

    private string TopName()
    {
        int top = _depth - 1;
        return DisplayName(_prefixes.AsSpan(_prefixStarts[top], Math.Min(_lengths[top], PrefixBytes)), _lengths[top]);
    }

    /// <summary>The name of the held end tag ("&lt;/name"), read up to <c>data[end]</c>.</summary>
    private string HeldName(ReadOnlySpan<byte> data, int end)
    {
        byte[] held = [.. _held.AsSpan(0, _heldLength), .. data[(_holdStart >= 0 ? _holdStart : 0)..end]];
        return DisplayName(held.AsSpan(2, Math.Min(held.Length - 2, PrefixBytes)), held.Length - 2);
    }

    private static string DisplayName(ReadOnlySpan<byte> prefix, int length) =>
        length <= prefix.Length ? Encoding.UTF8.GetString(prefix) : Encoding.UTF8.GetString(prefix).TrimEnd('�') + "…";

    private static bool IsNameStart(byte b) =>
        b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (byte)'_' or (byte)':' or >= 0x80;

    // ---- pieces and held bytes ----------------------------------------------------------------------------------

    private long Offset(int i) => _exact ? _dataOffset + i : _dataOffset;

    private void Begin(XmlTokenKind kind, int i)
    {
        _inToken = true;
        _first = true;
        _kind = kind;
        _preserve = false;
        _pieceStart = i;
    }

    /// <summary>Hands out the current token's bytes up to <c>data[end]</c>.</summary>
    private void Emit(ReadOnlySpan<byte> data, int end, bool last)
    {
        if (end > _pieceStart || last)
        {
            _handler.Piece(new XmlPiece(_kind, Offset(_pieceStart), _first, last, _preserve), data[_pieceStart..end]);
            _first = false;
        }
        _pieceStart = end;
        if (last) _inToken = false;
    }

    private void Hold(int i)
    {
        _holding = true;
        _holdStart = i;
        _heldLength = 0;
        _holdOffset = Offset(i);
    }

    private void AppendHeld(ReadOnlySpan<byte> bytes)
    {
        if (_heldLength + bytes.Length > _held.Length)
            Array.Resize(ref _held, Math.Max(_held.Length * 2, _heldLength + bytes.Length));
        bytes.CopyTo(_held.AsSpan(_heldLength));
        _heldLength += bytes.Length;
    }

    /// <summary>The held bytes start a token of <paramref name="kind"/>: those from earlier data go out now, those in
    /// the current data with the rest of the token.</summary>
    private void Release(XmlTokenKind kind)
    {
        _holding = false;
        int start = _holdStart >= 0 ? _holdStart : 0;
        Begin(kind, start);
        if (_heldLength > 0)
        {
            _handler.Piece(new XmlPiece(kind, _holdOffset, true, false, false), _held.AsSpan(0, _heldLength));
            _first = false;
            _heldLength = 0;
        }
    }

    // ---- errors -------------------------------------------------------------------------------------------------

    /// <summary>An error at <c>data[i]</c>: the bytes of the current token before it go out first.</summary>
    private int Fail(ReadOnlySpan<byte> data, int i, string message)
    {
        if (_inToken) Emit(data, i, last: false);
        ErrorMessage = message;
        ErrorIndex = i;
        ErrorOffset = Offset(i);
        _carryLength = 0;
        return -1;
    }

    /// <summary>An error at the start of the held bytes.</summary>
    private int FailHeld(string message)
    {
        ErrorMessage = message;
        if (_holdStart >= 0)
        {
            ErrorIndex = _holdStart;
            _carryLength = 0;
        }
        else
        {
            ErrorIndex = 0;
            _carryLength = _heldLength;
        }
        ErrorOffset = _holdOffset;
        return -1;
    }

    private static string Describe(byte b) =>
        b is >= 0x20 and < 0x7F ? $"'{(char)b}'" : $"byte 0x{b:X2}";
}
