using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Folding;
using LogLens.Core.Formatting;
using LogLens.Core.Viewing;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// Folding (collapse and expand) of a tab's formatted view: a formatted JSON, JSON Lines or XML tab (the copy's
/// ".depth" companion, nodes ending with a closing line) or the YAML view (depths from the indentation). Nothing is
/// collapsed at first: <see cref="Rows"/> are the document rows and <see cref="Depths"/> give the markers. The first
/// collapse makes <see cref="Folding"/> and shows it; when nothing is collapsed any more (expand all, the last node
/// expanded) the document rows come back. The state lasts while the view is open; a rebuilt formatted tab (JSON Lines
/// restart, reformat) starts unfolded, and so does the YAML view after a reload or rotation. The filter and folding are
/// exclusive: the filter shows its rows and keeps the folding aside, and turning it off shows the folding again.
/// Search, find all, go to line, F8 and the bookmarks go into collapsed nodes: the collapsed ancestors of the line are
/// expanded first (<see cref="RevealLineAsync"/>). Line numbers stay those of the document.
/// </summary>
public partial class DocumentViewModel
{
    /// <summary>The status of a folding command refused while the filter is on.</summary>
    public const string FoldingWhileFilteredNotice = "Folding is not available while the filter is on";

    /// <summary>How often a reveal waiting for the folded rows to show its line looks again without a change.</summary>
    private static readonly TimeSpan WaitShownPoll = TimeSpan.FromMilliseconds(200);

    private IDepthSource? _depths;
    private FoldKind _foldKind;
    private FoldingRowSource? _folding;
    private FoldSummaries? _foldSummaries;
    private CancellationTokenSource? _foldCts;   // the running collapse or reveal; a newer one cancels it

    /// <summary>The tab can fold: a formatted JSON, JSON Lines or XML tab, or the YAML view, whose depths could be
    /// opened.</summary>
    public bool CanFold => _depths is not null && !IsGridView;

    /// <summary>The rows of the folded view; non-null once something was collapsed, null again when nothing is (expand
    /// all, the last collapsed node expanded) or the folding was reset.</summary>
    public FoldingRowSource? Folding => _folding;

    /// <summary>The text shown after the opening line of a collapsed node (the view's suffix); null when the tab cannot
    /// fold.</summary>
    public FoldSummaries? FoldSummaries => _foldSummaries;

    /// <summary>The depths of the lines (the markers, also before anything is collapsed); null when the tab cannot
    /// fold.</summary>
    public IDepthSource? Depths => _depths;

