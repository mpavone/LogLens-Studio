using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Gui.Grid;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The grid mode of a CSV/TSV tab: the same tab shows its document as a grid (<see cref="Grid"/>) instead of text — no
/// copy, no new tab. Both ways keep the place: text → grid the record holding the top line's start, grid → text the
/// line of the top record's start, both computed on the thread pool, waiting (cancellably) for the index that has not
/// reached the place yet. The grid, with its record index and the dialect bar's choices, is kept while the tab is
/// open (toggling back is instant); it goes with the feature switched off, a format that is no longer CSV/TSV, or
/// the tab. In grid mode the search bar, find all, the filter and go to work on the grid (Task 9; find-all results
/// and the filter are dropped when switching, lines and records being different results); export writes the selected
/// rows (or the filtered ones); bookmarks are off.
/// </summary>
public partial class DocumentViewModel
{
    public const string GridTitleSuffix = " · grid";

    private CsvGridViewModel? _grid;
    private CancellationTokenSource? _gridPosition;   // the place being mapped between the views, if any
    private bool _gridPositionToGrid;                 // ... and its direction
    private CancellationTokenSource? _gridGoTo;       // a go to row waiting for the index, if any
    private CsvRecordIndex? _indexBeforeDialect;      // the grid's index when a dialect change started

    /// <summary>The grid of this tab once shown (kept while the tab is open); null before, and after the feature was
    /// switched off or the format stopped being CSV/TSV.</summary>
    public CsvGridViewModel? Grid
    {
        get => _grid;
        private set => SetProperty(ref _grid, value);
    }

    /// <summary>The tab shows <see cref="Grid"/> in place of its text.</summary>
    [ObservableProperty]
    private bool _isGridView;

    /// <summary>The encoding the document was opened with (dialect bar): <see cref="CsvGridViewModel.AutoEncoding"/>
    /// or one of <see cref="CsvGridViewModel.EncodingChoices"/>.</summary>
    internal string EncodingChoice { get; set; } = CsvGridViewModel.AutoEncoding;

    /// <summary>Completes when the place mapped last between the text and the grid is shown (tests).</summary>
    internal Task GridPositionReady { get; private set; } = Task.CompletedTask;

    /// <summary>The text view is shown: bookmarks work.</summary>
    private bool IsTextView() => !IsGridView;

    internal static bool IsCsv(FormatDetection? format) => format?.Format is DocumentFormat.Csv or DocumentFormat.Tsv;

    /// <summary>The dialect of a CSV/TSV detection (quote <c>"</c>).</summary>
    internal static CsvDialect DialectOf(FormatDetection format) =>
        new(format.Delimiter != '\0' ? format.Delimiter : format.Format == DocumentFormat.Tsv ? '\t' : ',', '"', format.HasHeader);

    /// <summary>Text → grid, keeping the top line's record (or the end, following). With <paramref name="dialect"/>
    /// and <paramref name="topRecord"/> (an encoding reopen): that dialect and that record. Returns the place's mapping.</summary>
    internal Task ShowGridAsync(CsvDialect? dialect = null, long? topRecord = null)
    {
        if (IsGridView || IsDisposed || (dialect is null && !IsCsv(Format))) return Task.CompletedTask;
        CsvGridViewModel grid;
        try
        {
            grid = Grid ??= CreateGrid(dialect ?? DialectOf(Format!));
        }
        catch (ArgumentException e)
        {
            Notification = $"Cannot show the grid: {e.Message}";
            return Task.CompletedTask;
        }
        CancelGridPosition();
        long line = TopLine;
        IsGridView = true;
        if (Follow) grid.ShowRowAtTop(long.MaxValue);
        else GridPositionReady = topRecord is { } record ? ShowRecordWhenIndexedAsync(grid, record) : MapToGridAsync(grid, line);
        return GridPositionReady;
    }

