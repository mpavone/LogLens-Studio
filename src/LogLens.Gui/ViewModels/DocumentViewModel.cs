using LogLens.Core.Viewing;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.TextView;
using Avalonia.Threading;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// One document tab: the open <see cref="LogDocument"/>, its rows, status bar, notifications and the reactions to
/// external changes (spec §7.1). Members are used on the UI thread; document events are marshalled to it.
/// Also keeps the tab's view state (top row, horizontal offset, selection), because the text view is recreated
/// from the tab template when tabs are switched.
/// </summary>
public partial class DocumentViewModel : ObservableObject, IAsyncDisposable
{
    public const string BinaryWarning = "This looks like a binary file";
    public const string ReloadedNotice = "File was truncated or replaced — reloaded";
    public const string RotatedNotice = "File rotated — now showing the new file";
    /// <summary>Status bar indicator shown for <see cref="ModifiedIndicatorDuration"/> after another program
    /// changed the file (growth or rewrite). LogLens never locks files (spec §7.1), so this is the user's cue.</summary>
    public const string ModifiedNotice = "Modified by another program";
    public const string CopyTooLargeNotice = "Selection too large to copy (> 64 MB) — use Export";

    /// <summary>A NUL byte in this many leading bytes marks a (single-byte or UTF-8) file as binary.</summary>
    internal const int BinarySampleBytes = BinaryCheck.SampleBytes;

    /// <summary>How long <see cref="ModifiedNotice"/> stays after the last change.</summary>
    internal static readonly TimeSpan ModifiedIndicatorDuration = TimeSpan.FromSeconds(5);

    /// <summary>Least time between two status updates caused by indexing progress (≤ 10 per second).</summary>
    internal static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>After a reload the top row is restored once this many rows past it exist (or indexing ended),
    /// so the restored row can stay at the top of any window.</summary>
    private const long RestoreMargin = 1000;

    private readonly DocumentRowSource _documentRows;
    private readonly Dispatcher _dispatcher;   // the UI thread the tab was created on
    private readonly TimeProvider _time;
    private readonly ITimer _modifiedTimer;    // clears ModifiedNotice
    private DateTimeOffset _modifiedUntil;
    private int _disposed;
    private long _rowsVersion;           // Rows.Version the saved view state belongs to
    private long? _restoreRow;           // top row to restore after a reload, while the new index grows
    private int _visibleRows;            // page height reported by the view (0 = unknown)
    private bool _statusQueued;
    private long _lastStatusTimestamp;
    private long _lastRowCount;

    /// <param name="time">Clock of the <see cref="ModifiedNotice"/> timeout (test seam; the system clock by default).</param>
    internal DocumentViewModel(LogDocument doc, bool looksBinary, TimeProvider? time = null)
        : this(doc, looksBinary, time, formattedFrom: null, session: null)
    {
    }

