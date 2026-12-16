using LogLens.Core.Viewing;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests.TestSupport;

/// <summary>Lines of <paramref name="lineBytes"/> bytes each (offset = line × lineBytes); the text is the first
/// <c>min(maxBytes, lineBytes)</c> 'x' chars. Counts reads and calls <see cref="OnRead"/> after each one.</summary>
internal sealed class ScriptedDocument(long lineCount, long lineBytes) : ITextDocument
{
    public int Reads;
    public Action<int>? OnRead;
    public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
    public long ByteLength => lineCount * lineBytes;
    public long LineCount => lineCount;
    public long IndexedBytes => ByteLength;
    public bool IsIndexComplete => true;
    public LineEnding DominantLineEnding => LineEnding.Lf;
    public long LfCount => lineCount;
    public long CrLfCount => 0;
    public (long Line, long Bytes) LongestLine => (0, lineBytes);

    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
        TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));

    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        int n = Interlocked.Increment(ref Reads);
        text = default;
        if (line < 0 || line >= lineCount) return false;
        long start = line * lineBytes, content = lineBytes - 1;
        int chars = (int)Math.Min(maxBytes, content);
        text = new LineText(line, start, start + content, start + lineBytes, new string('x', chars), content > maxBytes);
        OnRead?.Invoke(n);
        return true;
    }

    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => GetLine(startOffset / lineBytes, maxBytes);
    public long FindNextLineStart(long byteOffset) => byteOffset;
    public long LineAtOffset(long byteOffset) => byteOffset / lineBytes;
    public int ReadBytes(long offset, Span<byte> destination) => 0;
    public Task WaitForIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
    public event EventHandler<DocumentChangedEventArgs>? Changed { add { } remove { } }
}

/// <summary>Rows mapping to document lines <c>row × step</c> (step 1 = identity, 2 = a filtered view).</summary>
internal sealed class SteppedRows(long count, long step = 1) : IRowSource
{
    public long VersionValue;
    public long RowCount => count;
    public long Version => Interlocked.Read(ref VersionValue);
    public long DocumentLine(long row) => row * step;
    public long RowOfLine(long documentLine) => documentLine / step;
    public event EventHandler? Changed { add { } remove { } }
}

