using System.Buffers;
using System.Diagnostics;
using LogLens.Core.IO;
using LogLens.Core.Text;

namespace LogLens.Core.Documents;

/// <summary>
/// A read-only log file: encoding detected on open, lines indexed in the background, line text
/// read on demand through an LRU block cache, external changes (growth, truncation, rewrite,
/// deletion, rotation) detected by polling. All public members are thread-safe.
/// </summary>
/// <remarks>
/// <para><b>Reload safety.</b> Everything derived from one file content (encoding, line index,
/// scanner) lives in a <see cref="GenerationState"/>. A reload or rotation never clears an index in
/// place: it builds a new generation and publishes it with one reference write. Every reader
/// captures the current generation once per call, so it works on a consistent (possibly
/// superseded) index and never races <see cref="LineIndex.Clear"/>. Bytes are read through the
/// shared cache, so a reader overlapping a reload may get text of the new content; it never throws.</para>
/// <para><b>Serialization.</b> Checks (<see cref="CheckForChangesAsync"/>, timer, watcher hints) run
/// one at a time behind <c>_checkGate</c>. Indexing runs are chained (each starts after the previous
/// one finished), so one index only ever has one writer. State transitions (generation, cancellation
/// source, source swap) and every event post happen under <c>_stateLock</c>, which keeps events in
/// order: an <see cref="DocumentChangeKind.IndexCompleted"/> or <see cref="DocumentChangeKind.IndexProgress"/>
/// of a superseded scan is never posted after the <c>Reloaded</c>/<c>Rotated</c> that superseded it,
/// and <c>IndexCompleted</c> is posted only by the last queued run of the current generation.</para>
/// </remarks>
public sealed class LogDocument : ITextDocument, IDisposable
{
    private const int InitialLineBuffer = 4096;
    private const int ForwardScanChunk = 65536;
    /// <summary>Most bytes a forward LF search outside the index may read on the caller's thread.</summary>
    internal const int MaxForwardSearchBytes = 4 * 1024 * 1024;
    private const long LfNotFound = -1;      // EOF reached without an LF
    private const long LfUndetermined = -2;  // search bound reached first
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    /// <summary>Encoding, index and scanner of one file content; replaced as a whole, never cleared.</summary>
    private sealed class GenerationState
    {
        private long _scanEnd = long.MaxValue; // effective end of the latest scan of this generation

        public GenerationState(DetectedEncoding encoding, int scanBufferSize)
        {
            Encoding = encoding;
            Units = new CodeUnits(encoding);
            Scanner = new LineScanner(Index, encoding, scanBufferSize);
        }

        /// <summary>Assigned under _stateLock before the generation is published; 0 for the first.</summary>
        public long Id { get; set; }
        public DetectedEncoding Encoding { get; }
        public CodeUnits Units { get; }
        public LineIndex Index { get; } = new();
        public LineScanner Scanner { get; }

        public long ScanEnd
        {
            get => Volatile.Read(ref _scanEnd);
            set => Volatile.Write(ref _scanEnd, value);
        }
    }

    private readonly LogDocumentOptions _options;
    private readonly GuardedFileSource _source;
    private readonly RetainedLengthSource _cacheSource; // keeps cached content readable after deletion
    private readonly BlockCache _cache;
    private readonly SerialEventDispatcher _events;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly CancellationTokenSource _monitorCts = new();

    private GenerationState _gen;          // published with Volatile.Write under _stateLock
    private FileChangeMonitor _monitor;    // used only inside a check (behind _checkGate)
    private bool _rotationPending;         // a rotation was seen but not followed yet (check-only)
    private FileChange? _pendingReload;    // a reload the monitor reported but that failed (check-only)
    private long _length;
    private long _lastGenerationId;        // under _stateLock
    private int _pendingScans;             // queued + running indexing runs
    private CancellationTokenSource _indexCts = new();
    private Task _indexTask = Task.CompletedTask; // latest link of the indexing chain
    private volatile bool _follow;
    private volatile bool _isDeleted;
    private FileSystemWatcher? _watcher;
    private int _hintQueued;
    private int _hintedChecks;
    private Task _lastHintTask = Task.CompletedTask;
    private int _disposed;