    /// <summary>Grid → text, keeping the top record's first line. Returns the place's mapping.</summary>
    internal Task ShowTextAsync()
    {
        if (!IsGridView) return Task.CompletedTask;
        bool placed = !(_gridPosition is not null && _gridPositionToGrid);   // the grid never got the text's place
        CancelGridPosition();
        var grid = Grid!;
        long topRecord = grid.TopRecord();   // before leaving drops the filter: TopRow is a row of the rows shown now
        IsGridView = false;
        if (Follow || !placed) return GridPositionReady = Task.CompletedTask;
        return GridPositionReady = MapToTextAsync(grid, topRecord);
    }

    /// <summary>Leaves grid mode and drops the grid. The text gets the grid's top record (the mapping reads the grid's
    /// index), so the grid is disposed on the thread pool once that mapping has ended; a place still being mapped to
    /// the grid is dropped.</summary>
    internal void CloseGrid()
    {
        if (IsGridView) _ = ShowTextAsync();
        else if (_gridPositionToGrid) CancelGridPosition();
        if (Grid is not { } grid) return;
        Grid = null;
        Unsubscribe(grid);
        _ = DisposeGridAfterAsync(grid, GridPositionReady);
    }

    /// <summary>Disposes <paramref name="grid"/> on the thread pool after <paramref name="mapping"/> (which never
    /// throws: it ends quietly when cancelled, e.g. by closing the tab).</summary>
    private static async Task DisposeGridAfterAsync(CsvGridViewModel grid, Task mapping)
    {
        await mapping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.Run(grid.Dispose).ConfigureAwait(false);
    }

    /// <summary>The user moved the grid (wheel, keys, scroll bars, clicks): a place still awaited is dropped.</summary>
    public void OnGridUserInput()
    {
        if (_gridPositionToGrid) CancelGridPosition();
    }

    /// <summary>The grid's top record and dialect, carried over to a reopened tab.</summary>
    internal (CsvDialect Dialect, long TopRecord)? GridPlace() => Grid is { } g ? (g.Dialect, Math.Max(0, g.TopRecord())) : null;

    private CsvGridViewModel CreateGrid(CsvDialect dialect)
    {
        var grid = new CsvGridViewModel(Document, dialect, EncodingChoice);
        grid.StatusChanged += OnGridStatusChanged;
        grid.PropertyChanged += OnGridPropertyChanged;
        grid.DialectChanging += OnGridDialectChanging;
        grid.DialectApplied += OnGridDialectApplied;
        grid.IndexRebuilt += OnGridIndexRebuilt;
        return grid;
    }

    private void Unsubscribe(CsvGridViewModel grid)
    {
        grid.StatusChanged -= OnGridStatusChanged;
        grid.PropertyChanged -= OnGridPropertyChanged;
        grid.DialectChanging -= OnGridDialectChanging;
        grid.DialectApplied -= OnGridDialectApplied;
        grid.IndexRebuilt -= OnGridIndexRebuilt;
    }

    partial void OnIsGridViewChanged(bool value)
    {
        Title = value ? _baseTitle + GridTitleSuffix : _baseTitle;
        IsFormatted = value;   // View › Formatted View is checked in grid mode
        CancelGoToLine();
        Search.Cancel();
        Search.Grid = value ? Grid : null;
        DropResultsOfOtherMode(value ? Grid : null);
        ToggleBookmarkCommand.NotifyCanExecuteChanged();
        NextBookmarkCommand.NotifyCanExecuteChanged();
        PreviousBookmarkCommand.NotifyCanExecuteChanged();
        FindSelectionCommand.NotifyCanExecuteChanged();
        FindAllSelectionCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        UpdateCanExport();
        UpdateGridStatus();
        UpdateFormatLabel();
    }

