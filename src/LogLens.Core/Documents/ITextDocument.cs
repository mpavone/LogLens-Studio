using LogLens.Core.Text;

namespace LogLens.Core.Documents;

/// <summary>Read access to a (possibly still indexing) text document. All members are thread-safe.</summary>
public interface ITextDocument
{
    DetectedEncoding Encoding { get; }

    /// <summary>Length in bytes as last observed.</summary>
    long ByteLength { get; }

    /// <summary>Lines indexed so far.</summary>
    long LineCount { get; }

    /// <summary>Bytes of the current content scanned by the indexer so far (from 0, preamble
    /// included); equals the indexed end of <see cref="ByteLength"/> once <see cref="IsIndexComplete"/>.
    /// Starts again from 0 when the document reloads.</summary>
    long IndexedBytes { get; }

    bool IsIndexComplete { get; }

    LineEnding DominantLineEnding { get; }

    /// <summary>Number of LF terminators scanned so far, including the LF of every CRLF
    /// (pure LF lines = <see cref="LfCount"/> - <see cref="CrLfCount"/>).</summary>
    long LfCount { get; }

    /// <summary>Number of CRLF terminators scanned so far (each also counted in <see cref="LfCount"/>).</summary>
    long CrLfCount { get; }

    /// <summary>The longest line scanned so far as (0-based line number, length in bytes). The length runs from
    /// the line start to the next line start (it includes the terminator; the last line runs to
    /// <see cref="IndexedBytes"/>); the first of equally long lines wins; (0, 0) for an empty document. Maintained
    /// by the indexer, so reading it costs nothing and never touches the file.</summary>
    (long Line, long Bytes) LongestLine { get; }

    /// <summary>Reads indexed line <paramref name="line"/> (0 ≤ line &lt; LineCount). For the last
    /// indexed line, followed by a huge unindexed tail, <see cref="LineText.ContentEndOffset"/> and
    /// <see cref="LineText.NextLineStart"/> can be -1 (end not determinable yet; see <see cref="LineText"/>).</summary>
    LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes);

    /// <summary>Like <see cref="GetLine"/> but returns false (and <c>default</c>) when
    /// <paramref name="line"/> is outside the indexed lines of the current generation (for example
    /// after a reload); never throws <see cref="ArgumentOutOfRangeException"/> for the line number.</summary>
    bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes);

    /// <summary>Reads the line starting at <paramref name="startOffset"/>; needs no index. Never
    /// blocks on long unindexed lines: their end may come back as -1 (see <see cref="LineText"/>).</summary>
    LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes);

    /// <summary>First line start ≥ <paramref name="byteOffset"/>; ByteLength if none; -1 if not
    /// determinable yet (no LF within a bounded search beyond the indexed region).</summary>
    long FindNextLineStart(long byteOffset);

    /// <summary>Line containing <paramref name="byteOffset"/>; -1 if the offset is not yet indexed.</summary>
    long LineAtOffset(long byteOffset);

    int ReadBytes(long offset, Span<byte> destination);

    Task WaitForIndexAsync(CancellationToken ct = default);

    event EventHandler<DocumentChangedEventArgs>? Changed;
}
