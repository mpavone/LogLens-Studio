using System.Collections.Concurrent;
using MLogPad.Core.Documents;
using MLogPad.Core.Text;

namespace MLogPad.Core.Tests.TestSupport;

/// <summary>
/// Delegates to a real document; records the threads that read content and can report a
/// different <see cref="ByteLength"/> (simulates a document whose length grew ahead of its index).
/// </summary>
public sealed class RecordingDocument(ITextDocument inner) : ITextDocument
{
    /// <summary>Threads of every content read (line, offset and byte lookups); compared by
    /// reference, as managed thread ids can be reused once a thread ends.</summary>
    public ConcurrentBag<Thread> ReadThreads { get; } = new();

    public Func<long>? ByteLengthOverride { get; set; }

    private void Record() => ReadThreads.Add(Thread.CurrentThread);

    public DetectedEncoding Encoding => inner.Encoding;
    public long ByteLength => ByteLengthOverride?.Invoke() ?? inner.ByteLength;
    public long LineCount => inner.LineCount;
    public long IndexedBytes => inner.IndexedBytes;
    public bool IsIndexComplete => inner.IsIndexComplete;
    public LineEnding DominantLineEnding => inner.DominantLineEnding;
    public long LfCount => inner.LfCount;
    public long CrLfCount => inner.CrLfCount;
    public (long Line, long Bytes) LongestLine => inner.LongestLine;

    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes)
    {
        Record();
        return inner.GetLine(line, maxBytes);
    }

    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        Record();
        return inner.TryGetLine(line, out text, maxBytes);
    }

    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes)
    {
        Record();
        return inner.ReadLineAt(startOffset, maxBytes);
    }

    public long FindNextLineStart(long byteOffset)
    {
        Record();
        return inner.FindNextLineStart(byteOffset);
    }

    public long LineAtOffset(long byteOffset)
    {
        Record();
        return inner.LineAtOffset(byteOffset);
    }

    public int ReadBytes(long offset, Span<byte> destination)
    {
        Record();
        return inner.ReadBytes(offset, destination);
    }

    public Task WaitForIndexAsync(CancellationToken ct = default) => inner.WaitForIndexAsync(ct);

    public event EventHandler<DocumentChangedEventArgs>? Changed
    {
        add => inner.Changed += value;
        remove => inner.Changed -= value;
    }
}
