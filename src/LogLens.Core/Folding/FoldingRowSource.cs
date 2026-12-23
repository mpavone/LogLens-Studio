using System.Buffers;
using System.Runtime.CompilerServices;
using LogLens.Core.Viewing;

namespace LogLens.Core.Folding;

/// <summary>A gutter marker of a line of a folded view.</summary>
public enum FoldMarker
{
    /// <summary>The line opens no node (or the next line's depth is not known yet).</summary>
    None,

    /// <summary>The line opens a node that is shown.</summary>
    Expanded,

    /// <summary>The line opens a node that is collapsed.</summary>
    Collapsed,
}

/// <summary>
/// Rows of a folded view: every line of the formatted view except those inside a collapsed node, found by a
/// background scan of the per-line depths that goes on while the depths grow. Line <c>L</c> opens a node when the next
/// line is deeper; the node at depth <c>d</c> ends at the first later line of depth ≤ <c>d</c>, a line that belongs
/// to the node for <see cref="FoldKind.Closing"/> (hidden with it) and not for <see cref="FoldKind.Indented"/>.
/// A collapsed node hides every node inside it, whatever their state. With a record separator test (JSON Lines),
/// the separator line right after a collapsed depth-0 node is hidden too.
/// </summary>
/// <remarks>
/// <para>Memory is bounded by sparse checkpoints of the scan (one at least every 4,096 rows and every 65,536 lines),
/// not by the rows: a row is found by re-scanning forward from the checkpoint before it, at most 65,536 lines, and
/// the last decoded segment is cached.</para>
/// <para>Thread safety: one scan (the constructor's caller, <see cref="SetState"/>'s caller or the thread pool, under
/// a lock) writes; readers take no lock. A checkpoint is stored before its count is published, and the scanned extent
/// and the row count are published after the checkpoints that cover them (release/acquire). A row counts once its
/// line is scanned, so a row below <see cref="RowCount"/> is final; a hidden tail past the scan adds no row.
/// <see cref="SetState"/> makes a new numbering (a new negative <see cref="Version"/>) that the readers switch to at
/// once. The record separator test is called on any thread and must be thread-safe.</para>
/// </remarks>
public sealed class FoldingRowSource : IRowSource, IDisposable
{
    private const int BlockLines = 64 * 1024;
    private const int RowsPerCheckpoint = 4096;
    private const int LinesPerCheckpoint = 64 * 1024;
    private const int ChunkShift = 10;
    private const int ChunkSize = 1 << ChunkShift;
    private const int ChunkMask = ChunkSize - 1;
    private const long NotifyIntervalMs = 50;

    /// <summary>The scan state before line <see cref="Line"/>; a checkpoint is a copy of it.</summary>
    private struct ScanState
    {
        public long Line;           // the next line to scan
        public long Row;            // rows shown before Line
        public long OpenLine;       // the opening line of the outermost collapsed open node
        public int OpenDepth;       // its depth; -1 when none is open
        public int PrevDepth;       // the depth of Line - 1; -1 at line 0
        public bool SkipSeparator;  // Line is hidden when it is a record separator

        public static ScanState Start => new() { OpenLine = -1, OpenDepth = -1, PrevDepth = -1 };
    }

    /// <summary>One numbering of the rows (one state): checkpoints, extent and rows, growing.</summary>
    private sealed class Generation
    {
        public readonly long Version;
        public readonly FoldState State;
        public ScanState Scan;                 // writer only
        private ScanState[][] _chunks;         // replaced by a larger copy when full; published before the count
        private int _checkpoints;              // published checkpoints
        private long _scanned;                 // published scanned extent (lines)
        private long _rows;                    // published rows
        private volatile bool _ended;          // the scan reached the end of complete depths

        public Generation(long version, FoldState state, ScanState[][] chunks, int checkpoints)
        {
            Version = version;
            State = state;
            _chunks = chunks;
            _checkpoints = checkpoints;
            Scan = Checkpoint(checkpoints - 1);
            _scanned = Scan.Line;
            _rows = Scan.Row;
        }

        public long Rows => Volatile.Read(ref _rows);

        public long Scanned => Volatile.Read(ref _scanned);