    private LogDocument(string path, GuardedFileSource source, FileChangeMonitor monitor,
        DetectedEncoding encoding, long length, LogDocumentOptions options)
    {
        Path = path;
        _options = options;
        _source = source;
        _monitor = monitor;
        _length = length;
        _gen = new GenerationState(encoding, options.ScanBufferSize);
        _cacheSource = new RetainedLengthSource(new BusyTolerantSource(source));
        _cache = new BlockCache(_cacheSource, options.BlockSize, options.CacheBudgetBytes);
        _events = new SerialEventDispatcher(this, () => Changed);
    }

    /// <summary>
    /// Opens <paramref name="path"/>, detects the encoding from the first
    /// <see cref="EncodingDetector.SampleSize"/> bytes, starts background indexing and, when
    /// <see cref="LogDocumentOptions.MonitorChanges"/> is set, background change monitoring.
    /// </summary>
    /// <exception cref="FileLockException">The file cannot be opened with the requested lock mode, or
    /// (Detached) another process holds it exclusively so its first bytes cannot be read.</exception>
    /// <exception cref="PathIsDirectoryException"><paramref name="path"/> is a directory.</exception>
    public static LogDocument Open(string path, LogDocumentOptions? options = null) =>
        Open(path, options, startIndexing: true);

    /// <summary>Test seam: <paramref name="startIndexing"/> false leaves indexing to <see cref="StartIndexing"/>.</summary>
    internal static LogDocument Open(string path, LogDocumentOptions? options, bool startIndexing)
    {
        ArgumentNullException.ThrowIfNull(path);
        options ??= new LogDocumentOptions();
        options.Validate();
        var file = FileSource.Open(path, options.LockMode);
        try
        {
            long length = file.Length;
            var encoding = DetectEncoding(file, length, options);
            var monitor = new FileChangeMonitor(file);
            var doc = new LogDocument(path, new GuardedFileSource(file), monitor, encoding, length, options);
            if (startIndexing) doc.StartIndexing();
            if (options.MonitorChanges) doc.StartMonitoring();
            return doc;
        }
        catch (FileBusyException e)
        {
            // Detached, and another process holds the file exclusively: the encoding sample cannot be read.
            file.Dispose();
            throw new FileLockException(path, options.LockMode, e);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public string Path { get; }
    public LockMode LockMode => _source.LockMode;

    /// <summary>Encoding of the current content (re-detected on reload and rotation unless overridden).</summary>
    public DetectedEncoding Encoding => Current.Encoding;
    public long ByteLength => Volatile.Read(ref _length);
    public long LineCount => Current.Index.LineCount;
    public long IndexedBytes => Current.Index.ScannedBytes;
    public LineEnding DominantLineEnding => Current.Index.DominantLineEnding;
    public long LfCount => Current.Index.LfCount;
    public long CrLfCount => Current.Index.CrLfCount;
    public (long Line, long Bytes) LongestLine => Current.Index.LongestLine;

    /// <summary>No indexing run is queued or running and the last one reached the length it observed.</summary>
    public bool IsIndexComplete
    {
        get
        {
            // Generation first: a new generation is published only after its run was counted.
            var g = Current;
            return Volatile.Read(ref _pendingScans) == 0 && g.Index.ScannedBytes >= g.ScanEnd;
        }
    }

    /// <summary>
    /// Tail mode: when the file at <see cref="Path"/> is replaced by a new file (rotation), switch
    /// to it. Turning it on after a rotation was reported switches at the next check.
    /// </summary>
    public bool Follow
    {
        get => _follow;
        set => _follow = value;
    }

    /// <summary>
    /// The path no longer leads to this document's file (deleted, or rotated without
    /// <see cref="Follow"/>). Content already read stays readable; further reads return what the
    /// open handle (or, Detached, the path) still provides. Cleared when the document switches to
    /// the file at the path (rotation with Follow, or a Detached reload/growth).
    /// </summary>
    public bool IsDeleted => _isDeleted;

    public event EventHandler<DocumentChangedEventArgs>? Changed;

    /// <summary>Identifies the current content: 0 for the content opened, incremented each time a
    /// reload or rotation replaces it (with the matching <see cref="DocumentChangeKind.Reloaded"/> or
    /// <see cref="DocumentChangeKind.Rotated"/> event carrying the new value). Line numbers are only
    /// comparable within one generation.
    /// <para>It is not a read barrier: the file can be replaced before the document notices and
    /// publishes the new generation, so a reader that captured the old generation may read bytes of
    /// the new file during the swap. Consumers must re-check <see cref="Generation"/> after reading and
    /// discard what they read when it changed; an unchanged value narrows the window but does not
    /// prove the bytes came from the old file.</para></summary>
    public long Generation => Current.Id;

    /// <summary>
    /// <see cref="Follow"/> only: called when a rotation is about to be followed, after the old
    /// file's growth up to its end (read through the still-open handle) has been indexed and
    /// published, and before the document switches to the new file. The switch waits for the
    /// returned task, so a consumer can finish reading the old content (e.g. `tail -f` prints its
    /// last lines). It runs inside the change check: it must not wait for
    /// <see cref="CheckForChangesAsync"/> or <see cref="ChangeLockMode"/>. The token is cancelled by
    /// <see cref="Dispose"/>; an exception is traced and the switch goes ahead.
    /// With <see cref="LockMode.Detached"/> there is no handle to the old file: its growth since the
    /// last check is lost and the hook sees the content as last indexed.
    /// </summary>
    public Func<CancellationToken, Task>? BeforeFollowSwitch { get; set; }

    /// <summary>
    /// Switches the read mode between <see cref="LockMode.None"/> and <see cref="LockMode.Detached"/> (see
    /// <see cref="FileSource.ChangeLockMode"/>; neither locks the file). Waits for a running check, so it never
    /// interleaves with a reload or rotation.
    /// </summary>
    /// <exception cref="InvalidOperationException">The document is <see cref="IsDeleted"/> or a
    /// rotation is pending: reopening by path would lose the only handle to the content or
    /// silently switch to the new file at the path.</exception>
    /// <exception cref="FileNotFoundException">The path no longer names a file (not yet seen by a check).</exception>
    /// <exception cref="PathIsDirectoryException">The path now names a directory.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    /// <exception cref="FileLockException">Another process holds the file exclusively (switching to None).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="LockMode"/>.</exception>
    /// <remarks>On any failure the previous mode and handle are kept.</remarks>
    public void ChangeLockMode(LockMode mode)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _checkGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_isDeleted || _rotationPending)
                throw new InvalidOperationException(
                    $"Cannot change the lock mode of '{Path}': the file was deleted or replaced at its path; " +
                    "the document keeps reading the content it opened.");
            BeforeSourceLockChange?.Invoke();
            _source.ChangeLockMode(mode);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>Test seam: runs inside <see cref="ChangeLockMode"/> after its checks, just before the reopen.</summary>
    internal Action? BeforeSourceLockChange { get; set; }

    /// <summary>
    /// Polls the file once and reacts: growth extends the index (<c>Appended</c>), truncation or
    /// rewrite reloads (<c>Reloaded</c>), deletion sets <see cref="IsDeleted"/> (<c>Deleted</c>),
    /// rotation switches files with <see cref="Follow"/> (<c>Rotated</c>) or counts as deletion.
    /// Runs on the thread pool; checks never overlap. Completes once the change is applied and the
    /// re-indexing queued (await <see cref="WaitForIndexAsync"/> for the index). No-op after Dispose.
    /// </summary>
    public Task CheckForChangesAsync() => IsDisposed ? Task.CompletedTask : Task.Run(CheckGatedAsync);

    public LineText GetLine(long line, int maxBytes = LineText.DefaultMaxBytes)
    {
        var g = Current;
        long count = g.Index.LineCount;
        ArgumentOutOfRangeException.ThrowIfNegative(line);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(line, count);
        long start = g.Index.GetLineStart(line);
        long next = line + 1 < count ? g.Index.GetLineStart(line + 1) : -1;
        return ReadLineCore(g, start, line, maxBytes, next);
    }

    public bool TryGetLine(long line, out LineText text, int maxBytes = LineText.DefaultMaxBytes)
    {
        var g = Current; // one generation for the range check and the read
        long count = g.Index.LineCount;
        if (line < 0 || line >= count)
        {
            text = default;
            return false;
        }
        long start = g.Index.GetLineStart(line);
        long next = line + 1 < count ? g.Index.GetLineStart(line + 1) : -1;
        text = ReadLineCore(g, start, line, maxBytes, next);
        return true;
    }

    public LineText ReadLineAt(long startOffset, int maxBytes = LineText.DefaultMaxBytes)
    {
        var g = Current;
        long start = Math.Max(startOffset, g.Encoding.PreambleLength);
        return ReadLineCore(g, start, IndexedLineStartingAt(g, start), maxBytes, knownNext: -1);
    }

    public long FindNextLineStart(long byteOffset) => FindNextLineStart(Current, byteOffset);

    public long LineAtOffset(long byteOffset)
    {
        var index = Current.Index;
        if (byteOffset < 0 || byteOffset >= index.ScannedBytes) return -1;
        return index.FindLine(byteOffset);
    }

    public int ReadBytes(long offset, Span<byte> destination) => _cache.Read(offset, destination);

    /// <summary>
    /// Completes when all indexing queued so far has finished (also when it was cancelled, e.g. by
    /// a reload or <see cref="Dispose"/>; runs queued meanwhile are awaited too); rethrows an
    /// indexing I/O failure of the latest run.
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
        _monitorCts.Cancel();
        _watcher?.Dispose();
        Task indexTask;
        lock (_stateLock)
        {
            _indexCts.Cancel();
            indexTask = _indexTask;
        }
        bool stopped;
        try
        {
            stopped = indexTask.Wait(DisposeWait);
        }
        catch (AggregateException)
        {
            stopped = true; // cancelled or failed: finished either way
        }
        // A scan still running after the timeout keeps using the token; leave its source alive
        // (the file below falls back to open-per-read once its handle is closed).
        if (stopped) _indexCts.Dispose();
        // A check still in flight finds the document disposed before changing anything.
        _source.Dispose();
    }

