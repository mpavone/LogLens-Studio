using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LogLens.Core.Documents;
using LogLens.Core.Search;
using LogLens.Core.Viewing;

namespace LogLens.Core.Csv;

/// <summary>A match inside one cell: <paramref name="Start"/> and <paramref name="Length"/> are char positions in the
/// full decoded text of cell (<paramref name="Record"/>, <paramref name="Column"/>).</summary>
public readonly record struct CsvCellHit(long Record, int Column, int Start, int Length);

/// <summary>
/// Searches the cells of a CSV document cell by cell: find next/previous, and the matching records for the filter and
/// find all of the grid. A match never crosses cells, and <c>^</c>/<c>$</c> anchor to a cell. Matching runs on the full
/// decoded cell text (unescaped, line breaks kept), not the display text; a cell longer than
/// <see cref="MaxCellChars"/> chars is searched in its first <see cref="MaxCellChars"/> chars only, and a record
/// longer than <see cref="CsvScanner.MaxRecordBytes"/> in its first part only.
/// </summary>
/// <remarks>
/// Records are scanned in parallel chunks of about 8 MiB, results kept in record order (like
/// <see cref="SearchEngine"/>). When the query has a literal that encodes losslessly in the document's encoding,
/// records whose raw bytes do not contain it are not decoded. The header choice is the caller's (<c>skipHeader</c>:
/// record 0 is never searched). Searches wait for the index only for records not indexed yet: a backward search from
/// an indexed record does not wait. A rebuild of the index (new <see cref="CsvRecordIndex.Version"/>) while a search
/// runs ends it early with what it found so far; the owner restarts on <see cref="CsvRecordIndex.Rebuilt"/>.
/// The query is validated by the constructor; every search runs on the thread pool.
/// </remarks>
public sealed class CsvCellSearch
{
    /// <summary>Chars of a cell searched (the details-bar limit, 64 Ki).</summary>
    public const int MaxCellChars = 65536;

    private const int MaxReadBuffer = 1 << 20;
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(100);

    private enum Mode
    {
        /// <summary>Records holding a match, in order, up to a cap.</summary>
        Collect,
        /// <summary>The first hit of the chunk.</summary>
        First,
        /// <summary>The last hit of the chunk.</summary>
        Last,
    }

    private readonly ITextDocument _doc;
    private readonly CsvRecordIndex _index;
    private readonly TextMatcher _matcher;
    private readonly int? _column;
    private readonly int _first;   // first record searched: 1 when the header is skipped

