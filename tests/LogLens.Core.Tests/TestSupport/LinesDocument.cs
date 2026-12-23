using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;

namespace LogLens.Core.Tests.TestSupport;

/// <summary>In-memory <see cref="ITextDocument"/> whose line <c>n</c> is <c>textOf(n)</c>.</summary>
internal sealed class LinesDocument(long lineCount, Func<long, string> textOf) : ITextDocument
{
    public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
    public long ByteLength => lineCount * 16;
    public long LineCount => lineCount;
    public long IndexedBytes => ByteLength;
    public bool IsIndexComplete => true;
    public LineEnding DominantLineEnding => LineEnding.Lf;
    public long LfCount => lineCount;
    public long CrLfCount => 0;
    public (long Line, long Bytes) LongestLine => (0, 16);

    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
        TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));

    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        if (line < 0 || line >= lineCount) { text = default; return false; }
        string s = textOf(line);
        long start = line * 16;
        text = new LineText(line, start, start + s.Length, start + 16, s, false);
        return true;
    }

    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => GetLine(startOffset / 16, maxBytes);
    public long FindNextLineStart(long byteOffset) => Math.Min(ByteLength, (byteOffset + 15) / 16 * 16);
    public long LineAtOffset(long byteOffset) => byteOffset >= 0 && byteOffset < ByteLength ? byteOffset / 16 : -1;
    public int ReadBytes(long offset, Span<byte> destination) => 0;
    public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
    public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
}