    private GenerationState Current => Volatile.Read(ref _gen);
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private static DetectedEncoding DetectEncoding(IByteSource source, long length, LogDocumentOptions options)
    {
        var sample = new byte[(int)Math.Min(EncodingDetector.SampleSize, length)];
        int n = source.Read(0, sample);
        var span = sample.AsSpan(0, n);
        return options.EncodingOverride is { } e
            ? EncodingDetector.FromEncoding(e, span)
            : EncodingDetector.Detect(span, options.FallbackCodePage, sampleIsWholeFile: length <= EncodingDetector.SampleSize);
    }

    // ---- Change handling ----

    private async Task CheckGatedAsync()
    {
        await _checkGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsDisposed) await CheckCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private async Task CheckCoreAsync()
    {
        if (_rotationPending && _follow && File.Exists(Path))
        {
            await SwitchToPathAsync().ConfigureAwait(false);
            return;
        }

        // The monitor already moved its baseline past a change whose reload failed: retry it now
        // (a newer change found by the poll below would supersede it anyway).
        if (_pendingReload is { } failed)
        {
            Reload(failed);
            if (_pendingReload is not null) return;
        }

        var monitor = _monitor;
        if (_source.Use(_ => monitor.Poll()) is not { } change)
        {
            RequeueInterruptedScan();
            return;
        }
        switch (change.Kind)
        {
            case FileChangeKind.Grew:
                OnGrew(change);
                break;
            case FileChangeKind.Shrunk:
            case FileChangeKind.Replaced:
                Reload(change);
                break;
            case FileChangeKind.Deleted:
                MarkDeleted();
                break;
            case FileChangeKind.Rotated:
                _rotationPending = true;
                if (_follow) await SwitchToPathAsync().ConfigureAwait(false);
                else MarkDeleted();
                break;
        }
    }

