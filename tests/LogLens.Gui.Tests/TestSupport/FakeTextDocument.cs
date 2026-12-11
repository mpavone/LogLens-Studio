using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Text;
using LogLens.Gui.TextView;

namespace LogLens.Gui.Tests.TestSupport;

/// <summary>In-memory <see cref="ITextDocument"/> of generated lines ("line {n}"), each terminated by LF.
/// Counts <see cref="TryGetLine"/> calls; reads wait for <paramref name="readGate"/> when given. With
/// <paramref name="lineChars"/> &gt; 0 every line is that many 'x' chars instead. After <see cref="Disposed"/> is set,
/// reads throw <see cref="ObjectDisposedException"/>.</summary>
internal sealed class FakeTextDocument(long lineCount, ManualResetEventSlim? readGate = null, int lineChars = 0) : ITextDocument
{
    public const string DisposedMessage = "FakeTextDocument-disposed-marker";
    public volatile bool Disposed;

    /// <summary>When set, reads (after the gate) throw the exception it returns.</summary>
    public volatile Func<Exception>? FailWith;

    private long _reads;

    public long Reads => Interlocked.Read(ref _reads);
    public DetectedEncoding Encoding { get; } = new(TextEncodingKind.Utf8, new UTF8Encoding(false), 0);
    public long ByteLength => lineCount * 16;
    public long LineCount => lineCount;
    public long IndexedBytes => ByteLength;
    public bool IsIndexComplete => true;
    public LineEnding DominantLineEnding => LineEnding.Lf;
    public long LfCount => lineCount;
    public long CrLfCount => 0;
    public (long Line, long Bytes) LongestLine => (0, 16);

    public static string TextOf(long line) => $"line {line}";

    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes) =>
        TryGetLine(line, out var t, maxBytes) ? t : throw new ArgumentOutOfRangeException(nameof(line));

    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        Interlocked.Increment(ref _reads);
        readGate?.Wait(TimeSpan.FromSeconds(30));
        if (Disposed) throw new ObjectDisposedException(DisposedMessage);
        if (FailWith is { } fail) throw fail();
        if (line < 0 || line >= lineCount) { text = default; return false; }
        string s = lineChars > 0 ? new string('x', lineChars) : TextOf(line);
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

/// <summary>Fixed identity rows over <see cref="FakeTextDocument"/>.</summary>
internal sealed class FakeRowSource(long rowCount) : IRowSource
{
    public long RowCount => rowCount;
    public long Version => 0;
    public long DocumentLine(long row) => row;
    public long RowOfLine(long documentLine) => documentLine < rowCount ? Math.Max(0, documentLine) : -1;
    public event EventHandler? Changed { add { } remove { } }
}
