using System.Buffers;
using System.Diagnostics;
using MLogPad.Core.IO;
using MLogPad.Core.Text;

namespace MLogPad.Core.Documents;

/// <summary>
/// A read-only log file: encoding detected on open, lines indexed in the background, line text
/// read on demand through an LRU block cache. All public members are thread-safe.
/// </summary>
public sealed class LogDocument : ITextDocument, IDisposable
{
    private const int InitialLineBuffer = 4096;
    private const int ForwardScanChunk = 65536;
    /// <summary>Most bytes a forward LF search outside the index may read on the caller's thread.</summary>
    internal const int MaxForwardSearchBytes = 4 * 1024 * 1024;
    private const long LfNotFound = -1;      // EOF reached without an LF
    private const long LfUndetermined = -2;  // search bound reached first
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    private readonly GuardedFileSource _source;
    private readonly BlockCache _cache;
    private readonly LineIndex _index = new();
    private readonly LineScanner _scanner;
    private readonly CodeUnits _units;
    private readonly SerialEventDispatcher _events;

    private long _length;
    private long _scanEnd = long.MaxValue; // effective end of the current/last scan
    private volatile bool _scanRunning;
    private CancellationTokenSource _indexCts = new();
    private Task _indexTask = Task.CompletedTask;
    private int _disposed;

    private LogDocument(string path, GuardedFileSource source, DetectedEncoding encoding, long length, LogDocumentOptions options)
    {
        Path = path;
        _source = source;
        Encoding = encoding;
        _length = length;
        _units = new CodeUnits(encoding);
        _cache = new BlockCache(source, options.BlockSize, options.CacheBudgetBytes);
        _scanner = new LineScanner(_index, encoding, options.ScanBufferSize);
        _events = new SerialEventDispatcher(this, () => Changed);
    }

    /// <summary>
    /// Opens <paramref name="path"/>, detects the encoding from the first
    /// <see cref="EncodingDetector.SampleSize"/> bytes and starts background indexing.
    /// </summary>
    public static LogDocument Open(string path, LogDocumentOptions? options = null) =>
        Open(path, options, startIndexing: true);

    /// <summary>Test seam: <paramref name="startIndexing"/> false leaves indexing to <see cref="StartIndexing"/>.</summary>
    internal static LogDocument Open(string path, LogDocumentOptions? options, bool startIndexing)
    {
        ArgumentNullException.ThrowIfNull(path);
        options ??= new LogDocumentOptions();
        var file = FileSource.Open(path, options.LockMode);
        try
        {
            long length = file.Length;
            var sample = new byte[(int)Math.Min(EncodingDetector.SampleSize, length)];
            int n = file.Read(0, sample);
            var span = sample.AsSpan(0, n);
            var encoding = options.EncodingOverride is { } e
                ? EncodingDetector.FromEncoding(e, span)
                : EncodingDetector.Detect(span, options.FallbackCodePage, sampleIsWholeFile: length <= EncodingDetector.SampleSize);

            var doc = new LogDocument(path, new GuardedFileSource(file), encoding, length, options);
            if (startIndexing) doc.StartIndexing();
            return doc;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public string Path { get; }
    public LockMode LockMode => _source.LockMode;
    public DetectedEncoding Encoding { get; }
    public long ByteLength => Volatile.Read(ref _length);
    public long LineCount => _index.LineCount;
    public LineEnding DominantLineEnding => _index.DominantLineEnding;

    /// <summary>The last scan reached the length observed when it started, and no scan is running.</summary>
    public bool IsIndexComplete => !_scanRunning && _index.ScannedBytes >= Volatile.Read(ref _scanEnd);

    /// <summary>Task 9.</summary>
    public bool Follow { get; set; }

    /// <summary>Task 9.</summary>
    public bool IsDeleted { get; private set; }

    public event EventHandler<DocumentChangedEventArgs>? Changed;

    public void ChangeLockMode(LockMode mode) => _source.ChangeLockMode(mode);

    /// <summary>Task 9.</summary>
    public Task CheckForChangesAsync() => throw new NotImplementedException();

    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes)
    {
        long count = _index.LineCount;
        ArgumentOutOfRangeException.ThrowIfNegative(line);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(line, count);
        long start = _index.GetLineStart(line);
        long next = line + 1 < count ? _index.GetLineStart(line + 1) : -1;
        return ReadLineCore(start, line, maxBytes, next);
    }

    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes)
    {
        long start = Math.Max(startOffset, Encoding.PreambleLength);
        return ReadLineCore(start, IndexedLineStartingAt(start), maxBytes, knownNext: -1);
    }

