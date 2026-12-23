using LogLens.Core.Folding;
using LogLens.Core.Viewing;

namespace LogLens.Cli.Tui;

/// <summary>
/// Folding (collapse and expand) of the viewer model: the formatted view of JSON, JSON Lines and XML (the copy's
/// ".depth" companion, nodes ending with a closing line) and the YAML view (depths from the indentation), as the
/// Studio's (DocumentViewModel.Folding.cs).
/// <para><b>Rows.</b> Nothing is collapsed at first: the rows are the document rows and <see cref="Depths"/> give the
/// markers. The first collapse makes a <see cref="FoldingRowSource"/> and shows it; when nothing is collapsed any more
/// (<c>z 0</c>, the last node expanded) the document rows come back. A fold change keeps the top line on top (a line
/// hidden by it goes to the collapsed row that holds it); while the folded rows have not scanned that line yet the move
/// waits for them, unless another command comes first.</para>
/// <para><b>State.</b> It lasts while the model lives: a rebuilt formatted copy (JSON Lines restart, reformat) is a new
/// model, and a reload or rotation of the document drops it (the YAML view indexes the new content).</para>
/// <para><b>With other features.</b> The filter and folding are exclusive: the filter shows its rows and keeps the
/// folding aside, turning it off shows the folding again; fold commands are refused while it is on. Search, go to line,
/// <c>E</c> and the find-all list go into collapsed nodes: the collapsed ancestors of the line are expanded first.</para>
/// <para><b>Threading.</b> The fields are guarded by the model's lock. A fold change runs under it: making or renumbering
/// the folded rows scans one block of depths on the caller's thread (reads through the depth file's block cache, Ruling
/// M5-2); finding a node, the reveal walk and the rest of the scan run on the thread pool.</para>
/// </summary>
internal sealed partial class ViewerModel
{
    /// <summary>The status of a folding command refused while the filter is on.</summary>
    public const string FoldingWhileFilteredNotice = "Folding is not available while the filter is on";

    /// <summary>How often a wait for the folded rows looks again without a change.</summary>
    private static readonly TimeSpan FoldWaitPoll = TimeSpan.FromMilliseconds(200);

    // All guarded by _gate.
    private IDepthSource? _depths;          // owned
    private FoldKind _foldKind;
    private FoldSummaries? _foldSummaries;  // owned
    private FoldingRowSource? _folding;     // non-null while something is collapsed
    private long _foldTopLine = -1;         // a top line waiting for the folded rows to scan it; -1 when none
    private long _foldTopStamp;             // the command it belongs to (_navStamp)
    private CancellationTokenSource? _foldCts;   // the running '-' (finding the node on the thread pool)

    /// <summary>The depths of the lines (the markers, also before anything is collapsed); null when the view does not
    /// fold.</summary>
    internal IDepthSource? Depths { get { lock (_gate) return _depths; } }

    /// <summary>How a node of this view ends (<see cref="Core.Folding.FoldKind.Closing"/> for a copy,
    /// <see cref="Core.Folding.FoldKind.Indented"/> for YAML).</summary>
    internal FoldKind FoldKind { get { lock (_gate) return _foldKind; } }

    /// <summary>The folded rows while something is collapsed; null otherwise (test seam).</summary>
    internal FoldingRowSource? Folding { get { lock (_gate) return _folding; } }

    /// <summary>Starts folding over <paramref name="depths"/> (owned from now on; disposed with the model), replacing any
    /// folding before; nothing is collapsed.</summary>
    /// <param name="depths">The depths of the document's lines.</param>
    /// <param name="kind">How a node ends.</param>
    internal void StartFolding(IDepthSource depths, FoldKind kind)
    {
        ArgumentNullException.ThrowIfNull(depths);
        StopFolding();
        var summaries = new FoldSummaries(_doc, depths, kind);
        bool disposed;
        lock (_gate)
        {
            disposed = _disposed;
            if (!disposed)
            {
                _depths = depths;
                _foldKind = kind;
                _foldSummaries = summaries;
            }
        }
        if (disposed)
        {
            summaries.Dispose();
            (depths as IDisposable)?.Dispose();
            return;
        }
        summaries.Arrived += OnFoldChanged;
        depths.Changed += OnFoldChanged;
        RaiseChanged();
    }

