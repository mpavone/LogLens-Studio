using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Viewing;
using LogLens.Gui.Grid;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The CSV grid of a tab (its grid mode): the record index of the tab's document in the tab's dialect, the rows (the
/// data records, or a filter's matching records), the header names and the grid's place (top row, caret). A delimiter
/// or quote change rebuilds the index (the old one is disposed); the header choice only changes the rows and the names
/// (M3); either drops the filter. The header names are read from record 0 on the thread pool, once the index has it.
/// Members are used on the UI thread; the index's events are marshalled to it.
/// </summary>
public sealed class CsvGridViewModel : ObservableObject, IDisposable
{
    public const string CustomDelimiterChoice = "Custom";
    public const string NoQuoteChoice = "None";
    public const string AutoEncoding = "Auto";

    /// <summary>The dialect bar's delimiters: <c>,</c> <c>;</c> Tab <c>|</c> or one custom character.</summary>
    public static IReadOnlyList<string> DelimiterChoices { get; } = [",", ";", "Tab", "|", CustomDelimiterChoice];

    public static IReadOnlyList<string> QuoteChoices { get; } = ["\"", "'", NoQuoteChoice];

    /// <summary>The dialect bar's encodings (a change reopens the tab's document, see
    /// <see cref="MainWindowViewModel.EncodingFor"/>).</summary>
    public static IReadOnlyList<string> EncodingChoices { get; } =
        [AutoEncoding, "UTF-8", "UTF-16 LE", "UTF-16 BE", "Windows-1252", "ISO-8859-1"];

    /// <summary>Chars of a header cell kept as its name.</summary>
    internal const int MaxHeaderNameChars = 256;

    private readonly Dispatcher _dispatcher;
    private CsvRecordIndex _index;
    private CsvRecordRowSource _rows;
    private FilteredRowSource? _filter;   // the records shown instead of _rows, if any
    private SortedRowSource? _sorted;     // the records of _filter or _rows in a sorted order, if any
    private CancellationTokenSource? _sortCts;
    private double _sortProgress;
    private long _heldRecord = -1;        // the caret's record while an empty filter is shown
    private CsvDialect _dialect;
    private IReadOnlyList<string>? _headerNames;
    private string _delimiterChoice;
    private string _customDelimiter = "";
    private string? _message;
    private int _headerGeneration;   // a header read ends unseen when a newer one was asked for meanwhile
    private bool _headerWanted;      // the header is on and record 0 has not been read yet
    private int _indexEventQueued;
    private int _indexRebuilt;
    private int _disposed;

    /// <exception cref="ArgumentException">The dialect cannot be used with the document's encoding.</exception>
    internal CsvGridViewModel(ITextDocument document, CsvDialect dialect, string encodingChoice = AutoEncoding)
    {
        _dispatcher = Dispatcher.UIThread;
        Document = document;
        EncodingChoice = encodingChoice;
        _dialect = dialect;
        _delimiterChoice = ChoiceOf(dialect.Delimiter);
        if (_delimiterChoice == CustomDelimiterChoice) _customDelimiter = dialect.Delimiter.ToString();
        _index = StartIndex(dialect);
        _rows = new CsvRecordRowSource(_index, dialect.HasHeader);
        RequestHeader();
    }

    public ITextDocument Document { get; }

    /// <summary>The record index in <see cref="Dialect"/>'s delimiter and quote (replaced when they change).</summary>
    public CsvRecordIndex Index
    {
        get => _index;
        private set => SetProperty(ref _index, value);
    }

    public CsvDialect Dialect
    {
        get => _dialect;
        private set
        {
            if (!SetProperty(ref _dialect, value)) return;
            OnPropertyChanged(nameof(QuoteChoice));
            OnPropertyChanged(nameof(HasHeader));
        }
    }

    /// <summary>The rows shown: the data records (the header record skipped when <see cref="CsvDialect.HasHeader"/>),
    /// or the filter's matching records (<see cref="SetFilter"/>). <see cref="IRowSource.DocumentLine"/> is a record
    /// index either way.</summary>
    public IRowSource Rows => (IRowSource?)_sorted ?? (IRowSource?)_filter ?? _rows;

    /// <summary>A filter is shown (<see cref="SetFilter"/>).</summary>
    public bool IsFiltered => _filter is not null;

    /// <summary>Data records indexed so far (the header excluded).</summary>
    public long DataRowCount => Math.Max(0, Index.RecordCount - (Dialect.HasHeader ? 1 : 0));

    /// <summary>Columns of the grid: the header names or the most fields of a record, whichever is more, at most
    /// <see cref="CsvGridView.MaxColumns"/>.</summary>
    public int ColumnCount => Math.Min(CsvGridView.MaxColumns, FieldCount);

    /// <summary>The header names or the most fields of a record, whichever is more (not capped).</summary>
    private int FieldCount => Math.Max(HeaderNames?.Count ?? 0, Index.MaxFieldCount);

    /// <summary>"Showing the first 16,384 of {n} columns" when the records have more fields than the grid shows;
    /// null otherwise.</summary>
    internal string? ColumnsNotice() => FieldCount is var n && n > CsvGridView.MaxColumns
        ? string.Create(CultureInfo.InvariantCulture, $"Showing the first {CsvGridView.MaxColumns:N0} of {n:N0} columns")
        : null;

    /// <summary>The header record's cells; null without a header (the grid shows letters) or until it is read.</summary>
    public IReadOnlyList<string>? HeaderNames
    {
        get => _headerNames;
        private set => SetProperty(ref _headerNames, value);
    }

    /// <summary>The caret cell (view rows), as the view reports it.</summary>
    public GridPosition Caret { get; private set; }

    /// <summary>The selection's anchor cell (view rows), as the view reports it; the caret when one cell is selected.</summary>
    public GridPosition Anchor { get; private set; }

    /// <summary>The top row, as the view reports it (may exceed the rows: the view clamps it; long.MaxValue = the end).</summary>
    public long TopRow { get; private set; }

    /// <summary>The encoding the tab's document was opened with: <see cref="AutoEncoding"/> or one of
    /// <see cref="EncodingChoices"/>.</summary>
    public string EncodingChoice { get; }

    /// <summary>A dialect the bar could not apply (e.g. a delimiter the encoding cannot hold); null when none.</summary>
    public string? Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    /// <summary>Completes when the dialect change started last has ended (tests).</summary>
    internal Task DialectChanged { get; private set; } = Task.CompletedTask;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Raised (UI thread) when the status text may have changed: indexing progress, the caret, the rows.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Raised (UI thread) when the view should show this row at the top.</summary>
    public event EventHandler<long>? ScrollToRowRequested;

    /// <summary>Raised (UI thread) when the view should select a cell (a search match, a find-all result, a go-to,
    /// the filter toggled) and scroll to it; <see cref="Caret"/> already holds it.</summary>
    public event EventHandler<GridSelection>? SelectionRequested;

    /// <summary>Raised (UI thread) before a new dialect is applied: work on the current index or rows (a place
    /// being mapped, a go-to, a search) should stop.</summary>
    public event EventHandler? DialectChanging;

    /// <summary>Raised (UI thread) once a new dialect is applied: the rows (and, for a delimiter or quote, the index)
    /// were replaced and the filter dropped.</summary>
    public event EventHandler? DialectApplied;

    /// <summary>Raised (UI thread) when the index was rebuilt in place (<see cref="CsvRecordIndex.Rebuilt"/>: a reload,
    /// or appended data re-splitting the last records): record numbers found before may mean other records now.</summary>
    public event EventHandler? IndexRebuilt;

    // ---- Dialect bar ----

    /// <summary>One of <see cref="DelimiterChoices"/>; <see cref="CustomDelimiterChoice"/> applies
    /// <see cref="CustomDelimiter"/> (once it holds a character).</summary>
    public string DelimiterChoice
    {
        get => _delimiterChoice;
        set
        {
            if (!SetProperty(ref _delimiterChoice, value)) return;
            OnPropertyChanged(nameof(IsCustomDelimiter));
            char? delimiter = value switch
            {
                "Tab" => '\t',
                CustomDelimiterChoice => _customDelimiter.Length == 1 ? _customDelimiter[0] : null,
                { Length: 1 } c => c[0],
                _ => null,
            };
            if (delimiter is { } d) Change(Dialect with { Delimiter = d });
        }
    }

    /// <summary>The custom delimiter box is shown.</summary>
    public bool IsCustomDelimiter => _delimiterChoice == CustomDelimiterChoice;

    /// <summary>The custom delimiter: one character (applied while <see cref="DelimiterChoice"/> is
    /// <see cref="CustomDelimiterChoice"/>).</summary>
    public string CustomDelimiter
    {
        get => _customDelimiter;
        set
        {
            if (!SetProperty(ref _customDelimiter, value ?? "")) return;
            if (_customDelimiter.Length == 1 && _delimiterChoice == CustomDelimiterChoice)
                Change(Dialect with { Delimiter = _customDelimiter[0] });
        }
    }

    /// <summary>One of <see cref="QuoteChoices"/>.</summary>
    public string QuoteChoice
    {
        get => Dialect.Quote == CsvDialect.NoQuote ? NoQuoteChoice : Dialect.Quote.ToString();
        set
        {
            char quote = value == NoQuoteChoice ? CsvDialect.NoQuote : value is { Length: 1 } q ? q[0] : Dialect.Quote;
            if (quote != Dialect.Quote) Change(Dialect with { Quote = quote });
        }
    }

    /// <summary>The first record is the header (only the rows and the names change, never the index).</summary>
    public bool HasHeader
    {
        get => Dialect.HasHeader;
        set
        {
            if (value != Dialect.HasHeader) Change(Dialect with { HasHeader = value });
        }
    }

    private void Change(CsvDialect dialect) => DialectChanged = ChangeDialectAsync(dialect);

    private static string ChoiceOf(char delimiter) => delimiter switch
    {
        ',' => ",",
        ';' => ";",
        '\t' => "Tab",
        '|' => "|",
        _ => CustomDelimiterChoice,
    };

    /// <summary>Applies <paramref name="dialect"/>: a delimiter or quote change rebuilds the index (the old one is
    /// disposed on the thread pool) and goes back to the top; a header change only renumbers the rows, keeping the top
    /// record (or the top). A dialect the encoding cannot hold is refused (<see cref="Message"/>). Never throws.</summary>
    public async Task ChangeDialectAsync(CsvDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        if (IsDisposed || dialect == Dialect) return;
        DialectChanging?.Invoke(this, EventArgs.Empty);
        Message = null;
        var oldRows = _rows;
        if (dialect.Delimiter == Dialect.Delimiter && dialect.Quote == Dialect.Quote)
        {
            long topRecord = TopRow <= 0 ? -1 : TopRecord();   // at the top it stays at the top (the header row shows)
            Dialect = dialect;
            ReplaceRows(new CsvRecordRowSource(Index, dialect.HasHeader));
            oldRows.Dispose();
            RequestHeader();
            if (topRecord >= 0) ShowRecordAtTop(topRecord);
            else ShowRowAtTop(0);
            DialectApplied?.Invoke(this, EventArgs.Empty);
            return;
        }
        CsvRecordIndex index;
        try
        {
            index = StartIndex(dialect);
        }
        catch (ArgumentException e)
        {
            Message = e.Message;
            _delimiterChoice = ChoiceOf(Dialect.Delimiter);   // the bar shows the dialect still in use
            if (_delimiterChoice == CustomDelimiterChoice) _customDelimiter = Dialect.Delimiter.ToString();
            RefreshBar();
            return;
        }
        var oldIndex = Index;
        Dialect = dialect;
        _delimiterChoice = ChoiceOf(dialect.Delimiter);
        if (_delimiterChoice == CustomDelimiterChoice) _customDelimiter = dialect.Delimiter.ToString();
        RefreshBar();
        Index = index;
        HeaderNames = null;   // record 0 of the old split; read again below
        ReplaceRows(new CsvRecordRowSource(index, dialect.HasHeader));
        oldRows.Dispose();
        Unsubscribe(oldIndex);
        RequestHeader();
        Anchor = Caret = default;
        ShowRowAtTop(0);
        DialectApplied?.Invoke(this, EventArgs.Empty);
        await Task.Run(oldIndex.Dispose).ConfigureAwait(true);   // may wait for its run to stop
    }

    private void RefreshBar()
    {
        OnPropertyChanged(nameof(DelimiterChoice));
        OnPropertyChanged(nameof(IsCustomDelimiter));
        OnPropertyChanged(nameof(CustomDelimiter));
        OnPropertyChanged(nameof(QuoteChoice));
        OnPropertyChanged(nameof(HasHeader));
    }

    /// <summary>New data rows (a dialect change): the filter and the sort, made over the old ones, are dropped.</summary>
    private void ReplaceRows(CsvRecordRowSource rows)
    {
        DropSort();
        _rows = rows;
        _filter = null;
        _heldRecord = -1;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(IsFiltered));
        RaiseStatusChanged();
    }

    // ---- Filter ----

    /// <summary>Shows only <paramref name="filter"/>'s records (record indices in order, as find all collects them),
    /// or all the data records again (null). The caret's record stays selected and in view (centered) when shown, else
    /// the nearest shown record after it (the last one when none follows); leaving an empty filter (still searching,
    /// or nothing found) uses the record held when it was entered.</summary>
    public void SetFilter(FilteredRowSource? filter)
    {
        if (ReferenceEquals(filter, _filter)) return;
        var old = Rows;
        long count = old.RowCount;
        long record = count == 0 ? _heldRecord : old.DocumentLine(Math.Clamp(Caret.Row, 0, count - 1));
        int column = Caret.Column;   // read before the view, given new rows, resets its selection
        DropSort();   // it sorted the rows before: sort again to sort the new ones
        _filter = filter;
        var rows = Rows;
        _heldRecord = rows.RowCount == 0 ? record : -1;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(IsFiltered));
        long row = record < 0 ? 0 : rows.RowOfLine(record);
        if (row < 0) row = Math.Max(0, rows.RowCount - 1);
        TopRow = row;   // a row of the new rows until the view reports its own (it centres the caret)
        Select(new GridPosition(row, column), ScrollAlign.Center);
    }


    private CsvRecordIndex StartIndex(CsvDialect dialect)
    {
        var index = CsvRecordIndex.Start(Document, dialect);
        index.Changed += OnIndexChanged;
        index.Rebuilt += OnIndexRebuilt;
        return index;
    }

    private void Unsubscribe(CsvRecordIndex index)
    {
        index.Changed -= OnIndexChanged;
        index.Rebuilt -= OnIndexRebuilt;
    }

    // ---- Place ----

    /// <summary>The view's top row (cheap; may run during layout).</summary>
    public void ReportViewport(long topRow) => TopRow = topRow;

    /// <summary>The view's caret cell.</summary>
    public void ReportCaret(GridPosition caret) => ReportSelection(caret, caret);

    /// <summary>The view's selection: its anchor and caret cells.</summary>
    public void ReportSelection(GridPosition anchor, GridPosition caret)
    {
        if (caret == Caret && anchor == Anchor) return;
        Anchor = anchor;
        Caret = caret;
        RaiseStatusChanged();
    }

    /// <summary>Selects the cell <paramref name="caret"/> (view rows) and asks the view to scroll it into view as
    /// <paramref name="align"/> says (a view bound later restores <see cref="Caret"/>).</summary>
    internal void Select(GridPosition caret, ScrollAlign align)
    {
        // A match past the grid's columns (M15) selects the last column.
        if (caret.Column >= CsvGridView.MaxColumns) caret = caret with { Column = CsvGridView.MaxColumns - 1 };
        Anchor = Caret = caret;
        RaiseStatusChanged();
        SelectionRequested?.Invoke(this, new GridSelection(caret, caret, align));
    }

    /// <summary>The state a search on the thread pool works on (<see cref="CsvGridSearch"/>).</summary>
    internal GridScope Scope() => new(Document, Index, Rows, Dialect.HasHeader);

    /// <summary>The header name of <paramref name="column"/>, or its letter without one (as the grid's header shows).</summary>
    internal string ColumnName(int column) =>
        HeaderNames is { } names && column < names.Count && names[column].Length > 0 ? names[column] : CsvColumns.Name(column);

    // ---- Sort ----

    /// <summary>The column the rows are sorted by; null when they are in file order.</summary>
    public int? SortColumn { get; private set; }

    /// <summary>The sort is descending (with <see cref="SortColumn"/>).</summary>
    public bool SortDescending { get; private set; }

    /// <summary>A sort is running (<see cref="StatusText"/> shows its progress; <see cref="CancelSort"/> stops it).</summary>
    public bool IsSorting => _sortCts is not null;

    /// <summary>Completes when the sort started last has ended (tests).</summary>
    internal Task Sorted { get; private set; } = Task.CompletedTask;

    /// <summary>"Sorting is limited to …": shown in <see cref="Message"/> when the rows are too many to sort.</summary>
    internal static string TooManyRowsMessage => string.Create(CultureInfo.InvariantCulture,
        $"Sorting is limited to {CsvSort.MaxRows:N0} rows: filter the rows first");

    /// <summary>Shown in <see cref="Message"/> when a sort is asked while the records are being indexed.</summary>
    internal const string NotIndexedMessage = "Sorting is available once the records are indexed";

    /// <summary>A click on a column's header: ascending, then descending, then file order again.</summary>
    public void ToggleSort(int column)
    {
        // A click while a sort runs goes on from that sort (not from the rows shown until it ends).
        var (current, descending) = _sortCts is not null ? (_pendingSort?.Column, _pendingSort?.Descending ?? false)
            : (SortColumn, SortDescending);
        if (current == column && !descending) Sort(column, descending: true);
        else if (current == column) ClearSort();
        else Sort(column, descending: false);
    }

    private (int Column, bool Descending)? _pendingSort;   // the sort running, if any

    /// <summary>Sorts the rows shown now (the data records, or the filter's) by <paramref name="column"/>, on the thread
    /// pool; the caret's record stays selected. Rows added later (indexing, follow, a find all still running) are not
    /// in the sorted rows: sort again to include them.</summary>
    public void Sort(int column, bool descending)
    {
        if (IsDisposed || column < 0) return;
        CancelSort();
        Message = null;
        if (!Index.IsComplete)
        {
            Message = NotIndexedMessage;   // a sort of part of the records would hide the rest
            return;
        }
        var baseRows = (IRowSource?)_filter ?? _rows;
        if (baseRows.RowCount > CsvSort.MaxRows)
        {
            Message = TooManyRowsMessage;
            return;
        }
        var cts = new CancellationTokenSource();
        _sortCts = cts;
        _pendingSort = (column, descending);
        _sortProgress = 0;
        OnPropertyChanged(nameof(IsSorting));
        RaiseStatusChanged();
        Sorted = SortAsync(baseRows, column, descending, cts);
    }

    private async Task SortAsync(IRowSource baseRows, int column, bool descending, CancellationTokenSource cts)
    {
        var progress = new Progress<double>(p =>
        {
            if (!ReferenceEquals(_sortCts, cts)) return;
            _sortProgress = p;
            RaiseStatusChanged();
        });
        long[] records;
        try
        {
            records = await CsvSort.SortAsync(Document, Index, baseRows, column, descending, progress, cts.Token);
        }
        catch (Exception e)
        {
            if (ReferenceEquals(_sortCts, cts) && !IsDisposed)
            {
                EndSort();
                if (e is not OperationCanceledException) Message = "Sorting failed: " + e.Message;
            }
            Trace.WriteLineIf(e is not OperationCanceledException, $"LogLens: CSV sort failed: {e}");
            cts.Dispose();
            return;
        }
        bool current = ReferenceEquals(_sortCts, cts) && !IsDisposed;
        if (current) EndSort();   // _sortCts cleared before its source is disposed
        cts.Dispose();
        if (!current) return;
        if (!ReferenceEquals((IRowSource?)_filter ?? _rows, baseRows)) return;   // the rows changed meanwhile
        long record = CaretRecord();
        int caretColumn = Caret.Column;
        _sorted = new SortedRowSource(records);
        SortColumn = column;
        SortDescending = descending;
        OnSortChanged(record, caretColumn);
    }

    /// <summary>The rows in file order again (the filter's, when one is shown); the caret's record stays selected.</summary>
    public void ClearSort()
    {
        CancelSort();
        if (_sorted is null) return;
        long record = CaretRecord();
        int caretColumn = Caret.Column;
        DropSort();
        OnSortChanged(record, caretColumn);
    }

    /// <summary>Stops a running sort (Esc); the rows stay as they are.</summary>
    public void CancelSort()
    {
        if (_sortCts is not { } cts) return;
        EndSort();
        cts.Cancel();
    }

    private void EndSort()
    {
        _sortCts = null;
        _pendingSort = null;
        OnPropertyChanged(nameof(IsSorting));
        RaiseStatusChanged();
    }

    /// <summary>Forgets the sort without moving the caret (the caller replaces the rows).</summary>
    private void DropSort()
    {
        CancelSort();
        if (_sorted is null && SortColumn is null) return;
        _sorted = null;
        SortColumn = null;
        SortDescending = false;
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortDescending));
    }

    private long CaretRecord()
    {
        var rows = Rows;
        long count = rows.RowCount;
        return count == 0 ? -1 : rows.DocumentLine(Math.Clamp(Caret.Row, 0, count - 1));
    }

    /// <summary>The rows were sorted or put back in file order: the view shows them, with the caret on
    /// <paramref name="record"/> in <paramref name="column"/> (read before the view, given new rows, resets its
    /// selection).</summary>
    private void OnSortChanged(long record, int column)
    {
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(Rows));
        var rows = Rows;
        long row = record < 0 ? 0 : rows.RowOfLine(record);
        if (row < 0) row = Math.Max(0, rows.RowCount - 1);
        TopRow = row;
        Select(new GridPosition(row, column), ScrollAlign.Center);
    }

    // ---- Go to ----

    /// <summary>Selects column A of 1-based data row <paramref name="dataRow"/> (M4: the header is not a row),
    /// centered; a row the index has not reached yet is gone to once it has (cancel with <paramref name="ct"/>). Beyond
    /// the last row: the last row; under a filter: the nearest shown record at or after it (else the last shown).
    /// Completes with the record asked (clamped to the records) and the record gone to — they differ under a filter —
    /// once the caret moved; null when cancelled, rebuilt meanwhile or without rows.</summary>
    internal async Task<(long Target, long Shown)?> GoToRowAsync(long dataRow, CancellationToken ct)
    {
        var index = Index;
        long record = CsvGridView.RecordOfDataRow(Math.Max(1, dataRow), Dialect.HasHeader);
        if (record >= index.RecordCount && !index.IsComplete)
        {
            try
            {
                await Task.Run(() => WaitForRecordAsync(index, record, ct), ct);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return null;
            }
        }
        if (ct.IsCancellationRequested || IsDisposed || !ReferenceEquals(index, Index)) return null;
        var rows = Rows;
        long count = rows.RowCount;
        if (count == 0) return null;
        long target = Math.Min(record, index.RecordCount - 1);
        long row = rows.RowOfLine(target);
        if (row < 0) row = count - 1;
        Select(new GridPosition(row, 0), ScrollAlign.Center);
        return (target, rows.DocumentLine(row));
    }

    /// <summary>Selects <paramref name="column"/> in the caret's row and scrolls to it.</summary>
    internal void GoToColumn(int column) =>
        Select(new GridPosition(Math.Clamp(Caret.Row, 0, Math.Max(0, Rows.RowCount - 1)), column), ScrollAlign.MinimalReveal);

    /// <summary>The column <paramref name="text"/> names, case-insensitively: a header name, else a column letter
    /// (A, B, … AA) within the columns, else the first header name starting with it; null when none.</summary>
    internal int? FindColumn(string text)
    {
        string name = text.Trim();
        if (name.Length == 0) return null;
        var names = HeaderNames ?? [];
        for (int c = 0; c < names.Count; c++)
            if (string.Equals(names[c].Trim(), name, StringComparison.OrdinalIgnoreCase)) return c;
        if (ColumnOfLetters(name) is { } letter && letter < ColumnCount) return letter;
        for (int c = 0; c < names.Count; c++)
            if (names[c].Trim().StartsWith(name, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }

    /// <summary>The 0-based column of a spreadsheet name (A = 0, Z = 25, AA = 26; any case); null when not one.</summary>
    internal static int? ColumnOfLetters(string name)
    {
        if (name.Length is 0 or > 6) return null;   // ZZZZZZ is past any grid
        int n = 0;
        foreach (char ch in name)
        {
            char upper = char.ToUpperInvariant(ch);
            if (upper is < 'A' or > 'Z') return null;
            n = n * 26 + (upper - 'A' + 1);
        }
        return n - 1;
    }

    /// <summary>Thread pool: completes once <paramref name="index"/> has <paramref name="record"/> or is complete.</summary>
    internal static async Task WaitForRecordAsync(CsvRecordIndex index, long record, CancellationToken ct)
    {
        while (true)
        {
            var changed = IndexChangedAsync(index, ct);   // subscribed before the check: no change is missed
            if (index.RecordCount > record || index.IsComplete) return;
            await changed.ConfigureAwait(false);
        }
    }

    /// <summary>Completes at the index's next <see cref="CsvRecordIndex.Changed"/> or <see cref="CsvRecordIndex.Rebuilt"/>
    /// (cancelled with <paramref name="ct"/>).</summary>
    internal static Task IndexChangedAsync(CsvRecordIndex index, CancellationToken ct)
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

    /// <summary>The record at the top of the grid; -1 without rows.</summary>
    internal long TopRecord()
    {
        var rows = Rows;
        long count = rows.RowCount;
        return count == 0 ? -1 : rows.DocumentLine(Math.Clamp(TopRow, 0, count - 1));
    }

    /// <summary>Puts <paramref name="record"/>'s row at the top (row 0 for the skipped header).</summary>
    internal void ShowRecordAtTop(long record) => ShowRowAtTop(Math.Max(0, Rows.RowOfLine(record)));

    internal void ShowRowAtTop(long row)
    {
        TopRow = row;
        ScrollToRowRequested?.Invoke(this, row);
    }

    // ---- Status ----

    /// <summary>"Indexing records {p}%" while indexing, then "record {n} / {m}": n the caret's data row (1-based, M4),
    /// m the data rows.</summary>
    internal string StatusText()
    {
        var index = Index;
        if (IsSorting)
            return string.Create(CultureInfo.InvariantCulture, $"Sorting {(int)Math.Clamp(_sortProgress * 100, 0, 99)}%");
        if (!index.IsComplete) return IndexingText(index.IndexedBytes, Document.ByteLength);
        long rows = DataRowCount;
        long n = rows == 0 ? 0 : DataRowNumber(Math.Clamp(Caret.Row, 0, Math.Max(0, Rows.RowCount - 1)));
        return string.Create(CultureInfo.InvariantCulture, $"record {n:N0} / {rows:N0}");
    }

    /// <summary>"Indexing records {p}%", p of the document's bytes (0–99).</summary>
    internal static string IndexingText(long indexed, long length) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Indexing records {(length <= 0 ? 0 : (int)Math.Clamp(indexed * 100.0 / length, 0, 99))}%");

    /// <summary>The 1-based data row number of view row <paramref name="row"/> (M4/M10): its record less the header.</summary>
    internal long DataRowNumber(long row) =>
        Rows.DocumentLine(row) is >= 0 and var record ? CsvGridView.DataRowOfRecord(record, Dialect.HasHeader) : row + 1;

    private void RaiseStatusChanged() => StatusChanged?.Invoke(this, EventArgs.Empty);

    // ---- Index events and the header ----

    private void OnIndexChanged(object? sender, EventArgs e) => QueueIndexEvent(rebuilt: false);

    private void OnIndexRebuilt(object? sender, EventArgs e) => QueueIndexEvent(rebuilt: true);

    /// <summary>Thread pool: one UI update at a time is queued (the index raises at most every 100 ms for progress).</summary>
    private void QueueIndexEvent(bool rebuilt)
    {
        if (IsDisposed) return;
        if (rebuilt) Volatile.Write(ref _indexRebuilt, 1);
        if (Interlocked.Exchange(ref _indexEventQueued, 1) != 0) return;
        _dispatcher.Post(() =>
        {
            Volatile.Write(ref _indexEventQueued, 0);
            if (IsDisposed) return;
            bool rebuilt = Interlocked.Exchange(ref _indexRebuilt, 0) != 0;
            if (rebuilt && _sorted is not null)
            {
                // Its record numbers may mean other records now.
                long top = TopRecord();
                DropSort();
                OnPropertyChanged(nameof(Rows));
                if (top >= 0) ShowRecordAtTop(top);
            }
            else if (rebuilt) CancelSort();
            if (rebuilt) RequestHeader();   // record 0 may be another now
            else TryReadHeader();
            RaiseStatusChanged();
            if (rebuilt) IndexRebuilt?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>Reads the header names again (or clears them without a header).</summary>
    private void RequestHeader()
    {
        _headerGeneration++;
        _headerWanted = Dialect.HasHeader;
        if (!_headerWanted) HeaderNames = null;
        else TryReadHeader();
    }

    /// <summary>Reads record 0 on the thread pool once the index has closed it (or completed).</summary>
    private void TryReadHeader()
    {
        var index = Index;
        long count = index.RecordCount;
        if (!_headerWanted || !(count >= 2 || (count == 1 && index.IsComplete))) return;
        _headerWanted = false;
        _ = ReadHeaderAsync(index, _headerGeneration);
    }

    private async Task ReadHeaderAsync(CsvRecordIndex index, int generation)
    {
        var doc = Document;
        string[] names;
        try
        {
            names = await Task.Run(() =>
                CsvRecordReader.Read(doc, index, 0, MaxHeaderNameChars).Cells.Take(CsvGridView.MaxColumns).Select(c => c.Text).ToArray());
        }
        catch (Exception e)
        {
            // Rebuilt or disposed under the read (a newer request follows), or unreadable now: tried again on the next
            // index event.
            if (generation == _headerGeneration && !IsDisposed) _headerWanted = true;
            Trace.WriteLine($"LogLens: CSV header read failed: {e.Message}");
            return;
        }
        if (generation != _headerGeneration || IsDisposed || !ReferenceEquals(index, Index)) return;
        HeaderNames = names;
    }

    /// <summary>Stops indexing and releases the index (may wait for its run to stop: call on the thread pool).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Interlocked.Exchange(ref _sortCts, null)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The sort ended and disposed its source meanwhile.
        }
        var index = _index;
        Unsubscribe(index);
        _rows.Dispose();
        index.Dispose();
    }
}

/// <summary>A selection the view should make: <paramref name="Anchor"/> to <paramref name="Caret"/> (view rows),
/// scrolled into view as <paramref name="Align"/> says.</summary>
public readonly record struct GridSelection(GridPosition Anchor, GridPosition Caret, ScrollAlign Align);
