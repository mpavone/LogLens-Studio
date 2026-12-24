using System.Buffers;
using System.Runtime.CompilerServices;
using LogLens.Core.Documents;
using LogLens.Core.Text;

namespace LogLens.Core.Search;

/// <summary>
/// Searches a document in line-aligned chunks of about <c>chunkBytes</c>, up to
/// <c>maxParallelism</c> (0 = <see cref="Environment.ProcessorCount"/>) at a time, and yields
/// hits strictly in file order. When the query has a literal that encodes losslessly in the
/// document encoding, chunks are scanned as raw bytes and only lines holding a byte hit are
/// decoded; otherwise every line is decoded. Searches wait for the index first.
/// </summary>
/// <remarks>
/// Memory stays bounded however dense the matches: a chunk result holds at most about
/// <c>maxBufferedHits</c> hits (the rest of the chunk is scanned next, before any later chunk's
/// hits are yielded), and <see cref="CountAsync"/> only counts.
/// </remarks>
public sealed class SearchEngine
{
    private const int MaxReadBuffer = 1 << 20;
    private const int InitialCharBuffer = 4096;
    private const int DefaultMaxBufferedHits = 65536;

    /// <summary>What a chunk scan keeps of its hits.</summary>
    private enum HitMode
    {
        /// <summary>All hits, in order; stops at a line end once the cap is reached (resumable).</summary>
        All,
        /// <summary>Only the number of hits.</summary>
        Count,
        /// <summary>Only the hits of the last line that has any.</summary>
        Last,
    }

    private readonly int _parallelism;
    private readonly long _chunkBytes;

    private readonly int _maxBufferedHits;
    private int _peakChunkHits;

    public SearchEngine(int maxParallelism = 0, long chunkBytes = 8L * 1024 * 1024)
        : this(maxParallelism, chunkBytes, DefaultMaxBufferedHits)
    {
    }