    /// <summary>With <paramref name="formattedFrom"/>: the formatted view of that tab over <paramref name="session"/>'s
    /// copy (<paramref name="doc"/>), which the session owns and disposes.</summary>
    private DocumentViewModel(LogDocument doc, bool looksBinary, TimeProvider? time, DocumentViewModel? formattedFrom,
        FormattingSession? session)
    {
        _dispatcher = Dispatcher.UIThread;
        _time = time ?? TimeProvider.System;
        _modifiedTimer = _time.CreateTimer(_ => _dispatcher.Post(ClearModifiedIfExpired), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Document = doc;
        FormattedFrom = formattedFrom;
        Session = session;
        Path = formattedFrom?.Path ?? doc.Path;   // the source's: overrides, recent files, the Save As name
        _baseTitle = formattedFrom is null ? System.IO.Path.GetFileName(doc.Path) : formattedFrom.Title + FormattedTitleSuffix;
        _title = _baseTitle;
        _documentRows = new DocumentRowSource(doc);
        FormatLine = new FormatLineViewModel(doc, CurrentFormatLine);   // before Rows: a rows change refreshes it
        Rows = _documentRows;
        Notification = looksBinary ? BinaryWarning : null;
        Search = new SearchViewModel(doc, () => Rows, () => (SelectionAnchor, SelectionCaret), SelectMatch, Status);
        FindAll = new FindAllViewModel(doc, () => Rows, SelectCentered);
        Search.PropertyChanged += OnSearchPropertyChanged;
        FindAll.PropertyChanged += OnFindAllPropertyChanged;
        Search.Reveal = RevealLineAsync;   // into collapsed nodes
        FindAll.Reveal = RevealLineAsync;
        doc.Changed += OnDocumentChanged;
        UpdateStatus();   // after subscribing: what happened before is read here, what happens after arrives as events
        _lastRowCount = Rows.RowCount;
        if (session is not null) AttachSession(session);
    }

    /// <summary>Opens <paramref name="path"/> on the thread pool (encoding detection, binary check) and returns the
    /// tab on the caller's (UI) thread. Throws the open exceptions of <see cref="LogDocument.Open(string, LogDocumentOptions?)"/>.</summary>
    public static Task<DocumentViewModel> OpenAsync(string path, LockMode mode, AppSettings s, CancellationToken ct) =>
        OpenAsync(path, mode, s, (doc, binary) => new DocumentViewModel(doc, binary), ct);

    /// <summary>Like <see cref="OpenAsync(string, LockMode, AppSettings, CancellationToken)"/>, decoding with
    /// <paramref name="encoding"/> (null = detected).</summary>
    internal static Task<DocumentViewModel> OpenAsync(string path, LockMode mode, AppSettings s, System.Text.Encoding? encoding,
        CancellationToken ct) =>
        OpenAsync(path, mode, s, (doc, binary) => new DocumentViewModel(doc, binary), ct, encoding);

    /// <summary>Test seam: <paramref name="create"/> builds the tab from the opened document.</summary>
    internal static async Task<DocumentViewModel> OpenAsync(string path, LockMode mode, AppSettings s,
        Func<LogDocument, bool, DocumentViewModel> create, CancellationToken ct, System.Text.Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        var (doc, binary) = await Task.Run(() =>
        {
            var d = LogDocument.Open(path, new LogDocumentOptions { LockMode = mode, EncodingOverride = encoding });
            try
            {
                ct.ThrowIfCancellationRequested();
                return (d, LooksBinary(d));
            }
            catch
            {
                d.Dispose();
                throw;
            }
        }, ct);
        if (ct.IsCancellationRequested)
        {
            await Task.Run(doc.Dispose, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
        }
        try
        {
            return create(doc, binary);
        }
        catch
        {
            await Task.Run(doc.Dispose, CancellationToken.None);   // may wait for the indexer to stop
            throw;
        }
    }

    public LogDocument Document { get; }

    /// <summary>True while the top row saved before a reload is being restored.</summary>
    internal bool IsRestoringTopRow => _restoreRow is not null;

    /// <summary>The user scrolled the view (wheel, keys, scroll bar): stop restoring the pre-reload top row.</summary>
    public void OnUserScrolled()
    {
        _restoreRow = null;
        if (!_gridPositionToGrid) CancelGridPosition();   // the text's place to come: the reader moved on
        ClearPendingTop();   // the formatted view's position to come: the reader moved on
        CancelRecordGoTo();
        CancelPlaceMove();   // the place a fold change still awaits: the reader moved on
    }

    /// <summary>The rows shown: all lines, or the find-all results when <see cref="FilterEnabled"/>.</summary>
    [ObservableProperty]
    private IRowSource _rows = null!;

    /// <summary>The file name; " · formatted" for a formatted view, " · grid" in grid mode.</summary>
    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    private readonly string _baseTitle;
    private string _title;

    public string Path { get; }

    /// <summary>Tail mode: sets <see cref="LogDocument.Follow"/> (rotation is followed) and keeps the view at the end
    /// while the file grows.</summary>
    public bool Follow
    {
        get => Document.Follow;
        set
        {
            if (Document.Follow == value) return;
            Document.Follow = value;
            // A JSON Lines formatted tab: its source follows too, so a rotation formats the new file (not a deletion).
            if (FollowsSource && FormattedFrom is { } source) source.Document.Follow = value || SourceOwnFollow;
            OnPropertyChanged();
            Status.FollowState = value ? "Follow: on" : "Follow: off";
            if (!value) return;
            _restoreRow = null;   // the end wins over a position kept across a reload
            RequestScrollToEnd();
        }
    }

    /// <summary>View › Follow (Ctrl+Shift+F).</summary>
    [RelayCommand]
    private void ToggleFollow() => Follow = !Follow;

    /// <summary>A message shown above the text until dismissed (binary file, reload, rotation, refused copy).</summary>
    [ObservableProperty]
    private string? _notification;

    public StatusBarViewModel Status { get; } = new();

    /// <summary>The search bar (find next/previous, highlights) of this tab.</summary>
    public SearchViewModel Search { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Saved top row (may exceed the rows: the view clamps it).</summary>
    public long TopRow { get; private set; }

    public double HorizontalOffset { get; private set; }

    public TextPosition SelectionAnchor { get; private set; }

    public TextPosition SelectionCaret { get; private set; }

    /// <summary>Raised (UI thread) when the view should select <see cref="SelectionAnchor"/>..<see cref="SelectionCaret"/>
    /// and reveal the caret (a search match).</summary>
    public event EventHandler? SelectionRequested;

    /// <summary>Raised (UI thread) when the view should scroll to the last row (follow).</summary>
    public event EventHandler? ScrollToEndRequested;

    /// <summary>Raised (UI thread) after a reload or rotation replaced the content (after the format detection started).</summary>
    internal event EventHandler? ContentReplaced;

    /// <summary>Raised (UI thread) when the view should show this row at the top (position kept across a reload).</summary>
    public event EventHandler<long>? ScrollToRowRequested;

    /// <summary>The view's scroll position and page height in rows (cheap; called from the view's viewport handler,
    /// possibly during layout). Ignored while a reload is being restored or when the view still shows rows of an older
    /// version.</summary>
    public void ReportViewport(long topRow, double horizontalOffset, int visibleRows = 0)
    {
        if (_restoreRow is not null || Rows.Version != _rowsVersion) return;
        TopRow = topRow;
        _visibleRows = visibleRows;
        HorizontalOffset = horizontalOffset;
        UpdateRecordStatus();
    }

    /// <summary>The view's selection (cheap); ignored for rows of an older version.</summary>
    /// <param name="anchor">Selection anchor.</param>
    /// <param name="caret">Caret.</param>
    /// <param name="searchText">The selection as a search pattern (see <see cref="SelectionSearchText"/>), when the view
    /// has it.</param>
    public void ReportSelection(TextPosition anchor, TextPosition caret, string? searchText = null)
    {
        if (Rows.Version != _rowsVersion) return;
        bool moved = anchor != SelectionAnchor || caret != SelectionCaret;
        SelectionAnchor = anchor;
        SelectionCaret = caret;
        UpdateCanExport();
        UpdateTextCommands(searchText);
        if (moved) FormatLine.CaretMoved();   // not a view restoring the selection it was given
    }

    /// <summary>How the view reveals the caret of the last <see cref="SelectionRequested"/>: the least scroll
    /// (<see cref="ScrollAlign.MinimalReveal"/>, a search match) or <see cref="ScrollAlign.Center"/> (a find-all result,
    /// a filter toggle).</summary>
    public ScrollAlign SelectionRevealAlign { get; private set; } = ScrollAlign.MinimalReveal;

    /// <summary>A search selected a match: kept here (a tab not shown restores it when its view is created) and
    /// handed to the view.</summary>
    private void SelectMatch(TextPosition anchor, TextPosition caret) => Select(anchor, caret, ScrollAlign.MinimalReveal);

    private void SelectCentered(TextPosition anchor, TextPosition caret) => Select(anchor, caret, ScrollAlign.Center);

    private void Select(TextPosition anchor, TextPosition caret, ScrollAlign align)
    {
        SelectionRevealAlign = align;
        SelectionAnchor = anchor;
        SelectionCaret = caret;
        UpdateCanExport();
        UpdateTextCommands(null);   // until the view reports the new selection's text
        FormatLine.CaretMoved();
        SelectionRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Copy refused by the clipboard limit and the export offered instead declined (or not offered).</summary>
    public void OnCopyTooLarge() => Notification = CopyTooLargeNotice;

    [RelayCommand]
    private void DismissNotification() => Notification = null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Search.Cancel();
        FindAll.Cancel();
        FormatLine.Cancel();
        CancelExport();
        CancelGoToLine();
        Document.Changed -= OnDocumentChanged;
        DetachSession();
        StopFolding(showDocumentRows: false);
        CloseYamlView();
        await DisposeGridAsync();   // before the document: the index reads it
        _modifiedTimer.Dispose();
        _documentRows.Dispose();
        Release(Rows);
        await StopExportAsync();   // the export may be inside a read: the document stays open until it stopped
        // A formatted copy belongs to its session, which disposes it.
        if (FormattedFrom is null) await Task.Run(Document.Dispose).ConfigureAwait(false);   // may wait for the indexer to stop
        GC.SuppressFinalize(this);
    }

    partial void OnRowsChanged(IRowSource value)
    {
        _rowsVersion = value.Version;
        _lastRowCount = value.RowCount;
        ResetViewState(0);
        UpdateRecordStatus();
    }

    private static bool LooksBinary(LogDocument doc) => BinaryCheck.LooksBinary(doc);

    /// <summary>Document thread-pool thread: hand the event to the UI thread.</summary>
    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (IsDisposed) return;
        _dispatcher.Post(() => OnDocumentChangedOnUi(e));
    }

    internal void OnDocumentChangedOnUi(DocumentChangedEventArgs e)
    {
        if (IsDisposed) return;
        RefreshCopyDepths();   // the copy document grew: its depths may have too
        switch (e.Kind)
        {
            case DocumentChangeKind.IndexProgress:
                ScheduleStatusUpdate();
                break;
            case DocumentChangeKind.Appended:
                if (FormattedFrom is null) ShowModified();   // a formatted copy grows as it is written
                UpdateStatus();
                ScheduleYamlRestart();
                break;
            case DocumentChangeKind.Reloaded:
                ResetFoldingAfterReplace();
                RedetectFormat();
                ShowModified();
                DropFindAllResults();
                _rowsVersion = Rows.Version;
                // Follow keeps the view at the end: there is no position to restore.
                _restoreRow = Follow ? null : TopRow;
                ResetViewState(Follow ? long.MaxValue : TopRow);
                Notification = ReloadedNotice + (ClearBookmarks() ? BookmarksClearedSuffix : "");
                UpdateStatus();
                if (Follow) ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
                RestartYamlAfterReplace();
                ContentReplaced?.Invoke(this, EventArgs.Empty);
                break;
            case DocumentChangeKind.Rotated:
                ResetFoldingAfterReplace();
                RedetectFormat();
                DropFindAllResults();
                _rowsVersion = Rows.Version;
                _restoreRow = null;
                ResetViewState(Follow ? long.MaxValue : 0);
                Notification = RotatedNotice + (ClearBookmarks() ? BookmarksClearedSuffix : "");
                UpdateStatus();
                if (Follow) ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
                RestartYamlAfterReplace();
                ContentReplaced?.Invoke(this, EventArgs.Empty);
                break;
            default:
                UpdateStatus();
                break;
        }
        RestoreTopRow(final: e.Kind == DocumentChangeKind.IndexCompleted);
        ContinueGoToLine();
        ContinuePendingTop();   // only checks a line already known (no .offsets read)
        FormatLine.Retry(resolve: false);   // likewise for a Format Line panel waiting for its line

        long count = Rows.RowCount;
        bool grew = count > _lastRowCount;
        _lastRowCount = count;
        if (Follow && (grew || e.Kind == DocumentChangeKind.Appended)) RequestScrollToEnd();
    }

    /// <summary>Shows <see cref="ModifiedNotice"/>; each change restarts its <see cref="ModifiedIndicatorDuration"/>.</summary>
    private void ShowModified()
    {
        Status.ExternalChange = ModifiedNotice;
        _modifiedUntil = _time.GetUtcNow() + ModifiedIndicatorDuration;
        _modifiedTimer.Change(ModifiedIndicatorDuration, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Timer (posted to the UI thread): clears the indicator unless a later change restarted it meanwhile.</summary>
    private void ClearModifiedIfExpired()
    {
        if (IsDisposed || _time.GetUtcNow() < _modifiedUntil) return;
        Status.ExternalChange = null;
    }

    /// <summary>After a reload: asks the view to show the saved top row again as the new index reaches it.</summary>
    private void RestoreTopRow(bool final)
    {
        if (_restoreRow is not { } row) return;
        long count = Rows.RowCount;
        if (count == 0 && !final) return;
        bool done = final || count - row >= RestoreMargin;
        if (done) _restoreRow = null;
        ScrollToRowRequested?.Invoke(this, row);
    }

    private void ResetViewState(long topRow)
    {
        TopRow = topRow;
        HorizontalOffset = 0;
        SelectionAnchor = default;
        SelectionCaret = default;
        UpdateCanExport();
        UpdateTextCommands(null);
        FormatLine.Refresh();   // other rows or new content
    }

    private void RequestScrollToEnd()
    {
        if (_restoreRow is null) TopRow = long.MaxValue;   // a detached view restores to the end
        ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Indexing progress: at most one status update per <see cref="StatusInterval"/>; the last one is delayed,
    /// never dropped.</summary>
    private void ScheduleStatusUpdate()
    {
        if (_statusQueued) return;
        var wait = StatusInterval - Stopwatch.GetElapsedTime(_lastStatusTimestamp);
        if (wait <= TimeSpan.Zero)
        {
            UpdateStatus();
            return;
        }
        _statusQueued = true;
        DispatcherTimer.RunOnce(() =>
        {
            _statusQueued = false;
            if (!IsDisposed) UpdateStatus();
        }, wait);
    }

    private void UpdateStatus()
    {
        _lastStatusTimestamp = Stopwatch.GetTimestamp();
        Status.Update(Document, Follow);
    }
}
