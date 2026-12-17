using System.Buffers;

namespace LogLens.Core.Formatting;

/// <summary>
/// Decides, for each element, whether <see cref="XmlLayout"/> formats it structurally (one child per line) or copies it
/// as written, and hands the tokens on. An element is copied when it has <c>xml:space="preserve"</c> (known at its start
/// tag) or, by its content, when that content
/// <list type="bullet">
/// <item>holds non-whitespace text: text only (<c>&lt;b&gt;t&amp;amp;u&lt;/b&gt;</c>) or mixed content (text and child
/// markup), which re-indenting would change;</item>
/// <item>or is empty or whitespace without a line break (<c>&lt;b&gt;&lt;/b&gt;</c>, <c>&lt;b&gt; &lt;/b&gt;</c>).</item>
/// </list>
/// Its content decides only at its end tag, so from the start tag of an element in structural content on, the tokens are
/// held in one buffer (<see cref="XmlFormatter.LookaheadBytes"/> of source, at most <see cref="MaxRecords"/> tokens)
/// until that element ends; elements nested in it are decided together with it, at their own end tags.
/// <para>Fallback: when the buffer is full and the element is still open, the open elements are formatted structurally
/// and everything buffered is written. Text with non-whitespace met later directly in such an element then goes on its
/// own line(s), bytes unchanged (see <see cref="XmlLayout"/>). Exception: when the innermost open element has no child
/// markup yet (it holds text only so far), only the elements around it are decided; it stays undecided and its bytes
/// move to the front of the buffer. It started after the previous fallback (or it would now be the outermost one, and
/// be decided), so the bytes moved never exceed the bytes read since then: the work stays linear in the input.</para>
/// </summary>
internal sealed class XmlLookahead : IXmlTokenHandler
{
    /// <summary>The most tokens buffered, bounding the bookkeeping memory (16 bytes per token).</summary>
    public const int MaxRecords = 1 << 16;

