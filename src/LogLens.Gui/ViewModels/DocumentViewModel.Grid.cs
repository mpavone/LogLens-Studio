using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The grid mode of a CSV/TSV tab: the same tab shows its document as a grid (<see cref="Grid"/>) instead of text — no
/// copy, no new tab. Both ways keep the place: text → grid the record holding the top line's start, grid → text the
/// line of the top record's start, both computed on the thread pool, waiting (cancellably) for the index that has not
/// reached the place yet. The grid, with its record index and the dialect bar's choices, is kept while the tab is
/// open (toggling back is instant); it goes with the feature switched off, a format that is no longer CSV/TSV, or
/// the tab. Search, find all, the filter, go to, export and bookmarks are off in grid mode (Tasks 9/10 route them).
/// </summary>
public partial class DocumentViewModel
{
    public const string GridTitleSuffix = " · grid";

    private CsvGridViewModel? _grid;
    private CancellationTokenSource? _gridPosition;   // the place being mapped between the views, if any
    private bool _gridPositionToGrid;                 // ... and its direction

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

    /// <summary>The text view is shown: search, find all, the filter, go to, export and bookmarks work (Tasks 9/10
    /// route them to the grid).</summary>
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
        Search.CloseCommand.Execute(null);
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
        IsGridView = false;
        if (Follow || !placed) return GridPositionReady = Task.CompletedTask;
        return GridPositionReady = MapToTextAsync(grid, grid.TopRecord());
    }

    /// <summary>Leaves grid mode and drops the grid (its index is disposed on the thread pool).</summary>
    internal void CloseGrid()
    {
        if (IsGridView) _ = ShowTextAsync();
        CancelGridPosition();
        if (Grid is not { } grid) return;
        Grid = null;
        grid.StatusChanged -= OnGridStatusChanged;
        _ = Task.Run(grid.Dispose);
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
        return grid;
    }

    partial void OnIsGridViewChanged(bool value)
    {
        Title = value ? _baseTitle + GridTitleSuffix : _baseTitle;
        IsFormatted = value;   // View › Formatted View is checked in grid mode
        Search.IsEnabled = !value;
        RunFindAllCommand.NotifyCanExecuteChanged();
        ToggleFilterCommand.NotifyCanExecuteChanged();
        ToggleBookmarkCommand.NotifyCanExecuteChanged();
        NextBookmarkCommand.NotifyCanExecuteChanged();
        PreviousBookmarkCommand.NotifyCanExecuteChanged();
        FindSelectionCommand.NotifyCanExecuteChanged();
        FindAllSelectionCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        UpdateCanExport();
        UpdateGridStatus();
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
        if (ReferenceEquals(sender, Grid)) UpdateGridStatus();
    }

    /// <summary>Status "Indexing records {p}%" / "record {n} / {m}" in grid mode; the text view's otherwise.</summary>
    private void UpdateGridStatus()
    {
        if (IsGridView && Grid is { } grid) Status.Record = grid.StatusText();
        else
        {
            Status.Record = null;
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
            await Task.Run(async () =>
            {
                while (true)
                {
                    var changed = IndexChangedAsync(index, ct);
                    if (index.RecordCount > record || index.IsComplete) return;
                    await changed.ConfigureAwait(false);
                }
            }, ct);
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
            var changed = IndexChangedAsync(index, ct);   // subscribed before the check: no change is missed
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

    /// <summary>Completes at the index's next <see cref="CsvRecordIndex.Changed"/> or <see cref="CsvRecordIndex.Rebuilt"/>
    /// (cancelled with <paramref name="ct"/>).</summary>
    private static Task IndexChangedAsync(CsvRecordIndex index, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) => tcs.TrySetResult();
        index.Changed += handler;
        index.Rebuilt += handler;
        var registration = ct.Register(() => tcs.TrySetCanceled(ct));
        _ = tcs.Task.ContinueWith(_ =>
        {
            index.Changed -= handler;
            index.Rebuilt -= handler;
            registration.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return tcs.Task;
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
        if (Grid is not { } grid) return;
        grid.StatusChanged -= OnGridStatusChanged;
        await Task.Run(grid.Dispose).ConfigureAwait(false);
    }
}