    /// <summary>Text ↔ grid: the find-all results (lines, or records) and the filter of the other view are dropped;
    /// find all then runs on <paramref name="grid"/> (null: the text).</summary>
    private void DropResultsOfOtherMode(CsvGridViewModel? grid)
    {
        _heldPlace = null;
        if (_filterEnabled)
        {
            _filterEnabled = false;
            OnPropertyChanged(nameof(FilterEnabled));
            var old = Rows;
            Rows = _documentRows;
            Release(old);
        }
        Grid?.SetFilter(null);
        FindAll.Grid = grid;
        FindAll.Clear("");
    }

    /// <summary>The status bar's format: in grid mode the dialect in use (the dialect bar's choice), else the
    /// detected format.</summary>
    private void UpdateFormatLabel() => Status.FormatLabel = IsGridView && Grid is { } grid
        ? StatusBarViewModel.LabelFor(grid.Dialect)
        : StatusBarViewModel.LabelFor(Format);

    /// <summary>Go › Go to Line in grid mode: column A of 1-based data row <paramref name="dataRow"/> (see
    /// <see cref="CsvGridViewModel.GoToRowAsync"/>); the status says "Waiting for indexing…" while the index has not
    /// reached it (Esc, another go-to or a dialect change cancel). Completes with true once the caret moved.</summary>
    internal async Task<bool> GoToGridRowAsync(long dataRow)
    {
        CancelGoToLine();
        if (Grid is not { } grid) return false;
        var cts = new CancellationTokenSource();
        _gridGoTo = cts;
        var going = grid.GoToRowAsync(dataRow, cts.Token);
        if (!going.IsCompleted) Status.Navigation = WaitingForIndexNotice;
        try
        {
            if (await going is not { } went) return false;
            bool header = grid.Dialect.HasHeader;
            Status.Navigation = went.Shown == went.Target ? null : string.Create(CultureInfo.InvariantCulture,
                $"Row {CsvGridView.DataRowOfRecord(went.Target, header):N0} is not in the filtered view — went to row {CsvGridView.DataRowOfRecord(went.Shown, header):N0}");
            return true;
        }
        finally
        {
            if (_gridGoTo == cts)
            {
                _gridGoTo = null;
                if (Status.Navigation == WaitingForIndexNotice) Status.Navigation = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>Stops a grid go to row waiting for the index.</summary>
    private void CancelGridGoTo()
    {
        if (_gridGoTo is not { } cts) return;
        _gridGoTo = null;
        cts.Cancel();
        if (Status.Navigation == WaitingForIndexNotice) Status.Navigation = null;
    }

    /// <summary>Go › Go to Column in grid mode: the column <paramref name="text"/> names (header name, letter, or
    /// a header name's start; see <see cref="CsvGridViewModel.FindColumn"/>), in the caret's row; the status says
    /// "No column named …" when there is none.</summary>
    internal void GoToGridColumn(string text)
    {
        if (Grid is not { } grid) return;
        if (grid.FindColumn(text) is not { } column)
        {
            Status.Navigation = $"No column named {text.Trim()}";
            return;
        }
        Status.Navigation = null;
        grid.GoToColumn(column);
    }

    private void OnGridPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, Grid)) return;
        if (e.PropertyName is nameof(CsvGridViewModel.HeaderNames) or nameof(CsvGridViewModel.Index)) Search.RefreshColumns();
        else if (e.PropertyName == nameof(CsvGridViewModel.Dialect)) UpdateFormatLabel();
    }

    /// <summary>A new dialect is about to be applied: what works on the current index or rows stops — a place still
    /// being mapped to the grid (it would wait forever on the old index), a go to row, a search, a find all.</summary>
    private void OnGridDialectChanging(object? sender, EventArgs e)
    {
        if (sender is not CsvGridViewModel grid || !ReferenceEquals(grid, Grid)) return;
        _indexBeforeDialect = grid.Index;
        if (_gridPositionToGrid) CancelGridPosition();
        CancelGridGoTo();
        if (!IsGridView) return;   // View As CSV in the text view: the text's search is not the grid's
        Search.Cancel();
        if (FindAll.Grid is not null) FindAll.Cancel();
    }