        public int Checkpoints => Volatile.Read(ref _checkpoints);

        public bool Ended { get => _ended; set => _ended = value; }

        public ScanState Checkpoint(int index) => Volatile.Read(ref _chunks)[index >> ChunkShift][index & ChunkMask];

        /// <summary>Writer: stores a checkpoint at the current scan state when one is due.</summary>
        public void CheckpointIfDue()
        {
            int count = _checkpoints;
            var last = _chunks[(count - 1) >> ChunkShift][(count - 1) & ChunkMask];
            if (Scan.Row - last.Row < RowsPerCheckpoint && Scan.Line - last.Line < LinesPerCheckpoint) return;
            int chunk = count >> ChunkShift;
            var chunks = _chunks;
            if ((count & ChunkMask) == 0)
            {
                if (chunk == chunks.Length) Array.Resize(ref chunks, chunks.Length * 2);   // readers keep the old table
                chunks[chunk] = new ScanState[ChunkSize];
                Volatile.Write(ref _chunks, chunks);
            }
            chunks[chunk][count & ChunkMask] = Scan;
            Volatile.Write(ref _checkpoints, count + 1);
        }

        /// <summary>Writer: publishes the scan state reached.</summary>
        public void Publish()
        {
            Volatile.Write(ref _scanned, Scan.Line);
            Volatile.Write(ref _rows, Scan.Row);
        }

        /// <summary>The first generation: one checkpoint at line 0.</summary>
        public static Generation First(long version, FoldState state)
        {
            var chunks = new ScanState[4][];
            chunks[0] = new ScanState[ChunkSize];
            chunks[0][0] = ScanState.Start;
            return new Generation(version, state, chunks, 1);
        }

        /// <summary>A generation for <paramref name="state"/> that keeps this one's checkpoints up to line
        /// <paramref name="fromLine"/> (they do not depend on the collapsed state of that line or later ones).</summary>
        public Generation Restart(long version, FoldState state, long fromLine)
        {
            int keep = LastIndex(Checkpoints, i => Checkpoint(i).Line <= fromLine) + 1;
            var chunks = new ScanState[Math.Max(4, ((keep - 1) >> ChunkShift) + 1)][];
            for (int i = 0; i < keep; i++)
            {
                chunks[i >> ChunkShift] ??= new ScanState[ChunkSize];
                chunks[i >> ChunkShift][i & ChunkMask] = Checkpoint(i);
            }
            return new Generation(version, state, chunks, keep);
        }
    }

    /// <summary>The shown lines from one checkpoint to the next (or to the scanned extent).</summary>
    private sealed class Segment(Generation gen, int index, long firstRow, long endLine, List<long> lines)
    {
        public Generation Gen { get; } = gen;
        public int Index { get; } = index;
        public long FirstRow { get; } = firstRow;
        public long EndLine { get; } = endLine;
        public List<long> Lines { get; } = lines;   // not changed once published
    }

    private readonly IDepthSource _depths;
    private readonly FoldKind _kind;
    private readonly Func<long, bool>? _isRecordSeparator;
    private readonly Lock _scanGate = new();      // one scan at a time
    private readonly Lock _pumpGate = new();
    private readonly byte[] _buffer = new byte[BlockLines];   // under _scanGate
    private Generation _gen;                      // replaced under _scanGate, read lock-free
    private Segment? _segment;                    // the last decoded segment, any thread
    private bool _pumping;                        // under _pumpGate
    private bool _dirty;                          // under _pumpGate
    private volatile bool _disposed;

    /// <summary>Starts the rows of <paramref name="depths"/> folded by <paramref name="state"/>. The first 65,536 lines
    /// are scanned on the calling thread, the rest on the thread pool.</summary>
    /// <param name="depths">The depths of the view's lines; not owned (the caller disposes it).</param>
    /// <param name="kind">How a node ends.</param>
    /// <param name="state">What is collapsed.</param>
    /// <param name="isRecordSeparator">JSON Lines: true for a line that separates two records; null otherwise.</param>
    public FoldingRowSource(IDepthSource depths, FoldKind kind, FoldState state, Func<long, bool>? isRecordSeparator = null)
    {
        _depths = depths ?? throw new ArgumentNullException(nameof(depths));
        ArgumentNullException.ThrowIfNull(state);
        _kind = kind;
        _isRecordSeparator = isRecordSeparator;
        _gen = Generation.First(FilteredRowSource.NextVersion(), state);
        lock (_scanGate) ScanBlock(_gen);
        _depths.Changed += OnDepthsChanged;
        Kick();
    }