    /// <summary>View › Fold › Collapse (Ctrl+Shift+[): collapses the node the caret line belongs to (the line itself
    /// when it opens one), found on the thread pool. Nothing when it is collapsed already or at top level.</summary>
    [RelayCommand]
    private async Task CollapseNode()
    {
        if (!FoldingUsable() || _depths is not { } depths) return;
        long line = Rows.DocumentLine(SelectionCaret.Row);
        if (line < 0) return;
        var cts = NewFoldCancellation();
        long opener;
        try
        {
            opener = await FoldNavigator.EnclosingOpenerAsync(depths, _foldKind, line, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            EndFoldCancellation(cts);
        }
        if (cts.IsCancellationRequested || !ReferenceEquals(depths, _depths) || opener < 0 || !FoldingUsable()) return;
        var state = _folding?.State ?? FoldState.None;
        if (!TryDepth(depths, opener, out int depth) || state.IsCollapsed(opener, depth)) return;
        ApplyFoldState(state.Toggle(opener));
    }

    /// <summary>View › Fold › Expand (Ctrl+Shift+]): expands the caret line when it is a collapsed opening line.</summary>
    [RelayCommand]
    private void ExpandNode()
    {
        if (!FoldingUsable() || _folding is not { } folding) return;
        long line = Rows.DocumentLine(SelectionCaret.Row);
        if (folding.MarkerOf(line) != FoldMarker.Collapsed) return;
        ApplyFoldState(folding.State.Toggle(line));
    }

    /// <summary>View › Fold › Collapse to Level (Ctrl+K, then a digit; Ruling M5-1): digit k from 1 to 9 collapses every
    /// node at depth k − 1 or deeper, so only lines of depth up to k − 1 stay (in JSON Lines digit 1 shows one line per
    /// record); 0 expands all. A level clears the nodes toggled before it.</summary>
    /// <param name="digit">0 to 9; any other value does nothing.</param>
    [RelayCommand]
    private void CollapseToLevel(int digit)
    {
        if (digit is < 0 or > 9 || !FoldingUsable()) return;
        CancelFold();
        ApplyFoldState(digit == 0 ? FoldState.None : FoldState.None.WithLevel(digit - 1));
    }

    /// <summary>The view's marker click: collapses or expands the node opening on <paramref name="openingLine"/>.
    /// Nothing when that line opens no node (or the depth of the next line is not known yet).</summary>
    /// <param name="openingLine">The 0-based document line of the marker.</param>
    public void ToggleFold(long openingLine)
    {
        if (!FoldingUsable() || _depths is not { } depths || openingLine < 0) return;
        Span<byte> two = stackalloc byte[2];
        if (depths.Read(openingLine, two) < 2 || two[1] <= two[0]) return;
        CancelFold();
        ApplyFoldState((_folding?.State ?? FoldState.None).Toggle(openingLine));
    }

    /// <summary>Makes <paramref name="line"/> shown when the folded rows hide it: its collapsed ancestors are expanded
    /// (found on the thread pool), then the rows are awaited until they show it. Returns the rows shown now (the
    /// document rows when nothing stays collapsed); the rows as they are when nothing is folded (the filter, the
    /// document rows); null when cancelled (<paramref name="ct"/>, a newer fold command or reveal, the folding reset).
    /// </summary>
    /// <param name="line">The 0-based document line.</param>
    /// <param name="ct">Cancels the wait.</param>
    internal async Task<IRowSource?> RevealLineAsync(long line, CancellationToken ct)
    {
        if (_folding is not { } folding || !ReferenceEquals(Rows, folding) || IsShown(folding, line)) return Rows;
        var cts = NewFoldCancellation(ct);
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var before = folding.State;
                var state = await FoldNavigator.RevealAsync(folding, line, cts.Token);
                if (cts.IsCancellationRequested || !ReferenceEquals(_folding, folding) || !ReferenceEquals(Rows, folding))
                    return null;
                if (!ReferenceEquals(folding.State, before)) continue;   // folded meanwhile: walk the new state
                ApplyFoldState(state, keepPlace: false);   // the caller selects the line
                break;
            }
            if (Rows is FoldingRowSource rows) await WaitShownAsync(rows, line, cts.Token);
            return cts.IsCancellationRequested ? null : Rows;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            EndFoldCancellation(cts);
        }
    }

    /// <summary>Waits until <paramref name="rows"/> show <paramref name="line"/>, or until their scan reached the end of
    /// complete depths (the line then stays as it is).</summary>
    private Task WaitShownAsync(FoldingRowSource rows, long line, CancellationToken ct) =>
        WaitForRowsAsync(rows, () => IsShown(rows, line), ct);

    /// <summary>Waits, on the UI thread and without blocking it, until <paramref name="done"/> holds or the scan of
    /// <paramref name="rows"/> reached the end of complete depths; looks again on each change of the rows or the depths.
    /// Returns early when <paramref name="rows"/> are no longer shown.</summary>
    private async Task WaitForRowsAsync(FoldingRowSource rows, Func<bool> done, CancellationToken ct)
    {
        while (!done() && !(rows.ScanProgress >= 1 && _depths is { IsComplete: true }))
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e) => changed.TrySetResult();
            rows.Changed += OnChanged;
            var depths = _depths;
            if (depths is not null) depths.Changed += OnChanged;
            try
            {
                if (done()) return;   // before the subscription
                // A change, or a look again now and then (a change raised between the check and the subscription).
                await Task.WhenAny(changed.Task, Task.Delay(WaitShownPoll, ct));
                ct.ThrowIfCancellationRequested();
            }
            finally
            {
                rows.Changed -= OnChanged;
                if (depths is not null) depths.Changed -= OnChanged;
            }
            if (!ReferenceEquals(Rows, rows)) return;
        }
    }

    /// <summary>Starts the folding of this tab's view over <paramref name="depths"/> (owned from now on), replacing
    /// any previous one; nothing is collapsed.</summary>
    private void StartFolding(IDepthSource depths, FoldKind kind)
    {
        StopFolding(showDocumentRows: true);
        _depths = depths;
        _foldKind = kind;
        _foldSummaries = new FoldSummaries(Document, depths, kind);
        RaiseFoldingProperties();
    }

    /// <summary>Test seam: folds over <paramref name="depths"/> instead (owned from now on), the node kind kept;
    /// nothing is collapsed.</summary>
    internal void UseDepthsForTest(IDepthSource depths) => StartFolding(depths, _foldKind);

    /// <summary>The formatted tab of <paramref name="session"/>: folding over its copy's ".depth" companion; none when the
    /// file cannot be opened.</summary>
    private void StartCopyFolding(FormattingSession session)
    {
        bool follows = session.Records is not null;   // a JSON Lines session goes on following its source
        try
        {
            StartFolding(new CopyDepthSource(Document.Path + ".depth", Document,
                () => session.StopReason is not null || session.Completion.IsCompleted || (!follows && session.IsComplete)),
                FoldKind.Closing);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // No depths: this tab does not fold.
        }
    }

    /// <summary>Drops the folding: what is collapsed, the summaries and the depths. With
    /// <paramref name="showDocumentRows"/> the document rows come back in place of the folded rows (keeping the
    /// place).</summary>
    private void StopFolding(bool showDocumentRows)
    {
        CancelFold();
        if (_depths is null) return;
        var folding = _folding;
        _folding = null;
        if (folding is not null && showDocumentRows && ReferenceEquals(Rows, folding)) ShowRows(_documentRows);
        folding?.Dispose();
        _foldSummaries?.Dispose();
        _foldSummaries = null;
        (_depths as IDisposable)?.Dispose();
        _depths = null;
        RaiseFoldingProperties();
    }

    /// <summary>A reload or rotation replaced the content: nothing stays collapsed (the line numbers mean nothing now),
    /// the top line is kept; the YAML view indexes the new content.</summary>
    private void ResetFoldingAfterReplace()
    {
        if (_depths is null) return;
        if (_folding is { } folding)
        {
            CancelFold();
            long top = TopLine;
            _folding = null;
            if (ReferenceEquals(Rows, folding))
            {
                Rows = _documentRows;
                TopRow = top;
            }
            folding.Dispose();
            OnPropertyChanged(nameof(Folding));
        }
        if (IsYamlView) StartFolding(YamlDepthIndex.Start(Document), FoldKind.Indented);
    }

    /// <summary>A change of the copy document or of the session: the copy's depths read the file length again.</summary>
    private void RefreshCopyDepths() => (_depths as CopyDepthSource)?.Refresh();

    /// <summary>Shows <paramref name="state"/>: the first collapse makes and shows <see cref="Folding"/>, a later one
    /// renumbers it, and an empty state shows the document rows again. The current line stays in view (see
    /// <see cref="ShowRows"/>); a hidden caret line goes to the collapsed node that holds it. A state that is the current
    /// one changes nothing.</summary>
    /// <param name="state">What is collapsed from now on.</param>
    /// <param name="keepPlace">Select the current line again in the new numbering; false when the caller selects a line
    /// itself (a reveal).</param>
    private void ApplyFoldState(FoldState state, bool keepPlace = true)
    {
        if (_depths is not { } depths) return;
        var folding = _folding;
        if (folding is not null && FoldsAlike(state, folding.State)) return;   // e.g. the same level again
        CancelPlaceMove();
        if (state.IsEmpty)
        {
            if (folding is null) return;
            _folding = null;
            OnPropertyChanged(nameof(Folding));
            if (ReferenceEquals(Rows, folding)) ShowRows(_documentRows);
            folding.Dispose();
            return;
        }
        if (folding is null)
        {
            folding = new FoldingRowSource(depths, _foldKind, state, RecordSeparatorTest());
            _folding = folding;
            OnPropertyChanged(nameof(Folding));
            ShowRows(folding);
            return;
        }
        if (!ReferenceEquals(Rows, folding))
        {
            folding.SetState(state);   // kept aside (the filter is shown)
            return;
        }
        var place = PlaceIn(folding);
        folding.SetState(state);
        OnRowsChanged(folding);   // a new numbering of the same rows
        OnPropertyChanged(nameof(Rows));   // the view takes it now, before the selection below
        if (keepPlace) MoveToPlace(folding, place);
    }

    /// <summary>Both states collapse the same nodes: the same level and the same toggled lines (compared by content:
    /// a state's set compares by reference).</summary>
    private static bool FoldsAlike(FoldState a, FoldState b) =>
        ReferenceEquals(a, b) || (a.Level == b.Level && a.Toggled.Count == b.Toggled.Count && a.Toggled.SetEquals(b.Toggled));

    private CancellationTokenSource? _placeCts;   // a move to the current line waiting for the scan to reach it

    /// <summary>The folded rows have not scanned the current line yet (the scan of a large view goes on in the
    /// background): the move waits until they have, instead of going to the last row scanned. A newer fold change,
    /// scrolling or another move cancels it.</summary>
    private bool DeferMoveUntilScanned(FoldingRowSource rows, Place place)
    {
        if (place.Line < 0 || IsScanned(rows, place.Line) || rows.ScanProgress >= 1) return false;
        CancelPlaceMove();
        var cts = new CancellationTokenSource();
        _placeCts = cts;
        _ = MoveWhenScannedAsync(rows, place, cts);
        return true;
    }

    /// <summary>The folded rows have scanned <paramref name="line"/>: it has a row, or is hidden.</summary>
    private static bool IsScanned(FoldingRowSource rows, long line) => rows.RowOfLine(line) >= 0 || rows.IsHidden(line);

    private async Task MoveWhenScannedAsync(FoldingRowSource rows, Place place, CancellationTokenSource cts)
    {
        try
        {
            await WaitForRowsAsync(rows, () => IsScanned(rows, place.Line), cts.Token);
            if (cts.IsCancellationRequested || IsDisposed || !ReferenceEquals(Rows, rows)) return;
            if (ReferenceEquals(_placeCts, cts)) _placeCts = null;
            MoveToPlace(rows, place);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_placeCts, cts)) _placeCts = null;
            cts.Dispose();
        }
    }

    /// <summary>Cancels a move waiting for the scan, if any.</summary>
    private void CancelPlaceMove()
    {
        var cts = _placeCts;
        _placeCts = null;
        cts?.Cancel();
    }

    /// <summary>JSON Lines: the separator test of the folded rows, from the record map (no document text): a line
    /// inside a record's range that is not the record's first line. It is only asked about the line right after a
    /// collapsed record's closing line, which is the blank separator or the next record's first line.</summary>
    private Func<long, bool>? RecordSeparatorTest()
    {
        if (CopyRecords is not { } records) return null;
        return line =>
        {
            long index = records.RecordIndexOf(line);
            return index >= 0 && records.RangeOf(index).First != line;
        };
    }

    /// <summary>Folding commands can run: the tab folds and the filter is off (else the status says why).</summary>
    private bool FoldingUsable()
    {
        if (!CanFold) return false;
        if (!FilterEnabled) return true;
        Status.Navigation = FoldingWhileFilteredNotice;
        return false;
    }

    private static bool TryDepth(IDepthSource depths, long line, out int depth)
    {
        Span<byte> one = stackalloc byte[1];
        bool ok = line >= 0 && depths.Read(line, one) == 1;
        depth = ok ? one[0] : -1;
        return ok;
    }

    private CancellationTokenSource NewFoldCancellation(CancellationToken ct = default)
    {
        CancelFold();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _foldCts = cts;
        return cts;
    }

    private void EndFoldCancellation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_foldCts, cts)) _foldCts = null;
        cts.Dispose();
    }

    /// <summary>Cancels the running collapse or reveal, if any.</summary>
    private void CancelFold()
    {
        CancelPlaceMove();
        var cts = _foldCts;
        _foldCts = null;
        cts?.Cancel();
    }

    private void RaiseFoldingProperties()
    {
        OnPropertyChanged(nameof(Depths));
        OnPropertyChanged(nameof(FoldSummaries));
        OnPropertyChanged(nameof(Folding));
        OnPropertyChanged(nameof(CanFold));
    }
}
