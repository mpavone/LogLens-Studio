using LogLens.Core.Folding;
using LogLens.Core.Viewing;
using System.Collections.Immutable;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// Go to line and bookmarks of a tab. Both work on document lines: in the filtered view a go-to lands on the nearest
/// shown line (at or after the line asked, else the last shown one) and says so; the bookmark keys visit the bookmarks
/// whose lines are shown. Bookmarks belong to the tab and are cleared by a reload or rotation; the main window keeps
/// those of the plain view in the settings for the next start. A JSON Lines
/// formatted view goes to and bookmarks records (see DocumentViewModel.Records.cs).
/// </summary>
public partial class DocumentViewModel
{
    public const string WaitingForIndexNotice = "Waiting for indexing… (Esc to cancel)";
    public const string NoBookmarksNotice = "No bookmarks";
    public const string NoShownBookmarksNotice = "No bookmarks in the filtered view";
    /// <summary>Appended to the reload/rotation notification when bookmarks were cleared.</summary>
    public const string BookmarksClearedSuffix = " — bookmarks cleared";

    private ImmutableSortedSet<long> _bookmarks = ImmutableSortedSet<long>.Empty;
    private PendingGoTo? _pendingGoTo;

    /// <summary>A go-to waiting for the index to reach its line (or, JSON Lines, for the formatter to reach the record
    /// of <see cref="RecordSourceLine"/>).</summary>
    private sealed class PendingGoTo(long line, int matchStart = 0, int matchLength = 0, long recordSourceLine = -1)
    {
        public long Line { get; set; } = line;
        /// <summary>JSON Lines: the 0-based source line whose record is awaited; -1 once <see cref="Line"/> is known.</summary>
        public long RecordSourceLine { get; set; } = recordSourceLine;
        /// <summary>The line is known to come (a formatted record's line): waited for even while the growing copy's
        /// index has caught up with what was written so far.</summary>
        public bool AwaitCopy { get; set; }
        public int MatchStart { get; } = matchStart;
        public int MatchLength { get; } = matchLength;
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Test seam: replaces <see cref="LogLens.Core.Documents.LogDocument.IsIndexComplete"/>.</summary>
    internal Func<bool>? IndexCompleteOverride { get; set; }

    private bool IndexComplete => IndexCompleteOverride?.Invoke() ?? Document.IsIndexComplete;

    /// <summary>Bookmarked document lines (0-based), in order; a new set after each change
    /// (<see cref="System.ComponentModel.INotifyPropertyChanged.PropertyChanged"/>).</summary>
    public IReadOnlySet<long> Bookmarks => _bookmarks;

    /// <summary>Puts the caret at the start of 1-based <paramref name="oneBasedLine"/>, centered. The line is clamped to
    /// the file; a line the index has not reached yet is gone to once it has (the status says "Waiting for indexing…";
    /// <see cref="CancelGoToLine"/>, Esc or another go-to cancel the wait). Completes with true once the caret moved,
    /// false when cancelled or the file is empty. A JSON Lines formatted view takes a source line: the caret goes to
    /// its record's first line.</summary>
    public Task<bool> GoToLine(long oneBasedLine) => CopyRecords is { } records
        ? GoToRecord(records, oneBasedLine)
        : GoTo(oneBasedLine <= 1 ? 0 : oneBasedLine - 1, 0, 0);

    /// <summary>As <see cref="GoToLine"/> for 0-based <paramref name="line"/>, selecting the match
    /// [<paramref name="matchStart"/>, + <paramref name="matchLength"/>) on it, in chars of the displayed text: the
    /// caller passes a match within the displayed part of the line (the display cap). On a line the filtered view does
    /// not show, the caret goes to the start of the nearest shown line.</summary>
    public Task<bool> GoToMatch(long line, int matchStart, int matchLength) =>
        GoTo(Math.Max(0, line), Math.Max(0, matchStart), Math.Max(0, matchLength));

    private Task<bool> GoTo(long line, int matchStart, int matchLength)
    {
        CancelGoToLine();
        if (line < Document.LineCount || IndexComplete) return GoToShownLine(line, matchStart, matchLength);
        var pending = new PendingGoTo(line, matchStart, matchLength);
        _pendingGoTo = pending;
        Status.Navigation = WaitingForIndexNotice;
        return pending.Done.Task;
    }

    /// <summary>Stops a go-to waiting for the index (it completes with false); in grid mode, a go to row.</summary>
    public void CancelGoToLine()
    {
        CancelGridGoTo();
        if (_pendingGoTo is not { } pending) return;
        _pendingGoTo = null;
        Status.Navigation = null;
        pending.Done.TrySetResult(false);
    }

    /// <summary>After each document change: the waiting go-to goes once its line is indexed or indexing ended.</summary>
    private void ContinueGoToLine()
    {
        if (_pendingGoTo is not { } pending) return;
        if (pending.RecordSourceLine >= 0 && !ContinueRecordGoTo(pending)) return;
        if (pending.Line >= Document.LineCount && (!IndexComplete || pending.AwaitCopy)) return;
        _pendingGoTo = null;
        _ = CompleteGoToAsync(pending);
    }

    private async Task CompleteGoToAsync(PendingGoTo pending) =>
        pending.Done.TrySetResult(await GoToShownLine(pending.Line, pending.MatchStart, pending.MatchLength));