    /// <summary>Stops folding: the document rows come back (keeping the top line), the depths and summaries are
    /// disposed. Nothing when the view does not fold.</summary>
    internal void StopFolding()
    {
        Action? afterLock;
        lock (_gate) afterLock = DropFolding(keepDepths: false);
        if (afterLock is null) return;
        afterLock();
        RaiseChanged();
    }

    /// <summary>A change of the copy document or of its session: the copy's depths read the file length again.</summary>
    internal void RefreshFoldDepths() => (Depths as CopyDepthSource)?.Refresh();

    /// <summary>The marker of document line <paramref name="line"/>: <see cref="FoldMarker.None"/> when the view does
    /// not fold, while the filter is on, or when the line opens no node (or the next line's depth is not known yet).
    /// Never blocks (one depth read through the block cache).</summary>
    public FoldMarker MarkerOf(long line)
    {
        IDepthSource? depths;
        FoldingRowSource? folding;
        lock (_gate)
        {
            if (_filter is not null || _disposed) return FoldMarker.None;
            depths = _depths;
            folding = _folding;
        }
        if (folding is not null) return folding.MarkerOf(line);
        if (depths is null || line < 0) return FoldMarker.None;
        Span<byte> two = stackalloc byte[2];
        return depths.Read(line, two) == 2 && two[1] > two[0] ? FoldMarker.Expanded : FoldMarker.None;
    }

    /// <summary>The text drawn after collapsed line <paramref name="line"/> (<see cref="FoldSummaries.SuffixOf"/>:
    /// the final text, or <c> … NN%</c> / <c> …</c> while the node's end is searched); null when the line is not a
    /// collapsed opening line. Never blocks.</summary>
    public string? FoldSuffixOf(long line)
    {
        FoldSummaries? summaries;
        lock (_gate) summaries = _foldSummaries;
        if (summaries is null || MarkerOf(line) != FoldMarker.Collapsed) return null;
        return summaries.SuffixOf(line);
    }