    /// <summary>The depths this source folds.</summary>
    internal IDepthSource Depths => _depths;

    /// <summary>How a node of this source ends.</summary>
    internal FoldKind Kind => _kind;

    /// <summary>The record separator test (JSON Lines); null when there is none.</summary>
    internal Func<long, bool>? IsRecordSeparator => _isRecordSeparator;

    /// <summary>What is collapsed now.</summary>
    public FoldState State => Volatile.Read(ref _gen).State;

    /// <inheritdoc/>
    public long RowCount => Volatile.Read(ref _gen).Rows;

    /// <inheritdoc/>
    public long Version => Volatile.Read(ref _gen).Version;

    /// <summary>0..1: the lines scanned out of the lines whose depth is known (1 when none is known).</summary>
    public double ScanProgress
    {
        get
        {
            long scanned = Volatile.Read(ref _gen).Scanned;
            long count = _depths.Count;
            return count <= 0 || scanned >= count ? 1.0 : (double)scanned / count;
        }
    }

    /// <summary>Raised on any thread when <see cref="RowCount"/> or <see cref="Version"/> may have changed: at most
    /// every 50 ms while the scan runs, once at its end, and on <see cref="SetState"/> (on its caller).</summary>
    public event EventHandler? Changed;

    /// <summary>Folds by <paramref name="state"/>: a new <see cref="Version"/>, the rows before the first line whose
    /// collapsed state changed kept, the rest rescanned from there (one block on the calling thread, which covers a
    /// line already shown, the rest on the thread pool). No effect when nothing changes.</summary>
    public void SetState(FoldState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_scanGate)
        {
            var old = _gen;
            if (_disposed || FirstAffectedLine(old.State, state) is not long from) return;
            var next = old.Restart(FilteredRowSource.NextVersion(), state, from);
            ScanBlock(next);
            Volatile.Write(ref _gen, next);
        }
        Kick();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public long DocumentLine(long row) => DocumentLine(Volatile.Read(ref _gen), row);

    /// <inheritdoc/>
    public long RowOfLine(long documentLine)
    {
        var g = Volatile.Read(ref _gen);
        long line = Math.Max(0, documentLine);
        if (line >= g.Scanned) return -1;
        var seg = SegmentOfLine(g, line);
        int at = seg.Lines.BinarySearch(line);
        long row = seg.FirstRow + (at >= 0 ? at : ~at);
        return row < g.Rows ? row : -1;
    }

    /// <summary>The marker of <paramref name="line"/>, from the depths and <see cref="State"/>;
    /// <see cref="FoldMarker.None"/> while the depth of the next line is not known.</summary>
    public FoldMarker MarkerOf(long line)
    {
        if (line < 0) return FoldMarker.None;
        Span<byte> two = stackalloc byte[2];
        if (_depths.Read(line, two) < 2 || two[1] <= two[0]) return FoldMarker.None;
        return State.IsCollapsed(line, two[0]) ? FoldMarker.Collapsed : FoldMarker.Expanded;
    }

    /// <summary>True when <paramref name="line"/> is inside a collapsed node (or is a separator hidden with it); false
    /// while the line is not scanned yet.</summary>
    public bool IsHidden(long line)
    {
        var g = Volatile.Read(ref _gen);
        if (line < 0 || line >= g.Scanned) return false;
        var seg = SegmentOfLine(g, line);
        return seg.Lines.BinarySearch(line) < 0;
    }