    /// <param name="doc">The document indexed by <paramref name="index"/>.</param>
    /// <param name="index">The record index.</param>
    /// <param name="query">The query.</param>
    /// <param name="column">Only this column (0-based) is searched; null: every column.</param>
    /// <param name="skipHeader">Record 0 is the header and is never searched.</param>
    /// <exception cref="InvalidSearchPatternException">The pattern is not usable.</exception>
    public CsvCellSearch(ITextDocument doc, CsvRecordIndex index, SearchQuery query, int? column = null, bool skipHeader = false)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _index = index ?? throw new ArgumentNullException(nameof(index));
        if (column is int c) ArgumentOutOfRangeException.ThrowIfNegative(c, nameof(column));
        _matcher = TextMatcher.Create(query);
        _column = column;
        _first = skipHeader ? 1 : 0;
    }

    /// <summary>Only the records for which this returns true are searched (e.g. the records a filter shows); the
    /// others are skipped before they are decoded. Called on pool threads, in parallel; null: every record.</summary>
    public Func<long, bool>? RecordFilter { get; init; }

    /// <summary>Test seam: nominal bytes of a chunk (also bounds the read buffer).</summary>
    internal long ChunkBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>Test seam: runs after a search awaited the index and read its version.</summary>
    internal Func<Task>? AfterWaitForTest { get; set; }

    /// <summary>Test seam: chunks scanned at a time.</summary>
    internal int MaxParallelism { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Forward: the first hit starting at or after <paramref name="fromChar"/> in cell (<paramref name="fromRecord"/>,
    /// <paramref name="fromColumn"/>), then in the later cells of that record, then in later records (to find the hit
    /// after one, pass its start + 1). Backward: the last hit starting strictly before <paramref name="fromChar"/> in
    /// that cell, then in the earlier cells and records (<paramref name="fromRecord"/> at or beyond the record count
    /// searches from the end). Null when there is none: no wrap, the caller wraps.
    /// </summary>
    /// <exception cref="InvalidSearchPatternException">A regex match timed out.</exception>
    public async Task<CsvCellHit?> FindNextAsync(long fromRecord, int fromColumn, int fromChar, bool backward, CancellationToken ct)
    {
        await LeaveCallerThread();
        ct.ThrowIfCancellationRequested();
        if (!backward || fromRecord >= _index.RecordCount) await _index.WaitForCompleteAsync(ct).ConfigureAwait(false);
        long version = _index.Version;
        if (AfterWaitForTest is { } hook) await hook().ConfigureAwait(false);
        try
        {
            return await FindNextCoreAsync(fromRecord, fromColumn, fromChar, backward, version, ct).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException) when (_index.Version != version)
        {
            return null;   // a rebuild retracted the records being read or planned
        }
    }

    private async Task<CsvCellHit?> FindNextCoreAsync(long fromRecord, int fromColumn, int fromChar, bool backward,
        long version, CancellationToken ct)
    {
        long count = _index.RecordCount;

        if (fromRecord < _first)
        {
            if (backward) return null;
            (fromRecord, fromColumn, fromChar) = (_first, 0, 0);
        }
        if (backward && fromRecord >= count) (fromRecord, fromColumn, fromChar) = (count, int.MaxValue, 0);
        if (fromRecord < count && Searched(fromRecord))
        {
            var hits = Matches(ReadRecord(fromRecord), _matcher, _column);
            if (backward)
            {
                for (int i = hits.Count - 1; i >= 0; i--)
                    if (hits[i].Column < fromColumn || (hits[i].Column == fromColumn && hits[i].Start < fromChar)) return hits[i];
            }
            else
            {
                foreach (var hit in hits)
                    if (hit.Column > fromColumn || (hit.Column == fromColumn && hit.Start >= fromChar)) return hit;
            }
        }

        var chunks = backward ? PlanChunks(_first, fromRecord) : PlanChunks(fromRecord + 1, count);
        if (backward) chunks.Reverse();
        await foreach (var result in RunAsync(chunks, backward ? Mode.Last : Mode.First, static () => 0, version, null, ct).ConfigureAwait(false))
        {
            if (result.Stale) return null;   // a partial hit of a rebuilt index is not trusted
            if (result.Hit is { } hit) return hit;
        }
        return null;
    }

    /// <summary>
    /// Appends the records holding a match to <paramref name="results"/> in record order (the header skipped), up to
    /// <paramref name="maxRecords"/>; returns true when a further matching record was left out (capped).
    /// <paramref name="results"/> is notified at most every 100 ms and at the end; <paramref name="progress"/>
    /// receives the fraction of bytes searched (monotonic, ending with 1.0).
    /// </summary>
    /// <remarks><paramref name="results"/> should be empty (a new source per search): the cap counts its rows, and
    /// records must come after its last row.</remarks>
    /// <exception cref="InvalidSearchPatternException">A regex match timed out.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public async Task<bool> CollectAsync(FilteredRowSource results, IProgress<double>? progress, CancellationToken ct,
        long maxRecords = MatchingLineSearch.MaxMatchingLines)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecords);
        await LeaveCallerThread();
        ct.ThrowIfCancellationRequested();
        await _index.WaitForCompleteAsync(ct).ConfigureAwait(false);
        long version = _index.Version;
        if (AfterWaitForTest is { } hook) await hook().ConfigureAwait(false);
        List<(long First, long End, long Bytes)> chunks;
        try
        {
            chunks = PlanChunks(_first, _index.RecordCount);
        }
        catch (ArgumentOutOfRangeException) when (_index.Version != version)
        {
            results.NotifyChanged();
            return false;   // a rebuild retracted the records being planned
        }
        // A chunk keeps at most one record more than the rows still free when it starts (that one tells "capped").
        int ChunkCap() => (int)Math.Min(Math.Max(0, maxRecords - results.RowCount) + 1, int.MaxValue);
        long notified = Stopwatch.GetTimestamp();
        try
        {
            await foreach (var result in RunAsync(chunks, Mode.Collect, ChunkCap, version, progress, ct).ConfigureAwait(false))
            {
                // A stale chunk's records may belong to the old split: none is kept (the owner runs again).
                if (result.Stale) return false;
                foreach (long record in result.Records)
                {
                    if (results.RowCount >= maxRecords) return true;
                    results.Append(record);
                }
                if (Stopwatch.GetElapsedTime(notified) >= UpdateInterval)
                {
                    notified = Stopwatch.GetTimestamp();
                    results.NotifyChanged();
                }
            }
            return false;
        }
        finally
        {
            results.NotifyChanged();
        }
    }

    /// <summary>The hits in <paramref name="record"/>, by column then position; only in <paramref name="column"/>
    /// when given.</summary>
    /// <exception cref="InvalidSearchPatternException">A regex match timed out.</exception>
    public static List<CsvCellHit> Matches(CsvRecord record, TextMatcher matcher, int? column)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(matcher);
        var hits = new List<CsvCellHit>();
        var scratch = new List<SearchHit>();
        var cells = record.Cells;
        int from = column ?? 0;
        int to = column is int c ? Math.Min(c + 1, cells.Count) : cells.Count;
        for (int col = from; col < to; col++)
        {
            scratch.Clear();
            matcher.Matches(cells[col].Text, scratch, record.Record);
            foreach (var hit in scratch) hits.Add(new CsvCellHit(record.Record, col, hit.MatchStart, hit.MatchLength));
        }
        return hits;
    }

    private bool AnyMatch(CsvRecord record)
    {
        var cells = record.Cells;
        int from = _column ?? 0;
        int to = _column is int c ? Math.Min(c + 1, cells.Count) : cells.Count;
        for (int col = from; col < to; col++)
            if (_matcher.IsMatch(cells[col].Text)) return true;
        return false;
    }

    private bool Searched(long record) => RecordFilter is not { } filter || filter(record);

    private CsvRecord ReadRecord(long record) =>
        CsvRecordReader.Read(_doc, _index, record, MaxCellChars, CsvScanner.MaxRecordBytes);

    /// <summary>Continues on the thread pool, never on the caller's SynchronizationContext (see SearchEngine).</summary>
    private static ConfiguredTaskAwaitable LeaveCallerThread() =>
        Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    /// <summary>Splits records [<paramref name="first"/>, <paramref name="end"/>) into ranges of about
    /// <see cref="ChunkBytes"/>; a range extends to the end of the record holding its nominal end.</summary>
    private List<(long First, long End, long Bytes)> PlanChunks(long first, long end)
    {
        var chunks = new List<(long, long, long)>();
        while (first < end)
        {
            long start = _index.RecordStart(first);
            long at = _index.RecordAtOffset(start + ChunkBytes);
            long next = at < 0 ? end : Math.Min(end, at + 1);
            if (next <= first) next = first + 1;
            chunks.Add((first, next, _index.RecordEnd(next - 1) - start));
            first = next;
        }
        return chunks;
    }

    /// <summary>Scans <paramref name="chunks"/> with at most <see cref="MaxParallelism"/> in flight and yields their
    /// results in the order given. Leaving the enumeration early cancels and awaits the outstanding chunks.</summary>
    private async IAsyncEnumerable<ChunkResult> RunAsync(List<(long First, long End, long Bytes)> chunks, Mode mode,
        Func<int> maxRecords, long version, IProgress<double>? progress, [EnumeratorCancellation] CancellationToken ct)
    {
        long total = 0;
        foreach (var chunk in chunks) total += chunk.Bytes;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = cts.Token;
        var pending = new Queue<(Task<ChunkResult> Task, long Bytes)>();
        int next = 0;
        int parallelism = Math.Max(1, MaxParallelism);
        void Launch()
        {
            var (first, end, bytes) = chunks[next++];
            int cap = maxRecords();
            pending.Enqueue((Task.Run(() => ScanChunk(first, end, mode, cap, version, token), token), bytes));
        }

        try
        {
            while (next < chunks.Count && pending.Count < parallelism) Launch();
            long done = 0;
            while (pending.Count > 0)
            {
                var (task, bytes) = pending.Dequeue();
                var result = await task.ConfigureAwait(false);
                if (next < chunks.Count) Launch();
                done += bytes;
                progress?.Report(pending.Count == 0 || done >= total ? 1.0 : (double)done / total);
                ct.ThrowIfCancellationRequested();
                yield return result;
            }
            if (chunks.Count == 0) progress?.Report(1.0);
        }
        finally
        {
            cts.Cancel();
            foreach (var (task, _) in pending)
                await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Scans records [<paramref name="first"/>, <paramref name="end"/>): reads them in buffers of whole records, skips
    /// those without the required literal, and decodes and matches the rest. A record larger than the buffer is read
    /// on its own. Stops (<see cref="ChunkResult.Stale"/>) when the index is rebuilt or the document shrank.
    /// </summary>
    private ChunkResult ScanChunk(long first, long end, Mode mode, int maxRecords, long version, CancellationToken ct)
    {
        var result = new ChunkResult();
        var encoding = _index.Encoding;
        // Inside a quoted field a quote is doubled in the raw bytes, so a literal holding it is not pre-checked.
        string? literal = _matcher.RequiredLiteral;
        char quote = _index.Dialect.Quote;
        if (literal is not null && quote != CsvDialect.NoQuote && literal.Contains(quote)) literal = null;
        byte[]? needle = SearchEngine.EncodeLossless(encoding, literal);
        int bufferSize = (int)Math.Min(MaxReadBuffer, Math.Max(ChunkBytes, 2L * (needle?.Length ?? 1)));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long preamble = encoding.PreambleLength;
        try
        {
            long record = first;
            while (record < end)
            {
                ct.ThrowIfCancellationRequested();
                if (_index.Version != version) return result.MarkStale();
                long bufferStart = Math.Max(_index.RecordStart(record), preamble);
                long want = Math.Min(bufferSize, _index.RecordEnd(end - 1) - bufferStart);
                int n = want <= 0 ? 0 : _doc.ReadBytes(bufferStart, buffer.AsSpan(0, (int)want));
                long bufferEnd = bufferStart + n;
                long before = record;
                for (; record < end; record++)
                {
                    long s = Math.Max(_index.RecordStart(record), preamble);
                    long e = Math.Max(s, _index.RecordEnd(record));
                    if (e > bufferEnd) break;
                    if (!Searched(record)) continue;
                    var bytes = buffer.AsSpan((int)(s - bufferStart), (int)(e - s));
                    if (needle is not null && bytes.IndexOf(needle) < 0) continue;
                    var decoded = CsvRecordReader.Read(_index, record, bytes, truncated: false, _index.IsMalformed(record), MaxCellChars);
                    if (Process(decoded, mode, maxRecords, result)) return result;
                }
                if (record == before)
                {
                    // The record does not fit the buffer, or the document shrank under the scan.
                    if (n < want) return result.MarkStale();
                    if (Searched(record) && Process(ReadRecord(record), mode, maxRecords, result)) return result;
                    record++;
                }
            }
            return result;
        }
        catch (ArgumentOutOfRangeException) when (_index.Version != version)
        {
            return result.MarkStale();   // a rebuild retracted the records being read
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Matches one record into <paramref name="result"/>; true when the chunk scan can stop.</summary>
    private bool Process(CsvRecord record, Mode mode, int maxRecords, ChunkResult result)
    {
        switch (mode)
        {
            case Mode.Collect:
                if (!AnyMatch(record)) return false;
                result.Records.Add(record.Record);
                return result.Records.Count >= maxRecords;
            case Mode.First:
                var first = Matches(record, _matcher, _column);
                if (first.Count == 0) return false;
                result.Hit = first[0];
                return true;
            default:
                var last = Matches(record, _matcher, _column);
                if (last.Count > 0) result.Hit = last[^1];
                return false;
        }
    }

    private sealed class ChunkResult
    {
        /// <summary>Collect: the matching records, in order.</summary>
        public List<long> Records { get; } = [];

        /// <summary>First/Last: the hit found.</summary>
        public CsvCellHit? Hit { get; set; }

        /// <summary>The scan stopped early because the index was rebuilt or the document shrank.</summary>
        public bool Stale { get; private set; }

        public ChunkResult MarkStale()
        {
            Stale = true;
            return this;
        }
    }
}
