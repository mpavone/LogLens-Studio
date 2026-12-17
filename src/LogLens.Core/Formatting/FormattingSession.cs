using System.Text;
using LogLens.Core.Documents;

namespace LogLens.Core.Formatting;

/// <summary>
/// One formatted view of a source document: checks the disk space, formats the source in the background into a
/// temporary copy in the <see cref="CacheDirectory"/> and shows that copy as an ordinary <see cref="LogDocument"/>
/// (<see cref="Copy"/>) that follows the copy while it grows, so the first lines appear at once.
/// </summary>
/// <remarks>
/// <para><b>Formats.</b> JSON and XML are formatted once; a later change of the source marks the session
/// <see cref="IsStale"/> (formatting is not stopped). JSON Lines follows the source: lines appended later are
/// formatted into the copy; when the source is reloaded, rotated or deleted, formatting starts again into a new copy
/// (new <see cref="Copy"/>, <see cref="Positions"/>, <see cref="Records"/>, <see cref="Errors"/>) and
/// <see cref="Changed"/> is raised; the old copy document is disposed and its files deleted only after that.</para>
/// <para><b>Threads.</b> The members are read from any thread (the UI): the copy, its maps and errors are published
/// together as one immutable snapshot, so a reader sees a consistent set. A reader still holding the previous
/// <see cref="Copy"/> across a JSON Lines restart may get <see cref="ObjectDisposedException"/> from it, and nothing
/// else; it re-reads <see cref="Copy"/> on <see cref="Changed"/>. <see cref="Changed"/> is raised on any thread: on
/// progress (at most every 100 ms), completion, a stop, staleness and a copy swap; an exception thrown by a
/// handler is ignored.</para>
/// <para><b>Write failures.</b> When the disk fills (<see cref="StopReason"/> "disk full") or another I/O error stops
/// the writing ("I/O error: …"), formatting stops, the copy written so far stays readable and
/// <see cref="Completion"/> completes without throwing. An unexpected exception (a formatter bug) faults
/// <see cref="Completion"/>.</para>
/// <para><b>Reuse.</b> A JSON or XML session that completed and whose source did not change can be kept with
/// <see cref="DisposeAsync(bool)"/>; <see cref="Start"/> on the same source file (same length and modification time,
/// format and indent) then returns a complete session over the kept copy without formatting again. A kept copy lives
/// until <see cref="DiscardKeptCopy"/> or <see cref="DiscardKeptCopies"/> (its tab closed, the feature switched
/// off), a newer copy of the same source, or the process exit.</para>
/// </remarks>
public sealed class FormattingSession : IAsyncDisposable
{
    private const long ProgressIntervalMs = 100;
    private const long StaleCheckIntervalMs = 500;

    private static readonly LogDocumentOptions CopyOptions = new()
    {
        MonitorChanges = true,
        PollInterval = TimeSpan.FromMilliseconds(50),
        EncodingOverride = new UTF8Encoding(false),   // the copy is always UTF-8; it starts empty
    };

    private readonly LogDocument _source;
    private readonly DocumentFormat _format;
    private readonly FormatOptions _options;
    private readonly CopyKey _key;
    private readonly Func<string, bool, FormattedCopyWriter> _createWriter;
    private readonly Func<IStreamFormatter>? _createFormatter;
    private readonly JsonFormatter? _json;
    private readonly bool _cacheable;   // the document had the length of the key at start: its content is the key's
    private readonly bool _cachedHasComments;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _completion;

    private volatile CopyState _state;
    private volatile bool _complete;
    private volatile bool _stale;
    private int _staleRaised;       // Changed was raised for staleness (the IsStale getter can set _stale first)
    private long _lastStaleCheck = long.MinValue / 2;
    private volatile string? _stopReason;
    private double _progress;
    private long _lastProgressRaise = long.MinValue / 2;
    private int _disposed;

    /// <summary>A copy and what belongs to it, published as one unit. <see cref="Writer"/> is null for a reused copy,
    /// whose maps and errors come from the cache.</summary>
    private sealed record CopyState(string Path, LogDocument Copy, FormattedCopyWriter? Writer, PositionMap Positions,
        RecordMap? Records, IReadOnlyList<FormatError>? KeptErrors, long KeptErrorCount = 0);

