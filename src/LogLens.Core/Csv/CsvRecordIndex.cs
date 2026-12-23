using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LogLens.Core.Documents;
using LogLens.Core.Text;

namespace LogLens.Core.Csv;

/// <summary>
/// Quote-aware index of the CSV records of a document, built in the background from the document's bytes (like the
/// line index), following appends and rebuilt when the document reloads or rotates. All public members are
/// thread-safe and never read the document: they only read published index state. No object per record.
/// </summary>
/// <remarks>
/// <para><b>Storage.</b> Record starts live in a <see cref="LineIndex"/> (about 1.25 bytes per record, segments that
/// never move, lock-free readers). Malformed records, and records whose field count differs from the first record's,
/// go in sorted chunked lists, so a regular file costs nothing beyond the starts. Only the delimiter and the quote of
/// <see cref="Dialect"/> affect boundaries; <see cref="CsvDialect.HasHeader"/> is ignored (record 0 is the header).</para>
/// <para><b>The last record.</b> A record whose end is not known yet (no line break after it, or a quoted field still
/// open) is counted: when a run reaches the end of data, a copy of the scanner runs a <c>final</c> scan that ends it at
/// <see cref="IndexedBytes"/> (a quoted field that cannot close then ends the record at its first line break, and the
/// rest is re-scanned, as at a real end of file). These "tail" records are published apart from the stored ones.
/// When the document grows, the original scanner continues from where it stopped, with its state (an open quote
/// included); the tail is replaced, so the last record keeps its number and gets its real end. Only a quote that
/// was open at the old end and closes in the appended data re-splits the tail records after it (a new
/// <see cref="Version"/>, see below).</para>
/// <para><b>Reload safety.</b> Everything derived from one content (encoding, scanner, storage) lives in one storage
/// object; a <see cref="DocumentChangeKind.Reloaded"/> or <see cref="DocumentChangeKind.Rotated"/> builds a new one
/// and publishes it with one reference write, bumping <see cref="Version"/> and raising <see cref="Rebuilt"/>. Every
/// reader captures the published state once per call. Runs are chained (each starts after the previous one ended),
/// so a storage only ever has one writer. Events of an older document generation are ignored, and a run that sees
/// the document's generation change under it, or its length drop below what it scanned, stops without publishing.</para>
/// <para><b>Versions.</b> Within one <see cref="Version"/> published records are never retracted: a record keeps its
/// number and start, and only the last one's end grows. When a quote that was open at the old end closes in appended
/// data and re-splits the tail records, <see cref="Version"/> changes and <see cref="Rebuilt"/> is raised, as on a
/// reload.</para>
/// <para><b>Completion.</b> <see cref="WaitForCompleteAsync"/> waits for the runs queued so far; it can return while
/// <see cref="IsComplete"/> is false, when a run stopped early (the content changed under it: the document's reload
/// event rebuilds the index) or when growth was seen but its event is not delivered yet. A preamble (byte-order
/// mark) belongs to record 0 for <see cref="RecordAtOffset"/>.</para>
/// </remarks>
public sealed class CsvRecordIndex : IDisposable
{
    /// <summary>Bytes read from the document per scan step.</summary>
    internal const int BufferSize = 1 << 20;
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    private readonly ITextDocument _doc;
    private readonly Func<long>? _docGeneration;
    private readonly object _lock = new();
    private readonly Channel<bool> _events = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });
    private Snapshot _current = null!;    // published with Volatile.Write under _lock
    private long _lastVersion;            // under _lock
    private int _pendingRuns;             // queued + running runs
    private int _continueQueued;          // a continuation run is queued and has not started yet
    private volatile bool _deleted;
    private volatile bool _eventsCompleted;
    private CancellationTokenSource _cts = new(); // under _lock; replaced on a rebuild
    private Task _task = Task.CompletedTask;     // latest link of the run chain
    private int _disposed;

    private CsvRecordIndex(ITextDocument doc, CsvDialect dialect, Func<long>? docGeneration)
    {
        _doc = doc;
        Dialect = dialect;
        _docGeneration = docGeneration;
        _ = Task.Run(PumpEventsAsync);
    }

    /// <summary>Starts indexing <paramref name="doc"/> on the thread pool.</summary>
    /// <exception cref="ArgumentException">The dialect's delimiter or quote cannot be used with the document's
    /// encoding.</exception>
    public static CsvRecordIndex Start(ITextDocument doc, CsvDialect dialect) =>
        Start(doc, dialect, doc is LogDocument log ? () => log.Generation : null);

    /// <summary>Test seam: <paramref name="docGeneration"/> reads the document's content generation (null: unknown,
    /// every reload or rotation rebuilds).</summary>
    internal static CsvRecordIndex Start(ITextDocument doc, CsvDialect dialect, Func<long>? docGeneration)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(dialect);
        var index = new CsvRecordIndex(doc, dialect, docGeneration);
        lock (index._lock)
        {
            // Subscribe first: a reload after the generation is read below is then seen as an event.
            doc.Changed += index.OnDocumentChanged;
            try
            {
                var encoding = doc.Encoding;
                var storage = new Storage(index._docGeneration?.Invoke() ?? 0, encoding, new CsvScanner(dialect, encoding));
                // Published before the run is queued: the run reads the current snapshot.
                Volatile.Write(ref index._current, Snapshot.Empty(storage, 0));
                index.QueueRun(storage);
            }
            catch
            {
                doc.Changed -= index.OnDocumentChanged;
                index._events.Writer.TryComplete();
                throw;
            }
        }
        return index;
    }

    public CsvDialect Dialect { get; }

    /// <summary>Encoding of the content indexed (re-read from the document on each rebuild).</summary>
    public DetectedEncoding Encoding => Current.Storage.Encoding;

    /// <summary>Records indexed so far, the last one included even without a line break after it.</summary>
    public long RecordCount => Current.RecordCount;

    /// <summary>Records whose end is known (a line break after them, outside quotes); the records after them, up to
    /// <see cref="RecordCount"/>, were ended at the end of data and may still grow.</summary>
    public long ClosedRecordCount => Current.Closed;

    /// <summary>Bytes covered by the indexed records (from 0, preamble included): the end of the last record.</summary>
    public long IndexedBytes => Current.IndexedBytes;

    /// <summary>No run is queued or running and the last one reached the end of data it observed.</summary>
    public bool IsComplete
    {
        get
        {
            // A new storage's snapshot is incomplete until its run publishes, so the order of these reads is free.
            var c = Current;
            return Volatile.Read(ref _pendingRuns) == 0 && c.Complete;
        }
    }

    /// <summary>Changes on each rebuild, and when appended data re-splits records already published; within one
    /// version records only grow (see the remarks).</summary>
    public long Version => Current.Version;

    /// <summary>Most fields of any indexed record.</summary>
    public int MaxFieldCount => Current.MaxFieldCount;

    /// <summary>Raised on a thread-pool thread while indexing (at most every <see cref="ProgressInterval"/>) and when
    /// a run completes.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised on a thread-pool thread after a reload or rotation replaced the index, or appended data re-split
    /// published records (new <see cref="Version"/>).</summary>
    public event EventHandler? Rebuilt;

    /// <summary>Test seam: least time between two progress <see cref="Changed"/> events of a run.</summary>
    internal TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Bytes of index storage in use: the record starts plus the malformed and field-count lists.</summary>
    internal long ApproximateMemoryBytes
    {
        get
        {
            var s = Current.Storage;
            return s.Starts.ApproximateMemoryBytes + s.Malformed.MemoryBytes + s.OddRecords.MemoryBytes + s.OddCounts.MemoryBytes;
        }
    }

    /// <summary>Start offset of <paramref name="record"/> (0 ≤ record &lt; <see cref="RecordCount"/>).</summary>
    public long RecordStart(long record)
    {
        var c = Current;
        CheckRecord(c, record);
        return StartOf(c, record);
    }

    /// <summary>End of <paramref name="record"/>: the next record's start, or <see cref="IndexedBytes"/> for the last.</summary>
    public long RecordEnd(long record)
    {
        var c = Current;
        CheckRecord(c, record);
        return record + 1 < c.RecordCount ? StartOf(c, record + 1) : c.IndexedBytes;
    }

    /// <summary>Record containing <paramref name="byteOffset"/> (a preamble belongs to the first); -1 if not yet indexed.</summary>
    public long RecordAtOffset(long byteOffset)
    {
        var c = Current;
        long count = c.RecordCount;
        if (byteOffset < 0 || byteOffset >= c.IndexedBytes || count == 0) return -1;
        if (c.Tail is { } tail && byteOffset >= tail.Starts[0])
        {
            int i = Array.BinarySearch(tail.Starts, byteOffset);
            return c.Closed + (i >= 0 ? i : ~i - 1);
        }
        long found = c.Storage.Starts.FindLine(byteOffset);
        return Math.Clamp(found, 0, count - 1);
    }

    /// <summary>The record was cut at its first line break by the size limits (see <see cref="CsvScanner"/>).</summary>
    public bool IsMalformed(long record)
    {
        var c = Current;
        CheckRecord(c, record);
        if (record >= c.Closed) return c.Tail!.Malformed[record - c.Closed];
        return Find(c.Storage.Malformed, record) >= 0;
    }

    public int FieldCount(long record)
    {
        var c = Current;
        CheckRecord(c, record);
        if (record >= c.Closed) return c.Tail!.Fields[record - c.Closed];
        var s = c.Storage;
        long i = Find(s.OddRecords, record);
        return i >= 0 ? s.OddCounts[i] : c.FirstFieldCount;
    }

    /// <summary>
    /// Completes when every run queued so far has finished (also when it was cancelled by a rebuild or
    /// <see cref="Dispose"/>; runs queued meanwhile are awaited too); rethrows a read failure of the latest run.
    /// </summary>
    public async Task WaitForCompleteAsync(CancellationToken ct)
    {
        while (true)
        {
            var task = Volatile.Read(ref _task);
            try
            {
                await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (task.IsCanceled && !ct.IsCancellationRequested)
            {
            }
            if (ReferenceEquals(task, Volatile.Read(ref _task))) return;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _doc.Changed -= OnDocumentChanged;
        // Pending events are dropped; never wait for handlers (Dispose may run inside one).
        _eventsCompleted = true;
        _events.Writer.TryComplete();
        Task task;
        lock (_lock)
        {
            _cts.Cancel();
            task = _task;
        }
        try
        {
            task.Wait(DisposeWait);
        }
        catch (AggregateException)
        {
            // Cancelled or failed: finished either way.
        }
    }

    private Snapshot Current => Volatile.Read(ref _current);
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private static void CheckRecord(Snapshot c, long record)
    {
        if ((ulong)record >= (ulong)c.RecordCount) throw new ArgumentOutOfRangeException(nameof(record));
    }

    private static long StartOf(Snapshot c, long record) =>
        record < c.Closed ? c.Storage.Starts.GetLineStart(record) : c.Tail!.Starts[record - c.Closed];

    /// <summary>Index of <paramref name="key"/> in the sorted <paramref name="list"/>, or -1.</summary>
    private static long Find(ChunkedList<long> list, long key)
    {
        long lo = 0, hi = list.Count - 1;
        while (lo <= hi)
        {
            long mid = lo + (hi - lo) / 2;
            long v = list[mid];
            if (v == key) return mid;
            if (v < key) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    // ---- Document changes ----

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        lock (_lock)
        {
            if (IsDisposed) return;
            var c = Current;
            bool knowsGeneration = _docGeneration is not null;
            switch (e.Kind)
            {
                case DocumentChangeKind.Reloaded or DocumentChangeKind.Rotated:
                    if (knowsGeneration && e.Generation <= c.Storage.DocGeneration) return; // already indexing it
                    _deleted = false;
                    Rebuild(e.Generation);
                    break;
                case DocumentChangeKind.Deleted:
                    if (knowsGeneration && e.Generation != c.Storage.DocGeneration) return;
                    _deleted = true; // keep what is indexed; the running run ends its last record where it stopped
                    break;
                default: // Appended, IndexProgress, IndexCompleted
                    if (knowsGeneration && e.Generation != c.Storage.DocGeneration) return;
                    if (e.Kind == DocumentChangeKind.Appended) _deleted = false; // a file is at the path again
                    if (!_deleted && _doc.ByteLength > c.IndexedBytes) QueueContinue();
                    break;
            }
        }
    }

    /// <summary>Caller holds _lock. Indexes the new content into a new storage and publishes it.</summary>
    private void Rebuild(long docGeneration)
    {
        _cts.Cancel(); // the superseded source is left to the GC: a stopping run may still read its token
        _cts = new CancellationTokenSource();
        var encoding = _doc.Encoding;
        CsvScanner? scanner;
        try
        {
            scanner = new CsvScanner(Dialect, encoding);
        }
        catch (ArgumentException e)
        {
            // The new content's encoding cannot hold the delimiter or quote: no records.
            Trace.TraceWarning($"CSV index: {e.Message}");
            scanner = null;
        }
        var storage = new Storage(docGeneration, encoding, scanner);
        Volatile.Write(ref _current, Snapshot.Empty(storage, ++_lastVersion));
        QueueRun(storage);
        Post(rebuilt: true);
    }

    // ---- Runs ----

    /// <summary>Caller holds _lock. Queues a continuation of the current storage unless one is already waiting.</summary>
    private void QueueContinue()
    {
        if (Interlocked.Exchange(ref _continueQueued, 1) != 0) return;
        QueueRun(Current.Storage);
    }

    /// <summary>Caller holds _lock. Chains a run of <paramref name="storage"/> after the latest one.</summary>
    private void QueueRun(Storage storage)
    {
        Interlocked.Increment(ref _pendingRuns);
        var previous = _task;
        var ct = _cts.Token;
        // No token on Task.Run: the run must always execute to balance _pendingRuns.
        Volatile.Write(ref _task, Task.Run(() => RunAsync(previous, storage, ct)));
    }

    private async Task RunAsync(Task previous, Storage storage, CancellationToken ct)
    {
        bool completed = false;
        try
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Volatile.Write(ref _continueQueued, 0); // growth seen from now on needs another run
            if (!ct.IsCancellationRequested && !IsDisposed) completed = Scan(storage, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingRuns);
        }
        if (completed && Volatile.Read(ref _pendingRuns) == 0) Post(rebuilt: false);
    }

    /// <summary>Scans the storage up to the document's length; returns true when it published a complete index.</summary>
    private bool Scan(Storage s, CancellationToken ct)
    {
        long end = _doc.ByteLength;
        var scanner = s.Scanner;
        if (scanner is null) return Publish(s, s.Closed, null, end, complete: true, ct);
        // Shorter than already scanned (truncated or rotated, the reload event is on its way) or replaced: stop.
        if (end < scanner.ResumeOffset || !IsCurrentContent(s)) return false;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var clock = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            long pos = scanner.ResumeOffset;
            while (pos < end)
            {
                if (ct.IsCancellationRequested) return false;
                if (_deleted)
                {
                    end = pos;
                    break;
                }
                int want = (int)Math.Min(BufferSize, end - pos);
                int n = _doc.ReadBytes(pos, buffer.AsSpan(0, want));
                if (!IsCurrentContent(s)) return false;
                if (n < want) end = pos + n; // shorter than observed: a reload follows
                scanner.Scan(buffer.AsSpan(0, n), pos, s, final: false);
                pos = scanner.ResumeOffset;

                // Records whose end is known; never fewer than published (the last run's tail stays until then).
                s.Starts.Commit(pos, 0, 0);
                if (s.Closed >= Current.RecordCount) Publish(s, s.Closed, null, s.Closed > 0 ? s.LastEnd : 0, complete: false, ct);
                if (clock.Elapsed - lastReport >= ProgressInterval)
                {
                    lastReport = clock.Elapsed;
                    Post(rebuilt: false);
                }
            }

            if (!TryScanTail(s, scanner, end, buffer, ct, out var tail)) return false;
            s.Starts.Commit(end, 0, 0);
            return Publish(s, s.Closed, tail, end, complete: true, ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Ends the open record at <paramref name="end"/> with a <c>final</c> scan on a copy of the scanner, which is
    /// left to continue when the document grows. False when the content changed or the run was cancelled.
    /// </summary>
    private bool TryScanTail(Storage s, CsvScanner scanner, long end, byte[] buffer, CancellationToken ct, out Tail? tail)
    {
        tail = null;
        var copy = scanner.Clone();
        var sink = new TailSink(s.Started > s.Closed ? s.LastStart : -1);
        long pos = end;
        int n = 0;
        while (true)
        {
            bool final = pos + n == end;
            copy.Scan(buffer.AsSpan(0, n), pos, sink, final);
            if (final && copy.ResumeOffset == end) break;
            // A quoted field that can never close ended its record at its first line break: scan the rest again.
            pos = copy.ResumeOffset;
            if (ct.IsCancellationRequested) return false;
            int want = (int)Math.Min(BufferSize, end - pos);
            n = _doc.ReadBytes(pos, buffer.AsSpan(0, want));
            if (n != want || !IsCurrentContent(s)) return false;
        }
        tail = sink.ToTail();
        return true;
    }

    private bool IsCurrentContent(Storage s) => _docGeneration is null || _docGeneration() == s.DocGeneration;

    /// <summary>
    /// Publishes the state unless the storage was superseded or the run cancelled. A state that retracts published
    /// records gets a new <see cref="Version"/> and raises <see cref="Rebuilt"/>.
    /// </summary>
    private bool Publish(Storage s, long closed, Tail? tail, long indexedBytes, bool complete, CancellationToken ct)
    {
        lock (_lock)
        {
            var previous = Current;
            if (ct.IsCancellationRequested || !ReferenceEquals(previous.Storage, s)) return false;
            int max = Math.Max(s.MaxFieldCount, tail?.MaxFieldCount ?? 0);
            int first = closed > 0 ? s.FirstFieldCount : tail?.Fields[0] ?? 0;
            var next = new Snapshot(s, previous.Version, closed, tail, indexedBytes, max, first, complete);
            bool retracts = Retracts(previous, next);
            if (retracts) next = new Snapshot(s, ++_lastVersion, closed, tail, indexedBytes, max, first, complete);
            Volatile.Write(ref _current, next);
            if (retracts) Post(rebuilt: true);
            return true;
        }
    }

    /// <summary>
    /// True when <paramref name="next"/> drops a record of <paramref name="previous"/> or moves its start. Stored
    /// records are final, so only the previous tail (records whose end was not known) can be retracted.
    /// </summary>
    private static bool Retracts(Snapshot previous, Snapshot next)
    {
        if (previous.Tail is not { } tail) return false;
        long count = next.RecordCount;
        for (int i = 0; i < tail.Starts.Length; i++)
        {
            long record = previous.Closed + i;
            if (record >= count || StartOf(next, record) != tail.Starts[i]) return true;
        }
        return false;
    }

    // ---- Events ----

    private void Post(bool rebuilt) => _events.Writer.TryWrite(rebuilt);

    /// <summary>Raises the events in posting order on one pool task; a failing handler is traced and skipped.</summary>
    private async Task PumpEventsAsync()
    {
        await foreach (bool rebuilt in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var handlers = rebuilt ? Rebuilt : Changed;
            if (handlers is null) continue;
            foreach (EventHandler handler in handlers.GetInvocationList())
            {
                if (_eventsCompleted) return;
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch (Exception e)
                {
                    Trace.TraceError($"CSV index event handler failed: {e}");
                }
            }
        }
    }

    // ---- State ----

    /// <summary>Everything derived from one document content; written by one run at a time.</summary>
    private sealed class Storage(long docGeneration, DetectedEncoding encoding, CsvScanner? scanner) : ICsvRecordSink
    {
        public long DocGeneration { get; } = docGeneration;
        public DetectedEncoding Encoding { get; } = encoding;
        public CsvScanner? Scanner { get; } = scanner;
        public LineIndex Starts { get; } = new();
        public ChunkedList<long> Malformed { get; } = new();
        public ChunkedList<long> OddRecords { get; } = new(); // records whose field count differs from record 0's
        public ChunkedList<int> OddCounts { get; } = new();   // their field counts, in the same order

        // Writer-only (read by readers through a published snapshot).
        public long Started { get; private set; }
        public long Closed { get; private set; }
        public long LastStart { get; private set; } = -1;
        public long LastEnd { get; private set; }
        public int FirstFieldCount { get; private set; }
        public int MaxFieldCount { get; private set; }

        public void RecordStart(long offset)
        {
            Starts.Append(offset);
            Started++;
            LastStart = offset;
        }

        public void RecordEnd(long nextStart, int fieldCount, bool malformed)
        {
            long record = Closed;
            if (malformed) Malformed.Add(record);
            if (record == 0)
            {
                FirstFieldCount = fieldCount;
            }
            else if (fieldCount != FirstFieldCount)
            {
                OddCounts.Add(fieldCount); // before the record number: readers find the count once they find the record
                OddRecords.Add(record);
            }
            if (fieldCount > MaxFieldCount) MaxFieldCount = fieldCount;
            LastEnd = nextStart;
            Closed = record + 1;
        }
    }

    /// <summary>The records a final scan ended at the end of data; replaced by the next run.</summary>
    private sealed class Tail(long[] starts, int[] fields, bool[] malformed)
    {
        public long[] Starts { get; } = starts;
        public int[] Fields { get; } = fields;
        public bool[] Malformed { get; } = malformed;
        public int MaxFieldCount { get; } = fields.Max();
    }

    private sealed class TailSink(long openStart) : ICsvRecordSink
    {
        private readonly List<long> _starts = [];
        private readonly List<int> _fields = [];
        private readonly List<bool> _malformed = [];
        private long _open = openStart;

        public void RecordStart(long offset) => _open = offset;

        public void RecordEnd(long nextStart, int fieldCount, bool malformed)
        {
            _starts.Add(_open);
            _fields.Add(fieldCount);
            _malformed.Add(malformed);
        }

        public Tail? ToTail() => _starts.Count == 0 ? null : new Tail([.. _starts], [.. _fields], [.. _malformed]);
    }

    /// <summary>Published index state: one reference, so readers see consistent counts, tail and storage.</summary>
    private sealed class Snapshot(Storage storage, long version, long closed, Tail? tail, long indexedBytes,
        int maxFieldCount, int firstFieldCount, bool complete)
    {
        public static Snapshot Empty(Storage storage, long version) => new(storage, version, 0, null, 0, 0, 0, complete: false);

        public Storage Storage { get; } = storage;
        public long Version { get; } = version;
        /// <summary>Records stored in <see cref="Storage"/>; the tail's records follow them.</summary>
        public long Closed { get; } = closed;
        public Tail? Tail { get; } = tail;
        public long IndexedBytes { get; } = indexedBytes;
        public int MaxFieldCount { get; } = maxFieldCount;
        public int FirstFieldCount { get; } = firstFieldCount;
        public bool Complete { get; } = complete;
        public long RecordCount => Closed + (Tail?.Starts.Length ?? 0);
    }

    /// <summary>
    /// Append-only list in fixed chunks that never move: one writer, lock-free readers of the first
    /// <see cref="Count"/> items (the chunk-pointer array grows by copy-then-publish).
    /// </summary>
    private sealed class ChunkedList<T> where T : unmanaged
    {
        private const int ChunkBits = 12;
        private const int ChunkSize = 1 << ChunkBits;

        private T[][] _chunks = [];
        private long _count;

        public long Count => Volatile.Read(ref _count);

        public long MemoryBytes
        {
            get
            {
                var chunks = Volatile.Read(ref _chunks);
                return chunks.Length * ((long)ChunkSize * Unsafe.SizeOf<T>() + IntPtr.Size);
            }
        }

        public T this[long index] => Volatile.Read(ref _chunks)[index >> ChunkBits][index & (ChunkSize - 1)];

        public void Add(T item)
        {
            long index = _count;
            int chunk = (int)(index >> ChunkBits);
            if (chunk == _chunks.Length)
            {
                var grown = new T[chunk + 1][];
                Array.Copy(_chunks, grown, chunk);
                grown[chunk] = new T[ChunkSize];
                Volatile.Write(ref _chunks, grown);
            }
            _chunks[chunk][index & (ChunkSize - 1)] = item;
            Volatile.Write(ref _count, index + 1); // release: the item above is visible
        }
    }
}
