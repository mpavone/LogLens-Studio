using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;

namespace LogLens.Gui.Tests.TestSupport;

/// <summary>Lines from a replaceable array.</summary>
internal sealed class ListDocument(string[] lines) : ITextDocument
{
    public volatile string[] Lines = lines;
    public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
    public long ByteLength => Lines.Length * 1024L;
    public long LineCount => Lines.Length;
    public long IndexedBytes => ByteLength;
    public bool IsIndexComplete => true;
    public LineEnding DominantLineEnding => LineEnding.Lf;
    public long LfCount => LineCount;
    public long CrLfCount => 0;
    public (long Line, long Bytes) LongestLine => (0, 1024);
    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
        TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));
    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        var l = Lines;
        if (line < 0 || line >= l.Length) { text = default; return false; }
        text = new LineText(line, line * 1024, line * 1024 + l[line].Length, (line + 1) * 1024, l[line], false);
        return true;
    }
    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => GetLine(startOffset / 1024, maxBytes);
    public long FindNextLineStart(long byteOffset) => byteOffset;
    public long LineAtOffset(long byteOffset) => byteOffset / 1024;
    public int ReadBytes(long offset, Span<byte> destination) => 0;
    public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
    public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
}