    private FormattingSession(LogDocument source, DocumentFormat format, FormatOptions options, CopyKey key,
        Func<string, bool, FormattedCopyWriter> createWriter, Func<IStreamFormatter>? createFormatter, CachedCopy? cached)
    {
        _source = source;
        _format = format;
        _options = options;
        _key = key;
        _createWriter = createWriter;
        _createFormatter = createFormatter;
        _cacheable = source.ByteLength == key.Length;
        if (cached is not null)
        {
            _state = new CopyState(cached.CopyPath, LogDocument.Open(cached.CopyPath, CopyOptions), null, cached.Positions,
                null, cached.Errors, cached.ErrorCount);
            _cachedHasComments = cached.HasComments;
            _complete = true;
            _progress = 1;
            _completion = Task.CompletedTask;
        }
        else
        {
            _state = OpenCopy(CacheDirectory.NewCopyPath());
            if (format == DocumentFormat.Json && createFormatter is null) _json = new JsonFormatter();
            _completion = Task.Run(RunAsync);
        }
        if (format != DocumentFormat.JsonLines) source.Changed += OnSourceChanged;
    }

    /// <summary>The formatted copy as a document; replaced when a JSON Lines source restarts (see
    /// <see cref="Changed"/>).</summary>
    public LogDocument Copy => _state.Copy;

    /// <summary>Formatted line ↔ source offset checkpoints of <see cref="Copy"/>.</summary>
    public PositionMap Positions => _state.Positions;

    /// <summary>JSON Lines: the record of every formatted line; null for other formats.</summary>
    public RecordMap? Records => _state.Records;

    /// <summary>The first <see cref="FormattedCopyWriter.KeptErrors"/> syntax errors written into <see cref="Copy"/> so
    /// far (the copy holds every one as a "⚠ " line).</summary>
    public IReadOnlyList<FormatError> Errors
    {
        get
        {
            CopyState state = _state;
            return state.KeptErrors ?? state.Writer!.Errors;
        }
    }

    /// <summary>The number of syntax errors written into <see cref="Copy"/> so far.</summary>
    public long ErrorCount
    {
        get
        {
            CopyState state = _state;
            return state.Writer?.ErrorCount ?? state.KeptErrorCount;
        }
    }

    /// <summary>The fraction of the source formatted, 0 to 1 (JSON Lines: of the first pass).</summary>
    public double Progress => Volatile.Read(ref _progress);

    /// <summary>JSON and XML: the whole source is in the copy. JSON Lines: the first pass is done (later lines keep
    /// being added).</summary>
    public bool IsComplete => _complete;

    /// <summary>Why writing stopped early ("disk full", "I/O error: …"), or null.</summary>
    public string? StopReason => _stopReason;

    /// <summary>JSON: at least one comment was seen (the "JSON (with comments)" label).</summary>
    public bool HasComments => _cachedHasComments || (_json?.HasComments ?? false);

    /// <summary>JSON and XML: the source changed since formatting started (grown, reloaded, rotated, or its length
    /// or modification time differs; the file is checked at most every 500 ms). Always false for JSON Lines, which
    /// follows the source.</summary>
    public bool IsStale
    {
        get
        {
            long now = Environment.TickCount64;
            if (_stale || now - Interlocked.Read(ref _lastStaleCheck) < StaleCheckIntervalMs) return _stale;
            Interlocked.Exchange(ref _lastStaleCheck, now);
            return CheckStaleNow();
        }
    }

    /// <summary>Completes when formatting ends: JSON and XML when the copy is complete, JSON Lines when the session is
    /// disposed; also, without throwing, after a stop (<see cref="StopReason"/>) or cancellation. Faults only on an
    /// unexpected error.</summary>
    public Task Completion => _completion;

    /// <summary>Progress, completion, stop, staleness or a new <see cref="Copy"/>; raised on any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>Starts formatting <paramref name="source"/> as <paramref name="format"/> (JSON, JSON Lines or XML)
    /// and returns at once; only the space check and the creation of the copy and its document run here.</summary>
    /// <exception cref="InsufficientSpaceException">The estimated copy does not fit; nothing was written.</exception>
    /// <exception cref="NotSupportedException">No formatter for the format.</exception>
    public static FormattingSession Start(LogDocument source, FormatDetection format, FormatOptions options,
        FormattingLimits limits) =>
        Start(source, format, options, limits, FreeSpace);