    /// <summary>
    /// The latest scan stopped short of its end without a reload or growth to follow it (e.g. a
    /// Detached read refused while another process held the file exclusively): scan again from
    /// where it stopped. Not for a deleted document, whose path no longer leads to its content.
    /// </summary>
    private void RequeueInterruptedScan()
    {
        lock (_stateLock)
        {
            if (IsDisposed || _isDeleted || IsIndexComplete || Volatile.Read(ref _pendingScans) != 0) return;
            QueueScan(Current);
        }
    }

    /// <summary>Growth: drop the cached tail block(s) and continue scanning the same index.</summary>
    private void OnGrew(FileChange change)
    {
        lock (_stateLock)
        {
            if (IsDisposed) return;
            _cache.InvalidateFrom(change.OldLength);
            Volatile.Write(ref _length, change.NewLength);
            if (_source.LockMode == LockMode.Detached) ClearDeleted(); // a file is at the path again
            Raise(DocumentChangeKind.Appended, change.OldLength, change.NewLength, Current.Id);
            QueueScan(Current);
        }
    }

    /// <summary>Truncation or rewrite: re-detect the encoding and index the content from scratch
    /// into a new generation (a Detached document is bound to the path, so this reloads whatever
    /// file is there now). If the file cannot be read now (e.g. locked by another process), the
    /// change is kept and retried at the next check: the monitor has already accepted it.</summary>
    private void Reload(FileChange change)
    {
        GenerationState generation;
        long length;
        try
        {
            ReloadFault?.Invoke();
            length = _source.Length;
            generation = new GenerationState(DetectEncoding(_source, length, _options), _options.ScanBufferSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _pendingReload = change;
            Trace.TraceWarning($"Reload of '{Path}' failed, retrying at the next check: {e.Message}");
            return;
        }
        _pendingReload = null;
        lock (_stateLock)
        {
            if (IsDisposed) return;
            CancelIndexing();
            _cache.Clear();
            Volatile.Write(ref _length, length);
            if (_source.LockMode == LockMode.Detached) ClearDeleted();
            generation.Id = ++_lastGenerationId;
            Raise(DocumentChangeKind.Reloaded, change.OldLength, length, generation.Id);
            Publish(generation);
        }
    }

    /// <summary>Rotation with Follow: open the new file at the path with the same lock mode, finish
    /// the old content (index its growth to its end, then <see cref="BeforeFollowSwitch"/>) and swap
    /// the new file in (source, cache, monitor, index). If the new file cannot be opened yet, the
    /// document counts as deleted and the next check retries.</summary>
    private async Task SwitchToPathAsync()
    {
        FileSource file;
        try
        {
            file = FileSource.Open(Path, _source.LockMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MarkDeleted();
            return;
        }

        bool swapped = false;
        try
        {
            IndexOldFileToEnd();
            await Volatile.Read(ref _indexTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await RunBeforeFollowSwitchAsync().ConfigureAwait(false);
            long oldLength = ByteLength;

            long length = file.Length;
            var generation = new GenerationState(DetectEncoding(file, length, _options), _options.ScanBufferSize);
            var monitor = new FileChangeMonitor(file);
            lock (_stateLock)
            {
                if (IsDisposed) return;
                CancelIndexing();
                if (!_source.Swap(file)) return; // disposes the old file; false (new one disposed) once disposed
                swapped = true;
                _cache.Clear();
                _monitor = monitor;
                _rotationPending = false;
                _pendingReload = null;
                ClearDeleted();
                Volatile.Write(ref _length, length);
                generation.Id = ++_lastGenerationId;
                Raise(DocumentChangeKind.Rotated, oldLength, length, generation.Id);
                Publish(generation);
            }
        }
        finally
        {
            if (!swapped) file.Dispose();
        }
    }

    /// <summary>Rotation: the monitor reports the rotation, not growth of the old file since the
    /// last check. Queue the indexing of that growth, read through the still-open handle (Detached
    /// has none: the path already leads to the new file).</summary>
    private void IndexOldFileToEnd()
    {
        if (_source.LockMode == LockMode.Detached) return;
        long end;
        try
        {
            end = _source.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        long known = ByteLength;
        if (end > known) OnGrew(new FileChange(FileChangeKind.Grew, known, end));
    }

    private async Task RunBeforeFollowSwitchAsync()
    {
        if (BeforeFollowSwitch is not { } hook) return;
        try
        {
            await hook(_monitorCts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"BeforeFollowSwitch of '{Path}' failed, switching anyway: {e.Message}");
        }
    }

    private void MarkDeleted()
    {
        lock (_stateLock)
        {
            if (IsDisposed || _isDeleted) return;
            _isDeleted = true;
            long length = ByteLength;
            // The file may now report 0 bytes (Detached, path gone): keep cached blocks readable.
            _cacheSource.Retain(length);
            Raise(DocumentChangeKind.Deleted, length, length, Current.Id);
        }
    }

    /// <summary>Caller holds _stateLock. The document reads the file at the path again.</summary>
    private void ClearDeleted()
    {
        _isDeleted = false;
        _cacheSource.Release();
    }

    /// <summary>Caller holds _stateLock. Stops the current indexing chain; later runs get a fresh token.</summary>
    private void CancelIndexing()
    {
        _indexCts.Cancel(); // the superseded source is left to the GC: a stopping run may still read its token
        _indexCts = new CancellationTokenSource();
    }

    /// <summary>Caller holds _stateLock. Queues the generation's first scan, then makes it current.</summary>
    private void Publish(GenerationState generation)
    {
        QueueScan(generation);
        Volatile.Write(ref _gen, generation);
    }

    // ---- Background monitoring ----

    private void StartMonitoring()
    {
        _ = MonitorLoopAsync(_options.PollInterval, _monitorCts.Token);
        _watcher = TryCreateWatcher();
    }

    private async Task MonitorLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await BackgroundCheckAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task BackgroundCheckAsync()
    {
        try
        {
            await CheckForChangesAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Trace.TraceError($"Background change check failed for '{Path}': {e}");
        }
    }

    /// <summary>A watcher only hints that a check is worthwhile; polling stays authoritative, so any
    /// watcher failure (unsupported file system, inotify limits, ...) is ignored.</summary>
    private FileSystemWatcher? TryCreateWatcher()
    {
        FileSystemWatcher? watcher = null;
        try
        {
            string full = System.IO.Path.GetFullPath(Path);
            string? dir = System.IO.Path.GetDirectoryName(full);
            if (dir is null) return null;
            watcher = new FileSystemWatcher(dir, System.IO.Path.GetFileName(full))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            watcher.Changed += (_, _) => Hint();
            watcher.Created += (_, _) => Hint();
            watcher.Deleted += (_, _) => Hint();
            watcher.Renamed += (_, _) => Hint();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception)
        {
            watcher?.Dispose();
            return null;
        }
    }

    /// <summary>Test seam: least time between two <see cref="DocumentChangeKind.IndexProgress"/> events of a run.</summary>
    internal TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Test seam: runs at the start of every reload attempt (may throw to simulate a failure).</summary>
    internal Action? ReloadFault { get; set; }

    /// <summary>Test seam: the gate that serializes checks.</summary>
    internal SemaphoreSlim CheckGate => _checkGate;

    /// <summary>Test seam: hinted checks started so far.</summary>
    internal int HintedChecks => Volatile.Read(ref _hintedChecks);

    /// <summary>Test seam: the latest hinted check.</summary>
    internal Task LastHintTask => Volatile.Read(ref _lastHintTask);

    /// <summary>Coalesces watcher bursts: at most one hinted check waits behind the running one.</summary>
    internal void Hint()
    {
        if (IsDisposed || Interlocked.Exchange(ref _hintQueued, 1) != 0) return;
        Interlocked.Increment(ref _hintedChecks);
        Volatile.Write(ref _lastHintTask, Task.Run(HintedCheckAsync));
    }

    /// <summary>The hint flag is cleared only once this check owns the gate, so hints arriving
    /// while it waits are absorbed by it; hints arriving while it runs queue exactly one more.</summary>
    private async Task HintedCheckAsync()
    {
        try
        {
            await _checkGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Volatile.Write(ref _hintQueued, 0);
                if (!IsDisposed) await CheckCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _checkGate.Release();
            }
        }
        catch (Exception e)
        {
            Trace.TraceError($"Background change check failed for '{Path}': {e}");
        }
    }

    // ---- Indexing ----

    /// <summary>Queues an indexing run of the current generation (test seam for delayed start).</summary>
    internal void StartIndexing()
    {
        lock (_stateLock)
        {
            if (!IsDisposed) QueueScan(Current);
        }
    }

    /// <summary>Caller holds _stateLock. Chains a scan of <paramref name="generation"/> after the
    /// latest run, so an index never has two writers.</summary>
    private void QueueScan(GenerationState generation)
    {
        Interlocked.Increment(ref _pendingScans);
        var previous = _indexTask;
        var ct = _indexCts.Token;
        // No token on Task.Run: the run must always execute to balance _pendingScans.
        Volatile.Write(ref _indexTask, Task.Run(() => RunIndexingAsync(previous, generation, ct)));
    }

    private async Task RunIndexingAsync(Task previous, GenerationState g, CancellationToken ct)
    {
        try
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();

            long length = _source.Length;
            lock (_stateLock)
            {
                ct.ThrowIfCancellationRequested();
                Volatile.Write(ref _length, length);
            }
            g.ScanEnd = EffectiveScanEnd(g, length);

            var clock = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            try
            {
                g.Scanner.Scan(_source, length, ct, scanned =>
                {
                    if (clock.Elapsed - lastReport < ProgressInterval) return;
                    lastReport = clock.Elapsed;
                    lock (_stateLock)
                    {
                        if (!ct.IsCancellationRequested) Raise(DocumentChangeKind.IndexProgress, length, scanned, g.Id);
                    }
                });
            }
            catch (FileBusyException)
            {
                // Detached and the file is held exclusively by another process: keep what was
                // indexed; the next check re-queues the rest (see RequeueInterruptedScan).
            }
        }
        finally
        {
            Interlocked.Decrement(ref _pendingScans);
        }

        lock (_stateLock)
        {
            // The scanner may return normally on a cancelled token when there was nothing to scan.
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _pendingScans) == 0 && ReferenceEquals(g, Current) && g.Index.ScannedBytes >= g.ScanEnd)
            {
                long final = ByteLength;
                Raise(DocumentChangeKind.IndexCompleted, final, final, g.Id);
            }
        }
    }