    public long FindNextLineStart(long byteOffset)
    {
        int unit = _units.Size;
        long pre = Encoding.PreambleLength;
        long length = ByteLength;
        if (byteOffset <= pre) return length > pre ? pre : length;
        long offset = pre + (byteOffset - pre + unit - 1) / unit * unit;

        // A line start at `offset` or later follows the first LF at or after `offset - unit`.
        long scanFrom = offset - unit;
        long scanned = _index.ScannedBytes;
        if (offset <= scanned)
        {
            long count = _index.LineCount;
            long l = _index.FindLine(offset);
            if (l >= 0 && _index.GetLineStart(l) == offset) return offset;
            if (l + 1 < count) return _index.GetLineStart(l + 1);
            // Past the last indexed start: the only unindexed LF in the scanned range can be
            // the one ending exactly at `scanned` (its line start waits for more data).
            scanFrom = Math.Max(scanFrom, scanned - unit);
        }

        long lf = FindLf(scanFrom);
        return lf switch
        {
            >= 0 => lf + unit,
            LfUndetermined => -1,
            _ => length,
        };
    }

    public long LineAtOffset(long byteOffset)
    {
        if (byteOffset < 0 || byteOffset >= _index.ScannedBytes) return -1;
        return _index.FindLine(byteOffset);
    }

    public int ReadBytes(long offset, Span<byte> destination) => _cache.Read(offset, destination);

    /// <summary>
    /// Completes when the current indexing run finishes (also when it was cancelled, e.g. by
    /// <see cref="Dispose"/>); rethrows an indexing I/O failure.
    /// </summary>
    public async Task WaitForIndexAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var task = Volatile.Read(ref _indexTask);
            try
            {
                await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (task.IsCanceled && !ct.IsCancellationRequested)
            {
            }
            if (ReferenceEquals(task, Volatile.Read(ref _indexTask))) return;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Pending events are dropped; never wait for handlers (Dispose may run inside one).
        _events.Complete();
        _indexCts.Cancel();
        bool stopped;
        try
        {
            stopped = _indexTask.Wait(DisposeWait);
        }
        catch (AggregateException)
        {
            stopped = true; // cancelled or failed: finished either way
        }
        // A scan still running after the timeout keeps using the token; leave its source alive
        // (the file below falls back to open-per-read once its handle is closed).
        if (stopped) _indexCts.Dispose();
        _source.Dispose();
    }

    // ---- Indexing ----

    /// <summary>Starts (or, for Task 9, restarts) background indexing from the scanner's position.
    /// Callers must ensure no indexing run is in progress.</summary>
    internal void StartIndexing()
    {
        Volatile.Write(ref _scanEnd, long.MaxValue);
        _scanRunning = true;
        var ct = _indexCts.Token;
        Volatile.Write(ref _indexTask, Task.Run(() => RunIndexing(ct), ct));
    }

    private void RunIndexing(CancellationToken ct)
    {
        try
        {
            long length = _source.Length;
            Volatile.Write(ref _length, length);
            Volatile.Write(ref _scanEnd, EffectiveScanEnd(length));

            var clock = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            _scanner.Scan(_source, length, ct, _ =>
            {
                if (clock.Elapsed - lastReport < ProgressInterval) return;
                lastReport = clock.Elapsed;
                Raise(DocumentChangeKind.IndexProgress, length, length);
            });
        }
        finally
        {
            _scanRunning = false;
        }
        // The scanner may return normally on a cancelled token when there was nothing to scan.
        ct.ThrowIfCancellationRequested();
        long final = ByteLength;
        Raise(DocumentChangeKind.IndexCompleted, final, final);
    }

    /// <summary>Where the scanner stops for <paramref name="length"/>: whole code units after the preamble.</summary>
    private long EffectiveScanEnd(long length)
    {
        long pre = Encoding.PreambleLength;
        return length <= pre ? 0 : length - (length - pre) % _units.Size;
    }

    /// <summary>Queues the event for the background dispatcher; never runs handlers here.</summary>
    private void Raise(DocumentChangeKind kind, long oldLength, long newLength) =>
        _events.Post(new DocumentChangedEventArgs(kind, oldLength, newLength));

    // ---- Line reading ----

    private long IndexedLineStartingAt(long start)
    {
        if (start >= _index.ScannedBytes) return -1;
        long l = _index.FindLine(start);
        return l >= 0 && _index.GetLineStart(l) == start ? l : -1;
    }

