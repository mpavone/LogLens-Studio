using MLogPad.Core.Documents;
using MLogPad.Core.Text;

namespace MLogPad.Gui.Tests.TestSupport;

/// <summary>Wraps a document and calls <paramref name="beforeRead"/> (with the 1-based read count) before each line
/// read, on the reading thread; an exception from the inner read is recorded in <see cref="ReadFailure"/>.</summary>
internal sealed class HookedTextDocument(ITextDocument inner, Action<int> beforeRead) : ITextDocument
{
    private int _reads;

    public Exception? ReadFailure { get; private set; }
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

    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        beforeRead(Interlocked.Increment(ref _reads));
        try
        {
            return inner.TryGetLine(line, out text, maxBytes);
        }
        catch (Exception e)
        {
            ReadFailure ??= e;
            throw;
        }
    }

    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes) => inner.ReadLineAt(startOffset, maxBytes);
    public long FindNextLineStart(long byteOffset) => inner.FindNextLineStart(byteOffset);
    public long LineAtOffset(long byteOffset) => inner.LineAtOffset(byteOffset);
    public int ReadBytes(long offset, Span<byte> destination) => inner.ReadBytes(offset, destination);
    public Task WaitForIndexAsync(CancellationToken ct = default) => inner.WaitForIndexAsync(ct);

    public event EventHandler<DocumentChangedEventArgs>? Changed
    {
        add => inner.Changed += value;
        remove => inner.Changed -= value;
    }
}

/// <summary>Passes writes to <paramref name="inner"/> until <paramref name="failAfterBytes"/> bytes were written, then
/// throws an <see cref="IOException"/> like a full disk.</summary>
internal sealed class FullDiskStream(Stream inner, long failAfterBytes) : Stream
{
    public const string Message = "No space left on device";
    private long _written;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (_written + buffer.Length > failAfterBytes) throw new IOException(Message);
        _written += buffer.Length;
        inner.Write(buffer);
    }
}