    /// <summary><see cref="GoToDocumentLine"/>, after revealing the line when the folded rows hide it (its collapsed
    /// ancestors are expanded first); false when the reveal was cancelled.</summary>
    private Task<bool> GoToShownLine(long line, int matchStart, int matchLength)
    {
        long lines = Document.LineCount;
        if (Rows is FoldingRowSource folding && lines > 0)
        {
            long target = Math.Min(line, lines - 1);
            if (!IsShown(folding, target)) return RevealAndGoAsync(target, line, matchStart, matchLength);
        }
        return Task.FromResult(GoToDocumentLine(line, matchStart, matchLength));
    }

    private async Task<bool> RevealAndGoAsync(long target, long line, int matchStart, int matchLength)
    {
        if (await RevealLineAsync(target, CancellationToken.None) is null || IsDisposed) return false;
        return GoToDocumentLine(line, matchStart, matchLength);
    }

    private bool GoToDocumentLine(long line, int matchStart = 0, int matchLength = 0)
    {
        Status.Navigation = null;
        long lines = Document.LineCount;
        if (lines == 0) return false;
        line = Math.Min(line, lines - 1);
        var rows = Rows;
        long count = rows.RowCount;
        if (count == 0) return false;
        long row = rows.RowOfLine(line);
        if (row < 0) row = count - 1;   // after the last shown line (filtered view)
        long shown = rows.DocumentLine(row);
        if (shown != line)
            Status.Navigation = string.Create(CultureInfo.InvariantCulture,
                $"Line {line + 1:N0} is not in the filtered view — went to line {shown + 1:N0}");
        int start = shown == line ? matchStart : 0, end = shown == line ? matchStart + matchLength : 0;
        SelectCentered(new TextPosition(row, start), new TextPosition(row, end));
        return true;
    }

    /// <summary>Adds or removes the bookmark of the caret's line (Ctrl+F2); in a JSON Lines formatted view, of the
    /// caret's record.</summary>
    [RelayCommand(CanExecute = nameof(IsTextView))]
    public void ToggleBookmark()
    {
        long line = Rows.DocumentLine(SelectionCaret.Row);
        if (line < 0) return;
        if (CopyRecords is { } records)
        {
            ToggleRecordBookmark(records, line);
            return;
        }
        SetBookmarks(_bookmarks.Contains(line) ? _bookmarks.Remove(line) : _bookmarks.Add(line));
    }

    /// <summary>Goes to the next bookmark after the caret's line, wrapping to the first (F2).</summary>
    [RelayCommand(CanExecute = nameof(IsTextView))]
    public void NextBookmark() => GoToBookmark(forward: true);

    /// <summary>Goes to the previous bookmark before the caret's line, wrapping to the last (Shift+F2).</summary>
    [RelayCommand(CanExecute = nameof(IsTextView))]
    public void PreviousBookmark() => GoToBookmark(forward: false);

    private void GoToBookmark(bool forward)
    {
        Status.Navigation = null;
        var rows = Rows;
        long current = BookmarkOrigin(rows.DocumentLine(SelectionCaret.Row));
        // Bookmarks are few (set by hand): a scan is fine. Only bookmarks on shown lines are visited.
        long? first = null, next = null;
        // The folded rows: every bookmark counts, a hidden one is revealed (its collapsed nodes expanded).
        bool folded = rows is FoldingRowSource;
        foreach (long line in forward ? _bookmarks : _bookmarks.Reverse())
        {
            if (!folded && !IsShown(rows, line)) continue;
            first ??= line;
            if (next is null && (forward ? line > current : line < current)) next = line;
        }
        if (first is null)
        {
            Status.Navigation = _bookmarks.Count == 0 ? NoBookmarksNotice : NoShownBookmarksNotice;
            return;
        }
        long target = next ?? first.Value;   // wraps
        if (folded)
        {
            _ = GoTo(target, 0, 0);
            return;
        }
        long row = rows.RowOfLine(target);
        SelectCentered(new TextPosition(row, 0), new TextPosition(row, 0));
    }

    private static bool IsShown(IRowSource rows, long line)
    {
        long row = rows.RowOfLine(line);
        return row >= 0 && rows.DocumentLine(row) == line;
    }

    /// <summary>Gives a plain tab without bookmarks the bookmarks saved for its file (the next start). False when the tab
    /// is a formatted view, disposed, or got bookmarks meanwhile.</summary>
    public bool RestoreBookmarks(IEnumerable<long> lines)
    {
        if (IsDisposed || FormattedFrom is not null || !_bookmarks.IsEmpty) return false;
        var restored = ImmutableSortedSet.CreateRange(lines.Where(l => l >= 0));
        if (restored.IsEmpty) return false;
        SetBookmarks(restored);
        return true;
    }

    /// <summary>Reload or rotation: the bookmarks' line numbers mean nothing now. True when there were some.</summary>
    private bool ClearBookmarks()
    {
        if (_bookmarks.IsEmpty && _recordBookmarks.IsEmpty) return false;
        _recordBookmarks = ImmutableSortedSet<long>.Empty;
        SetBookmarks(ImmutableSortedSet<long>.Empty);
        return true;
    }

    private void SetBookmarks(ImmutableSortedSet<long> bookmarks)
    {
        _bookmarks = bookmarks;
        OnPropertyChanged(nameof(Bookmarks));
    }
}