    /// <summary>Test seam: <paramref name="freeSpace"/> gives the free bytes of a folder's disk,
    /// <paramref name="createWriter"/> makes the writer of a copy path (records tracked or not),
    /// <paramref name="createFormatter"/> replaces the JSON or XML formatter.</summary>
    internal static FormattingSession Start(LogDocument source, FormatDetection format, FormatOptions options,
        FormattingLimits limits, Func<string, long> freeSpace, Func<string, bool, FormattedCopyWriter>? createWriter = null,
        Func<IStreamFormatter>? createFormatter = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(freeSpace);
        if (format.Format is not (DocumentFormat.Json or DocumentFormat.JsonLines or DocumentFormat.Xml))
            throw new NotSupportedException($"The formatted view does not support {format.Format}.");
        createWriter ??= static (path, trackRecords) => new FormattedCopyWriter(path, trackRecords);

        var key = CopyKey.Of(source.Path, format.Format, options.Indent);
        // Reuse only when the document shows what is on disk: a document that has not noticed a change yet would be
        // paired with a copy of content it does not show.
        if (format.Format != DocumentFormat.JsonLines && createFormatter is null && source.ByteLength == key.Length
            && FormattedCopyCache.Take(key) is { } cached)
        {
            try
            {
                return new FormattingSession(source, format.Format, options, key, createWriter, null, cached);
            }
            catch (IOException)
            {
                FormattedCopyCache.DeleteFiles(cached.CopyPath);   // cannot be opened: format again
            }
            catch (UnauthorizedAccessException)
            {
                FormattedCopyCache.DeleteFiles(cached.CopyPath);
            }
        }

        CheckSpace(Math.Max(source.ByteLength, key.Length), limits, freeSpace);
        return new FormattingSession(source, format.Format, options, key, createWriter, createFormatter, cached: null);
    }

    /// <summary>Deletes the copy kept for reuse of <paramref name="sourcePath"/>, if any (its tab closed).</summary>
    public static void DiscardKeptCopy(string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        FormattedCopyCache.Remove(Path.GetFullPath(sourcePath));
    }

    /// <summary>Deletes every copy kept for reuse (the feature was switched off).</summary>
    public static void DiscardKeptCopies() => FormattedCopyCache.Clear();

    /// <summary>Deletes copies older than 24 h left behind by a crash.</summary>
    public static void RemoveStaleCopies() => CacheDirectory.RemoveStale(TimeSpan.FromHours(24));

    /// <summary>The IOException says the disk is full: Windows ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL, Unix ENOSPC
    /// (which .NET reports as the raw errno in <see cref="Exception.HResult"/>, 28 on Linux and macOS).</summary>
    internal static bool IsDiskFull(IOException e)
    {
        const int ErrorDiskFull = 0x70, ErrorHandleDiskFull = 0x27, Enospc = 28;
        int hr = e.HResult;
        if (hr is unchecked((int)0x80070000) + ErrorDiskFull or unchecked((int)0x80070000) + ErrorHandleDiskFull) return true;
        return OperatingSystem.IsWindows() ? (hr & 0xFFFF) is ErrorDiskFull or ErrorHandleDiskFull : hr == Enospc;
    }

    /// <summary>Same as <see cref="DisposeAsync(bool)"/> with keepForReuse false.</summary>
    public ValueTask DisposeAsync() => DisposeAsync(keepForReuse: false);