    private static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);

    private enum Decision : byte { None, Structural, Copy }

    /// <summary>A buffered token: <see cref="Start"/> indexes the buffer, its bytes end where the next one starts.</summary>
    private struct Record
    {
        public long Offset;
        public int Start;
        public XmlTokenKind Kind;
        public bool Complete;
        public Decision Decision;
    }

    /// <summary>An element open in the buffer and what its content holds so far.</summary>
    private struct Open
    {
        public int Record;
        public bool Preserve;
        public bool HasChild;   // child markup
        public bool HasText;    // non-whitespace text
        public bool HasLf;      // a line break in its text
    }

    private readonly XmlLayout _layout;
    private readonly int _limit;

    private bool _buffering;
    private byte[] _buffer = new byte[4096];
    private int _length;
    private Record[] _records = new Record[64];
    private int _count;
    private Open[] _chain = new Open[16];
    private int _chainCount;

    public XmlLookahead(XmlLayout layout, int lookaheadBytes)
    {
        _layout = layout;
        _limit = lookaheadBytes;
    }

    public void Piece(in XmlPiece piece, ReadOnlySpan<byte> bytes)
    {
        if (!_buffering)
        {
            if (_layout.InCopy || !piece.First || piece.Kind != XmlTokenKind.StartTag)
            {
                // A start tag reaching its end here began before a fallback: structural unless preserved.
                _layout.Piece(piece.Kind, bytes, piece.Offset, piece.First, piece.Last, piece.Preserve);
                return;
            }
            _buffering = true;
        }
        Buffer(piece, bytes);
    }

    /// <summary>On an error: the open elements are formatted structurally and everything buffered is written.</summary>
    public void Abort()
    {
        if (_buffering)
        {
            DecideOpen(_chainCount);
            FlushAll();
        }
        _layout.Abort();
    }

    private void Buffer(in XmlPiece piece, ReadOnlySpan<byte> bytes)
    {
        if (piece.First)
        {
            if (piece.Kind is not (XmlTokenKind.Text or XmlTokenKind.EndTag) && _chainCount > 0)
                _chain[_chainCount - 1].HasChild = true;
            if (_count == _records.Length) Array.Resize(ref _records, _records.Length * 2);
            _records[_count++] = new Record { Offset = piece.Offset, Start = _length, Kind = piece.Kind };
        }
        if (piece.Kind == XmlTokenKind.Text && _chainCount > 0)
        {
            ref Open top = ref _chain[_chainCount - 1];
            if (!top.HasText && bytes.ContainsAnyExcept(Whitespace)) top.HasText = true;
            if (!top.HasLf && bytes.Contains((byte)'\n')) top.HasLf = true;
        }
        if (_length + bytes.Length > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + bytes.Length));
        bytes.CopyTo(_buffer.AsSpan(_length));
        _length += bytes.Length;

        if (piece.Last)
        {
            ref Record record = ref _records[_count - 1];
            record.Complete = true;
            record.Kind = piece.Kind;
            switch (piece.Kind)
            {
                case XmlTokenKind.StartTag:
                    if (piece.Preserve) record.Decision = Decision.Copy;
                    if (_chainCount == _chain.Length) Array.Resize(ref _chain, _chain.Length * 2);
                    _chain[_chainCount++] = new Open { Record = _count - 1, Preserve = piece.Preserve };
                    if (_chainCount == 1 && piece.Preserve)
                    {
                        FlushAll();
                        return;
                    }
                    break;
                case XmlTokenKind.EmptyTag when _chainCount == 0:
                    FlushAll();
                    return;
                case XmlTokenKind.EndTag when _chainCount > 0:
                    Decide(_chain[--_chainCount]);
                    if (_chainCount == 0)
                    {
                        FlushAll();
                        return;
                    }
                    break;
            }
        }

        while (_buffering && (_length >= _limit || _count >= MaxRecords)) Fallback();
    }

    private void Decide(Open element)
    {
        ref Record record = ref _records[element.Record];
        if (record.Decision != Decision.None) return;
        bool copy = element.HasText || !(element.HasChild || element.HasLf);
        record.Decision = copy ? Decision.Copy : Decision.Structural;
    }

    /// <summary>The buffer is full: see the class comment.</summary>
    private void Fallback()
    {
        int preserved = 0;
        while (preserved < _chainCount && !_chain[preserved].Preserve) preserved++;
        bool textOnlyInner = preserved == _chainCount && _chainCount > 1 && !_chain[_chainCount - 1].HasChild;
        if (!textOnlyInner)
        {
            DecideOpen(preserved);   // elements inside a preserved one are copied with it
            FlushAll();
            return;
        }

        DecideOpen(_chainCount - 1);
        Open inner = _chain[_chainCount - 1];
        Emit(0, inner.Record);
        int shift = _records[inner.Record].Start;
        _buffer.AsSpan(shift, _length - shift).CopyTo(_buffer);
        _length -= shift;
        _records.AsSpan(inner.Record, _count - inner.Record).CopyTo(_records);
        _count -= inner.Record;
        for (int i = 0; i < _count; i++) _records[i].Start -= shift;
        inner.Record = 0;
        _chain[0] = inner;
        _chainCount = 1;
    }

    /// <summary>The first <paramref name="count"/> open elements are formatted structurally.</summary>
    private void DecideOpen(int count)
    {
        for (int i = 0; i < count; i++)
        {
            ref Record record = ref _records[_chain[i].Record];
            if (record.Decision == Decision.None) record.Decision = Decision.Structural;
        }
    }

    private void FlushAll()
    {
        Emit(0, _count);
        _count = 0;
        _length = 0;
        _chainCount = 0;
        _buffering = false;
    }

    private void Emit(int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            Record record = _records[i];
            int end = i + 1 < _count ? _records[i + 1].Start : _length;
            _layout.Piece(record.Kind, _buffer.AsSpan(record.Start, end - record.Start), record.Offset, first: true,
                record.Complete, record.Decision == Decision.Copy);
        }
    }
}