    /// <summary><c>-</c>: collapses the node the top line belongs to (the line itself when it opens one), found on the
    /// thread pool; its opening line goes on top. Nothing when it is collapsed already, at top level, or the view does
    /// not fold; refused while the filter is on.</summary>
    public async Task CollapseTopAsync()
    {
        IDepthSource? depths = null;
        FoldKind kind = default;
        long line = -1, stamp = 0;
        CancellationTokenSource? cts = null, previous = null;
        bool notify = false;
        lock (_gate)
        {
            if (FoldingUsable(ref notify))
            {
                notify = true;
                BeginCommand();
                line = TopLineCore();
                if (line >= 0)
                {
                    depths = _depths!;
                    kind = _foldKind;
                    stamp = _navStamp;
                    previous = _foldCts;
                    cts = new CancellationTokenSource();
                    _foldCts = cts;
                }
            }
        }
        CancelQuietly(previous);
        if (notify) RaiseChanged();
        if (depths is null || cts is null) return;
        long opener;
        try
        {
            opener = await FoldNavigator.EnclosingOpenerAsync(depths, kind, line, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            lock (_gate)
                if (_foldCts == cts) _foldCts = null;
            cts.Dispose();
        }
        Action? afterLock = null;
        lock (_gate)
        {
            if (stamp != _navStamp || _disposed || !ReferenceEquals(depths, _depths) || opener < 0 || _filter is not null)
                return;
            var state = _folding?.State ?? FoldState.None;
            if (!TryDepth(depths, opener, out int depth) || state.IsCollapsed(opener, depth)) return;
            afterLock = ApplyFoldState(state.Toggle(opener), topLine: opener);
        }
        afterLock?.Invoke();
        RaiseChanged();
    }

    /// <summary><c>+</c>: expands the top line when it is a collapsed opening line; refused while the filter is on.</summary>
    public void ExpandTop()
    {
        Action? afterLock = null;
        bool notify = false;
        lock (_gate)
        {
            if (FoldingUsable(ref notify))
            {
                notify = true;
                BeginCommand();
                CancelFoldWork();
                long line = TopLineCore();
                if (_folding is { } folding && line >= 0 && folding.MarkerOf(line) == FoldMarker.Collapsed)
                    afterLock = ApplyFoldState(folding.State.Toggle(line), topLine: line);
            }
        }
        afterLock?.Invoke();
        if (notify) RaiseChanged();
    }

    /// <summary><c>z</c> then a digit (Ruling M5-1): digit k from 1 to 9 collapses every node at depth k − 1 or deeper,
    /// so only lines of depth up to k − 1 stay (in JSON Lines 1 shows one line per record); 0 expands all. A level
    /// clears the nodes toggled before it. Works while the formatting goes on; refused while the filter is on.</summary>
    /// <param name="digit">0 to 9; any other value does nothing.</param>
    public void CollapseToLevel(int digit)
    {
        if (digit is < 0 or > 9) return;
        Action? afterLock = null;
        bool notify = false;
        lock (_gate)
        {
            if (FoldingUsable(ref notify))
            {
                notify = true;
                BeginCommand();
                CancelFoldWork();
                afterLock = ApplyFoldState(digit == 0 ? FoldState.None : FoldState.None.WithLevel(digit - 1), TopLineCore());
            }
        }
        afterLock?.Invoke();
        if (notify) RaiseChanged();
    }

    // ---- under _gate ----

    /// <summary>Under _gate: folding commands can run — the view folds and the filter is off (else the notice says
    /// why, and <paramref name="notify"/> is set).</summary>
    private bool FoldingUsable(ref bool notify)
    {
        if (_depths is null || _disposed) return false;
        if (_filter is null) return true;
        BeginCommand();
        _notice = FoldingWhileFilteredNotice;
        notify = true;
        return false;
    }

    /// <summary>Under _gate: a change of the rows that puts <paramref name="topLine"/> on top stays at the end instead —
    /// when following at the end, or in end mode where the top line is not known (-1: the end shown from bytes, as
    /// after <c>G</c> while the formatting goes on).</summary>
    private bool StaysAtEnd(long topLine) => _follow && (_endMode || _atEnd) || _endMode && topLine < 0;

    /// <summary>Under _gate: the document line on top; -1 in end mode or without rows.</summary>
    private long TopLineCore() => _endMode ? -1 : _rows.DocumentLine(EffectiveTop());

    /// <summary>Under _gate: cancels a running <c>-</c> and a top line waiting for the scan.</summary>
    private void CancelFoldWork()
    {
        _foldTopLine = -1;
        var cts = _foldCts;
        _foldCts = null;
        CancelQuietly(cts);
    }

    /// <summary>Under _gate: shows <paramref name="state"/> — the first collapse makes and shows the folded rows, a
    /// later one renumbers them, an empty state shows the document rows again; while the filter is shown the folded
    /// rows change aside. With <paramref name="topLine"/> ≥ 0 that line (or the collapsed row holding it) goes on top;
    /// following at the end, or end mode without a known top line, stays at the end (<see cref="StaysAtEnd"/>). A state
    /// that folds as the current one changes nothing. Returns the disposal to run once the lock is released.</summary>
    private Action? ApplyFoldState(FoldState state, long topLine)
    {
        if (_depths is not { } depths) return null;
        var folding = _folding;
        if (folding is not null && FoldsAlike(state, folding.State)) return null;
        if (folding is null && state.IsEmpty) return null;
        _foldTopLine = -1;
        bool stick = StaysAtEnd(topLine);
        if (state.IsEmpty)
        {
            _folding = null;
            VisibleLineCache? old = ReferenceEquals(_rows, folding) ? ShowRows(_docRows, topLine, stick) : null;
            return () =>
            {
                old?.Dispose();
                folding!.Dispose();
            };
        }
        if (folding is null)
        {
            folding = new FoldingRowSource(depths, _foldKind, state, RecordSeparatorTest());
            _folding = folding;
            if (_filter is not null) return null;   // kept aside until the filter is left
            var old = ShowRows(folding, topLine, stick);
            return old.Dispose;
        }
        if (!ReferenceEquals(_rows, folding))
        {
            folding.SetState(state);   // kept aside (the filter is shown)
            return null;
        }
        var carry = ShownTexts();
        folding.SetState(state);   // a new numbering of the same rows
        _carry = (folding.Version, carry);
        PlaceTop(topLine, stick);
        return null;
    }

    /// <summary>Under _gate: the visible rows become <paramref name="rows"/> with <paramref name="topLine"/> on top
    /// (see <see cref="PlaceTop"/>); the texts on screen are carried over so that nothing blinks. Returns the old line
    /// cache.</summary>
    private VisibleLineCache ShowRows(IRowSource rows, long topLine, bool stick)
    {
        var carry = ShownTexts();
        LeaveEndMode();
        var old = SwapRows(rows);
        _carry = (rows.Version, carry);
        PlaceTop(topLine, stick);
        return old;
    }

    /// <summary>Under _gate: the rows on screen by document line (the texts loaded so far).</summary>
    private Dictionary<long, ViewerRow> ShownTexts()
    {
        var shown = new Dictionary<long, ViewerRow>();
        if (_endMode) return shown;
        long top = EffectiveTop(), count = _rows.RowCount;
        for (long row = top; row < Math.Min(count, top + PageRows); row++)
            if (_cache.TryGet(row, out var line) && line.DocumentLine >= 0)
                shown[line.DocumentLine] = new ViewerRow(line.DocumentLine, line.Text, line.Truncated);
        return shown;
    }

    /// <summary>Under _gate: puts <paramref name="line"/> on top of the rows shown: the row showing it, or for a line
    /// inside a collapsed node the collapsed row that holds it. While the folded rows have not scanned the line yet,
    /// the move waits for them (another command cancels it); for the document rows not indexed that far yet, the line
    /// stays the wanted top (the end is shown until it is indexed). With <paramref name="stick"/> (following at the end)
    /// the view stays at the end; a negative line goes to the start.</summary>
    private void PlaceTop(long line, bool stick)
    {
        _foldTopLine = -1;
        if (stick)
        {
            _top = long.MaxValue;
            _atEnd = true;
            Prefetch();
            return;
        }
        if (line < 0)
        {
            SetTop(0);
            return;
        }
        long row = RowShowing(_rows, line);
        if (row >= 0)
        {
            SetTop(row);
            return;
        }
        if (_rows is FoldingRowSource folding)
        {
            if (!ScanEnded(folding))
            {
                _foldTopLine = line;   // OnFoldRowsChanged places it once scanned
                _foldTopStamp = _navStamp;
                Prefetch();
                return;
            }
            SetTop(long.MaxValue);
            return;
        }
        // The document rows, not indexed that far yet (a reload or rotation indexes the new content): the line stays
        // the wanted top, shown as the end until it is indexed, as the plain view keeps its top.
        _top = line;
        _atEnd = _top >= MaxTop();
        Prefetch();
    }

    /// <summary>The row of <paramref name="rows"/> that shows <paramref name="line"/>: its own row, or the collapsed
    /// row holding it; -1 when the line is not scanned yet (or past the rows).</summary>
    private static long RowShowing(IRowSource rows, long line)
    {
        long row = rows.RowOfLine(line);
        if (rows is not FoldingRowSource folding) return row;
        if (!folding.IsHidden(line)) return row;
        // Hidden: the row before the first shown line after it is the collapsed node that holds it.
        return row < 0 ? folding.RowCount - 1 : Math.Max(0, row - 1);
    }

    /// <summary>The folded rows have scanned every line whose depth is known, and no more will come.</summary>
    private bool ScanEnded(FoldingRowSource rows) => rows.ScanProgress >= 1 && _depths is { IsComplete: true };

    /// <summary>The folded rows have scanned <paramref name="line"/>: it has a row, or is hidden.</summary>
    private static bool IsScanned(FoldingRowSource rows, long line) => rows.RowOfLine(line) >= 0 || rows.IsHidden(line);

    /// <summary>Under _gate: a top line waiting for the scan goes on top once the folded rows have scanned it (or the
    /// scan ended); dropped when another command came.</summary>
    private void PlacePendingTop()
    {
        if (_foldTopLine < 0) return;
        if (_foldTopStamp != _navStamp || _rows is not FoldingRowSource rows || _disposed)
        {
            _foldTopLine = -1;
            return;
        }
        if (!IsScanned(rows, _foldTopLine) && !ScanEnded(rows)) return;
        PlaceTop(_foldTopLine, stick: false);
    }

    /// <summary>Under _gate: drops what is collapsed (the document rows come back with the top line kept) and, unless
    /// <paramref name="keepDepths"/>, the depths and summaries too. Returns the disposals to run once the lock is
    /// released; null when the view does not fold.</summary>
    private Action? DropFolding(bool keepDepths)
    {
        if (_depths is null) return null;
        CancelFoldWork();
        var folding = _folding;
        _folding = null;
        VisibleLineCache? old = null;
        if (folding is not null && ReferenceEquals(_rows, folding) && !_disposed)
        {
            long topLine = TopLineCore();
            old = ShowRows(_docRows, topLine, StaysAtEnd(topLine));
        }
        IDepthSource? depths = null;
        FoldSummaries? summaries = null;
        if (!keepDepths)
        {
            depths = _depths;
            summaries = _foldSummaries;
            _depths = null;
            _foldSummaries = null;
        }
        return () =>
        {
            old?.Dispose();
            folding?.Dispose();
            if (summaries is not null)
            {
                summaries.Arrived -= OnFoldChanged;
                summaries.Dispose();
            }
            if (depths is not null)
            {
                depths.Changed -= OnFoldChanged;
                (depths as IDisposable)?.Dispose();
            }
        };
    }

    /// <summary>Under _gate, on a reload or rotation: nothing stays collapsed (the line numbers mean nothing now); the
    /// YAML view indexes the new content. Returns the work to do once the lock is released.</summary>
    private Action? FoldingOnContentReplaced()
    {
        if (_depths is null) return null;
        bool yaml = _foldKind == FoldKind.Indented;
        var drop = DropFolding(keepDepths: !yaml);
        return () =>
        {
            drop?.Invoke();
            if (yaml) StartFolding(YamlDepthIndex.Start(_doc), FoldKind.Indented);
        };
    }

    /// <summary>JSON Lines: the separator test of the folded rows, from the record map (no document text): a line
    /// inside a record's range that is not the record's first line. It is only asked about the line right after a
    /// collapsed record's closing line, which is the blank separator or the next record's first line.</summary>
    private Func<long, bool>? RecordSeparatorTest()
    {
        if (Records is not { } records) return null;
        return line =>
        {
            long index = records.RecordIndexOf(line);
            return index >= 0 && records.RangeOf(index).First != line;
        };
    }

    /// <summary>Both states collapse the same nodes (compared by content: a state's set compares by reference).</summary>
    private static bool FoldsAlike(FoldState a, FoldState b) =>
        ReferenceEquals(a, b) || (a.Level == b.Level && a.Toggled.Count == b.Toggled.Count && a.Toggled.SetEquals(b.Toggled));

    private static bool TryDepth(IDepthSource depths, long line, out int depth)
    {
        Span<byte> one = stackalloc byte[1];
        bool ok = line >= 0 && depths.Read(line, one) == 1;
        depth = ok ? one[0] : -1;
        return ok;
    }

    // ---- reveal ----

    /// <summary>Under _gate: <paramref name="line"/> must be revealed (or scanned) before the view can go there: the
    /// folded rows are shown and hide it, or have not scanned it yet.</summary>
    private bool NeedsReveal(long line) =>
        _rows is FoldingRowSource rows && ReferenceEquals(rows, _folding)
        && (rows.IsHidden(line) || (rows.RowOfLine(line) < 0 && !ScanEnded(rows)));

    /// <summary>Makes <paramref name="line"/> shown when the folded rows hide it: waits until they have scanned it, then
    /// expands its collapsed ancestors (found on the thread pool) and waits until the rows show it. Returns false when
    /// the caller's command is no longer wanted (<paramref name="stillWanted"/>, asked under the lock, or the model
    /// disposed); true otherwise, also when nothing was folded.</summary>
    private async Task<bool> RevealLineAsync(long line, Func<bool> stillWanted, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            FoldingRowSource rows;
            lock (_gate)
            {
                if (_disposed || !stillWanted()) return false;
                if (_rows is not FoldingRowSource shown || !ReferenceEquals(shown, _folding)) return true;
                rows = shown;
            }
            if (!await WaitForFoldingAsync(rows, () => IsScanned(rows, line), stillWanted, ct).ConfigureAwait(false))
                return false;
            if (!rows.IsHidden(line)) return Wanted(stillWanted);
            var before = rows.State;
            var state = await FoldNavigator.RevealAsync(rows, line, ct).ConfigureAwait(false);
            Action? afterLock;
            lock (_gate)
            {
                if (_disposed || !stillWanted()) return false;
                if (!ReferenceEquals(_folding, rows) || !ReferenceEquals(_rows, rows) || !ReferenceEquals(rows.State, before))
                    continue;   // folded or unfolded meanwhile: look again
                afterLock = ApplyFoldState(state, topLine: TopLineCore());
            }
            afterLock?.Invoke();
            RaiseChanged();
            bool stillFolded;
            lock (_gate) stillFolded = ReferenceEquals(_rows, rows);
            if (stillFolded
                && !await WaitForFoldingAsync(rows, () => !rows.IsHidden(line) && rows.RowOfLine(line) >= 0, stillWanted, ct)
                    .ConfigureAwait(false))
                return false;
            return Wanted(stillWanted);
        }
        return Wanted(stillWanted);
    }