    /// <summary>A new dialect was applied (the grid dropped its filter). A rebuilt index (delimiter or quote) splits
    /// the records into other columns: the column chooser goes back to "All columns" and the highlights cover every
    /// column; a header-only change keeps the chosen column (same split). Find all then runs again with the same
    /// query in the chooser's column, so its results and the filter — if on — are the new records'; results nobody
    /// looks at are dropped.</summary>
    private void OnGridDialectApplied(object? sender, EventArgs e)
    {
        if (sender is not CsvGridViewModel grid || !ReferenceEquals(grid, Grid)) return;
        bool rebuilt = !ReferenceEquals(_indexBeforeDialect, grid.Index);
        _indexBeforeDialect = null;
        if (rebuilt) Search.ResetColumn();
        if (!IsGridView || FindAll.Query is not { } query) return;
        if (FindAll.IsOpen || _filterEnabled) _ = FindAll.RunAsync(query, Search.Column);
        else FindAll.Clear("");
    }

    /// <summary>The grid's index was rebuilt in place (appended data closed a quote and re-split the last records; a
    /// reload drops the results on its own): the find-all results and the filter hold old record numbers, so find all
    /// runs again with the same query and column — the filter, if on, then shows the new results.</summary>
    private void OnGridIndexRebuilt(object? sender, EventArgs e)
    {
        if (sender is not CsvGridViewModel grid || !ReferenceEquals(grid, Grid)) return;
        if (!IsGridView || FindAll.Grid is null || FindAll.Query is not { } query) return;
        if (FindAll.IsOpen || _filterEnabled) _ = FindAll.RunAsync(query, FindAll.Column);
        else FindAll.Clear("");
    }

    /// <summary>The detected or chosen format changed: a tab that is no longer CSV/TSV (or whose feature was
    /// switched off) leaves grid mode and drops its grid.</summary>
    private void OnGridFormatChanged(FormatDetection? format)
    {
        if (Grid is not null && !IsCsv(format)) CloseGrid();
    }

    /// <summary>View As CSV/TSV re-detected the dialect: the grid takes it (the bar's earlier choice is replaced).</summary>
    private void ApplyViewAsDialect(FormatDetection format)
    {
        if (Grid is { } grid && IsCsv(format)) _ = grid.ChangeDialectAsync(DialectOf(format) with { Quote = grid.Dialect.Quote });
    }