    /// <summary>Where the scanner stops for <paramref name="length"/>: whole code units after the preamble.</summary>
    private static long EffectiveScanEnd(GenerationState g, long length)
    {
        long pre = g.Encoding.PreambleLength;
        return length <= pre ? 0 : length - (length - pre) % g.Units.Size;
    }

    /// <summary>Queues the event for the background dispatcher; never runs handlers here.</summary>
    private void Raise(DocumentChangeKind kind, long oldLength, long newLength, long generation) =>
        _events.Post(new DocumentChangedEventArgs(kind, oldLength, newLength, generation));

    // ---- Line reading ----

    private long FindNextLineStart(GenerationState g, long byteOffset)
    {
        int unit = g.Units.Size;
        long pre = g.Encoding.PreambleLength;
        long length = ByteLength;
        if (byteOffset <= pre) return length > pre ? pre : length;
        long offset = pre + (byteOffset - pre + unit - 1) / unit * unit;

        // A line start at `offset` or later follows the first LF at or after `offset - unit`.
        long scanFrom = offset - unit;
        long scanned = g.Index.ScannedBytes;
        if (offset <= scanned)
        {
            long count = g.Index.LineCount;
            long l = g.Index.FindLine(offset);
            if (l >= 0 && g.Index.GetLineStart(l) == offset) return offset;
            if (l + 1 < count) return g.Index.GetLineStart(l + 1);
            // Past the last indexed start: the only unindexed LF in the scanned range can be
            // the one ending exactly at `scanned` (its line start waits for more data).
            scanFrom = Math.Max(scanFrom, scanned - unit);
        }

        long lf = FindLf(g, scanFrom);
        return lf switch
        {
            >= 0 => lf + unit,
            LfUndetermined => -1,
            _ => length,
        };
    }