    /// <summary>Stops formatting, closes <see cref="Copy"/> and deletes the copy and its .depth and .offsets files; or, with
    /// <paramref name="keepForReuse"/>, keeps a complete, unchanged JSON or XML copy for a later <see cref="Start"/>
    /// (JSON Lines copies are always deleted). Idempotent; never throws.</summary>
    public async ValueTask DisposeAsync(bool keepForReuse)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _source.Changed -= OnSourceChanged;
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException)
        {
            // A token callback failed; the run still sees the cancellation.
        }
        await _completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        CopyState state = _state;
        // Kept only when the copy is of the key's content: complete, the document had the key's length at start and
        // still has it, and the file is unchanged.
        bool keep = keepForReuse && _format != DocumentFormat.JsonLines && _completion.IsCompletedSuccessfully
                    && _complete && _stopReason is null && _cacheable && _source.ByteLength == _key.Length
                    && !CheckStaleNow();
        try { state.Copy.Dispose(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        state.Writer?.Dispose();
        if (keep) FormattedCopyCache.Put(new CachedCopy(_key, state.Path, state.Positions, Errors, ErrorCount, HasComments));
        else FormattedCopyCache.DeleteFiles(state.Path);
        _cts.Dispose();
    }

    private static long FreeSpace(string folder) => new DriveInfo(folder).AvailableFreeSpace;

    private static void CheckSpace(long sourceBytes, FormattingLimits limits, Func<string, long> freeSpace)
    {
        long needed = sourceBytes > long.MaxValue / Math.Max(1, limits.EstimateFactor)
            ? long.MaxValue
            : sourceBytes * limits.EstimateFactor;
        long free = freeSpace(CacheDirectory.FormattedCopies());
        if (limits.MaxTempBytes > 0 && needed > limits.MaxTempBytes)
            throw InsufficientSpaceException.OverLimit(needed, free, limits.MaxTempBytes);
        if (free - needed < limits.MarginBytes) throw new InsufficientSpaceException(needed, free);
    }

    /// <summary>Creates the (empty) copy at <paramref name="path"/> with its writer and opens it as a document.</summary>
    private CopyState OpenCopy(string path)
    {
        FormattedCopyWriter? writer = null;
        try
        {
            writer = _createWriter(path, _format == DocumentFormat.JsonLines);
            var copy = LogDocument.Open(path, CopyOptions);
            return new CopyState(path, copy, writer, writer.Positions, writer.Records, null);
        }
        catch
        {
            writer?.Dispose();
            FormattedCopyCache.DeleteFiles(path);
            throw;
        }
    }

    private async Task RunAsync()
    {
        CancellationToken ct = _cts.Token;
        var progress = new SyncProgress(OnProgress);
        try
        {
            if (_format == DocumentFormat.JsonLines)
            {
                await FollowJsonLinesAsync(progress, ct).ConfigureAwait(false);
            }
            else
            {
                IStreamFormatter formatter = _createFormatter?.Invoke() ?? _json ?? (IStreamFormatter)new XmlFormatter();
                FormattedCopyWriter writer = _state.Writer!;
                await formatter.FormatAsync(_source, writer, _options, progress, ct).ConfigureAwait(false);
                writer.Complete();
                Volatile.Write(ref _progress, 1);
                _complete = true;
                CheckStaleNow();   // a change missed by the events is noticed now; Changed below reports it
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disposed: the session ends quietly.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _stopReason = e is IOException io && IsDiskFull(io) ? "disk full" : $"I/O error: {e.Message}";
        }
        finally
        {
            _state.Writer?.Dispose();
            RaiseChanged();
        }
    }

    /// <summary>Follows the source until cancelled; each reset of the source starts a new copy.</summary>
    private async Task FollowJsonLinesAsync(IProgress<double> progress, CancellationToken ct)
    {
        while (true)
        {
            var formatter = new JsonLinesFormatter();
            CopyState state = _state;
            // FollowAsync returns normally only after raising SourceReset (reloaded, rotated or deleted).
            await formatter.FollowAsync(_source, state.Writer!, _options, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            try
            {
                _complete = false;
                Volatile.Write(ref _progress, 0);
                _state = OpenCopy(CacheDirectory.NewCopyPath());
                RaiseChanged();
            }
            finally
            {
                // After the swap is visible (or failed: then the run stops and DisposeAsync cleans up the new state).
                if (!ReferenceEquals(_state, state))
                {
                    state.Writer!.Dispose();
                    try { state.Copy.Dispose(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    FormattedCopyCache.DeleteFiles(state.Path);
                }
            }
        }
    }

    private void OnProgress(double value)
    {
        Volatile.Write(ref _progress, value);
        if (_format == DocumentFormat.JsonLines && value >= 1)
        {
            if (!_complete)
            {
                _complete = true;
                RaiseChanged();
            }
            return;
        }
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastProgressRaise) < ProgressIntervalMs) return;
        Interlocked.Exchange(ref _lastProgressRaise, now);
        RaiseChanged();
    }

    private void OnSourceChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (e.Kind is not (DocumentChangeKind.Appended or DocumentChangeKind.Reloaded or DocumentChangeKind.Rotated)) return;
        _stale = true;
        if (Interlocked.Exchange(ref _staleRaised, 1) == 0) RaiseChanged();
    }

    /// <summary>JSON and XML: compares the source file with the key now; latches true.</summary>
    private bool CheckStaleNow()
    {
        if (!_stale && _format != DocumentFormat.JsonLines && _key.SourceChanged()) _stale = true;
        return _stale;
    }

    /// <summary>Calls every handler; one that throws is skipped, so it never stops formatting or reaches the source
    /// document's monitor thread.</summary>
    private void RaiseChanged()
    {
        if (Volatile.Read(ref _disposed) != 0 || Changed is not { } changed) return;
        foreach (EventHandler handler in changed.GetInvocationList().Cast<EventHandler>())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // A handler's bug is not the session's: ignored.
            }
        }
    }

    /// <summary>Reports on the formatter's thread (<see cref="Progress{T}"/> would post to a captured context).</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