    /// <param name="maxBufferedHits">Hits a chunk result may hold before the chunk is split (test seam).</param>
    internal SearchEngine(int maxParallelism, long chunkBytes, int maxBufferedHits)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBufferedHits);
        _maxBufferedHits = maxBufferedHits;
        ArgumentOutOfRangeException.ThrowIfNegative(maxParallelism);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkBytes);
        _parallelism = maxParallelism == 0 ? Environment.ProcessorCount : maxParallelism;
        _chunkBytes = chunkBytes;
    }

    /// <summary>
    /// All hits in file order. <paramref name="progress"/> receives the fraction of bytes
    /// searched (monotonic, ending with 1.0). The query is validated before this returns.
    /// </summary>
    /// <exception cref="InvalidSearchPatternException">The pattern is not usable.</exception>
    public IAsyncEnumerable<SearchHit> FindAllAsync(ITextDocument doc, SearchQuery query,
        IProgress<double>? progress = null, CancellationToken ct = default) =>
        FindAllAsync(doc, query, 0, progress, ct);

    /// <summary>
    /// The hits on lines <paramref name="fromLine"/> and later, in file order; none when the document has no such
    /// line. Progress is the fraction of the searched range.
    /// </summary>
    /// <exception cref="InvalidSearchPatternException">The pattern is not usable.</exception>
    public IAsyncEnumerable<SearchHit> FindAllAsync(ITextDocument doc, SearchQuery query, long fromLine,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentOutOfRangeException.ThrowIfNegative(fromLine);
        var matcher = LineMatcher.Create(query);
        return FindAllCoreAsync(doc, matcher, fromLine, progress, ct);
    }

    /// <summary>
    /// Forward: the first hit at or after (<paramref name="fromLine"/>, <paramref name="fromChar"/>);
    /// backward: the last hit starting before it. Null when there is none (no wrap-around).
    /// <paramref name="reached"/> receives the byte offset the scan has passed (forward: up to; backward: down to), as
    /// the chunks end, in order; it is called on the scanning thread.
    /// </summary>
    public async Task<SearchHit?> FindNextAsync(ITextDocument doc, SearchQuery query,
        long fromLine, int fromChar, bool backward = false, CancellationToken ct = default, IProgress<long>? reached = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentOutOfRangeException.ThrowIfNegative(fromLine);
        ArgumentOutOfRangeException.ThrowIfNegative(fromChar);
        var matcher = LineMatcher.Create(query);
        await LeaveCallerThread();
        await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
        var context = new Context(doc, matcher, _chunkBytes);

        var hits = new List<SearchHit>();
        LineText? current = null;
        if (fromLine < doc.LineCount)
        {
            var line = doc.GetLine(fromLine, int.MaxValue);
            current = line;
            matcher.FindAll(line.Text, fromLine, hits);
        }

        long rangeStart, rangeEnd;
        if (backward)
        {
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].MatchStart < fromChar) return hits[i];
            rangeStart = context.DocumentStart;
            rangeEnd = current?.StartOffset ?? context.DocumentEnd;
        }
        else
        {
            foreach (var hit in hits)
                if (hit.MatchStart >= fromChar) return hit;
            if (current is not { NextLineStart: >= 0 } line) return null;
            rangeStart = line.NextLineStart;
            rangeEnd = context.DocumentEnd;
        }

        // Forward needs the first hit only (stop each chunk at its first matching line);
        // backward the last one (keep only the last matching line of each chunk).
        var chunks = PlanChunks(doc, rangeStart, rangeEnd);
        var mode = backward ? HitMode.Last : HitMode.All;
        long length = rangeEnd - rangeStart;
        var progress = reached is null ? null : new InlineProgress(f =>
            reached.Report(backward ? rangeEnd - (long)(f * length) : rangeStart + (long)(f * length)));
        await foreach (var result in ScanAsync(context, chunks, backward, mode, 1, progress, ct).ConfigureAwait(false))
            if (result.Hits.Count > 0) return backward ? result.Hits[^1] : result.Hits[0];
        return null;
    }

    /// <summary>Number of hits; same progress reporting as <see cref="FindAllAsync"/>.</summary>
    public async Task<long> CountAsync(ITextDocument doc, SearchQuery query,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var matcher = LineMatcher.Create(query);
        await LeaveCallerThread();
        await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
        var context = new Context(doc, matcher, _chunkBytes);
        var chunks = PlanChunks(doc, context.DocumentStart, context.DocumentEnd);
        long count = 0;
        await foreach (var result in ScanAsync(context, chunks, backward: false, HitMode.Count, int.MaxValue, progress, ct)
                           .ConfigureAwait(false))
            count += result.Count;
        return count;
    }

    private async IAsyncEnumerable<SearchHit> FindAllCoreAsync(ITextDocument doc, LineMatcher matcher, long fromLine,
        IProgress<double>? progress, [EnumeratorCancellation] CancellationToken ct)
    {
        await LeaveCallerThread();
        await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
        var context = new Context(doc, matcher, _chunkBytes);
        long start = context.DocumentStart;
        if (fromLine > 0)
            start = fromLine < doc.LineCount ? doc.GetLine(fromLine, 1).StartOffset : context.DocumentEnd;
        var chunks = PlanChunks(doc, start, context.DocumentEnd);
        await foreach (var result in ScanAsync(context, chunks, backward: false, HitMode.All, _maxBufferedHits, progress, ct)
                           .ConfigureAwait(false))
        {
            foreach (var hit in result.Hits)
            {
                ct.ThrowIfCancellationRequested();
                yield return hit;
            }
        }
    }

    /// <summary>
    /// Continues on the thread pool. A complete index makes WaitForIndexAsync finish
    /// synchronously, so without this the first line reads and matches (a regex may run up to its
    /// timeout) would run on the caller's (UI) thread. Unlike Task.Yield it never resumes on the
    /// caller's SynchronizationContext.
    /// </summary>
    private static ConfiguredTaskAwaitable LeaveCallerThread() =>
        Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    /// <summary>
    /// The bytes of <paramref name="literal"/> when decoding them gives back exactly the literal
    /// and the encoding maps each character independently enough that a decoded match implies a
    /// byte match (UTF-8, UTF-16, true single-byte code pages); otherwise null.
    /// </summary>
    internal static byte[]? EncodeLossless(DetectedEncoding encoding, string? literal)
    {
        if (literal is null || literal.Contains('�')) return null;
        if (encoding.Kind == TextEncodingKind.SingleByte && !encoding.Encoding.IsSingleByte) return null;
        byte[] bytes = encoding.Encoding.GetBytes(literal);
        return encoding.Encoding.GetString(bytes) == literal ? bytes : null;
    }

    internal int PeakChunkHits => Volatile.Read(ref _peakChunkHits);

    private static void InterlockedMax(ref int target, int value)
    {
        int seen = Volatile.Read(ref target);
        while (value > seen)
        {
            int prior = Interlocked.CompareExchange(ref target, value, seen);
            if (prior == seen) return;
            seen = prior;
        }
    }

    /// <summary>
    /// Splits [<paramref name="start"/>, <paramref name="end"/>) at line starts into ranges of
    /// about <see cref="_chunkBytes"/>; a range extends to the end of the line holding its nominal end.
    /// </summary>
    private List<(long Start, long End)> PlanChunks(ITextDocument doc, long start, long end)
    {
        var chunks = new List<(long, long)>();
        while (start < end)
        {
            long next = end - start <= _chunkBytes ? end : doc.FindNextLineStart(start + _chunkBytes);
            if (next <= start || next > end) next = end; // -1 (undeterminable) or a changed document
            chunks.Add((start, next));
            start = next;
        }
        return chunks;
    }

    /// <summary>
    /// Scans <paramref name="chunks"/> with at most <see cref="_parallelism"/> in flight and yields
    /// their results in chunk order (reversed when <paramref name="backward"/>). A result that stopped
    /// at the hit cap is followed by the rest of its chunk, which is scanned next, so hits still come
    /// strictly in file order. Leaving the enumeration early cancels and awaits the outstanding chunks.
    /// </summary>
    private async IAsyncEnumerable<ChunkResult> ScanAsync(Context context, List<(long Start, long End)> chunks,
        bool backward, HitMode mode, int maxHits, IProgress<double>? progress, [EnumeratorCancellation] CancellationToken ct)
    {
        if (backward) chunks.Reverse();
        long total = 0;
        foreach (var (s, e) in chunks) total += e - s;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = cts.Token;
        var pending = new LinkedList<(Task<ChunkResult> Task, long Start, long End)>();
        int next = 0;
        (Task<ChunkResult>, long, long) Launch(long s, long e) =>
            (Task.Run(() => context.ScanChunk(s, e, mode, maxHits, token), token), s, e);

        try
        {
            while (next < chunks.Count && pending.Count < _parallelism)
            {
                var (s, e) = chunks[next++];
                pending.AddLast(Launch(s, e));
            }
            long done = 0;
            while (pending.Count > 0)
            {
                var (task, start, end) = pending.First!.Value;
                pending.RemoveFirst();
                var result = await task.ConfigureAwait(false);
                InterlockedMax(ref _peakChunkHits, result.Hits.Count);
                if (result.ResumeAt >= 0)
                {
                    pending.AddFirst(Launch(result.ResumeAt, end)); // the rest of this chunk comes next
                }
                else if (next < chunks.Count)
                {
                    var (s, e) = chunks[next++];
                    pending.AddLast(Launch(s, e));
                }
                done += (result.ResumeAt >= 0 ? result.ResumeAt : end) - start;
                progress?.Report(done == total ? 1.0 : (double)done / total);
                ct.ThrowIfCancellationRequested();
                yield return result;
            }
            if (total == 0) progress?.Report(1.0);
        }
        finally
        {
            cts.Cancel();
            foreach (var (task, _, _) in pending)
                await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Hits of one chunk scan, kept according to a <see cref="HitMode"/>. The scan calls
    /// <see cref="LineDone"/> after every line it matched and stops when it returns true.
    /// </summary>
    private sealed class ChunkResult(HitMode mode, int maxHits, long chunkEnd)
    {
        private long _counted;
        private int _kept; // Last: hits of the last matching line start at 0 and end here

        /// <summary>Hits (All: in order, at most about maxHits; Last: the last matching line's; Count: none).</summary>
        public List<SearchHit> Hits { get; } = new();

        /// <summary>Number of hits the scan found.</summary>
        public long Count => _counted + Hits.Count;

        /// <summary>Line start where the rest of the chunk begins when the hit cap stopped the scan; -1 when done.</summary>
        public long ResumeAt { get; private set; } = -1;

        /// <summary>A matched line ended; <paramref name="nextLineStart"/> is where the following one starts.</summary>
        public bool LineDone(long nextLineStart)
        {
            switch (mode)
            {
                case HitMode.Count:
                    _counted += Hits.Count;
                    Hits.Clear();
                    return false;
                case HitMode.Last:
                    if (Hits.Count > _kept)
                    {
                        Hits.RemoveRange(0, _kept);
                        _kept = Hits.Count;
                    }
                    return false;
                default:
                    if (Hits.Count < maxHits || nextLineStart >= chunkEnd) return false;
                    ResumeAt = nextLineStart;
                    return true;
            }
        }

        /// <summary>The scan ended (chunk end or a changed document).</summary>
        public ChunkResult Done()
        {
            if (mode != HitMode.All) LineDone(chunkEnd);
            return this;
        }
    }

    /// <summary>Per-search state shared by the chunk workers (all read-only).</summary>
    private sealed class Context
    {
        private readonly ITextDocument _doc;
        private readonly LineMatcher _matcher;
        private readonly byte[]? _needle;
        private readonly int _unit;
        private readonly long _preamble;
        private readonly int _bufferSize;
        private readonly System.Text.Encoding _encoding;
        private readonly CodeUnits _units;

        /// <param name="chunkBytes">Also bounds the read buffer, so tiny chunks (tests) get tiny reads.</param>
        public Context(ITextDocument doc, LineMatcher matcher, long chunkBytes)
        {
            _doc = doc;
            _matcher = matcher;
            var encoding = doc.Encoding;
            _unit = encoding.CodeUnitSize;
            _preamble = encoding.PreambleLength;
            _encoding = encoding.Encoding;
            _units = new CodeUnits(encoding);
            _needle = EncodeLossless(encoding, matcher.RequiredLiteral);
            long size = Math.Max(Math.Min(MaxReadBuffer, chunkBytes), 2L * (_needle?.Length ?? _unit));
            _bufferSize = (int)((size + 1) & ~1L);
            DocumentStart = doc.FindNextLineStart(0);
            // Only the indexed extent has line numbers: a document that grew after the index was
            // awaited must not produce hits on lines beyond LineCount. A complete index may stop
            // short of the length by a partial code unit (odd UTF-16 tail); that tail is kept.
            long indexed = doc.IndexedBytes;
            long length = doc.ByteLength;
            DocumentEnd = length - indexed >= _unit ? indexed : length;
        }

        /// <summary>Start of the first line (after the preamble).</summary>
        public long DocumentStart { get; }

        /// <summary>End of the indexed content when the search started (the document length once indexed).</summary>
        public long DocumentEnd { get; }

        /// <summary>Hits of the lines starting in [<paramref name="start"/>, <paramref name="end"/>), in order.</summary>
        public ChunkResult ScanChunk(long start, long end, HitMode mode, int maxHits, CancellationToken ct)
        {
            var result = new ChunkResult(mode, maxHits, end);
            return _needle is null ? ScanLines(start, end, result, ct) : ScanBytes(start, end, result, ct);
        }

        /// <summary>
        /// Reads the chunk in large buffers, splits it at LFs and matches each line decoded into a
        /// reused char buffer: no per-line string, cache lookup or index lookup. A line longer than
        /// the buffer is read whole through <see cref="ITextDocument.GetLine"/>. Lines are decoded
        /// exactly as GetLine decodes them (content without LF or CR+LF), so positions agree.
        /// </summary>
        private ChunkResult ScanLines(long start, long end, ChunkResult result, CancellationToken ct)
        {
            var hits = result.Hits;
            long line = _doc.LineAtOffset(start);
            if (line < 0) return result.Done();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);
            char[] chars = ArrayPool<char>.Shared.Rent(InitialCharBuffer);
            try
            {
                long pos = start;
                while (pos < end)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(_bufferSize, end - pos);
                    int n = _doc.ReadBytes(pos, buffer.AsSpan(0, want));
                    var span = buffer.AsSpan(0, n);
                    int lineStart = 0;
                    while (true)
                    {
                        int lf = _units.IndexOfLf(span[lineStart..]);
                        if (lf < 0) break;
                        lf += lineStart;
                        MatchLine(span[lineStart..ContentEnd(span, lineStart, lf)], line++, ref chars, hits);
                        lineStart = lf + _unit;
                        if (result.LineDone(pos + lineStart)) return result;
                    }
                    if (pos + n >= end)
                    {
                        // Chunk end: what follows the last LF is the unterminated last line of the document.
                        if (lineStart < n) MatchLine(span[lineStart..], line, ref chars, hits);
                        return result.Done();
                    }
                    if (n < want) return result.Done(); // short read: the file shrank
                    if (lineStart == 0)
                    {
                        // No LF in a full buffer: a long line; let the document read it whole.
                        var text = _doc.GetLine(line, int.MaxValue);
                        _matcher.FindAll(text.Text, line, hits);
                        if (text.NextLineStart <= pos) return result.Done(); // end unknown: the document changed
                        pos = text.NextLineStart;
                        line++;
                        if (result.LineDone(pos)) return result;
                        continue;
                    }
                    pos += lineStart;
                }
                return result.Done();
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>Decodes a line into <paramref name="chars"/> (grown from the pool when too small) and matches it.</summary>
        private void MatchLine(ReadOnlySpan<byte> bytes, long line, ref char[] chars, List<SearchHit> hits)
        {
            int max = _encoding.GetMaxCharCount(bytes.Length);
            if (max > chars.Length)
            {
                ArrayPool<char>.Shared.Return(chars);
                chars = ArrayPool<char>.Shared.Rent(max);
            }
            int count = _encoding.GetChars(bytes, chars);
            _matcher.FindAll(chars.AsSpan(0, count), line, hits);
        }

        /// <summary>
        /// Reads the chunk through a sliding buffer (overlapping by the needle length minus one
        /// code unit) and decodes only the lines holding a byte hit, straight from the buffer when
        /// it holds the whole line (else through <see cref="ITextDocument.GetLine"/>). A match never
        /// crosses a line end and chunks end at line starts, so every match lies inside one chunk.
        /// </summary>
        private ChunkResult ScanBytes(long start, long end, ChunkResult result, CancellationToken ct)
        {
            var hits = result.Hits;
            byte[] needle = _needle!;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);
            char[] chars = ArrayPool<char>.Shared.Rent(InitialCharBuffer);
            try
            {
                long pos = start;
                long resume = start; // end of the last decoded line: never search before it again
                while (end - pos >= needle.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(_bufferSize, end - pos);
                    int n = _doc.ReadBytes(pos, buffer.AsSpan(0, want));
                    var span = buffer.AsSpan(0, n);
                    bool atChunkEnd = pos + n >= end;
                    // Code units of the buffer line up with the document's (always, but for a broken
                    // odd-length UTF-16 tail); only then may LFs be searched in it.
                    bool aligned = _unit == 1 || ((pos - _preamble) & 1) == 0;
                    bool startsAtLine = pos == start || pos == resume;
                    int from = 0;
                    while (n - from >= needle.Length)
                    {
                        int i = span[from..].IndexOf(needle);
                        if (i < 0) break;
                        int at = from + i;
                        long offset = pos + at;
                        if (_unit == 2 && ((offset - _preamble) & 1) != 0) { from = at + 1; continue; }

                        long line = _doc.LineAtOffset(offset);
                        if (line < 0) return result.Done(); // not indexed: the document changed under us
                        long next = aligned ? MatchLineInBuffer(span, pos, at, startsAtLine, atChunkEnd, line, ref chars, hits) : -1;
                        if (next < 0)
                        {
                            var text = _doc.GetLine(line, int.MaxValue);
                            _matcher.FindAll(text.Text, line, hits);
                            next = text.NextLineStart;
                            if (next <= offset) return result.Done(); // end unknown: document changed
                        }
                        resume = next;
                        if (result.LineDone(resume)) return result;
                        if (resume >= pos + n) break;
                        from = (int)(resume - pos);
                    }
                    if (n < want) break; // short read: the file shrank
                    pos = Math.Max(pos + n - needle.Length + _unit, resume);
                }
                return result.Done();
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Matches line <paramref name="line"/>, which holds buffer position <paramref name="at"/>,
        /// when the buffer holds all of it: it starts after an LF in the buffer (or at the buffer
        /// start when that is a line start) and ends at an LF in the buffer (or at the chunk end).
        /// Returns the next line start, or -1 when the line is not wholly in the buffer.
        /// </summary>
        private long MatchLineInBuffer(ReadOnlySpan<byte> span, long spanStart, int at, bool startsAtLine,
            bool atChunkEnd, long line, ref char[] chars, List<SearchHit> hits)
        {
            int lfBefore = _units.LastIndexOfLf(span[..at]);
            if (lfBefore < 0 && !startsAtLine) return -1;
            int lineStart = lfBefore < 0 ? 0 : lfBefore + _unit;

            int lfAfter = _units.IndexOfLf(span[at..]);
            if (lfAfter < 0)
            {
                if (!atChunkEnd) return -1;
                MatchLine(span[lineStart..], line, ref chars, hits); // unterminated last line
                return spanStart + span.Length;
            }
            int lf = at + lfAfter;
            MatchLine(span[lineStart..ContentEnd(span, lineStart, lf)], line, ref chars, hits);
            return spanStart + lf + _unit;
        }

        /// <summary>End of the content of the line [<paramref name="lineStart"/>, <paramref name="lf"/>]: before a CR+LF or LF.</summary>
        private int ContentEnd(ReadOnlySpan<byte> span, int lineStart, int lf) =>
            lf > lineStart && _units.IsUnit(span, lf - _unit, '\r') ? lf - _unit : lf;
    }

    /// <summary>Reports on the caller's thread (no synchronization context involved).</summary>
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
