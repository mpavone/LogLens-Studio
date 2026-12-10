using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MLogPad.Core.Documents;
using MLogPad.Core.IO;
using MLogPad.Gui.Settings;
using MLogPad.Gui.TextView;
using Avalonia.Threading;

namespace MLogPad.Gui.ViewModels;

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
    public const string CopyTooLargeNotice = "Selection too large to copy (> 64 MB) — use Export";

    /// <summary>A NUL byte in this many leading bytes marks a (single-byte or UTF-8) file as binary.</summary>
    internal const int BinarySampleBytes = 64 * 1024;

    /// <summary>Least time between two status updates caused by indexing progress (≤ 10 per second).</summary>
    internal static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>After a reload the top row is restored once this many rows past it exist (or indexing ended),
    /// so the restored row can stay at the top of any window.</summary>
    private const long RestoreMargin = 1000;

    private readonly DocumentRowSource _documentRows;
    private readonly Dispatcher _dispatcher;   // the UI thread the tab was created on
    private int _disposed;
    private long _rowsVersion;           // Rows.Version the saved view state belongs to
    private long? _restoreRow;           // top row to restore after a reload, while the new index grows
    private bool _statusQueued;
    private long _lastStatusTimestamp;
    private long _lastRowCount;

    private DocumentViewModel(LogDocument doc, bool looksBinary, IUserPrompt? prompt)
    {
        _dispatcher = Dispatcher.UIThread;
        Document = doc;
        Lock = new LockModeViewModel(doc, prompt, () => Follow);
        Status.Lock = Lock;
        Path = doc.Path;
        Title = System.IO.Path.GetFileName(doc.Path);
        _documentRows = new DocumentRowSource(doc);
        Rows = _documentRows;
        Notification = looksBinary ? BinaryWarning : null;
        doc.Changed += OnDocumentChanged;
        UpdateStatus();   // after subscribing: what happened before is read here, what happens after arrives as events
        _lastRowCount = Rows.RowCount;
    }

    /// <summary>Opens <paramref name="path"/> on the thread pool (encoding detection, binary check) and returns the
    /// tab on the caller's (UI) thread. Throws the open exceptions of <see cref="LogDocument.Open(string, LogDocumentOptions?)"/>.</summary>
    public static Task<DocumentViewModel> OpenAsync(string path, LockMode mode, AppSettings s, CancellationToken ct,
        IUserPrompt? prompt = null) =>
        OpenAsync(path, mode, s, (doc, binary) => new DocumentViewModel(doc, binary, prompt), ct);

    /// <summary>Test seam: <paramref name="create"/> builds the tab from the opened document.</summary>
    internal static async Task<DocumentViewModel> OpenAsync(string path, LockMode mode, AppSettings s,
        Func<LogDocument, bool, DocumentViewModel> create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        var (doc, binary) = await Task.Run(() =>
        {
            var d = LogDocument.Open(path, new LogDocumentOptions { LockMode = mode });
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

    /// <summary>The tab's lock mode selector; also the status bar's lock indicator.</summary>
    public LockModeViewModel Lock { get; }

    /// <summary>True while the top row saved before a reload is being restored.</summary>
    internal bool IsRestoringTopRow => _restoreRow is not null;

    /// <summary>The user scrolled the view (wheel, keys, scroll bar): stop restoring the pre-reload top row.</summary>
    public void OnUserScrolled() => _restoreRow = null;

    /// <summary>The rows shown (all lines; a filtered view replaces them, Task 10).</summary>
    [ObservableProperty]
    private IRowSource _rows = null!;

    public string Title { get; }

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
            OnPropertyChanged();
            Status.FollowState = value ? "Follow: on" : "Follow: off";
            if (!value) return;
            _restoreRow = null;   // the end wins over a position kept across a reload
            RequestScrollToEnd();
        }
    }

    /// <summary>A message shown above the text until dismissed (binary file, reload, rotation, refused copy).</summary>
    [ObservableProperty]
    private string? _notification;

    public StatusBarViewModel Status { get; } = new();

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Saved top row (may exceed the rows: the view clamps it).</summary>
    public long TopRow { get; private set; }

    public double HorizontalOffset { get; private set; }

    public TextPosition SelectionAnchor { get; private set; }

    public TextPosition SelectionCaret { get; private set; }

    /// <summary>Raised (UI thread) when the view should scroll to the last row (follow).</summary>
    public event EventHandler? ScrollToEndRequested;

    /// <summary>Raised (UI thread) when the view should show this row at the top (position kept across a reload).</summary>
    public event EventHandler<long>? ScrollToRowRequested;

    /// <summary>The view's scroll position (cheap; called from the view's viewport handler, possibly during layout).
    /// Ignored while a reload is being restored or when the view still shows rows of an older version.</summary>
    public void ReportViewport(long topRow, double horizontalOffset)
    {
        if (_restoreRow is not null || Rows.Version != _rowsVersion) return;
        TopRow = topRow;
        HorizontalOffset = horizontalOffset;
    }

    /// <summary>The view's selection (cheap); ignored for rows of an older version.</summary>
    public void ReportSelection(TextPosition anchor, TextPosition caret)
    {
        if (Rows.Version != _rowsVersion) return;
        SelectionAnchor = anchor;
        SelectionCaret = caret;
    }

    /// <summary>Copy refused by the clipboard limit (the export offer comes with Task 12).</summary>
    public void OnCopyTooLarge() => Notification = CopyTooLargeNotice;

    [RelayCommand]
    private void DismissNotification() => Notification = null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Lock.Close();
        Document.Changed -= OnDocumentChanged;
        _documentRows.Dispose();
        await Task.Run(Document.Dispose).ConfigureAwait(false);   // may wait for the indexer to stop
        GC.SuppressFinalize(this);
    }

    partial void OnRowsChanged(IRowSource value)
    {
        _rowsVersion = value.Version;
        _lastRowCount = value.RowCount;
        ResetViewState(0);
    }

    private static bool LooksBinary(LogDocument doc)
    {
        if (doc.Encoding.CodeUnitSize != 1) return false;   // UTF-16 text is full of NUL bytes
        var sample = new byte[(int)Math.Min(doc.ByteLength, BinarySampleBytes)];
        int read = doc.ReadBytes(0, sample);
        return sample.AsSpan(0, read).Contains((byte)0);
    }

    /// <summary>Document thread-pool thread: hand the event to the UI thread.</summary>
    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (IsDisposed) return;
        _dispatcher.Post(() => OnDocumentChangedOnUi(e));
    }

    internal void OnDocumentChangedOnUi(DocumentChangedEventArgs e)
    {
        if (IsDisposed) return;
        switch (e.Kind)
        {
            case DocumentChangeKind.IndexProgress:
                ScheduleStatusUpdate();
                break;
            case DocumentChangeKind.Reloaded:
                _rowsVersion = Rows.Version;
                // Follow keeps the view at the end: there is no position to restore.
                _restoreRow = Follow ? null : TopRow;
                ResetViewState(Follow ? long.MaxValue : TopRow);
                Notification = ReloadedNotice;
                UpdateStatus();
                if (Follow) ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
                break;
            case DocumentChangeKind.Rotated:
                _rowsVersion = Rows.Version;
                _restoreRow = null;
                ResetViewState(Follow ? long.MaxValue : 0);
                Notification = RotatedNotice;
                UpdateStatus();
                if (Follow) ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
                break;
            default:
                UpdateStatus();
                break;
        }
        RestoreTopRow(final: e.Kind == DocumentChangeKind.IndexCompleted);

        long count = Rows.RowCount;
        bool grew = count > _lastRowCount;
        _lastRowCount = count;
        if (Follow && (grew || e.Kind == DocumentChangeKind.Appended)) RequestScrollToEnd();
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
        Lock.Refresh();
    }
}