    /// <summary>
    /// Reads the line at <paramref name="start"/> through the cache. <paramref name="knownNext"/>
    /// is the next line start from the index, or -1. Never throws for offsets beyond the file:
    /// whatever can still be read is returned.
    /// </summary>
    private LineText ReadLineCore(long start, long line, int maxBytes, long knownNext)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        int unit = _units.Size;
        // Room for the content up to maxBytes plus CR+LF, so a line of exactly maxBytes is seen whole.
        int cap = (int)Math.Min((long)maxBytes + 2L * unit, Array.MaxLength);

        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Min(cap, InitialLineBuffer));
        try
        {
            int filled = 0, searched = 0, lf = -1;
            bool eof = false;
            while (true)
            {
                int limit = Math.Min(buf.Length, cap);
                if (filled == limit)
                {
                    if (limit == cap) break;
                    var bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min(cap, 2L * buf.Length));
                    buf.AsSpan(0, filled).CopyTo(bigger);
                    ArrayPool<byte>.Shared.Return(buf);
                    buf = bigger;
                    limit = Math.Min(buf.Length, cap);
                }
                int want = limit - filled;
                int n = _cache.Read(start + filled, buf.AsSpan(filled, want));
                filled += n;
                int aligned = filled - filled % unit;
                int hit = _units.IndexOfLf(buf.AsSpan(searched, aligned - searched));
                if (hit >= 0) { lf = searched + hit; break; }
                searched = aligned;
                if (n < want) { eof = true; break; }
            }

            long contentEnd, next;
            if (lf >= 0)
            {
                int c = _units.IsUnit(buf, lf - unit, '\r') ? lf - unit : lf;
                contentEnd = start + c;
                next = start + lf + unit;
            }
            else if (eof)
            {
                contentEnd = next = start + filled;
            }
            else
            {
                // Longer than the buffer cap: locate the real end without decoding it (bounded
                // search when not indexed; -1 = not determinable yet).
                long scannedTo = start + searched;
                next = knownNext >= scannedTo + unit ? knownNext : FindNextLineStart(scannedTo);
                if (next < 0)
                {
                    contentEnd = next = -1;
                }
                else
                {
                    next = Math.Max(scannedTo, next);
                    contentEnd = TerminatorStart(start, next);
                }
            }

            // Without an LF or EOF in the buffer the content is longer than maxBytes.
            bool truncated = contentEnd < 0 || contentEnd - start > maxBytes;
            long contentBytes = contentEnd - start;
            int decode = truncated
                ? _units.TrimToCodePoint(buf, Math.Min(maxBytes, filled))
                : (int)contentBytes;
            string text = Encoding.Encoding.GetString(buf, 0, decode);
            return new LineText(line, start, contentEnd, next, text, truncated);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>Start of the LF or CRLF that ends just before <paramref name="next"/>, or
    /// <paramref name="next"/> itself when the line has no terminator (end of file).</summary>
    private long TerminatorStart(long start, long next)
    {
        int unit = _units.Size;
        Span<byte> tail = stackalloc byte[4];
        long from = Math.Max(start, next - 2L * unit);
        int n = _cache.Read(from, tail[..(int)(next - from)]);
        int lfPos = (int)(next - from) - unit;
        if (n < next - from || !_units.IsUnit(tail, lfPos, '\n')) return next;
        return _units.IsUnit(tail, lfPos - unit, '\r') ? next - 2L * unit : next - unit;
    }

    /// <summary>
    /// Offset of the first LF code unit at or after <paramref name="from"/>; <see cref="LfNotFound"/>
    /// when the file ends first; <see cref="LfUndetermined"/> after <see cref="MaxForwardSearchBytes"/>
    /// without either (keeps the caller's thread from walking a huge unindexed line).
    /// </summary>
    private long FindLf(long from)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(ForwardScanChunk);
        try
        {
            long pos = from;
            long end = from + MaxForwardSearchBytes;
            while (pos < end)
            {
                int want = (int)Math.Min(ForwardScanChunk, end - pos);
                int n = _cache.Read(pos, buf.AsSpan(0, want));
                int aligned = n - n % _units.Size;
                if (aligned == 0) return LfNotFound;
                int hit = _units.IndexOfLf(buf.AsSpan(0, aligned));
                if (hit >= 0) return pos + hit;
                pos += aligned;
            }
            // Bound reached: distinguish "file ends exactly here" from "line goes on".
            return _cache.Read(pos, buf.AsSpan(0, _units.Size)) < _units.Size ? LfNotFound : LfUndetermined;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