    private static long IndexedLineStartingAt(GenerationState g, long start)
    {
        if (start >= g.Index.ScannedBytes) return -1;
        long l = g.Index.FindLine(start);
        return l >= 0 && g.Index.GetLineStart(l) == start ? l : -1;
    }

    /// <summary>
    /// Reads the line at <paramref name="start"/> through the cache. <paramref name="knownNext"/>
    /// is the next line start from the index, or -1. Never throws for offsets beyond the file:
    /// whatever can still be read is returned.
    /// </summary>
    private LineText ReadLineCore(GenerationState g, long start, long line, int maxBytes, long knownNext)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        int unit = g.Units.Size;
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
                int n = ReadForLine(start + filled, buf.AsSpan(filled, want));
                filled += n;
                int aligned = filled - filled % unit;
                int hit = g.Units.IndexOfLf(buf.AsSpan(searched, aligned - searched));
                if (hit >= 0) { lf = searched + hit; break; }
                searched = aligned;
                if (n < want) { eof = true; break; }
            }

            long contentEnd, next;
            if (lf >= 0)
            {
                int c = g.Units.IsUnit(buf, lf - unit, '\r') ? lf - unit : lf;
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
                next = knownNext >= scannedTo + unit ? knownNext : FindNextLineStart(g, scannedTo);
                if (next < 0)
                {
                    contentEnd = next = -1;
                }
                else
                {
                    next = Math.Max(scannedTo, next);
                    contentEnd = TerminatorStart(g, start, next);
                }
            }

            // Without an LF or EOF in the buffer the content is longer than maxBytes.
            bool truncated = contentEnd < 0 || contentEnd - start > maxBytes;
            long contentBytes = contentEnd - start;
            int decode = truncated
                ? g.Units.TrimToCodePoint(buf, Math.Min(maxBytes, filled))
                : (int)contentBytes;
            string text = g.Encoding.Encoding.GetString(buf, 0, decode);
            return new LineText(line, start, contentEnd, next, text, truncated);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>Line reads never throw for I/O: a failed read counts as end of data, so the
    /// caller gets what was read so far (the next read retries the file).</summary>
    private int ReadForLine(long offset, Span<byte> destination)
    {
        try
        {
            return _cache.Read(offset, destination);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Start of the LF or CRLF that ends just before <paramref name="next"/>, or
    /// <paramref name="next"/> itself when the line has no terminator (end of file).</summary>
    private long TerminatorStart(GenerationState g, long start, long next)
    {
        int unit = g.Units.Size;
        Span<byte> tail = stackalloc byte[4];
        long from = Math.Max(start, next - 2L * unit);
        int n = ReadForLine(from, tail[..(int)(next - from)]);
        int lfPos = (int)(next - from) - unit;
        if (n < next - from || !g.Units.IsUnit(tail, lfPos, '\n')) return next;
        return g.Units.IsUnit(tail, lfPos - unit, '\r') ? next - 2L * unit : next - unit;
    }

    /// <summary>
    /// Offset of the first LF code unit at or after <paramref name="from"/>; <see cref="LfNotFound"/>
    /// when the file ends first; <see cref="LfUndetermined"/> after <see cref="MaxForwardSearchBytes"/>
    /// without either (keeps the caller's thread from walking a huge unindexed line).
    /// </summary>
    private long FindLf(GenerationState g, long from)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(ForwardScanChunk);
        try
        {
            long pos = from;
            long end = from + MaxForwardSearchBytes;
            while (pos < end)
            {
                int want = (int)Math.Min(ForwardScanChunk, end - pos);
                int n = ReadForLine(pos, buf.AsSpan(0, want));
                int aligned = n - n % g.Units.Size;
                if (aligned == 0) return LfNotFound;
                int hit = g.Units.IndexOfLf(buf.AsSpan(0, aligned));
                if (hit >= 0) return pos + hit;
                pos += aligned;
            }
            // Bound reached: distinguish "file ends exactly here" from "line goes on".
            return ReadForLine(pos, buf.AsSpan(0, g.Units.Size)) < g.Units.Size ? LfNotFound : LfUndetermined;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
