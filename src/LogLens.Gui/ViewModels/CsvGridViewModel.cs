using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Viewing;
using LogLens.Gui.Grid;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The CSV grid of a tab (its grid mode): the record index of the tab's document in the tab's dialect, the rows (the
/// data records), the header names and the grid's place (top row, caret). A delimiter or quote change rebuilds the
/// index (the old one is disposed); the header choice only changes the rows and the names (M3). The header names are
/// read from record 0 on the thread pool, once the index has it. Members are used on the UI thread; the index's
/// events are marshalled to it.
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

    /// <summary>The data records (the header record skipped when <see cref="CsvDialect.HasHeader"/>).</summary>
    public IRowSource Rows => _rows;

    /// <summary>The header record's cells; null without a header (the grid shows letters) or until it is read.</summary>
    public IReadOnlyList<string>? HeaderNames
    {
        get => _headerNames;
        private set => SetProperty(ref _headerNames, value);
    }

    /// <summary>The caret cell (view rows), as the view reports it.</summary>
    public GridPosition Caret { get; private set; }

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
        Caret = default;
        ShowRowAtTop(0);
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

    private void ReplaceRows(CsvRecordRowSource rows)
    {
        _rows = rows;
        OnPropertyChanged(nameof(Rows));
        RaiseStatusChanged();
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
    public void ReportCaret(GridPosition caret)
    {
        if (caret == Caret) return;
        Caret = caret;
        RaiseStatusChanged();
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
        if (!index.IsComplete) return IndexingText(index.IndexedBytes, Document.ByteLength);
        long rows = Math.Max(0, index.RecordCount - (Dialect.HasHeader ? 1 : 0));
        long n = rows == 0 ? 0 : DataRowNumber(Math.Clamp(Caret.Row, 0, Math.Max(0, Rows.RowCount - 1)));
        return string.Create(CultureInfo.InvariantCulture, $"record {n:N0} / {rows:N0}");
    }

    /// <summary>"Indexing records {p}%", p of the document's bytes (0–99).</summary>
    internal static string IndexingText(long indexed, long length) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Indexing records {(length <= 0 ? 0 : (int)Math.Clamp(indexed * 100.0 / length, 0, 99))}%");

    /// <summary>The 1-based data row number of view row <paramref name="row"/> (M4): its record less the header.</summary>
    internal long DataRowNumber(long row) =>
        Rows.DocumentLine(row) is >= 0 and var record ? record - (Dialect.HasHeader ? 1 : 0) + 1 : row + 1;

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
            if (Interlocked.Exchange(ref _indexRebuilt, 0) != 0) RequestHeader();   // record 0 may be another now
            else TryReadHeader();
            RaiseStatusChanged();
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
                CsvRecordReader.Read(doc, index, 0, MaxHeaderNameChars).Cells.Select(c => c.Text).ToArray());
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
        var index = _index;
        Unsubscribe(index);
        _rows.Dispose();
        index.Dispose();
    }
}