    /// <summary>The last line shown by <paramref name="row"/>: for a collapsed opening line, the node's last hidden
    /// line (its closing line for <see cref="FoldKind.Closing"/>; while the end is not scanned yet, the last line
    /// scanned); otherwise <see cref="DocumentLine"/>. -1 outside [0, <see cref="RowCount"/>).</summary>
    public long LastLineOfRow(long row)
    {
        var g = Volatile.Read(ref _gen);
        long opening = DocumentLine(g, row);
        if (opening < 0) return opening;
        long scanned = g.Scanned;
        if (opening + 1 >= scanned) return opening;
        var buffer = ArrayPool<byte>.Shared.Rent(BlockLines);
        try
        {
            var s = g.Checkpoint(LastIndex(g.Checkpoints, i => g.Checkpoint(i).Line <= opening));
            Replay(g, ref s, opening + 2, buffer, null);   // through the first line after the opening line
            if (s.OpenDepth < 0 || s.OpenLine != opening) return opening;
            // The checkpoints inside the node (the node is open at each of them) come first: jump to the last one.
            int inside = LastIndex(g.Checkpoints, i =>
            {
                var cp = g.Checkpoint(i);
                return cp.Line <= opening + 1 || (cp.OpenDepth >= 0 && cp.OpenLine == opening);
            });
            var jump = g.Checkpoint(inside);
            if (jump.Line > s.Line) s = jump;
            while (s.Line < scanned)
            {
                long end = Math.Min(scanned, s.Line + buffer.Length);
                int n = _depths.Read(s.Line, buffer.AsSpan(0, (int)(end - s.Line)));
                if (n == 0) break;
                for (int i = 0; i < n; i++)
                {
                    long line = s.Line;
                    Step(ref s, buffer[i], g.State);
                    if (s.OpenDepth < 0) return _kind == FoldKind.Closing ? line : line - 1;
                }
            }
            return s.Line - 1;   // not closed in the scanned lines (or closed by the end of the depths)
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Stops the scan. The depth source is not disposed.</summary>
    public void Dispose()
    {
        _disposed = true;
        _depths.Changed -= OnDepthsChanged;
    }

    /// <summary>Scans one line: returns whether it is shown and advances <paramref name="s"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Step(ref ScanState s, byte depth, FoldState state)
    {
        long line = s.Line;
        bool shown;
        bool skipNext = false;
        if (s.SkipSeparator && _isRecordSeparator!(line))
        {
            shown = false;
        }
        else
        {
            if (s.OpenDepth < 0 && s.PrevDepth >= 0 && depth > s.PrevDepth && state.IsCollapsed(line - 1, s.PrevDepth))
            {
                s.OpenDepth = s.PrevDepth;
                s.OpenLine = line - 1;
            }
            if (s.OpenDepth < 0) shown = true;
            else if (depth > s.OpenDepth) shown = false;
            else
            {
                bool closesRecord = s.OpenDepth == 0;
                s.OpenDepth = -1;
                s.OpenLine = -1;
                shown = _kind == FoldKind.Indented;
                skipNext = !shown && closesRecord && _isRecordSeparator is not null;
            }
        }
        s.SkipSeparator = skipNext;
        s.Line = line + 1;
        s.PrevDepth = depth;
        if (shown) s.Row++;
        return shown;
    }

    /// <summary>Re-scans from <paramref name="s"/> up to line <paramref name="until"/> (exclusive), adding the shown
    /// lines to <paramref name="shown"/> when given.</summary>
    private void Replay(Generation g, ref ScanState s, long until, byte[] buffer, List<long>? shown)
    {
        while (s.Line < until)
        {
            int n = _depths.Read(s.Line, buffer.AsSpan(0, (int)Math.Min(until - s.Line, buffer.Length)));
            if (n == 0) break;
            for (int i = 0; i < n; i++)
            {
                long line = s.Line;
                if (Step(ref s, buffer[i], g.State)) shown?.Add(line);
            }
        }
    }

    private long DocumentLine(Generation g, long row)
    {
        if (row < 0 || row >= g.Rows) return -1;
        var seg = GetSegment(g, LastIndex(g.Checkpoints, i => g.Checkpoint(i).Row <= row));
        long at = row - seg.FirstRow;
        return at < seg.Lines.Count ? seg.Lines[(int)at] : -1;
    }

    private Segment SegmentOfLine(Generation g, long line) =>
        GetSegment(g, LastIndex(g.Checkpoints, i => g.Checkpoint(i).Line <= line));

    /// <summary>The shown lines from checkpoint <paramref name="index"/> to the next one, or to the scanned extent
    /// for the last one; the cached segment when it is still whole.</summary>
    private Segment GetSegment(Generation g, int index)
    {
        long scanned = g.Scanned;                 // before the checkpoint count: every checkpoint it covers is seen
        int checkpoints = g.Checkpoints;
        long end = index + 1 < checkpoints ? g.Checkpoint(index + 1).Line : scanned;
        var cached = Volatile.Read(ref _segment);
        if (cached is not null && cached.Gen == g && cached.Index == index && cached.EndLine >= end) return cached;

        var s = g.Checkpoint(index);
        long firstRow = s.Row;
        var lines = new List<long>(RowsPerCheckpoint);
        var buffer = ArrayPool<byte>.Shared.Rent(BlockLines);
        try { Replay(g, ref s, end, buffer, lines); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        var seg = new Segment(g, index, firstRow, s.Line, lines);
        Volatile.Write(ref _segment, seg);
        return seg;
    }

    /// <summary>Writer, under <see cref="_scanGate"/>: scans the next block of known depths of <paramref name="g"/>
    /// and publishes it; returns whether anything changed.</summary>
    private bool ScanBlock(Generation g)
    {
        bool complete = _depths.IsComplete;   // before the count: when complete, the count read is final
        long count = _depths.Count;
        long start = g.Scan.Line;
        int n = count > start ? _depths.Read(start, _buffer.AsSpan(0, (int)Math.Min(count - start, BlockLines))) : 0;
        var state = g.State;
        for (int i = 0; i < n; i++)
        {
            g.CheckpointIfDue();
            Step(ref g.Scan, _buffer[i], state);
        }
        if (n > 0) g.Publish();
        bool ended = complete && g.Scan.Line >= count;
        bool changed = n > 0 || ended != g.Ended;
        g.Ended = ended;
        return changed;
    }

    private void OnDepthsChanged(object? sender, EventArgs e) => Kick();

    private void Kick()
    {
        lock (_pumpGate)
        {
            if (_disposed) return;
            _dirty = true;
            if (_pumping) return;
            _pumping = true;
        }
        _ = Task.Run(Pump);
    }

    /// <summary>Thread pool: scans until caught up with the depths, raising <see cref="Changed"/> at most every
    /// 50 ms and once at the end. A depth file that fails to read (replaced, or closed under it) ends the round; the
    /// next change of the depths starts another.</summary>
    private void Pump()
    {
        long lastRaise = Environment.TickCount64;
        bool ended = false;
        try
        {
            while (true)
            {
                lock (_pumpGate)
                {
                    if (!_dirty || _disposed) { _pumping = false; ended = true; return; }
                    _dirty = false;
                }
                bool pending = false;
                while (true)
                {
                    bool progressed;
                    lock (_scanGate)
                    {
                        if (_disposed) break;
                        try { progressed = ScanBlock(_gen); }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { progressed = false; }
                    }
                    if (!progressed) break;
                    pending = true;
                    if (Environment.TickCount64 - lastRaise >= NotifyIntervalMs)
                    {
                        pending = false;
                        lastRaise = Environment.TickCount64;
                        Changed?.Invoke(this, EventArgs.Empty);
                    }
                }
                if (pending && !_disposed) Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            // Anything else escaping (a failing Changed subscriber) must not leave the rows stuck.
            if (!ended) lock (_pumpGate) _pumping = false;
        }
    }

    /// <summary>The first line whose collapsed state differs between <paramref name="a"/> and <paramref name="b"/>
    /// (line 0 for a level change); null when they fold the same.</summary>
    private static long? FirstAffectedLine(FoldState a, FoldState b)
    {
        if (a.Level != b.Level) return 0;
        long? first = null;
        foreach (long line in a.Toggled.SymmetricExcept(b.Toggled))
            if (first is null || line < first) first = line;
        return first;
    }

    /// <summary>The last index in [0, <paramref name="count"/>) where <paramref name="isBefore"/> holds (it holds
    /// for a prefix, and at index 0); 0 when none.</summary>
    private static int LastIndex(int count, Func<int, bool> isBefore)
    {
        int lo = 0, hi = count - 1, found = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (isBefore(mid)) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }
}
