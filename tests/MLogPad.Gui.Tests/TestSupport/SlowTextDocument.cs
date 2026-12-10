using MLogPad.Core.Documents;
using MLogPad.Core.Text;

namespace MLogPad.Gui.Tests.TestSupport;

/// <summary>Wraps a document so each byte read (the search engine's chunk reads) takes <paramref name="readDelay"/>:
/// a whole-file search then runs long enough to be observed and cancelled midway.</summary>
internal sealed class SlowTextDocument(ITextDocument inner, TimeSpan readDelay) : ITextDocument
{
    public DetectedEncoding Encoding => inner.Encoding;
    public long ByteLength => inner.ByteLength;
    public long LineCount => inner.LineCount;
    public long IndexedBytes => inner.IndexedBytes;
    public bool IsIndexComplete => inner.IsIndexComplete;
    public LineEnding DominantLineEnding => inner.DominantLineEnding;
    public long LfCount => inner.LfCount;
    public long CrLfCount => inner.CrLfCount;
    public (long Line, long Bytes) LongestLine => inner.LongestLine;
    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) => inner.GetLine(line, maxBytes);
    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes) => inner.TryGetLine(line, out text, maxBytes);
    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => inner.ReadLineAt(startOffset, maxBytes);
    public long FindNextLineStart(long byteOffset) => inner.FindNextLineStart(byteOffset);
    public long LineAtOffset(long byteOffset) => inner.LineAtOffset(byteOffset);

    public int ReadBytes(long offset, Span<byte> destination)
    {
        Thread.Sleep(readDelay);
        return inner.ReadBytes(offset, destination);
    }

    public Task WaitForIndexAsync(CancellationToken ct = default) => inner.WaitForIndexAsync(ct);

    public event EventHandler<DocumentChangedEventArgs>? Changed
    {
        add => inner.Changed += value;
        remove => inner.Changed -= value;
    }
}