    private bool Wanted(Func<bool> stillWanted)
    {
        lock (_gate) return !_disposed && stillWanted();
    }

    /// <summary>Waits, without blocking a thread, until <paramref name="done"/> holds or the scan of
    /// <paramref name="rows"/> ended; looks again on each change of the rows or the depths (and every
    /// <see cref="FoldWaitPoll"/>). Returns false when the command is no longer wanted; true when done, the scan ended
    /// or the rows are no longer shown.</summary>
    private async Task<bool> WaitForFoldingAsync(FoldingRowSource rows, Func<bool> done, Func<bool> stillWanted,
        CancellationToken ct)
    {
        while (true)
        {
            IDepthSource? depths;
            lock (_gate)
            {
                if (_disposed || !stillWanted()) return false;
                if (!ReferenceEquals(_rows, rows) || done() || ScanEnded(rows)) return true;
                depths = _depths;
            }
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e) => changed.TrySetResult();
            rows.Changed += OnChanged;
            if (depths is not null) depths.Changed += OnChanged;
            try
            {
                if (done()) continue;   // changed before the subscription
                await Task.WhenAny(changed.Task, Task.Delay(FoldWaitPoll, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            finally
            {
                rows.Changed -= OnChanged;
                if (depths is not null) depths.Changed -= OnChanged;
            }
        }
    }

    // ---- events ----

    /// <summary>The summaries or the depths changed (markers, suffixes): the view draws again.</summary>
    private void OnFoldChanged(object? sender, EventArgs e) => RaiseChanged();

    /// <summary>The folded rows grew or were renumbered: a top line waiting for the scan may go on top now. A change
    /// raised by a fold change under the lock is left to that command, which raises <see cref="Changed"/> itself.</summary>
    private void OnFoldRowsChanged()
    {
        lock (_gate)
        {
            if (_foldTopLine >= 0) PlacePendingTop();
        }
    }
}