    private void OnGridStatusChanged(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, Grid)) return;
        UpdateGridStatus();
        UpdateCanExport();
        Search.RefreshColumns();   // the index may have found records with more fields
    }

    /// <summary>Status "Indexing records {p}%" / "record {n} / {m}" in grid mode; the text view's otherwise.</summary>
    private void UpdateGridStatus()
    {
        if (IsGridView && Grid is { } grid)
        {
            Status.Record = grid.StatusText();
            Status.Columns = grid.ColumnsNotice();
        }
        else
        {
            Status.Record = null;
            Status.Columns = null;
            UpdateRecordStatus();
        }
    }

    private CancellationToken BeginGridPosition(bool toGrid)
    {
        CancelGridPosition();
        _gridPosition = new CancellationTokenSource();
        _gridPositionToGrid = toGrid;
        return _gridPosition.Token;
    }

    private void CancelGridPosition()
    {
        _gridPosition?.Cancel();
        _gridPosition = null;
        _gridPositionToGrid = false;
    }

    private void EndGridPosition(CancellationToken ct)
    {
        if (_gridPosition is { } cts && cts.Token == ct)
        {
            _gridPosition = null;
            _gridPositionToGrid = false;
            cts.Dispose();
        }
    }

    /// <summary>Shows the record holding text line <paramref name="line"/>'s start at the grid's top, once the index has
    /// it (the last record when the index completes short of it).</summary>
    private async Task MapToGridAsync(CsvGridViewModel grid, long line)
    {
        var ct = BeginGridPosition(toGrid: true);
        var doc = Document;
        var index = grid.Index;
        try
        {
            long record = await Task.Run(() => RecordOfLineAsync(doc, index, line, ct), ct);
            if (ct.IsCancellationRequested || IsDisposed || !ReferenceEquals(index, grid.Index)) return;
            grid.ShowRecordAtTop(record);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException
                                      or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // Cancelled, closed, unreadable, or rebuilt under the mapping: the grid stays where it is.
        }
        finally
        {
            EndGridPosition(ct);
        }
    }

    /// <summary>An encoding reopen: shows <paramref name="record"/> at the grid's top once the index has it.</summary>
    private async Task ShowRecordWhenIndexedAsync(CsvGridViewModel grid, long record)
    {
        var ct = BeginGridPosition(toGrid: true);
        var index = grid.Index;
        try
        {
            await Task.Run(() => CsvGridViewModel.WaitForRecordAsync(index, record, ct), ct);
            if (ct.IsCancellationRequested || IsDisposed || !ReferenceEquals(index, grid.Index)) return;
            grid.ShowRecordAtTop(Math.Min(record, Math.Max(0, index.RecordCount - 1)));
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            EndGridPosition(ct);
        }
    }

    /// <summary>Shows the first line of <paramref name="record"/> at the text's top, once the line index has it.</summary>
    private async Task MapToTextAsync(CsvGridViewModel grid, long record)
    {
        if (record < 0) return;
        var ct = BeginGridPosition(toGrid: false);
        var doc = Document;
        var index = grid.Index;
        try
        {
            long line = await Task.Run(() => LineOfRecordAsync(doc, index, record, ct), ct);
            if (ct.IsCancellationRequested || IsDisposed || IsGridView) return;
            ShowLineAtTop(line);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException
                                      or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
        }
        finally
        {
            EndGridPosition(ct);
        }
    }

    /// <summary>Thread pool: the record holding <paramref name="line"/>'s first byte, waiting for the index to reach it.</summary>
    internal static async Task<long> RecordOfLineAsync(ITextDocument doc, CsvRecordIndex index, long line, CancellationToken ct)
    {
        long offset = doc.TryGetLine(Math.Max(0, line), out var text, maxBytes: 1) ? Math.Max(0, text.StartOffset) : 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var changed = CsvGridViewModel.IndexChangedAsync(index, ct);   // subscribed before the check: no change is missed
            long record = index.RecordAtOffset(offset);
            if (record >= 0) return record;
            if (index.IsComplete) return Math.Max(0, index.RecordCount - 1);
            await changed.ConfigureAwait(false);
        }
    }

    /// <summary>Thread pool: the line holding <paramref name="record"/>'s start, waiting for the line index to reach it.</summary>
    internal static async Task<long> LineOfRecordAsync(ITextDocument doc, CsvRecordIndex index, long record, CancellationToken ct)
    {
        long offset = index.RecordStart(record);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var changed = DocumentChangedAsync(doc, ct);
            long line = doc.LineAtOffset(offset);
            if (line >= 0) return line;
            if (doc.IsIndexComplete) return Math.Max(0, doc.LineCount - 1);
            await changed.ConfigureAwait(false);
        }
    }

    private static Task DocumentChangedAsync(ITextDocument doc, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<DocumentChangedEventArgs> handler = (_, _) => tcs.TrySetResult();
        doc.Changed += handler;
        var registration = ct.Register(() => tcs.TrySetCanceled(ct));
        _ = tcs.Task.ContinueWith(_ =>
        {
            doc.Changed -= handler;
            registration.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return tcs.Task;
    }

    /// <summary>Closing: the grid's index stops (on the thread pool: it may wait for its run).</summary>
    private async Task DisposeGridAsync()
    {
        CancelGridPosition();
        CancelGridGoTo();
        if (Grid is not { } grid) return;
        Unsubscribe(grid);
        await Task.Run(grid.Dispose).ConfigureAwait(false);
    }
}
